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
        var conditionalSupported = self.Host?.ConditionalCreation is not null;
        ceremony.Run(signal,
            () => (WebAuthnCeremonies.CreateTimeout(realm, publicKey, mediation, sameOriginWithAncestors),
                WebAuthnCeremonies.CheckRpId(realm, publicKey.RpId, self.RelatedOriginsSupported)),
            () =>
            {
                WebAuthnCeremonies.CreateAfterRpId(realm, publicKey, mediation, conditionalSupported, signal);
                ThrowIfExtensionError(realm, self, publicKey.ExtensionError);
            },
            rpId => Register(realm, self, publicKey, mediation, sameOriginWithAncestors, ceremony, rpId));
        return ceremony.Promise;
    }

    // WebAuthn §5.1.3 step 22 for a ceremony whose options passed every check.
    private static void Register(JsRealm realm, CredentialsContainer self, WebAuthnCeremonies.CreationOptions publicKey, CredentialMediation mediation,
        bool sameOriginWithAncestors, Ceremony ceremony, string rpId)
    {
        if (self.Host is { } host)
        {
            var conditional = mediation == CredentialMediation.Conditional ? host.ConditionalCreation : null;
            var (consent, request) = WebAuthnCeremonies.Registration(realm, publicKey, rpId, TopOrigin(realm, sameOriginWithAncestors), host.Capabilities.LargeBlob,
                conditional);
            var registration = new Registration(request, publicKey.AnonymizeAttestation, publicKey.CredProps, publicKey.LargeBlob);
            if (conditional is not null)
            {
                ceremony.RegisterConditionally(host, conditional, consent, registration);
            }
            else if (HasCandidate(host, registration))
            {
                ceremony.Register(host, consent, registration);
            }
        }
    }

    // Credential Management §2.5.1 Request a Credential.
    private static partial JsValue CredentialsContainerGet(JsRealm realm, CredentialsContainer self, JsValue[] args)
    {
        var options = IdlMarshal.ToDictionary(realm, IdlMarshal.Argument(args, 0), "CredentialRequestOptions");
        var mediation = ToMediation(realm, IdlMarshal.DictionaryMember(realm, options, "mediation"));
        var publicKey = IdlMarshal.DictionaryMember(realm, options, "publicKey") is { IsUndefined: false } value
            ? WebAuthnCeremonies.ToRequestOptions(realm, value, mediation == CredentialMediation.Conditional)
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

        // PublicKeyCredential supports conditional mediation only through a host
        // that offers it, as isConditionalMediationAvailable() reports. It does
        // not support the immediate UI mode.
        if (mediation == CredentialMediation.Conditional && !self.ConditionalMediationAvailable)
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
            ceremony.Run(signal,
                () => (WebAuthnCeremonies.DiscoverTimeout(publicKey, mediation == CredentialMediation.Conditional),
                    WebAuthnCeremonies.CheckRpId(realm, publicKey.RpId, self.RelatedOriginsSupported)),
                () =>
                {
                    WebAuthnCeremonies.ThrowIfAborted(signal);
                    ThrowIfExtensionError(realm, self, publicKey.ExtensionError);
                },
                rpId => Authenticate(realm, self, publicKey, mediation, sameOriginWithAncestors, ceremony, rpId));
        }

        return ceremony.Promise;
    }

    // WebAuthn §5.1.4.1 step 20 for a request whose options passed every check.
    private static void Authenticate(JsRealm realm, CredentialsContainer self, WebAuthnCeremonies.RequestOptions publicKey, CredentialMediation mediation,
        bool sameOriginWithAncestors, Ceremony ceremony, string rpId)
    {
        if (self.Host is { } host)
        {
            var topOrigin = TopOrigin(realm, sameOriginWithAncestors);
            var (consent, request) = WebAuthnCeremonies.Authentication(realm, publicKey, rpId, topOrigin, host.Capabilities.LargeBlob);
            if (mediation == CredentialMediation.Conditional && host.ConditionalMediation is { } conditional)
            {
                var suggestions = new WebAuthnCredentialSuggestions(consent.Origin, rpId, []) { TopOrigin = topOrigin, Hints = request.Hints };
                ceremony.AuthenticateConditionally(host, conditional, suggestions, request, publicKey);
            }
            else
            {
                ceremony.Authenticate(host, consent, request, publicKey);
            }
        }
    }

    // Credential Management §2.5.3 Store a Credential. No script can obtain a
    // Credential, and WebAuthn §5.1.5 [[Store]] throws for PublicKeyCredential.
    private static partial JsValue CredentialsContainerStore(JsRealm realm, CredentialsContainer self, JsValue[] args)
    {
        IdlMarshal.ToInterface<Credential>(realm, args[0], "Credential");
        RequireFullyActive(realm);
        throw DomExceptionBinding.Throw(realm, "NotSupportedError", "A PublicKeyCredential cannot be stored.");
    }

    // A client without a host supports no extension, so it ignores their
    // inputs and errors (the extensions steps of WebAuthn §5.1.3 and §5.1.4.1).
    // WebAuthn §10.1.5: largeBlob support "required" ignores authenticators
    // that cannot store large blobs. A host without that capability then has
    // no candidate, and the ceremony ends when its timer expires or its signal
    // aborts.
    private static bool HasCandidate(WebAuthnHost host, Registration registration) =>
        registration.LargeBlob != LargeBlobSupport.Required || host.Capabilities.LargeBlob;

    // The authenticatorMakeCredential inputs and the page's choices that shape the credential.
    private sealed record Registration(WebAuthnMakeCredentialRequest Request, bool Anonymize, bool CredProps, LargeBlobSupport? LargeBlob);

    private static void ThrowIfExtensionError(JsRealm realm, CredentialsContainer container, WebAuthnCeremonies.ExtensionError? error)
    {
        if (container.Host is not null)
        {
            WebAuthnCeremonies.ThrowIfExtensionError(realm, error);
        }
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
        private Action? _clearTimeout;
        private bool _settled;

        public JsValue Promise => JsValue.Object(_promise);

        // Steps that throw run in parallel in the specification, so their
        // exception rejects the promise in a queued task. start runs the steps
        // up to the RP ID step, rest the steps after it, and proceed reaches
        // the authenticator with the RP ID. A related RP ID (§5.11.1) runs rest
        // once the well-known document lists the caller's origin.
        public void Run(AbortSignalObject? signal, Func<(int? Timeout, WebAuthnCeremonies.RpIdCheck RpId)> start, Action rest, Action<string> proceed)
        {
            (int? Timeout, WebAuthnCeremonies.RpIdCheck RpId) started;
            try
            {
                started = start();
            }
            catch (JsThrow thrown)
            {
                WindowEventLoop.Post(realm, () => Reject(thrown.Value));
                return;
            }

            _abort = signal?.Add(reason =>
            {
                // Consent may already be queued ahead of the rejection.
                WindowEventLoop.Post(realm, () => Reject(reason));
                _cancel.Cancel();
            });
            if (started.Timeout is { } timeout)
            {
                _clearTimeout = AbortBinding.RunAfter(realm, () => Reject(DomExceptionBinding.Make(realm, "NotAllowedError", "The operation timed out.")), timeout);
            }

            switch (started.RpId)
            {
                case WebAuthnCeremonies.RpIdCheck.Valid valid:
                    try
                    {
                        rest();
                    }
                    catch (JsThrow thrown)
                    {
                        WindowEventLoop.Post(realm, () => Reject(thrown.Value));
                        return;
                    }

                    proceed(valid.RpId);
                    break;
                case WebAuthnCeremonies.RpIdCheck.Related related:
                    OnSettledTask(WebAuthnRelatedOrigins.ValidateAsync(realm, related.RpIdRequested, _cancel.Token), validated =>
                    {
                        if (validated is not { Status: TaskStatus.RanToCompletion, Result: true })
                        {
                            Reject(DomExceptionBinding.Make(realm, "SecurityError", $"'{related.RpIdRequested}' does not list this origin as related."));
                            return;
                        }

                        try
                        {
                            rest();
                        }
                        catch (JsThrow thrown)
                        {
                            Reject(thrown.Value);
                            return;
                        }

                        proceed(related.RpIdRequested);
                    });
                    break;
            }
        }

        // WebAuthn §5.1.3 step 22 with one host authenticator.
        public void Register(WebAuthnHost host, WebAuthnConsentRequest consent, Registration registration) =>
            AfterConsent(host, consent, token => host.MakeCredentialAsync(registration.Request, token), result => FinishRegistration(registration, result));

        // WebAuthn §5.1.3 with conditional mediation and one host authenticator.
        // Consent collected earlier replaces the prompt. Without it the ceremony
        // throws NotAllowedError before any candidate authenticator is
        // considered. A required user verification that the host cannot
        // collect throws ConstraintError.
        public void RegisterConditionally(WebAuthnHost host, WebAuthnConditionalCreation conditional, WebAuthnConsentRequest consent, Registration registration)
        {
            var token = _cancel.Token;
            OnSettledTask(HostCall(() => conditional.CheckPriorConsentAsync(consent, token)), granted =>
            {
                if (granted is not { Status: TaskStatus.RanToCompletion, Result: true })
                {
                    Reject(DomExceptionBinding.Make(realm, "NotAllowedError", "No recent authentication allows conditional creation."));
                    return;
                }

                if (!HasCandidate(host, registration))
                {
                    return;
                }

                if (registration.Request.UserVerification == UserVerificationRequirement.Required && !conditional.UserVerification)
                {
                    Reject(DomExceptionBinding.Make(realm, "ConstraintError", "User verification cannot be collected during conditional creation."));
                    return;
                }

                OnSettledTask(HostCall(() => host.MakeCredentialAsync(registration.Request, token)), done =>
                {
                    if (done.Status == TaskStatus.RanToCompletion)
                    {
                        FinishRegistration(registration, done.Result);
                    }
                });
            });
        }

        private void FinishRegistration(Registration registration, WebAuthnMakeCredentialResult result)
        {
            switch (result)
            {
                case WebAuthnMakeCredentialResult.Created created
                    when PublicKeyCredential.FromRegistration(registration.Request, created, registration.Anonymize, registration.CredProps, registration.LargeBlob)
                        is { } credential:
                    Resolve(IdlInterfaces.Wrap(realm, credential));
                    break;
                case WebAuthnMakeCredentialResult.Excluded:
                    Reject(DomExceptionBinding.Make(realm, "InvalidStateError", "The authenticator holds an excluded credential."));
                    break;
                case WebAuthnMakeCredentialResult.Failed:
                    RejectCanceled();
                    break;
            }
        }

        // WebAuthn §5.1.4.1 step 20 and §5.1.4.2 with one host authenticator.
        public void Authenticate(WebAuthnHost host, WebAuthnConsentRequest consent, WebAuthnGetAssertionRequest request, WebAuthnCeremonies.RequestOptions options) =>
            AfterConsent(host, consent, token => host.GetAssertionAsync(request, token), result => FinishAssertion(request, result, options));

        // WebAuthn §5.1.4.1 step 20 with conditional mediation and one host
        // authenticator that supports silentCredentialDiscovery. The user's
        // selection of a suggestion is the consent. Without a selection, or after
        // an authenticator error, the promise stays pending until the signal
        // aborts or the document unloads (Credential Management §2.3.2).
        public void AuthenticateConditionally(WebAuthnHost host, WebAuthnConditionalMediation conditional, WebAuthnCredentialSuggestions suggestions,
            WebAuthnGetAssertionRequest request, WebAuthnCeremonies.RequestOptions options)
        {
            var token = _cancel.Token;
            var credentialIdFilter = options.CredentialIdFilter;
            OnSettledTask(HostCall(() => conditional.DiscoverCredentialsAsync(suggestions.RpId, token)), discovered =>
            {
                if (discovered is not { Status: TaskStatus.RanToCompletion, Result: { } found })
                {
                    return;
                }

                List<WebAuthnDiscoverableCredential> offered =
                [
                    .. found.Where(c => c is not null && c.RpId == suggestions.RpId
                        && (credentialIdFilter.Count == 0 || credentialIdFilter.Any(f => f.CredentialId.Span.SequenceEqual(c.CredentialId.Span)))),
                ];
                if (offered.Count == 0)
                {
                    return;
                }

                OnSettledTask(HostCall(() => conditional.ChooseCredentialAsync(suggestions with { Credentials = offered }, token)), chosen =>
                {
                    if (chosen is not { Status: TaskStatus.RanToCompletion, Result: { } choice }
                        || offered.FirstOrDefault(c => c.CredentialId.Span.SequenceEqual(choice.CredentialId.Span)) is not { } selected)
                    {
                        return;
                    }

                    var selectedRequest = request with { AllowCredentials = [new WebAuthnCredentialDescriptor(selected.CredentialId.ToArray(), [])] };
                    OnSettledTask(HostCall(() => host.GetAssertionAsync(selectedRequest, token)), done =>
                    {
                        if (done.Status == TaskStatus.RanToCompletion)
                        {
                            FinishAssertion(selectedRequest, done.Result, options);
                        }
                    });
                });
            });
        }

        // WebAuthn §5.1.4.1 uses the original credentialIdFilter, not the authenticator's allow list.
        private void FinishAssertion(WebAuthnGetAssertionRequest request, WebAuthnGetAssertionResult result, WebAuthnCeremonies.RequestOptions options)
        {
            switch (result)
            {
                case WebAuthnGetAssertionResult.Asserted asserted
                    when (options.CredentialIdFilter.Count > 0 || asserted.UserHandle is not null)
                        && PublicKeyCredential.FromAssertion(request, asserted, options.LargeBlob) is { } credential:
                    Resolve(IdlInterfaces.Wrap(realm, credential));
                    break;
                case WebAuthnGetAssertionResult.Failed:
                    RejectCanceled();
                    break;
            }
        }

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
            _clearTimeout?.Invoke();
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
