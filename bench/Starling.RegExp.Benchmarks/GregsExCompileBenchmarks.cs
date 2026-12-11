// SPDX-License-Identifier: Apache-2.0

using BenchmarkDotNet.Attributes;
using GregsEx;
using System.Text.RegularExpressions;

namespace Starling.RegExp.Benchmarks;

/// <summary>Cost of a first use of a new pattern: compile, then one search.
/// GregsEx pays for its workspace on the first search.</summary>
[MemoryDiagnoser]
public class GregsExCompileBenchmarks
{
    [ParamsSource(nameof(Patterns))]
    public string Pattern { get; set; } = "";

    public static IEnumerable<string> Patterns =>
    [
        "foo",
        @"\d{4}-\d{2}-\d{2}",
        @"(?<year>\d{4})-(?<month>\d{2})",
        @"^https?://[^\s/$.?#].[^\s]*$",
        @"^[a-z][a-zA-Z0-9]*$",
    ];

    private const string Input = "visit https://example.com on 2026-12-11 ok";
    private static readonly EcmaScriptProfile Profile = new(EcmaScriptFlags.None, UnicodeVersion.Unicode17_0);

    [Benchmark(Baseline = true)]
    public bool BclEcmaScript() =>
        new System.Text.RegularExpressions.Regex(Pattern, RegexOptions.ECMAScript | RegexOptions.CultureInvariant).IsMatch(Input);

    [Benchmark]
    public bool Pike() => CompiledRegex.Compile(Pattern, RegexFlags.None).Exec(Input, 0) is not null;

    [Benchmark]
    public RegexPattern GregsExParseOnly() => RegexPattern.Parse(Pattern, Profile);

    [Benchmark]
    public bool GregsExParseAndFirstSearch()
    {
        var pattern = RegexPattern.Parse(Pattern, Profile);
        using var workspace = pattern.CreateWorkspace(new RegexWorkspaceOptions(default, allowGrowth: true));
        return workspace.Find(Input, 0, out _) == RegexSearchStatus.Match;
    }
}
