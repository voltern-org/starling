// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Media;
using Starling.Css.Parser;
using Starling.Url;
using StarlingUrl = global::Starling.Url.Url;

namespace Starling.Css.Cssom;

/// <summary>Fetches the sheet of an <c>@import</c> rule for the document.</summary>
public interface IStyleSheetImportFetcher
{
    /// <summary>CSSOM §6.1.3 "fetch a CSS style sheet" in no-cors mode, with
    /// <paramref name="referrer"/> as the referrer. Null on a network error
    /// or a response that is not a style sheet.</summary>
    Task<ImportedStyleSheet?> FetchAsync(StarlingUrl url, StarlingUrl referrer, CancellationToken ct);

    /// <summary>Reports render blocking when both the parent and the
    /// import's media query require this resource for the first paint.</summary>
    Task<ImportedStyleSheet?> FetchAsync(StarlingUrl url, StarlingUrl referrer, bool renderBlocking, CancellationToken ct)
        => FetchAsync(url, referrer, ct);
}

/// <summary>A fetched imported sheet. <see cref="CorsSameOrigin"/> and the parent sheet set its
/// origin-clean flag.</summary>
public sealed record ImportedStyleSheet(StarlingUrl Url, StyleSheet Sheet, bool CorsSameOrigin);

/// <summary>The settled imports of one sheet, keyed by their rule. An import
/// that was ignored, as a cycle, past a limit or with a URL that does not
/// parse, has no entry.</summary>
public sealed record LoadedImports(IReadOnlyDictionary<AtRule, ImportResult> ByRule)
{
    public static LoadedImports None { get; } = new(new Dictionary<AtRule, ImportResult>());
}

/// <summary>How one fetched <c>@import</c> ended.</summary>
public abstract record ImportResult
{
    private ImportResult()
    {
    }

    /// <summary>The sheet loaded, with the imports of its own.</summary>
    public sealed record Loaded(ImportedStyleSheet Fetched, LoadedImports Imports) : ImportResult;

    /// <summary>The fetch failed, which fails the importing sheet's critical
    /// subresources (HTML §4.2.6).</summary>
    public sealed record Failed : ImportResult
    {
        public static Failed Instance { get; } = new();

        private Failed()
        {
        }
    }
}

/// <summary>
/// Loads the <c>@import</c> tree of a document's sheets. An import that would
/// repeat a URL of its ancestor chain is a cycle and is ignored. Imports past
/// <see cref="MaxDepth"/> levels or past <see cref="MaxSheets"/> sheets for
/// the loader are not fetched. One loader serves one document.
/// </summary>
public sealed class CssImportLoader(IStyleSheetImportFetcher fetcher)
{
    /// <summary>The deepest import chain that loads. The top sheet is depth 0.</summary>
    public const int MaxDepth = 16;

    /// <summary>The most imported sheets one document fetches.</summary>
    public const int MaxSheets = 256;

    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    /// <summary>Fetches every import of <paramref name="sheet"/>, which was
    /// loaded from <paramref name="sheetUrl"/>, and their imports in turn.
    /// Completes when all have settled. Off the owner's thread is fine: it
    /// touches no CSSOM object.</summary>
    public Task<LoadedImports> LoadAsync(StyleSheet sheet, StarlingUrl sheetUrl, CancellationToken ct)
        => LoadAsync(sheet, sheetUrl, blockingMedia: null, ct);

    public Task<LoadedImports> LoadAsync(StyleSheet sheet, StarlingUrl sheetUrl, MediaContext? blockingMedia, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        ArgumentNullException.ThrowIfNull(sheetUrl);
        return LoadAsync(sheet, sheetUrl, [sheetUrl.ToString()], depth: 1, blockingMedia, ct);
    }

    /// <summary>Loads one import <paramref name="rule"/> of a sheet whose URL
    /// and those of its ancestor sheets are <paramref name="chain"/>, the
    /// sheet's own URL last.</summary>
    public Task<LoadedImports> LoadRuleAsync(CssomImportRule rule, IReadOnlyList<StarlingUrl> chain, CancellationToken ct)
        => LoadRuleAsync(rule, chain, blockingMedia: null, ct);

    public async Task<LoadedImports> LoadRuleAsync(CssomImportRule rule, IReadOnlyList<StarlingUrl> chain, MediaContext? blockingMedia, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentOutOfRangeException.ThrowIfZero(chain.Count);
        var source = rule.Source;
        var loaded = await LoadOneAsync(source, chain[^1], [.. chain.Select(static u => u.ToString())], chain.Count, blockingMedia, ct).ConfigureAwait(false);
        return loaded is null
            ? LoadedImports.None
            : new LoadedImports(new Dictionary<AtRule, ImportResult>(ReferenceEqualityComparer.Instance) { [source] = loaded });
    }

