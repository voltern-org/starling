// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using GregsEx;
using Starling.RegExp;

// The NativeAOT binary can be older than the adjacent CoreCLR build.
var version = typeof(EcmaScriptMatcher).Assembly.GetName().Version!.ToString(3);
if (version != args[1])
{
    throw new InvalidOperationException($"Expected GregsEx {args[1]}, loaded {version}");
}

var fixture = JsonSerializer.Deserialize(Console.OpenStandardInput(), BenchJson.Default.Fixture)!;
var engine = args[0];
var profile = new EcmaScriptProfile(EcmaScriptFlags.None, UnicodeVersion.Unicode17_0);
foreach (var family in fixture.Families)
{
    int slots = Math.Max(1, family[0].Groups.Length);
    switch (engine)
    {
        case "Starling":
            MeasureUses(family, source =>
            {
                var regex = CompiledRegex.Compile(source, RegexFlags.None);
                return (regex, regex.CaptureCount + 1);
            }, () => new int[2 * slots], Pike, (spans, i) => (spans[2 * i], spans[2 * i + 1] - spans[2 * i]));
            break;
        case "GregsEx":
            MeasureUses(family, source =>
            {
                var pattern = RegexPattern.Parse(source, profile);
                return (EcmaScriptMatcher.Bind(pattern, frameCapacity: 16), pattern.GroupCount);
            }, () => new RegexCapture[slots], Exec, (groups, i) => (groups[i].Index, groups[i].Length));
            break;
        default:
            throw new ArgumentException(engine);
    }
}

foreach (var test in fixture.Cases)
{
    switch (engine)
    {
        case "Starling":
            if (!RegexFlagParser.TryParse(test.Flags, out var flags, out string? error))
            {
                throw new ArgumentException(error);
            }

            var regex = CompiledRegex.Compile(test.Pattern, flags);
            var offsets = new int[2 * (regex.CaptureCount + 1)];
            int Starling() => Pike(regex, test.Input, offsets);
            test.Check(Starling(), regex.CaptureCount + 1, i => (offsets[i * 2], offsets[i * 2 + 1] - offsets[i * 2]));
            Measure(test.Name, Starling, test.Expected);
            break;
        case "GregsEx":
            var options = test.Flags switch
            {
                "" => EcmaScriptFlags.None,
                "i" => EcmaScriptFlags.IgnoreCase,
                "u" => EcmaScriptFlags.Unicode,
                "v" => EcmaScriptFlags.UnicodeSets,
                _ => throw new ArgumentException(test.Flags)
            };
            var pattern = RegexPattern.Parse(test.Pattern, new EcmaScriptProfile(options, UnicodeVersion.Unicode17_0));
            using (var session = EcmaScriptMatcher.Bind(pattern))
            {
                var buffer = new RegexCapture[pattern.GroupCount];
                int Run() => Exec(session, test.Input, buffer);
                try
                {
                    test.Check(Run(), buffer.Length, i => (buffer[i].Index, buffer[i].Length));
                }
                catch (RegexExecutionException ex) when (ex.Failure.Code == RegexExecutionFailureCode.WorkLimitExceeded)
                {
                    var failure = new Limit(test.Name, ex.Failure.Code.ToString(), ex.Failure.WorkConsumed);
                    Console.WriteLine(JsonSerializer.Serialize(failure, BenchJson.Default.Limit));
                    break;
                }

                Measure(test.Name, Run, test.Expected);
            }

            break;
    }
}

static int Pike(CompiledRegex regex, string input, int[] spans) =>
    regex.ExecSpans(input, 0, spans) ? Score(spans[0], spans[1] - spans[0]) : -1;

static int Exec(EcmaScriptMatcher session, string input, RegexCapture[] groups) =>
    session.Exec(input, groups, out var match) switch
    {
        RegexSearchStatus.Match => Score(match.Index, match.Length),
        RegexSearchStatus.NoMatch => -1,
        _ => throw new RegexExecutionException(session.LastFailure)
    };

static int Score(int start, int length) => (start << 16) | length;

