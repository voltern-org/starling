using System.Collections.Concurrent;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;

namespace Starling.Js.Test262.Tests;

public enum ScenarioMode { NonStrict, Strict, Raw }

public enum Outcome { Pass, Fail, Timeout, Skip }

public sealed record ScenarioResult(string File, ScenarioMode Mode, Outcome Outcome, string? Detail);

/// <summary>
/// Parsed subset of a Test262 file's YAML frontmatter (<c>/*--- … ---*/</c>)
/// that the runner acts on. See https://github.com/tc39/test262/blob/main/INTERPRETING.md.
/// </summary>
public sealed class Test262Metadata
{
    public List<string> Flags { get; } = new();
    public List<string> Includes { get; } = new();
    public List<string> Features { get; } = new();
    public string? NegativePhase { get; set; }
    public string? NegativeType { get; set; }

    public bool IsRaw => Flags.Contains("raw");
    public bool IsModule => Flags.Contains("module");
    public bool IsAsync => Flags.Contains("async");
    public bool OnlyStrict => Flags.Contains("onlyStrict");
    public bool NoStrict => Flags.Contains("noStrict");
    public bool IsNegative => NegativePhase is not null;
}

/// <summary>
/// A self-contained Test262 harness runner: parses frontmatter, assembles the
/// required harness includes, runs each applicable scenario (non-strict / strict
/// / raw) in a fresh realm, and classifies the outcome (incl. negative-test and
/// async-<c>$DONE</c> handling). Reused across files; harness chunks are parsed
/// once and re-run per realm.
/// </summary>
public sealed class Test262Runner
{
    private readonly string _root;                 // testdata/test262
    private readonly string _harnessDir;
    private readonly ConcurrentDictionary<string, Chunk> _harnessCache = new(StringComparer.Ordinal);
    private readonly int _timeoutMs;

    public Test262Runner(string test262Root, int timeoutMs = 10_000)
    {
        _root = test262Root;
        _harnessDir = Path.Combine(test262Root, "harness");
        _timeoutMs = timeoutMs;
    }

    /// <summary>Test262 <c>features</c> tags that fall outside our targeted
    /// ECMAScript level (ES2024 / ES15): post-ES2024 proposals (ES2025+ and
    /// Stage-3 proposals) and explicitly out-of-scope subsystems (worker-only
    /// shared memory, tail calls, ECMA-402 Intl). An ES2024-conformant engine
    /// is not expected to implement these, so they are skipped rather than
    /// counted as failures. Kept deliberately conservative — only features that
    /// are unambiguously beyond ES2024.</summary>
    internal static readonly HashSet<string> OutOfScopeFeatures = new(StringComparer.Ordinal)
    {
        // Stage-3 proposals (not in any published edition):
        "decorators",
        "explicit-resource-management",
        "Temporal",
        "ShadowRealm",
        "import-attributes",
        "import-assertions",

        // Source-phase imports (`import source x from …`, `import.source(…)`):
        // a Stage-3 proposal beyond ES2024. Test262 tags it `source-phase-imports`
        // (plural); the earlier singular spelling never matched, so these were
        // run and counted as failures.
        "source-phase-imports",
        "source-phase-import",
        "import-defer",
        "tail-call-optimization",

        // Worker-only shared memory is outside this runner's scope:
        "Atomics",
        "SharedArrayBuffer",

        // ES2025+ library proposals:
        "set-methods",
        "Float16Array",
        "uint8array-base64",
        "regexp-duplicate-named-groups",
        "promise-try",
        "regexp-escape",
        "regexp-modifiers",
        "Array.fromAsync",
        "json-parse-with-source",
        "iterator-sequencing",

        // ECMA-402 (Intl) is outside this runner's scope:
        "Intl.DurationFormat",
        "Intl-enumeration",
        "Intl.Locale-info",
    };

