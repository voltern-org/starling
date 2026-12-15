// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;
using Starling.Net.Fetch;

namespace Starling.Js.Hosting;

public static class DocumentEmbedderPolicies
{
    private static readonly ConditionalWeakTable<Document, Policy> Policies = [];

    public static EmbedderPolicy Of(Document document) =>
        Policies.TryGetValue(document, out var policy) ? policy.Value : EmbedderPolicy.UnsafeNone;

    public static void Open(Document document, EmbedderPolicy policy)
    {
        if (policy != EmbedderPolicy.UnsafeNone)
        {
            Policies.Add(document, new Policy(policy));
        }
    }

    private sealed record Policy(EmbedderPolicy Value);
}
