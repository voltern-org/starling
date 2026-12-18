// SPDX-License-Identifier: Apache-2.0
namespace Starling.Html.Sanitization;

/// <summary>A canonical sanitizer name (HTML §8.6.2 "canonicalize a sanitizer
/// name"): an element or attribute local name and its namespace.</summary>
/// <param name="Name">The local name.</param>
/// <param name="Namespace">Null for no namespace.</param>
public readonly record struct SanitizerName(string Name, string? Namespace)
{
    /// <summary>A custom data attribute: a name in no namespace that starts with <c>data-</c>.</summary>
    public bool IsCustomDataAttribute => Namespace is null && Name.StartsWith("data-", StringComparison.Ordinal);

    /// <summary>HTML §8.6.4 "compare sanitizer items": a null namespace sorts
    /// first, then namespaces and names in code unit order.</summary>
    public static int Compare(SanitizerName a, SanitizerName b)
    {
        if (a.Namespace is null != b.Namespace is null)
        {
            return a.Namespace is null ? -1 : 1;
        }

        var byNamespace = string.CompareOrdinal(a.Namespace, b.Namespace);
        return byNamespace != 0 ? byNamespace : string.CompareOrdinal(a.Name, b.Name);
    }
}

/// <summary>A <c>SanitizerElementNamespaceWithAttributes</c> dictionary. A null
/// list is a member that does not exist.</summary>
public sealed class SanitizerElementRule(SanitizerName name)
{
    public SanitizerName Name { get; } = name;

    public List<SanitizerName>? Attributes { get; set; }

    public List<SanitizerName>? RemoveAttributes { get; set; }

    internal SanitizerElementRule Clone() => new(Name)
    {
        Attributes = Attributes is null ? null : [.. Attributes],
        RemoveAttributes = RemoveAttributes is null ? null : [.. RemoveAttributes],
    };

    internal bool ContentEquals(SanitizerElementRule other) =>
        Name == other.Name && SameList(Attributes, other.Attributes) && SameList(RemoveAttributes, other.RemoveAttributes);

    private static bool SameList(List<SanitizerName>? a, List<SanitizerName>? b) =>
        a is null ? b is null : b is not null && a.SequenceEqual(b);
}

/// <summary>
/// A <c>SanitizerConfig</c> dictionary (HTML §8.6.3) as script supplies it. A
/// null member does not exist. Names are canonical. The dictionary can break
/// the configuration invariants; <see cref="Sanitizer.TryConfigure"/> accepts
/// only a valid one.
/// </summary>
public sealed class SanitizerConfig
{
    public List<SanitizerElementRule>? Elements { get; set; }

    public List<SanitizerName>? RemoveElements { get; set; }

    public List<SanitizerName>? ReplaceWithChildrenElements { get; set; }

    public List<string>? ProcessingInstructions { get; set; }

    public List<string>? RemoveProcessingInstructions { get; set; }

    public List<SanitizerName>? Attributes { get; set; }

    public List<SanitizerName>? RemoveAttributes { get; set; }

    public bool? Comments { get; set; }

    public bool? DataAttributes { get; set; }

    public bool? JavascriptUrls { get; set; }

    /// <summary>Trusted Types "needs vetting": an empty configuration does not change the parsed markup.</summary>
    public bool IsEmpty =>
        Elements is null && RemoveElements is null && ReplaceWithChildrenElements is null && ProcessingInstructions is null
        && RemoveProcessingInstructions is null && Attributes is null && RemoveAttributes is null && Comments is null
        && DataAttributes is null && JavascriptUrls is null;

    public SanitizerConfig Clone() => new()
    {
        Elements = Elements?.ConvertAll(static rule => rule.Clone()),
        RemoveElements = RemoveElements is null ? null : [.. RemoveElements],
        ReplaceWithChildrenElements = ReplaceWithChildrenElements is null ? null : [.. ReplaceWithChildrenElements],
        ProcessingInstructions = ProcessingInstructions is null ? null : [.. ProcessingInstructions],
        RemoveProcessingInstructions = RemoveProcessingInstructions is null ? null : [.. RemoveProcessingInstructions],
        Attributes = Attributes is null ? null : [.. Attributes],
        RemoveAttributes = RemoveAttributes is null ? null : [.. RemoveAttributes],
        Comments = Comments,
        DataAttributes = DataAttributes,
        JavascriptUrls = JavascriptUrls,
    };

