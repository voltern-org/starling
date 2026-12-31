// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Js.Hosting;
using Starling.Js.Runtime;
using Starling.Url;

namespace Starling.Bindings;

/// <summary>
/// The origin of each document and worker: one <see cref="Origin"/> instance
/// per environment. Fetch, the blob URL store and messaging all read it here,
/// so an opaque origin is the same origin as its own environment and no other.
/// </summary>
internal static class EnvironmentOrigins
{
    private static readonly ConditionalWeakTable<Document, Origin> Fixed = [];
    private static readonly ConditionalWeakTable<Document, Derived> FromUrl = [];
    private static readonly Lock FromUrlLock = new();

    /// <summary>Gives <paramref name="document"/> a fixed origin, as a worker's
    /// stand-in document takes the worker's origin.</summary>
    public static void Set(Document document, Origin origin) => Fixed.AddOrUpdate(document, origin);

    /// <summary>The origin of <paramref name="document"/>: the opaque origin a sandbox
    /// gave it, else derived from its URL. A frame showing about:blank or about:srcdoc
    /// has its container's origin.</summary>
    public static Origin Of(JsRealm realm, Document document)
    {
        if (document.SandboxedOrigin is { } sandboxed)
        {
            return sandboxed;
        }

        var url = WindowBinding.UrlFor(realm, document);

        // [HTML] An about:blank or about:srcdoc frame document takes its
        // container document's origin. A loop, as script sets the nesting depth.
        while (HtmlNavigation.InheritsFrameEnvironment(url)
            && document.SandboxedOrigin is null
            && !Fixed.TryGetValue(document, out _)
            && FrameContext.FrameOf(document)?.OwnerDocument is { } container)
        {
            document = container;
            url = DocumentAddress.For(document)?.CurrentUrl ?? WindowBinding.UrlFor(realm, document);
        }

        if (document.SandboxedOrigin is { } containerSandboxed)
        {
            return containerSandboxed;
        }

        if (Fixed.TryGetValue(document, out var fixedOrigin))
        {
            return fixedOrigin;
        }

        lock (FromUrlLock)
        {
            var known = FromUrl.TryGetValue(document, out var derived) ? derived : null;
            if (known is not null && known.Url == url)
            {
                return known.Origin;
            }

            var origin = UrlParser.Parse(url) is { IsOk: true } parsed ? Origin.Of(parsed.Value) : Origin.NewOpaque();

            // A same-document URL change, such as pushState, keeps the
            // document's opaque origin.
            if (known is { Origin.IsOpaque: true } && origin.IsOpaque)
            {
                origin = known.Origin;
            }

            FromUrl.AddOrUpdate(document, new Derived(url, origin));
            return origin;
        }
    }

    /// <summary>Records whether the environment of <paramref name="realm"/> is a
    /// secure context. Call it before any binding installs: the installed
    /// surface depends on the value, so the first value recorded stays.</summary>
    public static void SetSecureContext(JsRealm realm, bool isSecureContext) =>
        SecureContexts.TryAdd(realm, new SecureContextMark(isSecureContext));

    /// <summary>[HTML] Whether the environment of <paramref name="realm"/> is a
    /// secure context. False for a realm with no window or worker environment.</summary>
    public static bool IsSecureContext(JsRealm realm) =>
        SecureContexts.TryGetValue(realm, out var mark) && mark.IsSecureContext;

    /// <summary>[HTML] [Secure Contexts] Whether the window of
    /// <paramref name="document"/>, created at <paramref name="creationUrl"/>,
    /// is a secure context. A frame is secure only when its URL is potentially
    /// trustworthy and its container's window is secure, so every ancestor
    /// must be. A top-level <c>data:</c> document is not secure.</summary>
    public static bool IsSecureWindow(Document document, string creationUrl)
    {
        if (UrlParser.Parse(creationUrl) is not { IsOk: true } parsed || !parsed.Value.IsPotentiallyTrustworthy)
        {
            return false;
        }

        if (FrameContext.FrameOf(document)?.OwnerDocument is { } container)
        {
            return WindowBinding.ActiveRealm(container) is { } parent && IsSecureContext(parent);
        }

        return !parsed.Value.IsData;
    }

    private static readonly ConditionalWeakTable<JsRealm, SecureContextMark> SecureContexts = [];

    private sealed record Derived(string Url, Origin Origin);

    private sealed record SecureContextMark(bool IsSecureContext);
}