    /// <summary>Tags from <see cref="OutOfScopeFeatures"/> to run anyway, read
    /// from <c>STARLING_TEST262_UNSKIP</c> (comma-separated).</summary>
    internal static readonly HashSet<string> UnskippedFeatures = new(
        (Environment.GetEnvironmentVariable("STARLING_TEST262_UNSKIP") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        StringComparer.Ordinal);

    /// <summary>Filesystem module host: resolves a (relative) specifier against
    /// the referrer's directory and reads the file. Lets dynamic <c>import()</c>
    /// in a Test262 script load that test's fixture modules from disk.</summary>
    private sealed class FsModuleHost : Starling.Js.Modules.IModuleHost
    {
        public string? Resolve(string specifier, string? referrer)
        {
            try
            {
                var baseDir = referrer is not null
                    ? Path.GetDirectoryName(referrer)
                    : Directory.GetCurrentDirectory();
                if (baseDir is null)
                {
                    return null;
                }
                // Only relative/absolute path specifiers are resolvable here;
                // bare specifiers (no leading . or /) have no mapping.
                if (!specifier.StartsWith('.') && !specifier.StartsWith('/'))
                {
                    return null;
                }

                return Path.GetFullPath(Path.Combine(baseDir, specifier));
            }
            catch { return null; }
        }

        public string? FetchSource(string resolvedUrl)
        {
            try { return File.Exists(resolvedUrl) ? File.ReadAllText(resolvedUrl) : null; }
            catch { return null; }
        }

        public byte[]? FetchBytes(string resolvedUrl)
        {
            try { return File.Exists(resolvedUrl) ? File.ReadAllBytes(resolvedUrl) : null; }
            catch { return null; }
        }
    }

    public IReadOnlyList<ScenarioResult> RunFile(string path)
    {
        string source;
        try { source = File.ReadAllText(path); }
        catch (Exception ex) { return new[] { new ScenarioResult(path, ScenarioMode.NonStrict, Outcome.Skip, "read: " + ex.Message) }; }

        var meta = ParseMetadata(source);
        var rel = Path.GetRelativePath(_root, path);

        // Skip tests that require a feature outside our targeted spec level
        // (ES2024 / ES15). These are post-ES2024 proposals or explicitly
        // out-of-scope subsystems — an
        // ES2024 engine is not expected to pass them, so counting them would
        // understate conformance against the targeted surface.
        foreach (var f in meta.Features)
        {
            if (OutOfScopeFeatures.Contains(f) && !UnskippedFeatures.Contains(f))
            {
                return new[] { new ScenarioResult(rel, ScenarioMode.NonStrict, Outcome.Skip, "out-of-scope:" + f) };
            }
        }

        var results = new List<ScenarioResult>();
        foreach (var mode in Modes(meta))
        {
            results.Add(RunScenario(rel, source, meta, mode, path));
        }

        return results;
    }

    internal static IEnumerable<ScenarioMode> Modes(Test262Metadata meta)
    {
        if (meta.IsRaw) { yield return ScenarioMode.Raw; yield break; }
        // Module code is always strict (§11.2.2) and is parsed/run as-is by the
        // loader — there is no non-strict variant and we must not inject a
        // "use strict" prologue. Run a single scenario.
        if (meta.IsModule) { yield return ScenarioMode.NonStrict; yield break; }
        if (!meta.OnlyStrict)
        {
            yield return ScenarioMode.NonStrict;
        }

        if (!meta.NoStrict)
        {
            yield return ScenarioMode.Strict;
        }
    }

    private ScenarioResult RunScenario(string rel, string source, Test262Metadata meta, ScenarioMode mode, string absPath)
    {
        Outcome outcome = Outcome.Fail;
        string? detail = null;

        // Cancellation reaches the VM's dispatch loop (polled every ~1024
        // opcodes), so a timed-out scenario actually STOPS instead of leaving a
        // spinning background thread. Hundreds of leaked spinners from
        // long-running buckets (built-ins string builders) used to starve the
        // scheduler until the whole run wedged.
        using var cts = new CancellationTokenSource();
        var ct = cts.Token;
        var worker = new Thread(() =>
        {
            try { (outcome, detail) = Execute(source, meta, mode, absPath, ct); }
            catch (Exception ex) { outcome = Outcome.Fail; detail = "host:" + ex.GetType().Name + ":" + Truncate(ex.Message); }
        }, maxStackSize: 64 * 1024 * 1024)  // headroom for the depth-1000 guard (~16 KB/frame)
        { IsBackground = true };

        worker.Start();
        if (!worker.Join(_timeoutMs))
        {
            cts.Cancel();
            // Give the dispatch loop a moment to observe the token and unwind;
            // a worker stuck outside the VM (native code) is abandoned as before.
            worker.Join(2_000);
            return new ScenarioResult(rel, mode, Outcome.Timeout, "timeout");
        }

        return new ScenarioResult(rel, mode, outcome, detail);
    }

    private (Outcome, string?) Execute(string source, Test262Metadata meta, ScenarioMode mode, string absPath, CancellationToken abort = default)
    {
        // ---- Negative parse: the test body itself must fail to parse. ----
        if (meta.IsNegative && meta.NegativePhase == "parse")
        {
            try
            {
                // Parse under the matching goal symbol: a [module] test uses the
                // Module goal (strict, [+Await] top level, module early errors via
                // ParseModule); a classic script uses ParseProgram. Module code
                // then runs its own early-error pass (CompileModule); a classic
                // script uses the script compiler. Routing each to its own goal +
                // compiler keeps module-only syntax (import/export at top level,
                // top-level await) and module-only early errors classified
                // correctly.
                var prog = meta.IsModule
                    ? new JsParser(source).ParseModule()
                    : new JsParser(WithStrict(source, mode)).ParseProgram();
                if (meta.IsModule)
                {
                    _ = JsCompiler.CompileModule(prog, "<test262>");
                }
                else
                {
                    _ = JsCompiler.Compile(prog, "<test262>");
                }

                return (Outcome.Fail, "expected parse error, parsed OK");
            }
            catch (JsParseException) { return (Outcome.Pass, null); }
            catch (Exception ex) when (IsParseLevel(ex)) { return (Outcome.Pass, null); }
            // A non-parse error means it parsed then failed — wrong phase.
            catch (Exception ex) { return (Outcome.Fail, "expected parse error, got " + ex.GetType().Name); }
        }

        // ---- Build a fresh realm + harness for an executable scenario. ----
        var runtime = new JsRuntime { AbortToken = abort, CanBlock = !meta.Flags.Contains("CanBlockIsFalse") };
        using var agents = new Test262Agents(abort);
        var printed = new List<string>();
        runtime.RegisterGlobal("print", args =>
        {
            printed.Add(args.Length > 0 && args[0].IsString ? args[0].AsString : Stringify(args.Length > 0 ? args[0] : JsValue.Undefined));
            return JsValue.Undefined;
        });
        var vm = new JsVm(runtime);

        // Wire a filesystem module loader so dynamic import() in a script AND
        // static import in a [module] test resolve the test's fixture modules
        // relative to the test file. The loader publishes itself on the realm so
        // the VM can reach it; we also keep the reference to drive module
        // evaluation for [module] tests below. The referrer for the entry is the
        // test body's absolute path (passed to LoadAndEvaluate / set as the
        // script chunk name) so specifiers resolve against the test file's dir.
        var loader = new Starling.Js.Modules.ModuleLoader(runtime, new FsModuleHost());

        try
        {
            // Minimal $262 host object (INTERPRETING.md §"Host-Defined Functions"),
            // now with createRealm()/evalScript()/detachArrayBuffer() so the
            // createRealm cluster runs instead of failing on a missing host fn.
            InstallHost262(runtime, vm);
            agents.Install(runtime);

            if (!meta.IsRaw)
            {
                RunHarness(vm, "assert.js");
                RunHarness(vm, "sta.js");
                if (meta.IsAsync)
                {
                    RunHarness(vm, "doneprintHandle.js");
                }

                foreach (var inc in meta.Includes)
                {
                    RunHarness(vm, inc);
                }
            }
        }
        catch (Exception ex)
        {
            return (Outcome.Fail, "harness:" + ex.GetType().Name + ":" + Truncate(ExtractMessage(ex)));
        }

        // ---- Run the test body. ----
        // For [module] tests, evaluate the test file through the module loader so
        // its static imports/exports resolve + link against on-disk fixtures and
        // top-level await drains the microtask/event loop (LoadAndEvaluate does
        // the resolve→link→evaluate→drain and rethrows the evaluation error). The
        // harness globals installed above (assert/$DONE/…) are shared on the same
        // realm, so the module body sees them. For classic scripts, name the chunk
        // with the test's absolute path so dynamic import() resolves relative to
        // the test file.
        try
        {
            if (meta.IsModule)
            {
                runtime.WithActiveVm(() => loader.LoadAndEvaluate(absPath));
            }
            else
            {
                RunSource(vm, WithStrict(source, mode), absPath);
            }
        }
        catch (JsThrow jt)
        {
            if (meta.IsNegative)
            {
                var name = ErrorName(jt.Value);
                return name == meta.NegativeType
                    ? (Outcome.Pass, null)
                    : (Outcome.Fail, $"expected {meta.NegativeType}, threw {FormatThrow(jt.Value)}");
            }
            return (Outcome.Fail, "threw " + FormatThrow(jt.Value));
        }
        catch (Exception ex) when (IsParseLevel(ex))
        {
            // A [module] test with `negative: phase: resolution, type: SyntaxError`
            // expects a fixture it imports to fail to parse. The loader reports
            // that fixture's parse error as a host-level exception; it passes
            // when the test's own body is a valid module.
            if (meta.IsModule && meta.NegativePhase == "resolution" && meta.NegativeType == "SyntaxError")
            {
                try
                {
                    _ = new JsParser(source).ParseModule();
                    return (Outcome.Pass, null);
                }
                catch (Exception bodyEx) when (IsParseLevel(bodyEx))
                {
                    return (Outcome.Fail, "parse:" + Truncate(bodyEx.Message));
                }
            }

            // Unexpected parse failure on a runnable test.
            return (Outcome.Fail, "parse:" + Truncate(ex.Message));
        }
        catch (Exception ex)
        {
            return (Outcome.Fail, "host:" + ex.GetType().Name + ":" + Truncate(ex.Message));
        }

        // Reached end without throwing.
        if (meta.IsNegative)
        {
            return (Outcome.Fail, $"expected {meta.NegativeType}, no throw");
        }

        if (meta.IsAsync)
        {
            agents.DrainTimeouts(runtime, () => printed.Exists(line => line.StartsWith("Test262:Async", StringComparison.Ordinal)));
            return printed.Contains("Test262:AsyncTestComplete")
                ? (Outcome.Pass, null)
                : (Outcome.Fail, "async incomplete: " + Truncate(string.Join("|", printed)));
        }

        return (Outcome.Pass, null);
    }

    private void RunHarness(JsVm vm, string name)
    {
        var chunk = _harnessCache.GetOrAdd(name, n =>
        {
            var src = File.ReadAllText(Path.Combine(_harnessDir, n));
            return JsCompiler.Compile(new JsParser(src).ParseProgram(), "<harness:" + n + ">");
        });
        vm.Run(chunk);
    }

    private static void RunSource(JsVm vm, string source, string name)
    {
        var chunk = JsCompiler.Compile(new JsParser(source).ParseProgram(), name);
        vm.Run(chunk);
    }

    /// <summary>Install the Test262 <c>$262</c> host object on a realm's global
    /// (INTERPRETING.md §"Host-Defined Functions"). Beyond the previous
    /// <c>global</c>/<c>detachArrayBuffer</c>/<c>gc</c> stubs this adds the two
    /// members the createRealm cluster needs:
    /// <list type="bullet">
    ///   <item><c>createRealm()</c> — returns the <c>$262</c> of a brand-new
    ///   realm (fresh global, intrinsics, module loader), so cross-realm identity
    ///   tests have a second realm to probe.</item>
    ///   <item><c>evalScript(src)</c> — evaluates its <c>src</c> argument as a
    ///   classic (sloppy) script in <em>this</em> realm and returns the
    ///   completion value.</item>
    /// </list>
    /// <c>detachArrayBuffer</c> calls the engine's real detach so tests can
    /// observe detachment.</summary>
    private static void InstallHost262(JsRuntime runtime, JsVm vm)
    {
        var realm = runtime.Realm;
        var host = realm.NewOrdinaryObject();

        // $262.global — the realm's global object.
        host.Set("global", JsValue.Object(realm.GlobalObject));
        host.Set("AbstractModuleSource", JsValue.Object(Starling.Js.Modules.AbstractModuleSource.GetIntrinsic(realm)));

        // $262.evalScript(src) — classic-script eval in this realm. Surfaces
        // parse/runtime errors as a JsThrow so a test that catches them works and
        // an uncaught one fails the scenario like any other throw.
        host.Set("evalScript", JsValue.Object(new JsNativeFunction(realm, "evalScript", length: 1,
            (_, args) =>
            {
                var src = args.Length > 0 && args[0].IsString ? args[0].AsString : Stringify(args.Length > 0 ? args[0] : JsValue.Undefined);
                Chunk chunk;
                // CompileForScriptEval — SCRIPT semantics with the completion
                // value kept: a top-level `var` creates a persistent global
                // binding and a top-level `let`/`const` lands in the realm's
                // shared global lexical record, the §16.1.7 ScriptEvaluation
                // contract $262.evalScript requires.
                try { chunk = JsCompiler.CompileForScriptEval(new JsParser(src).ParseProgram(), "<evalScript>"); }
                catch (JsParseException ex) { throw new JsThrow(realm.NewSyntaxError(ex.Message)); }
                return vm.RunEval(chunk);
            }, isConstructor: false)));

        // $262.IsHTMLDDA — an object with the [[IsHTMLDDA]] slot (§B.3.6).
        // Calling it with no argument or "" returns null, as the harness expects.
        host.Set("IsHTMLDDA", JsValue.Object(new JsNativeFunction(realm, "IsHTMLDDA", length: 0,
            (_, _) => JsValue.Null, isConstructor: false)
        { IsHTMLDDA = true }));

        // $262.createRealm() — spin up an independent realm and return its $262.
        host.Set("createRealm", JsValue.Object(new JsNativeFunction(realm, "createRealm", length: 0,
            (_, _) =>
            {
                var child = runtime.CreateRuntimeInSameAgent();
                // The child realm needs the same host surface a freshly-run test
                // would have: print (for any harness it evalScripts) + $262.
                child.RegisterGlobal("print", _ => JsValue.Undefined);
                _ = new Starling.Js.Modules.ModuleLoader(child, new FsModuleHost());
                InstallHost262(child, new JsVm(child));
                return child.GetGlobal("$262");
            }, isConstructor: false)));

        host.Set("detachArrayBuffer", JsValue.Object(new JsNativeFunction(realm, "detachArrayBuffer", length: 1,
            (_, args) =>
            {
                if (args.Length > 0 && args[0].IsObject && args[0].AsObject is JsArrayBuffer buffer)
                {
                    if (buffer.IsImmutable)
                    {
                        throw new JsThrow(realm.NewTypeError("Cannot detach an immutable ArrayBuffer"));
                    }

                    buffer.Detach();
                }

                return JsValue.Undefined;
            }, isConstructor: false)));
        host.Set("gc", JsValue.Object(new JsNativeFunction(realm, "gc", length: 0,
            (_, _) => JsValue.Undefined, isConstructor: false)));

        realm.GlobalObject.Set("$262", JsValue.Object(host));
    }

    private static string WithStrict(string source, ScenarioMode mode) =>
        mode == ScenarioMode.Strict ? "\"use strict\";\n" + source : source;

    private static bool IsParseLevel(Exception ex) =>
        ex is JsParseException || ex.GetType().Name is "JsParseException" or "JsLexException";

    /// <summary>Read the <c>name</c> property of a thrown error value (e.g.
    /// "TypeError"); null when the throw isn't an error-shaped object.</summary>
    private static string? ErrorName(JsValue value)
    {
        if (!value.IsObject)
        {
            return null;
        }

        var n = value.AsObject.Get("name");
        if (n.IsString)
        {
            return n.AsString;
        }

        // Test262Error (harness sta.js) never sets a `name` — identify it via
        // constructor.name, the same fallback upstream test262 hosts use.
        var ctor = value.AsObject.Get("constructor");
        if (ctor.IsObject)
        {
            var cn = ctor.AsObject.Get("name");
            if (cn.IsString)
            {
                return cn.AsString;
            }
        }

        return null;
    }

    private static string ExtractMessage(Exception ex) =>
        ex is JsThrow jt ? FormatThrow(jt.Value) : ex.Message;

    /// <summary>Format a thrown JS value as "Name: message" for triage.</summary>
    private static string FormatThrow(JsValue value)
    {
        if (!value.IsObject)
        {
            return Stringify(value);
        }

        var obj = value.AsObject;
        var name = obj.Get("name");
        var msg = obj.Get("message");
        var n = name.IsString ? name.AsString : "Error";
        var mraw = msg.IsString ? msg.AsString : "";
        return mraw.Length > 0 ? $"{n}: {Truncate(mraw)}" : n;
    }

    private static string Stringify(JsValue v) =>
        v.IsString ? v.AsString : v.IsUndefined ? "undefined" : v.ToString() ?? "";

    private static string Truncate(string s) => s.Length <= 120 ? s : s[..120];

    // ---------------------------------------------------------------------
    // Frontmatter parsing (lightweight; not a full YAML parser).
    // ---------------------------------------------------------------------
    public static Test262Metadata ParseMetadata(string source)
    {
        var meta = new Test262Metadata();
        var start = source.IndexOf("/*---", StringComparison.Ordinal);
        if (start < 0)
        {
            return meta;
        }

        var end = source.IndexOf("---*/", start, StringComparison.Ordinal);
        if (end < 0)
        {
            return meta;
        }

        var block = source.Substring(start + 5, end - start - 5);
        var lines = block.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            if (trimmed.StartsWith("flags:", StringComparison.Ordinal))
            {
                AddInlineList(trimmed["flags:".Length..], meta.Flags);
            }
            else if (trimmed.StartsWith("features:", StringComparison.Ordinal))
            {
                CollectList(lines, ref i, trimmed["features:".Length..], meta.Features);
            }
            else if (trimmed.StartsWith("includes:", StringComparison.Ordinal))
            {
                CollectList(lines, ref i, trimmed["includes:".Length..], meta.Includes);
            }
            else if (trimmed.StartsWith("negative:", StringComparison.Ordinal))
            {
                ParseNegative(lines, ref i, meta);
            }
        }
        return meta;
    }

