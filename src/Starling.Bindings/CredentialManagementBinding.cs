// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Hosting;
using Starling.Js.Intrinsics;
using Starling.Js.Runtime;
using Starling.Net.Permissions;

namespace Starling.Bindings;

internal static partial class CredentialManagementBindings
{
    private const string PublicKey = CredentialsContainer.PublicKeyType;

    // Credential Management §2.2 Credential's default isConditionalMediationAvailable().
    private static partial JsValue CredentialStaticIsConditionalMediationAvailable(JsRealm realm) =>
        FetchBinding.ResolvedPromise(realm, JsValue.Boolean(false));

    // Credential Management §2.5.5 Prevent Silent Access. No credential type
    // that Starling supports reads the prevent silent access flag, so it is not stored.
    private static partial JsValue CredentialsContainerPreventSilentAccess(JsRealm realm, CredentialsContainer self, JsObject wrapper)
    {
        RequireFullyActive(realm);
        return FetchBinding.ResolvedPromise(realm, JsValue.Undefined);
    }

    // Credential Management §2.5.4 Create a Credential. PublicKeyCredential is
    // the only credential type, so publicKey is the only relevant member.
    private static partial JsValue CredentialsContainerCreate(JsRealm realm, CredentialsContainer self, JsValue[] args)
    {
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "CredentialCreationOptions");
        var mediation = ToMediation(realm, IdlMarshal.DictionaryMember(realm, options, "mediation"));
        var publicKey = IdlMarshal.DictionaryMember(realm, options, "publicKey") is { IsUndefined: false } value
            ? WebAuthnCeremonies.ToCreationOptions(realm, value)
            : null;
        var signal = ToSignal(realm, IdlMarshal.DictionaryMember(realm, options, "signal"));
        RequireFullyActive(realm);
        WebAuthnCeremonies.ThrowIfAborted(signal);
        var sameOriginWithAncestors = SameOriginWithAncestors(realm);
        if (publicKey is null)
        {
            throw DomExceptionBinding.Throw(realm, "NotSupportedError", "The options name no supported credential type.");
        }

        if (!DocumentPermissionsPolicies.IsAllowedToUse(WindowBinding.AssociatedDocument(realm), PolicyControlledFeature.PublickeyCredentialsCreate))
        {
            throw DomExceptionBinding.Throw(realm, "NotAllowedError", "Permissions Policy does not allow publickey-credentials-create.");
        }