    /// <summary>The <c>@import</c> rules that CSS Cascade 5 §6.4 lets take
    /// effect: those before any rule other than <c>@import</c> and
    /// <c>@layer</c> statements. An import that does not parse is dropped.</summary>
    public static IEnumerable<AtRule> LeadingImports(StyleSheet sheet)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        foreach (var rule in sheet.Rules)
        {
            if (rule is AtRule { HasBlock: false } at && at.Name.Equals("import", StringComparison.OrdinalIgnoreCase))
            {
                if (ImportRuleParser.TryParse(at, out _))
                {
                    yield return at;
                }

                continue;
            }

            if (rule is AtRule { HasBlock: false } layer && layer.Name.Equals("layer", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            yield break;
        }
    }

    /// <summary>Every import rule of <paramref name="sheets"/> and of the
    /// sheets they imported, with the sheet that holds it.</summary>
    public static IEnumerable<(CssomStyleSheet Sheet, CssomImportRule Rule)> ImportRules(IEnumerable<CssomStyleSheet> sheets)
    {
        ArgumentNullException.ThrowIfNull(sheets);
        var pending = new Stack<CssomStyleSheet>(sheets);
        while (pending.Count > 0)
        {
            var sheet = pending.Pop();
            foreach (var rule in sheet.Rules.Rules.OfType<CssomImportRule>().ToList())
            {
                yield return (sheet, rule);
                if (rule.StyleSheet is { } imported)
                {
                    pending.Push(imported);
                }
            }
        }
    }

    /// <summary>True when an import of <paramref name="sheet"/>, or of a sheet
    /// it imported, failed to load.</summary>
    public static bool HasFailedImport(CssomStyleSheet sheet)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        return ImportRules([sheet]).Any(static pair => pair.Rule.LoadFailed);
    }

    /// <summary>Gives each import rule of <paramref name="sheet"/> that loaded
    /// its imported sheet, and those sheets their imports, and marks the
    /// imports that failed. Run it on the sheet owner's thread.</summary>
    public static void Attach(CssomStyleSheet sheet, LoadedImports imports)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        ArgumentNullException.ThrowIfNull(imports);
        var pending = new Stack<(CssomStyleSheet Sheet, LoadedImports Imports)>();
        pending.Push((sheet, imports));
        while (pending.Count > 0)
        {
            var (current, loaded) = pending.Pop();
            foreach (var rule in current.Rules.Rules.OfType<CssomImportRule>())
            {
                if (rule.StyleSheet is not null || !loaded.ByRule.TryGetValue(rule.Source, out var result))
                {
                    continue;
                }

                if (result is not ImportResult.Loaded import)
                {
                    rule.MarkFailed();
                    continue;
                }

                // A sheet under one script cannot read stays unreadable, so no
                // walk from a readable sheet reaches the hidden sheet's rules.
                var originClean = import.Fetched.CorsSameOrigin && current.OriginClean;
                var child = new CssomStyleSheet(import.Fetched.Sheet, rule, import.Fetched.Url.ToString(), originClean);
                pending.Push((child, import.Imports));
                rule.Attach(child);
            }
        }
    }

    // A URL already admitted does not count again.
    private bool Admit(string key)
    {
        lock (_seen)
        {
            return _seen.Contains(key) || (_seen.Count < MaxSheets && _seen.Add(key));
        }
    }

    private async Task<LoadedImports> LoadAsync(StyleSheet sheet, StarlingUrl sheetUrl, IReadOnlyList<string> ancestors, int depth,
        MediaContext? blockingMedia, CancellationToken ct)
    {
        var rules = LeadingImports(sheet).ToList();
        if (rules.Count == 0)
        {
            return LoadedImports.None;
        }

        var loads = rules.Select(rule => LoadOneAsync(rule, sheetUrl, ancestors, depth, blockingMedia, ct)).ToList();
        await Task.WhenAll(loads).ConfigureAwait(false);
        var byRule = new Dictionary<AtRule, ImportResult>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < rules.Count; i++)
        {
            if (loads[i].Result is { } loaded)
            {
                byRule.TryAdd(rules[i], loaded);
            }
        }

        return new LoadedImports(byRule);
    }

    // Null when the import is ignored.
    private async Task<ImportResult?> LoadOneAsync(AtRule rule, StarlingUrl sheetUrl, IReadOnlyList<string> ancestors, int depth,
        MediaContext? blockingMedia, CancellationToken ct)
    {
        // CSS Cascade 6 §2.1. An unsupported import must not fetch the
        // resource, even when another link already loaded the same URL.
        if (depth > MaxDepth || !ImportRuleParser.TryParse(rule, out var import)
            || import.SupportsCondition is { } condition && !Cascade.SupportsEvaluator.EvaluateImport(condition))
        {
            return null;
        }

        var resolved = UrlParser.Parse(import.Url, sheetUrl);
        if (resolved.IsErr)
        {
            return null;
        }

        var url = resolved.Value;
        var key = url.ToString();
        if (ancestors.Contains(key, StringComparer.Ordinal) || !Admit(key))
        {
            return null;
        }

        if (blockingMedia is not null && !MediaQueryEvaluator.Evaluate(import.MediaQueryList, blockingMedia))
        {
            blockingMedia = null;
        }
        var fetched = await fetcher.FetchAsync(url, sheetUrl, blockingMedia is not null, ct).ConfigureAwait(false);
        if (fetched is null)
        {
            return ImportResult.Failed.Instance;
        }

        var imports = await LoadAsync(fetched.Sheet, fetched.Url, [.. ancestors, key, fetched.Url.ToString()], depth + 1, blockingMedia, ct).ConfigureAwait(false);
        return new ImportResult.Loaded(fetched, imports);
    }
}