    private static void ParseNegative(string[] lines, ref int i, Test262Metadata meta)
    {
        // negative:
        //   phase: parse
        //   type: SyntaxError
        for (var j = i + 1; j < lines.Length; j++)
        {
            var t = lines[j].Trim();
            if (t.Length == 0)
            {
                continue;
            }
            // Stop at the next top-level key (no leading indent on original line).
            if (!char.IsWhiteSpace(lines[j][0]) && t.Contains(':')) { i = j - 1; return; }
            if (t.StartsWith("phase:", StringComparison.Ordinal))
            {
                meta.NegativePhase = t["phase:".Length..].Trim();
            }
            else if (t.StartsWith("type:", StringComparison.Ordinal))
            {
                meta.NegativeType = t["type:".Length..].Trim();
            }
            else { i = j - 1; return; }
        }
    }

    /// <summary>Handle both inline (<c>key: [a, b]</c>) and block list
    /// (<c>key:</c> then <c>  - a</c>) forms.</summary>
    private static void CollectList(string[] lines, ref int i, string rest, List<string> into)
    {
        rest = rest.Trim();
        if (rest.StartsWith('['))
        {
            AddInlineList(rest, into);
            return;
        }
        // Block list on following indented "- item" lines.
        for (var j = i + 1; j < lines.Length; j++)
        {
            var raw = lines[j];
            var t = raw.Trim();
            if (t.Length == 0) { continue; }
            if (t.StartsWith("- ", StringComparison.Ordinal) || t == "-")
            {
                var item = t.Length > 2 ? t[2..].Trim() : "";
                if (item.Length > 0)
                {
                    into.Add(item);
                }

                i = j;
            }
            else { return; }
        }
    }

    private static void AddInlineList(string rest, List<string> into)
    {
        rest = rest.Trim();
        var lb = rest.IndexOf('[');
        var rb = rest.LastIndexOf(']');
        if (lb < 0 || rb < lb)
        {
            return;
        }

        foreach (var part in rest.Substring(lb + 1, rb - lb - 1).Split(','))
        {
            var item = part.Trim().Trim('"', '\'');
            if (item.Length > 0)
            {
                into.Add(item);
            }
        }
    }
}
