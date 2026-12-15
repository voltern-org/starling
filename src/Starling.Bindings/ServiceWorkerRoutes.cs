// SPDX-License-Identifier: Apache-2.0
using Starling.Dom.Events;
using Starling.Js.Hosting.Workers;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using Starling.Net.Csp;
using Starling.Net.Fetch;
using Starling.Url;

namespace Starling.Bindings;

internal sealed class InstallEventHost(string type, EventInit init) : ExtendableEventHost(type, init);

internal sealed partial class ServiceWorkerScope
{
    private JsObject? _installEventPrototype;
    private int _routeConditionCount;

    private void InstallInstallEvent(JsRealm realm)
    {
        var proto = new JsObject(_extendableEventPrototype);
        EventTargetBinding.DefineSubtypeCtor(realm, proto, "InstallEvent",
            (type, init) => new InstallEventHost(type, EventTargetBinding.ReadInit(init)));
        IdlInterfaces.PromiseOperation(realm, proto, "addRoutes", 1, (receiver, args) =>
        {
            if (!EventTargetBinding.TryGetHostEvent(receiver, out var host) || host is not InstallEventHost ev)
            {
                throw new JsThrow(realm.NewTypeError("Illegal invocation: receiver is not an InstallEvent"));
            }

            IdlMarshal.RequireArguments(realm, args, 1, "InstallEvent", "addRoutes");
            return AddRoutes(ev, args[0]);
        });
        _installEventPrototype = proto;
    }

