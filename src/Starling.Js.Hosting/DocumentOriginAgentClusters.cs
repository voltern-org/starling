// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Dom;

namespace Starling.Js.Hosting;

/// <summary>[HTML] The documents whose secure response sent <c>Origin-Agent-Cluster: ?1</c>, which request an
/// origin-keyed agent cluster for their window.</summary>
public static class DocumentOriginAgentClusters
{
    private static readonly ConditionalWeakTable<Document, object> Requests = [];

    public static void Request(Document document) => Requests.AddOrUpdate(document, Requests);

    public static bool IsRequested(Document document) => Requests.TryGetValue(document, out _);
}