    /// <summary>HTML §8.6.2 "canonicalize the configuration": fills the
    /// members that a valid configuration always has.</summary>
    internal void Canonicalize(bool permissiveDefaults)
    {
        if (Elements is null && RemoveElements is null)
        {
            RemoveElements = [];
        }

        if (Attributes is null && RemoveAttributes is null)
        {
            RemoveAttributes = [];
        }

        if (ProcessingInstructions is null && RemoveProcessingInstructions is null)
        {
            if (permissiveDefaults)
            {
                RemoveProcessingInstructions = [];
            }
            else
            {
                ProcessingInstructions = [];
            }
        }

        if (Elements is not null)
        {
            foreach (var rule in Elements)
            {
                if (rule.Attributes is null && rule.RemoveAttributes is null)
                {
                    rule.RemoveAttributes = [];
                }
            }
        }

        Comments ??= permissiveDefaults;
        if (Attributes is not null)
        {
            DataAttributes ??= permissiveDefaults;
        }

        JavascriptUrls ??= permissiveDefaults;
    }

    /// <summary>HTML §8.6.4 "valid", for a canonicalized configuration.</summary>
    internal bool IsValid()
    {
        if ((Elements is not null && RemoveElements is not null)
            || (ProcessingInstructions is not null && RemoveProcessingInstructions is not null)
            || (Attributes is not null && RemoveAttributes is not null))
        {
            return false;
        }

        if (Elements is not null ? HasDuplicateRules(Elements) : HasDuplicates(RemoveElements!))
        {
            return false;
        }

        if (ReplaceWithChildrenElements is not null && HasDuplicates(ReplaceWithChildrenElements))
        {
            return false;
        }

        if (HasDuplicates(ProcessingInstructions ?? RemoveProcessingInstructions!) || HasDuplicates(Attributes ?? RemoveAttributes!))
        {
            return false;
        }

        if (ReplaceWithChildrenElements is not null)
        {
            foreach (var element in ReplaceWithChildrenElements)
            {
                if (SanitizerBuiltIns.IsNonReplaceable(element)
                    || (Elements is not null ? FindRule(element) is not null : RemoveElements!.Contains(element)))
                {
                    return false;
                }
            }
        }

        return Attributes is not null ? LocalListsFitAllowList(Attributes) : LocalListsFitRemoveList(RemoveAttributes!);
    }

    private bool LocalListsFitAllowList(List<SanitizerName> allowed)
    {
        var dataAttributes = DataAttributes == true;
        foreach (var rule in Elements ?? [])
        {
            if ((rule.Attributes is not null && HasDuplicates(rule.Attributes))
                || (rule.RemoveAttributes is not null && HasDuplicates(rule.RemoveAttributes))
                || (rule.Attributes is not null && rule.Attributes.Exists(allowed.Contains))
                || (rule.RemoveAttributes is not null && !rule.RemoveAttributes.TrueForAll(allowed.Contains))
                || (dataAttributes && rule.Attributes is not null && rule.Attributes.Exists(static name => name.IsCustomDataAttribute)))
            {
                return false;
            }
        }

        return !(dataAttributes && allowed.Exists(static name => name.IsCustomDataAttribute));
    }

    private bool LocalListsFitRemoveList(List<SanitizerName> removed)
    {
        foreach (var rule in Elements ?? [])
        {
            if ((rule.Attributes is not null && rule.RemoveAttributes is not null)
                || (rule.Attributes is not null && (HasDuplicates(rule.Attributes) || rule.Attributes.Exists(removed.Contains)))
                || (rule.RemoveAttributes is not null && (HasDuplicates(rule.RemoveAttributes) || rule.RemoveAttributes.Exists(removed.Contains))))
            {
                return false;
            }
        }

        return DataAttributes is null;
    }

    internal SanitizerElementRule? FindRule(SanitizerName name) => Elements?.Find(rule => rule.Name == name);

    private static bool HasDuplicates<T>(List<T> list) => new HashSet<T>(list).Count != list.Count;

    private static bool HasDuplicateRules(List<SanitizerElementRule> rules)
    {
        var seen = new HashSet<SanitizerName>();
        foreach (var rule in rules)
        {
            if (!seen.Add(rule.Name))
            {
                return true;
            }
        }

        return false;
    }
}