    // Service Workers §4.5.1. The lifetime promise fulfills even when the batch exceeds the quota.
    private JsValue AddRoutes(InstallEventHost ev, JsValue input)
    {
        var count = 0;
        ServiceWorkerRoute Rule(JsValue value)
        {
            var rule = IdlMarshal.ToDictionary(Realm, value, "RouterRule");
            var condition = ReadCondition(IdlMarshal.RequiredMember(Realm, rule, "RouterRule", "condition"), RouteCondition.MaxDepth);
            var source = IdlMarshal.RequiredMember(Realm, rule, "RouterRule", "source");
            if (source.IsObject)
            {
                var name = IdlMarshal.RequiredMember(Realm, source.AsObject, "RouterSourceDict", "cacheName");
                return new ServiceWorkerRoute(condition, new RouteSource.Cache(IdlMarshal.ToDomString(Realm, name)));
            }

            return new ServiceWorkerRoute(condition, IdlMarshal.ToDomString(Realm, source) switch
            {
                "network" => new RouteSource.Network(),
                "cache" => new RouteSource.Cache(null),
                "fetch-event" when _record.HandlesFetch => new RouteSource.FetchEvent(),
                "race-network-and-fetch-handler" when _record.HandlesFetch => new RouteSource.Race(),
                _ => throw new JsThrow(Realm.NewTypeError("Unsupported router source or missing fetch handler.")),
            });
        }

        RouteCondition ReadCondition(JsValue value, int depth)
        {
            if (depth == 0 || ++count >= RouteCondition.CountLimit)
            {
                throw new JsThrow(Realm.NewTypeError("The service worker route limit was exceeded."));
            }

            var condition = IdlMarshal.ToDictionary(Realm, value, "RouterCondition");
            JsValue Member(string name) => IdlMarshal.DictionaryMember(Realm, condition, name);
            var not = Member("not");
            var or = Member("or");
            var destination = Member("requestDestination");
            var method = Member("requestMethod");
            var mode = Member("requestMode");
            var status = Member("runningStatus");
            var pattern = Member("urlPattern");
            var fields = !destination.IsUndefined || !method.IsUndefined || !mode.IsUndefined || !status.IsUndefined || !pattern.IsUndefined;
            if ((fields ? 1 : 0) + (not.IsUndefined ? 0 : 1) + (or.IsUndefined ? 0 : 1) != 1)
            {
                throw new JsThrow(Realm.NewTypeError("A condition requires request fields, 'not' or 'or', exclusively."));
            }

            if (!not.IsUndefined)
            {
                return new RouteCondition.Not(ReadCondition(not, depth - 1));
            }

            if (!or.IsUndefined)
            {
                return new RouteCondition.Or([.. IdlMarshal.ToSequence(Realm, or, child => ReadCondition(child, depth - 1))]);
            }

            var dest = destination.IsUndefined ? null : IdlMarshal.ToDomString(Realm, destination);
            if (dest is not (null or "audioworklet" or "paintworklet" or "report" or "text" or "xslt")
                && !FetchKeywords.TryParse(dest, out RequestDestination _))
            {
                throw new JsThrow(Realm.NewTypeError("Invalid request destination."));
            }

            var verb = method.IsUndefined ? null : IdlMarshal.ToByteString(Realm, method);
            if (verb is not null && (!FetchHeaderRules.IsMethod(verb) || FetchHeaderRules.IsForbiddenMethod(verb)))
            {
                throw new JsThrow(Realm.NewTypeError("Invalid request method."));
            }

            return new RouteCondition.Request
            {
                UrlPattern = pattern.IsUndefined ? null : ParsePattern(pattern)
                    ?? throw new JsThrow(Realm.NewTypeError("Invalid or unsupported router URL pattern.")),
                Destination = dest,
                Method = verb is null ? null : FetchHeaderRules.NormalizeMethod(verb),
                Mode = mode.IsUndefined ? null : FetchKeywords.TryParse(IdlMarshal.ToDomString(Realm, mode), out RequestMode parsed)
                    ? parsed : throw new JsThrow(Realm.NewTypeError("Invalid request mode.")),
                Running = status.IsUndefined ? null : IdlMarshal.ToDomString(Realm, status) switch
                {
                    "running" => true,
                    "not-running" => false,
                    _ => throw new JsThrow(Realm.NewTypeError("Invalid worker running status.")),
                },
            };
        }

        RouteUrlPattern? ParsePattern(JsValue value)
        {
            if (!value.IsObject)
            {
                return RouteUrlPattern.Parse(IdlMarshal.ToUsvString(Realm, value), _record.ScriptUrl);
            }

            string? Component(string name)
            {
                var part = IdlMarshal.DictionaryMember(Realm, value.AsObject, name);
                return part.IsUndefined ? null : IdlMarshal.ToUsvString(Realm, part);
            }

            return RouteUrlPattern.Parse(new UrlPatternInit
            {
                BaseUrl = Component("baseURL"),
                Hash = Component("hash"),
                Hostname = Component("hostname"),
                Password = Component("password"),
                Pathname = Component("pathname"),
                Port = Component("port"),
                Protocol = Component("protocol"),
                Search = Component("search"),
                Username = Component("username"),
            }, _record.ScriptUrl);
        }

        IReadOnlyList<ServiceWorkerRoute> rules = input.IsObject && !AbstractOperations.GetMethod(Realm.ActiveVm, input, SymbolCtor.Iterator).IsNullish
            ? IdlMarshal.ToSequence(Realm, input, Rule) : [Rule(input)];
        var lifetime = new JsPromise(Realm.PromisePrototype);
        AddLifetimePromise(Realm, ev, lifetime);
        var result = new JsPromise(Realm.PromisePrototype);
        _thread.Post(() =>
        {
            if (_routeConditionCount + count >= RouteCondition.CountLimit)
            {
                PromiseCtor.Reject(Realm, result, Realm.NewTypeError("The service worker route limit was exceeded."));
            }
            else
            {
                _record.Routes = _record.Routes.AddRange(rules);
                _routeConditionCount += count;
                PromiseCtor.Resolve(Realm, result, JsValue.Undefined);
            }

            PromiseCtor.Resolve(Realm, lifetime, JsValue.Undefined);
        }, null);
        return JsValue.Object(result);
    }
}