static void MeasureUses<TMatcher, TBuffer>(Case[] family,
    Func<string, (TMatcher Matcher, int GroupCount)> compile, Func<TBuffer> createBuffer,
    Func<TMatcher, string, TBuffer, int> exec, Func<TBuffer, int, (int Start, int Length)> capture)
{
    int count = family.Length / 10;
    var matchers = new (TMatcher Matcher, int GroupCount)[count];
    var buffers = new TBuffer[count];
    var scores = new int[count];
    for (int i = 0; i < count; i++)
    {
        buffers[i] = createBuffer();
    }

    var first = new Result(family[0].Name + "/first", count, []);
    var second = new Result(family[0].Name + "/second", count, []);
    for (int round = 0; round < 10; round++)
    {
        var batch = family.AsSpan(round * count, count);
        // Time the second call on the exact matcher that ran the first, before any warm-up.
        for (int use = 1; use <= 2; use++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < count; i++)
            {
                if (use == 1)
                {
                    matchers[i] = compile(batch[i].Pattern);
                }

                scores[i] = exec(matchers[i].Matcher, batch[i].Input, buffers[i]);
            }

            var elapsed = Stopwatch.GetElapsedTime(start);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            if (round >= 3)
            {
                (use == 1 ? first : second).Samples.Add(new Sample(elapsed.TotalNanoseconds / count, (double)bytes / count));
            }

            for (int i = 0; i < count; i++)
            {
                batch[i].Check(scores[i], matchers[i].GroupCount, j => capture(buffers[i], j));
            }
        }

        if (round == 9)
        {
            Console.WriteLine(JsonSerializer.Serialize(first, BenchJson.Default.Result));
            Console.WriteLine(JsonSerializer.Serialize(second, BenchJson.Default.Result));
            var test = batch[0];
            Measure(test.Name + "/warm", () => exec(matchers[0].Matcher, test.Input, buffers[0]), test.Expected);
        }

        foreach (var (matcher, _) in matchers)
        {
            (matcher as IDisposable)?.Dispose();
        }

        Array.Clear(matchers);
    }
}

static void Measure(string name, Func<int> operation, int expected)
{
    int count = 1;
    var samples = new List<Sample>();
    for (int round = 0; round < 10; round++)
    {
        long sum = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < count; i++)
        {
            sum += operation();
        }

        var elapsed = Stopwatch.GetElapsedTime(start);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        if (sum != (long)expected * count)
        {
            throw new InvalidOperationException($"{name}: expected {(long)expected * count}, got {sum}");
        }

        if (round < 3 && elapsed.TotalMilliseconds < 8)
        {
            count *= 2;
            round--;
        }
        else if (round >= 3)
        {
            samples.Add(new Sample(elapsed.TotalNanoseconds / count, (double)bytes / count));
        }
    }

    Console.WriteLine(JsonSerializer.Serialize(new Result(name, count, samples), BenchJson.Default.Result));
}

internal sealed record Fixture(Case[][] Families, Case[] Cases);
internal sealed record Case(string Name, string Pattern, string Flags, string Input, int Index, string[] Groups)
{
    public int Expected => Index < 0 ? -1 : (Index << 16) | Groups[0].Length;

    public void Check(int actual, int count, Func<int, (int Start, int Length)> capture)
    {
        if (actual != Expected || (Index >= 0 && count != Groups.Length))
        {
            throw new InvalidOperationException($"{Name}: incorrect match or group count");
        }

        for (int i = 0; i < Groups.Length; i++)
        {
            var (start, length) = capture(i);
            if (!Input.AsSpan(start, length).SequenceEqual(Groups[i]))
            {
                throw new InvalidOperationException($"{Name}: incorrect group {i}");
            }
        }
    }
}

internal sealed record Sample(double Ns, double Bytes);
internal sealed record Result(string Name, int Count, List<Sample> Samples);
internal sealed record Limit(string Name, string Error, long WorkConsumed);

[JsonSerializable(typeof(Fixture))]
[JsonSerializable(typeof(Result))]
[JsonSerializable(typeof(Limit))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class BenchJson : JsonSerializerContext;