        BeginOperation(realm, self);
        var ceremony = new Ceremony(realm, self);
        ceremony.Run(signal, () => WebAuthnCeremonies.Create(realm, publicKey, mediation, sameOriginWithAncestors, signal));
        return ceremony.Promise;
    }

    // Credential Management §2.5.1 Request a Credential.
    private static partial JsValue CredentialsContainerGet(JsRealm realm, CredentialsContainer self, JsValue[] args)
    {
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "CredentialRequestOptions");
        var mediation = ToMediation(realm, IdlMarshal.DictionaryMember(realm, options, "mediation"));
        var publicKey = IdlMarshal.DictionaryMember(realm, options, "publicKey") is { IsUndefined: false } value
            ? WebAuthnCeremonies.ToRequestOptions(realm, value)
            : null;
        var signal = ToSignal(realm, IdlMarshal.DictionaryMember(realm, options, "signal"));
        var uiMode = IdlMarshal.DictionaryMember(realm, options, "uiMode") is { IsUndefined: false } mode
            ? IdlMarshal.ToDomString(realm, mode)
            : null;
        RequireFullyActive(realm);
        WebAuthnCeremonies.ThrowIfAborted(signal);
        if (publicKey is null)
        {
            throw DomExceptionBinding.Throw(realm, "NotSupportedError", "The options name no supported credential type.");
        }

        // PublicKeyCredential reports through isConditionalMediationAvailable()
        // that it supports neither conditional nor immediate mediation.
        if (mediation == CredentialMediation.Conditional)
        {
            throw new JsThrow(realm.NewTypeError("PublicKeyCredential does not support conditional mediation."));
        }

        if (uiMode == "immediate")
        {
            throw new JsThrow(realm.NewTypeError("PublicKeyCredential does not support the immediate UI mode."));
        }

        if (!DocumentPermissionsPolicies.IsAllowedToUse(WindowBinding.AssociatedDocument(realm), PolicyControlledFeature.PublickeyCredentialsGet))
        {
            throw DomExceptionBinding.Throw(realm, "NotAllowedError", "Permissions Policy does not allow publickey-credentials-get.");
        }

        BeginOperation(realm, self);
        var ceremony = new Ceremony(realm, self);

        // PublicKeyCredential's credential store is always empty. Silent
        // mediation then resolves with null; other modes discover remotely.
        if (mediation == CredentialMediation.Silent)
        {
            WindowEventLoop.Post(realm, () => ceremony.Resolve(JsValue.Null));
        }
        else
        {
            ceremony.Run(signal, () => WebAuthnCeremonies.Discover(realm, publicKey, signal));
        }

        return ceremony.Promise;
    }

    // Credential Management §2.5.3 Store a Credential. No script can obtain a
    // Credential, and WebAuthn §5.1.5 [[Store]] throws for PublicKeyCredential.
    private static partial JsValue CredentialsContainerStore(JsRealm realm, CredentialsContainer self, JsValue[] args)
    {
        IdlMarshal.ToInterface<Credential>(realm, args[0], "Credential");
        RequireFullyActive(realm);
        throw DomExceptionBinding.Throw(realm, "NotSupportedError", "A PublicKeyCredential cannot be stored.");
    }

    private static void RequireFullyActive(JsRealm realm)
    {
        if (WindowBinding.ActiveRealm(realm, WindowBinding.AssociatedDocument(realm)) is null)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The document is not fully active.");
        }
    }

    private static void BeginOperation(JsRealm realm, CredentialsContainer self)
    {
        if (self.IsOperationActive(PublicKey))
        {
            throw DomExceptionBinding.Throw(realm, "NotAllowedError", "A Web Authentication operation is already pending.");
        }

        self.BeginOperation(PublicKey);
    }

    private static bool SameOriginWithAncestors(JsRealm realm)
    {
        var origin = WindowProxies.OriginOf(realm);
        var visited = new HashSet<JsRealm>(ReferenceEqualityComparer.Instance) { realm };
        for (var ancestor = IFrameBinding.ParentWindow(realm); ancestor is not null && visited.Add(ancestor); ancestor = IFrameBinding.ParentWindow(ancestor))
        {
            if (WindowProxies.OriginOf(ancestor) != origin)
            {
                return false;
            }
        }

        return true;
    }

    private static CredentialMediation ToMediation(JsRealm realm, JsValue value)
    {
        if (value.IsUndefined)
        {
            return CredentialMediation.Optional;
        }

        return IdlMarshal.ToDomString(realm, value) switch
        {
            "silent" => CredentialMediation.Silent,
            "optional" => CredentialMediation.Optional,
            "conditional" => CredentialMediation.Conditional,
            "required" => CredentialMediation.Required,
            var other => throw new JsThrow(realm.NewTypeError($"'{other}' is not a valid CredentialMediationRequirement.")),
        };
    }

    private static AbortSignalObject? ToSignal(JsRealm realm, JsValue value)
    {
        if (value.IsUndefined)
        {
            return null;
        }

        return value.IsObject && value.AsObject is AbortSignalObject signal
            ? signal
            : throw new JsThrow(realm.NewTypeError("The signal member is not an AbortSignal."));
    }

    // A pending WebAuthn operation. Starling has no authenticator, so only
    // the lifetime timer or the abort signal ends a ceremony. Settling it
    // removes "public-key" from the active credential types.
    private sealed class Ceremony(JsRealm realm, CredentialsContainer container)
    {
        private readonly JsPromise _promise = new(realm.PromisePrototype);
        private AbortAlgorithm? _abort;
        private bool _settled;

        public JsValue Promise => JsValue.Object(_promise);

        // Steps that throw run in parallel in the specification, so their
        // exception rejects the promise in a queued task.
        public void Run(AbortSignalObject? signal, Func<int> start)
        {
            int timeout;
            try
            {
                timeout = start();
            }
            catch (JsThrow thrown)
            {
                WindowEventLoop.Post(realm, () => Reject(thrown.Value));
                return;
            }

            _abort = signal?.Add(reason => WindowEventLoop.Post(realm, () => Reject(reason)));
            AbortBinding.RunAfter(realm, () => Reject(DomExceptionBinding.Make(realm, "NotAllowedError", "The operation timed out.")), timeout);
        }

        public void Resolve(JsValue value)
        {
            if (Settle())
            {
                PromiseCtor.Resolve(realm, _promise, value);
            }
        }

        private void Reject(JsValue reason)
        {
            if (Settle())
            {
                PromiseCtor.Reject(realm, _promise, reason);
            }
        }

        private bool Settle()
        {
            if (_settled)
            {
                return false;
            }

            _settled = true;
            _abort?.Remove();
            container.EndOperation(PublicKey);
            return true;
        }
    }
}
