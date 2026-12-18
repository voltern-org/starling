// SPDX-License-Identifier: Apache-2.0
namespace Starling.Html.Sanitization;

/// <summary>
/// The <c>Sanitizer</c> interface (HTML §8.6.2). Its configuration is always
/// canonical and valid: <see cref="TryConfigure"/> is the only way to make one,
/// and each modifier keeps the configuration invariants.
/// </summary>
public sealed class Sanitizer
{
    private readonly SanitizerConfig _configuration;

    private Sanitizer(SanitizerConfig configuration) => _configuration = configuration;

    /// <summary>HTML "configure a sanitizer": a sanitizer with a canonical copy
    /// of <paramref name="configuration"/>, or null when the copy is not valid.</summary>
    public static Sanitizer? TryConfigure(SanitizerConfig configuration, bool permissiveDefaults)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var fresh = configuration.Clone();
        fresh.Canonicalize(permissiveDefaults);
        return fresh.IsValid() ? new Sanitizer(fresh) : null;
    }

    /// <summary>A sanitizer with the built-in safe default configuration.</summary>
    public static Sanitizer Default() =>
        TryConfigure(SanitizerBuiltIns.DefaultConfiguration(), permissiveDefaults: true)
        ?? throw new InvalidOperationException("The built-in safe default configuration is not valid.");

    /// <summary>A sanitizer with a copy of this configuration.</summary>
    public Sanitizer Copy() => new(_configuration.Clone());

    /// <summary>The <c>get()</c> method: a copy of the configuration with every list sorted.</summary>
    public SanitizerConfig Get()
    {
        var config = _configuration.Clone();
        if (config.Elements is not null)
        {
            foreach (var rule in config.Elements)
            {
                rule.Attributes?.Sort(SanitizerName.Compare);
                rule.RemoveAttributes?.Sort(SanitizerName.Compare);
            }

            config.Elements.Sort(static (a, b) => SanitizerName.Compare(a.Name, b.Name));
        }

        config.RemoveElements?.Sort(SanitizerName.Compare);
        config.ReplaceWithChildrenElements?.Sort(SanitizerName.Compare);
        config.ProcessingInstructions?.Sort(StringComparer.Ordinal);
        config.RemoveProcessingInstructions?.Sort(StringComparer.Ordinal);
        config.Attributes?.Sort(SanitizerName.Compare);
        config.RemoveAttributes?.Sort(SanitizerName.Compare);
        return config;
    }

    /// <summary>The configuration as the parser applies it. Later changes to
    /// this sanitizer do not reach the snapshot.</summary>
    public ParserSanitizer Snapshot() => new(_configuration);

    public bool AllowElement(SanitizerElementRule element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var config = _configuration;
        element = element.Clone();
        if (element.Attributes is null && element.RemoveAttributes is null)
        {
            element.RemoveAttributes = [];
        }

        if (config.Elements is null)
        {
            if (element.Attributes is not null || element.RemoveAttributes is { Count: > 0 })
            {
                return false;
            }

            var changed = config.ReplaceWithChildrenElements?.Remove(element.Name) == true;
            return config.RemoveElements!.Remove(element.Name) || changed;
        }

        var modified = config.ReplaceWithChildrenElements?.Remove(element.Name) == true;
        if (config.Attributes is { } allowed)
        {
            if (element.Attributes is not null)
            {
                element.Attributes = [.. element.Attributes.Distinct().Where(name =>
                    !allowed.Contains(name) && !(config.DataAttributes == true && name.IsCustomDataAttribute))];
            }

            if (element.RemoveAttributes is not null)
            {
                element.RemoveAttributes = [.. element.RemoveAttributes.Distinct().Where(allowed.Contains)];
            }
        }
        else
        {
            var removed = config.RemoveAttributes!;
            if (element.Attributes is not null)
            {
                var local = element.RemoveAttributes ?? [];
                element.Attributes = [.. element.Attributes.Distinct().Where(name => !local.Contains(name) && !removed.Contains(name))];
                element.RemoveAttributes = null;
            }

            if (element.RemoveAttributes is not null)
            {
                element.RemoveAttributes = [.. element.RemoveAttributes.Distinct().Where(name => !removed.Contains(name))];
            }
        }

        var index = config.Elements.FindIndex(rule => rule.Name == element.Name);
        if (index < 0)
        {
            config.Elements.Add(element);
            return true;
        }

        if (config.Elements[index].ContentEquals(element))
        {
            return modified;
        }

        config.Elements.RemoveAt(index);
        config.Elements.Add(element);
        return true;
    }

    /// <summary>HTML "remove an element" from the configuration.</summary>
    public bool RemoveElement(SanitizerName element)
    {
        var config = _configuration;
        var modified = config.ReplaceWithChildrenElements?.Remove(element) == true;
        if (config.Elements is { } elements)
        {
            return elements.RemoveAll(rule => rule.Name == element) > 0 || modified;
        }

        if (config.RemoveElements!.Contains(element))
        {
            return modified;
        }

        config.RemoveElements.Add(element);
        return true;
    }

    public bool ReplaceElementWithChildren(SanitizerName element)
    {
        if (SanitizerBuiltIns.IsNonReplaceable(element))
        {
            return false;
        }

        var config = _configuration;
        var modified = config.Elements?.RemoveAll(rule => rule.Name == element) > 0;
        modified |= config.RemoveElements?.Remove(element) == true;
        config.ReplaceWithChildrenElements ??= [];
        if (config.ReplaceWithChildrenElements.Contains(element))
        {
            return modified;
        }

        config.ReplaceWithChildrenElements.Add(element);
        return true;
    }

    public bool AllowProcessingInstruction(string target)
    {
        var config = _configuration;
        if (config.ProcessingInstructions is { } allowed)
        {
            if (allowed.Contains(target))
            {
                return false;
            }

            allowed.Add(target);
            return true;
        }

        return config.RemoveProcessingInstructions!.Remove(target);
    }

    public bool RemoveProcessingInstruction(string target)
    {
        var config = _configuration;
        if (config.ProcessingInstructions is { } allowed)
        {
            return allowed.Remove(target);
        }

        if (config.RemoveProcessingInstructions!.Contains(target))
        {
            return false;
        }

        config.RemoveProcessingInstructions.Add(target);
        return true;
    }

    public bool AllowAttribute(SanitizerName attribute)
    {
        var config = _configuration;
        if (config.Attributes is not { } allowed)
        {
            return config.RemoveAttributes!.Remove(attribute);
        }

        if ((config.DataAttributes == true && attribute.IsCustomDataAttribute) || allowed.Contains(attribute))
        {
            return false;
        }

        foreach (var rule in config.Elements ?? [])
        {
            rule.Attributes?.Remove(attribute);
        }

        allowed.Add(attribute);
        return true;
    }

    /// <summary>HTML "remove an attribute" from the configuration.</summary>
    public bool RemoveAttribute(SanitizerName attribute)
    {
        var config = _configuration;
        if (config.Attributes is { } allowed)
        {
            var modified = allowed.Remove(attribute);
            foreach (var rule in config.Elements ?? [])
            {
                modified |= rule.Attributes?.Remove(attribute) == true;
                rule.RemoveAttributes?.Remove(attribute);
            }

            return modified;
        }

        if (config.RemoveAttributes!.Contains(attribute))
        {
            return false;
        }

        foreach (var rule in config.Elements ?? [])
        {
            rule.Attributes?.Remove(attribute);
            rule.RemoveAttributes?.Remove(attribute);
        }

        config.RemoveAttributes.Add(attribute);
        return true;
    }

    public bool SetComments(bool allow)
    {
        if (_configuration.Comments == allow)
        {
            return false;
        }

        _configuration.Comments = allow;
        return true;
    }

    public bool SetDataAttributes(bool allow)
    {
        var config = _configuration;
        if (config.Attributes is null || config.DataAttributes == allow)
        {
            return false;
        }

        if (allow)
        {
            foreach (var rule in config.Elements ?? [])
            {
                rule.Attributes?.RemoveAll(static name => name.IsCustomDataAttribute);
            }

            config.Attributes.RemoveAll(static name => name.IsCustomDataAttribute);
        }

        config.DataAttributes = allow;
        return true;
    }

    public bool SetJavascriptUrls(bool allow)
    {
        if (_configuration.JavascriptUrls == allow)
        {
            return false;
        }

        _configuration.JavascriptUrls = allow;
        return true;
    }

    /// <summary>HTML "remove unsafe": removes the elements of the built-in
    /// safe baseline, every event handler content attribute and
    /// <c>javascript:</c> URLs.</summary>
    /// <param name="eventHandlerAttributes">The local names of the event handler content attributes.</param>
    public bool RemoveUnsafe(IEnumerable<string> eventHandlerAttributes)
    {
        ArgumentNullException.ThrowIfNull(eventHandlerAttributes);
        var result = false;
        foreach (var element in SanitizerBuiltIns.BaselineRemoveElements)
        {
            result |= RemoveElement(element);
        }

        foreach (var attribute in eventHandlerAttributes)
        {
            result |= RemoveAttribute(new SanitizerName(attribute, null));
        }

        return SetJavascriptUrls(false) || result;
    }
}
