// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Hosting;
using Starling.Js.Runtime;

namespace Starling.Bindings;

internal static partial class CredentialManagementBindings
{
    // Credential Management §2.2 Credential's default isConditionalMediationAvailable().
    private static partial JsValue CredentialStaticIsConditionalMediationAvailable(JsRealm realm) =>
        FetchBinding.ResolvedPromise(realm, JsValue.Boolean(false));

    // Credential Management §2.5.5 Prevent Silent Access. No credential type
    // that Starling supports reads the prevent silent access flag, so it is not stored.
    private static partial JsValue CredentialsContainerPreventSilentAccess(JsRealm realm, CredentialsContainer self, JsObject wrapper)
    {
        if (WindowBinding.ActiveRealm(realm, WindowBinding.AssociatedDocument(realm)) is null)
        {
            throw DomExceptionBinding.Throw(realm, "InvalidStateError", "The document is not fully active.");
        }

        return FetchBinding.ResolvedPromise(realm, JsValue.Undefined);
    }
}
