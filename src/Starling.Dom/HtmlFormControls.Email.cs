// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Text;
using Starling.Url;

namespace Starling.Dom;

public static partial class HtmlFormControls
{
    private static readonly SearchValues<char> EmailLocal = SearchValues.Create(
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789.!#$%&'*+/=?^_`{|}~-");

    private static readonly SearchValues<char> EmailLabel = SearchValues.Create(
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-");

    // HTML §4.10.5.1.5. A non-ASCII domain returns its start for UTS #46 conversion.
    // The value IDL setter applies only the value sanitization algorithm.
    private static int EmailAddress(ReadOnlySpan<char> address)
    {
#if STARLING_BLOOD_ENGINE
        var result = Starling.Codecs.BloodNative.HtmlEmailAddress(address);
        if (result != 0)
        {
            return result;
        }
#endif
        var at = address.IndexOf('@');
        if (at < 1 || at == address.Length - 1 || address[..at].ContainsAnyExcept(EmailLocal))
        {
            return -1;
        }
        var domain = address[(at + 1)..];
        if (!Ascii.IsValid(domain))
        {
            return at + 1;
        }
        foreach (var range in domain.Split('.'))
        {
            var label = domain[range];
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-' || label.ContainsAnyExcept(EmailLabel))
            {
                return -1;
            }
        }
        return 1;
    }

    private static bool ValidAddresses(Element input, ReadOnlySpan<char> value)
    {
        if (!input.HasAttribute("multiple"))
        {
            return EmailAddress(value) == 1;
        }
        foreach (var range in value.Split(','))
        {
            if (EmailAddress(value[range]) != 1)
            {
                return false;
            }
        }
        return true;
    }

    private static string DisplayedInputValue(Element input, string type, string text, out bool badEmail)
    {
        badEmail = false;
        var value = HtmlInputTypes.Sanitize(input, type, text);
        if (type != "email" || Ascii.IsValid(value) || (!input.HasAttribute("multiple") && value.Contains(',')))
        {
            return value;
        }

        var addresses = value.AsSpan();
        StringBuilder? encoded = null;
        var copied = 0;
        foreach (var range in addresses.Split(','))
        {
            var address = addresses[range];
            var start = EmailAddress(address);
            if (start <= 1)
            {
                continue;
            }

            if (HostParser.DomainToAscii(address[start..].ToString()).Host is not { } domain)
            {
                badEmail = true;
                continue;
            }
            encoded ??= new StringBuilder(value.Length);
            encoded.Append(addresses[copied..(range.Start.Value + start)]).Append(domain);
            copied = range.End.Value;
        }
        return encoded?.Append(addresses[copied..]).ToString() ?? value;
    }
}
