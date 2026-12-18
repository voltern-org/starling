// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Dom.Events;
using Starling.Js.Runtime;
using Starling.Net.Csp;
using Starling.Url;

namespace Starling.Bindings;

/// <summary>
/// CSP §5.5 "Report a violation" for a window: a <c>securitypolicyviolation</c>
/// event in a queued task. Network reports (<c>report-uri</c>, <c>report-to</c>)
/// are not sent.
/// </summary>
internal static class CspReporting
{
    /// <summary>The most violations a document keeps before its window exists.</summary>
    public const int MaxPendingViolations = 256;

    // Style and font checks run before the window's realm exists. Their
    // violations wait here and fire once the window is installed.
    private static readonly ConditionalWeakTable<Document, List<(Element? Element, CspViolation Violation)>> Pending = [];
    private static readonly ConditionalWeakTable<Document, JsRealm> Windows = [];

    /// <summary>Records <paramref name="realm"/> as <paramref name="document"/>'s
    /// window, and fires the violations found before it existed.</summary>
    public static void Install(JsRealm realm, Document document)
    {
        List<(Element? Element, CspViolation Violation)>? pending;
        lock (Windows)
        {
            Windows.AddOrUpdate(document, realm);
            if (Pending.TryGetValue(document, out pending))
            {
                Pending.Remove(document);
            }
        }

        if (pending is not null)
        {
            lock (pending)
            {
                foreach (var (element, violation) in pending)
                {
                    Queue(realm, document, element, violation);
                }
            }
        }
    }

    /// <summary>Queues the event of a request that violates a policy. CSP §4.1.1 to §4.1.3 report each
    /// request check, so two requests for one URL fire two events. A fetcher that asks for one resource
    /// more than once on its own makes one request.</summary>
    public static void QueueRequestViolation(Document document, CspViolation violation) => Queue(document, null, [violation]);

    /// <summary>Queues the events of <paramref name="violations"/>, at
    /// <paramref name="element"/> when it is connected, else at <paramref name="document"/>.</summary>
    public static void Queue(Document document, Element? element, System.Collections.Immutable.ImmutableArray<CspViolation> violations)
    {
        if (violations.IsDefaultOrEmpty)
        {
            return;
        }

        JsRealm? realm;
        lock (Windows)
        {
            if (!Windows.TryGetValue(document, out realm))
            {
                var pending = Pending.GetValue(document, static _ => []);
                foreach (var violation in violations)
                {
                    if (pending.Count < MaxPendingViolations)
                    {
                        pending.Add((element, violation));
                    }
                }

                return;
            }
        }

        foreach (var violation in violations)
        {
            Queue(realm, document, element, violation);
        }
    }

    private static void Queue(JsRealm realm, Document document, Element? element, CspViolation violation)
    {
        void Fire()
        {
            EventTarget target = element is { IsConnected: true } && ReferenceEquals(element.OwnerDocument, document) ? element : document;
            var documentUrl = UrlParser.Parse(WindowBinding.UrlFor(realm, document)) is { IsOk: true } parsed ? parsed.Value : null;
            var ev = new SecurityPolicyViolationEvent("securitypolicyviolation", new EventInit(Bubbles: true, Cancelable: false, Composed: true))
            {
                DocumentURI = documentUrl is null ? "" : CspResource.StripForReport(documentUrl),
                BlockedURI = violation.Resource.BlockedUri,
                EffectiveDirective = violation.EffectiveDirective,
                ViolatedDirective = violation.EffectiveDirective,
                OriginalPolicy = violation.Policy.Serialized,
                Sample = violation.Sample,
                Disposition = violation.Policy.Disposition == CspDisposition.Report ? ViolationDisposition.Report : ViolationDisposition.Enforce,
                StatusCode = (ushort)(documentUrl is { IsHttp: true } or { IsHttps: true } ? 200 : 0),
            };
            try
            {
                target.DispatchEvent(ev);
            }
            catch (JsThrow ex)
            {
                EventTargetBinding.ReportException(realm, ex.Value, "Uncaught");
            }
        }

        if (WindowEventLoop.For(realm) is { } loop)
        {
            loop.Post(Fire);
        }
        else
        {
            // A window that a session has not started pumping yet gets the task once it does.
            realm.Microtasks.Enqueue(() =>
            {
                if (WindowEventLoop.For(realm) is { } started)
                {
                    started.Post(Fire);
                }
                else
                {
                    WindowBinding.RuntimeForRealm(realm)?.WithActiveVm(Fire);
                }
            });
        }
    }
}
