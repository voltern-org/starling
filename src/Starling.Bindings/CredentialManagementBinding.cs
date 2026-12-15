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
        if (ceremony.Run(signal, () => WebAuthnCeremonies.Create(realm, publicKey, mediation, sameOriginWithAncestors, signal)) is { } rpId
            && self.Host is { } host)
        {
            var (consent, request) = WebAuthnCeremonies.Registration(realm, publicKey, rpId, TopOrigin(realm, sameOriginWithAncestors));
            ceremony.Register(host, consent, request, publicKey.AnonymizeAttestation, publicKey.CredProps);
        }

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
        var sameOriginWithAncestors = SameOriginWithAncestors(realm);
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
        else if (ceremony.Run(signal, () => WebAuthnCeremonies.Discover(realm, publicKey, signal)) is { } rpId && self.Host is { } host)
        {
            var (consent, request) = WebAuthnCeremonies.Authentication(realm, publicKey, rpId, TopOrigin(realm, sameOriginWithAncestors));
            ceremony.Authenticate(host, consent, request);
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

    /// <summary>HTML "unloading document cleanup steps" for the realm's window:
    /// cancels the host work of its pending ceremonies.</summary>
    internal static void Shutdown(JsRealm realm) => WindowBinding.NavigatorFor(realm)?.Credentials.Close();

    // WebAuthn §5.8.1 topOrigin: set only for a caller that is not same origin
    // with its ancestors.
    private static string? TopOrigin(JsRealm realm, bool sameOriginWithAncestors) =>
        sameOriginWithAncestors ? null : WindowProxies.OriginOf(TopLevelWindow(realm)).Serialize();

    private static JsRealm TopLevelWindow(JsRealm realm)
    {
        var visited = new HashSet<JsRealm>(ReferenceEqualityComparer.Instance) { realm };
        while (IFrameBinding.ParentWindow(realm) is { } parent && visited.Add(parent))
        {
            realm = parent;
        }

        return realm;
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

    // A pending WebAuthn operation. The lifetime timer, the abort signal or a
    // host authenticator ends it. Settling it removes "public-key" from the
    // active credential types and cancels the host's work, as does the
    // document's teardown.
    private sealed class Ceremony(JsRealm realm, CredentialsContainer container)
    {
        private readonly JsPromise _promise = new(realm.PromisePrototype);
        private readonly CancellationTokenSource _cancel = CancellationTokenSource.CreateLinkedTokenSource(container.Lifetime);
        private AbortAlgorithm? _abort;
        private bool _settled;

        public JsValue Promise => JsValue.Object(_promise);

        // Steps that throw run in parallel in the specification, so their
        // exception rejects the promise in a queued task. Returns the
        // effective RP ID, or null when a step threw.
        public string? Run(AbortSignalObject? signal, Func<(int Timeout, string RpId)> start)
        {
            (int Timeout, string RpId) started;
            try
            {
                started = start();
            }
            catch (JsThrow thrown)
            {
                WindowEventLoop.Post(realm, () => Reject(thrown.Value));
                return null;
            }

            _abort = signal?.Add(reason => WindowEventLoop.Post(realm, () => Reject(reason)));
            AbortBinding.RunAfter(realm, () => Reject(DomExceptionBinding.Make(realm, "NotAllowedError", "The operation timed out.")), started.Timeout);
            return started.RpId;
        }

        // WebAuthn §5.1.3 step 22 with one host authenticator.
        public void Register(WebAuthnHost host, WebAuthnConsentRequest consent, WebAuthnMakeCredentialRequest request, bool anonymize, bool credProps) =>
            AfterConsent(host, consent, token => host.MakeCredentialAsync(request, token), result =>
            {
                switch (result)
                {
                    case WebAuthnMakeCredentialResult.Created created
                        when PublicKeyCredential.FromRegistration(request.ClientDataJson, created, anonymize, credProps) is { } credential:
                        Resolve(IdlInterfaces.Wrap(realm, credential));
                        break;
                    case WebAuthnMakeCredentialResult.Excluded:
                        Reject(DomExceptionBinding.Make(realm, "InvalidStateError", "The authenticator holds an excluded credential."));
                        break;
                    case WebAuthnMakeCredentialResult.Failed:
                        RejectCanceled();
                        break;
                }
            });

        // WebAuthn §5.1.4.1 step 20 and §5.1.4.2 with one host authenticator.
        public void Authenticate(WebAuthnHost host, WebAuthnConsentRequest consent, WebAuthnGetAssertionRequest request) =>
            AfterConsent(host, consent, token => host.GetAssertionAsync(request, token), result =>
            {
                switch (result)
                {
                    case WebAuthnGetAssertionResult.Asserted asserted
                        when PublicKeyCredential.FromAssertion(request.ClientDataJson, request.AllowCredentials, asserted) is { } credential:
                        Resolve(IdlInterfaces.Wrap(realm, credential));
                        break;
                    case WebAuthnGetAssertionResult.Failed:
                        RejectCanceled();
                        break;
                }
            });

        // The host asks for consent before the authenticator runs. A user who
        // denies consent ends the ceremony with NotAllowedError. An
        // authenticator that fails, or whose result the finish steps do not
        // accept, only leaves the ceremony, which then ends when its timer
        // expires or its signal aborts.
        private void AfterConsent<T>(WebAuthnHost host, WebAuthnConsentRequest consent, Func<CancellationToken, Task<T>> operate, Action<T> finish)
        {
            var token = _cancel.Token;
            OnSettledTask(HostCall(() => host.RequestConsentAsync(consent, token)), granted =>
            {
                if (granted is not { Status: TaskStatus.RanToCompletion, Result: true })
                {
                    Reject(DomExceptionBinding.Make(realm, "NotAllowedError", "The user denied the request."));
                    return;
                }

                OnSettledTask(HostCall(() => operate(token)), done =>
                {
                    if (done.Status == TaskStatus.RanToCompletion)
                    {
                        finish(done.Result);
                    }
                });
            });
        }

        private void RejectCanceled() =>
            Reject(DomExceptionBinding.Make(realm, "NotAllowedError", "The operation either timed out or was not allowed."));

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
            _cancel.Cancel();
            return true;
        }

        // Runs a host task's result on the event loop while the ceremony is pending.
        private void OnSettledTask<T>(Task<T> task, Action<Task<T>> steps) =>
            task.ContinueWith(
                done => WindowEventLoop.Post(realm, () =>
                {
                    // A settled ceremony or a discarded document takes no result.
                    if (!_cancel.IsCancellationRequested)
                    {
                        steps(done);
                    }
                }),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

        // A host delegate that throws counts as a faulted task.
        private static Task<T> HostCall<T>(Func<Task<T>> call)
        {
            try
            {
                return call() ?? Task.FromException<T>(new InvalidOperationException("The host returned no task."));
            }
            catch (Exception exception)
            {
                return Task.FromException<T>(exception);
            }
        }
    }
}
