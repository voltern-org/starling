// SPDX-License-Identifier: Apache-2.0
using System.Collections.Immutable;

namespace Starling.Net.Permissions;

/// <summary>A policy-controlled feature that Starling supports (Permissions Policy §4.1).</summary>
public enum PolicyControlledFeature
{
    Unknown = 0,
    Camera,
    DisplayCapture,
    EncryptedMedia,
    Microphone,
    PublickeyCredentialsCreate,
    PublickeyCredentialsGet,
    FocusWithoutUserActivation,
    SyncXhr,
    Fullscreen,
}

/// <summary>The user agent's supported features and their tokens.</summary>
public static class PolicyControlledFeatures
{
    /// <summary>The default allowlist is <c>*</c> for sync-xhr and <c>'self'</c> otherwise.</summary>
    internal static bool DefaultsToAll(PolicyControlledFeature feature) => feature == PolicyControlledFeature.SyncXhr;

    /// <summary>Every supported feature, in token order.</summary>
    public static ImmutableArray<PolicyControlledFeature> Supported { get; } =
    [
        PolicyControlledFeature.Camera,
        PolicyControlledFeature.DisplayCapture,
        PolicyControlledFeature.EncryptedMedia,
        PolicyControlledFeature.FocusWithoutUserActivation,
        PolicyControlledFeature.Fullscreen,
        PolicyControlledFeature.Microphone,
        PolicyControlledFeature.PublickeyCredentialsCreate,
        PolicyControlledFeature.PublickeyCredentialsGet,
        PolicyControlledFeature.SyncXhr,
    ];

    /// <summary>The token that names <paramref name="feature"/> in policies and script.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="feature"/> is not supported.</exception>
    public static string TokenOf(PolicyControlledFeature feature) => feature switch
    {
        PolicyControlledFeature.Camera => "camera",
        PolicyControlledFeature.DisplayCapture => "display-capture",
        PolicyControlledFeature.EncryptedMedia => "encrypted-media",
        PolicyControlledFeature.FocusWithoutUserActivation => "focus-without-user-activation",
        PolicyControlledFeature.Fullscreen => "fullscreen",
        PolicyControlledFeature.Microphone => "microphone",
        PolicyControlledFeature.PublickeyCredentialsCreate => "publickey-credentials-create",
        PolicyControlledFeature.PublickeyCredentialsGet => "publickey-credentials-get",
        PolicyControlledFeature.SyncXhr => "sync-xhr",
        _ => throw new ArgumentOutOfRangeException(nameof(feature), feature, "The feature is not supported."),
    };

    /// <summary>The supported feature that <paramref name="token"/> names, compared case-sensitively,
    /// or <see cref="PolicyControlledFeature.Unknown"/>.</summary>
    public static PolicyControlledFeature FromToken(ReadOnlySpan<char> token)
    {
        foreach (var feature in Supported)
        {
            if (token.SequenceEqual(TokenOf(feature)))
            {
                return feature;
            }
        }

        return PolicyControlledFeature.Unknown;
    }
}
