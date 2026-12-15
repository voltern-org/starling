// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;
using Starling.Net.Fetch;
using Starling.Net.Http;
using Starling.Url;

namespace Starling.Js.Hosting.Workers;

public sealed record ServiceWorkerRoute(RouteCondition Condition, RouteSource Source);

public abstract record RouteSource
{
    private RouteSource() { }

    public sealed record Network : RouteSource;
    public sealed record FetchEvent : RouteSource;
    public sealed record Race : RouteSource;

    /// <summary>A null name searches all caches in insertion order. The empty string names one cache.</summary>
    public sealed record Cache(string? Name) : RouteSource;
}

/// <summary>Service Workers “Match Router Condition”. Logical conditions never have request fields.</summary>
public abstract record RouteCondition
{
    private RouteCondition() { }

    // Count Router Inner Conditions rejects the condition that decrements the count to zero.
    public const int CountLimit = 1024;
    public const int MaxDepth = 10;

    public abstract bool Matches(FetchRequest request, bool running);

    public sealed record Request : RouteCondition
    {
        public RouteUrlPattern? UrlPattern { get; init; }
        public string? Method { get; init; }
        public RequestMode? Mode { get; init; }
        public string? Destination { get; init; }
        public bool? Running { get; init; }

        public override bool Matches(FetchRequest request, bool running) =>
            (Method is null || Method == request.Method)
            && (Mode is null || Mode == request.Mode)
            && (Destination is null || Destination == FetchKeywords.Of(request.Destination))
            && (Running is null || Running == running)
            && (UrlPattern is null || UrlPattern.Matches(request.ParsedUrl));
    }

    public sealed record Not(RouteCondition Inner) : RouteCondition
    {
        public override bool Matches(FetchRequest request, bool running) => !Inner.Matches(request, running);
    }

    public sealed record Or(ImmutableArray<RouteCondition> Alternatives) : RouteCondition
    {
        public override bool Matches(FetchRequest request, bool running)
        {
            foreach (var condition in Alternatives)
            {
                if (condition.Matches(request, running))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
