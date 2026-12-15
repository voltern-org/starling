// SPDX-License-Identifier: Apache-2.0
namespace Starling.Html.MediaCapture;

/// <summary>The value a constraint gives one constrainable property.</summary>
public abstract record MediaConstraint;

/// <summary>A <c>ConstrainULongRange</c> or <c>ConstrainDoubleRange</c>. A null member is absent.</summary>
public sealed record NumberRangeConstraint(double? Min, double? Max, double? Exact, double? Ideal) : MediaConstraint;

/// <summary>A bare number: ideal in the basic set, exact in an advanced set.</summary>
public sealed record BareNumberConstraint(double Value) : MediaConstraint;

/// <summary>A <c>ConstrainDOMStringParameters</c>. An empty list is absent.</summary>
public sealed record TextParametersConstraint(IReadOnlyList<string> Exact, IReadOnlyList<string> Ideal) : MediaConstraint;

/// <summary>A bare string or sequence of strings: ideal in the basic set, exact in an advanced set.</summary>
public sealed record BareTextConstraint(IReadOnlyList<string> Values) : MediaConstraint;

/// <summary>One member of a <c>MediaTrackConstraintSet</c>.</summary>
public sealed record MediaConstraintEntry(string Name, MediaConstraint Value);

/// <summary>Media Capture and Streams §4.3.8 <c>MediaTrackConstraints</c>: the
/// basic set and the <c>advanced</c> sets, with only the supported members.</summary>
public sealed record MediaTrackConstraints(IReadOnlyList<MediaConstraintEntry> Basic, IReadOnlyList<IReadOnlyList<MediaConstraintEntry>> Advanced)
{
    /// <summary>No constraint, as for <c>true</c> in <c>getUserMedia</c>.</summary>
    public static MediaTrackConstraints None { get; } = new([], []);
}

/// <summary>
/// Media Capture and Streams §4.3.8 <c>MediaTrackSettings</c> of a source.
/// A source has one settings dictionary, so each value is also its only
/// capability. A null member is a setting the source does not have.
/// </summary>
public sealed record MediaTrackSettings
{
    /// <summary><c>"audio"</c> or <c>"video"</c>: the kind of track the source feeds.</summary>
    public required string Kind { get; init; }

    public string? DeviceId { get; init; }

    public string? GroupId { get; init; }

    public int? Width { get; init; }

    public int? Height { get; init; }

    public double? AspectRatio => Width is { } width && Height is { } height && height > 0 ? (double)width / height : null;

    public double? FrameRate { get; init; }

    public int? SampleRate { get; init; }

    public int? SampleSize { get; init; }

    public int? ChannelCount { get; init; }
}

/// <summary>The outcome of the SelectSettings algorithm over candidates.</summary>
public abstract record MediaSettingsSelection
{
    private MediaSettingsSelection()
    {
    }

    /// <summary>The candidate at <paramref name="Index"/> satisfies the constraints.</summary>
    public sealed record Selected(int Index) : MediaSettingsSelection;

    /// <summary>No candidate satisfies the constraints. <paramref name="Constraint"/>
    /// names a required constraint that every candidate failed, or is empty.</summary>
    public sealed record Overconstrained(string Constraint) : MediaSettingsSelection;
}

/// <summary>Media Capture and Streams §3 constrainable pattern: fitness
/// distance and the SelectSettings algorithm.</summary>
public static class MediaConstraintSelection
{
    /// <summary>The constrainable properties Starling applies, in the order
    /// Web IDL reads dictionary members. Other members are ignored, as for
    /// properties a user agent does not support.</summary>
    public static IReadOnlyList<string> SupportedNames { get; } =
        ["aspectRatio", "channelCount", "deviceId", "frameRate", "groupId", "height", "sampleRate", "sampleSize", "width"];

    /// <summary>True for a supported property whose value is a string.</summary>
    public static bool IsText(string name) => name is "deviceId" or "groupId";

    /// <summary>True for a supported property whose IDL type is <c>ConstrainULong</c>.</summary>
    public static bool IsUnsignedLong(string name) => name is "width" or "height" or "sampleRate" or "sampleSize" or "channelCount";

    /// <summary>
    /// SelectSettings: drops each candidate whose fitness distance to the
    /// basic set is infinite, then keeps the candidates that satisfy each
    /// advanced set in turn, when some do. Selects the first candidate with the
    /// smallest basic distance, so the order of <paramref name="candidates"/>
    /// breaks ties.
    /// </summary>
    public static MediaSettingsSelection Select(IReadOnlyList<MediaTrackSettings> candidates, MediaTrackConstraints constraints)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(constraints);
        var distances = new double[candidates.Count];
        var remaining = new List<int>(candidates.Count);
        for (var index = 0; index < candidates.Count; index++)
        {
            distances[index] = Distance(constraints.Basic, candidates[index], advanced: false);
            if (!double.IsPositiveInfinity(distances[index]))
            {
                remaining.Add(index);
            }
        }

        if (remaining.Count == 0)
        {
            return new MediaSettingsSelection.Overconstrained(FailedConstraint(candidates, constraints.Basic));
        }

        foreach (var set in constraints.Advanced)
        {
            var kept = remaining.FindAll(index => !double.IsPositiveInfinity(Distance(set, candidates[index], advanced: true)));
            if (kept.Count > 0)
            {
                remaining = kept;
            }
        }

        var best = remaining[0];
        foreach (var index in remaining)
        {
            if (distances[index] < distances[best])
            {
                best = index;
            }
        }

        return new MediaSettingsSelection.Selected(best);
    }

    // §3 "any required constraint whose fitness distance was infinity for
    // all settings dictionaries examined", the first in member order.
    private static string FailedConstraint(IReadOnlyList<MediaTrackSettings> candidates, IReadOnlyList<MediaConstraintEntry> set)
    {
        foreach (var entry in set)
        {
            var failsAll = true;
            foreach (var candidate in candidates)
            {
                if (!double.IsPositiveInfinity(Distance(entry, candidate, advanced: false)))
                {
                    failsAll = false;
                    break;
                }
            }

            if (failsAll)
            {
                return entry.Name;
            }
        }

        return "";
    }

    private static double Distance(IReadOnlyList<MediaConstraintEntry> set, MediaTrackSettings settings, bool advanced)
    {
        var sum = 0.0;
        foreach (var entry in set)
        {
            sum += Distance(entry, settings, advanced);
        }

        return sum;
    }

    // §3 "fitness distance" of one member. A bare value is exact in an
    // advanced set and ideal in the basic set.
    private static double Distance(MediaConstraintEntry entry, MediaTrackSettings settings, bool advanced)
    {
        // A property of the other kind does not apply unless it is required.
        var applies = KindOf(entry.Name) is not { } kind || kind == settings.Kind;
        var distance = DistanceIfApplies(entry, settings, advanced);
        return applies || double.IsPositiveInfinity(distance) ? distance : 0;
    }

    private static string? KindOf(string name) => name switch
    {
        "sampleRate" or "sampleSize" or "channelCount" => "audio",
        "width" or "height" or "aspectRatio" or "frameRate" => "video",
        _ => null,
    };

    private static double DistanceIfApplies(MediaConstraintEntry entry, MediaTrackSettings settings, bool advanced)
    {
        switch (entry.Value)
        {
            case BareNumberConstraint bare:
                return NumberDistance(Number(entry.Name, settings), advanced ? new(null, null, bare.Value, null) : new(null, null, null, bare.Value));
            case NumberRangeConstraint range:
                return NumberDistance(Number(entry.Name, settings), range);
            case BareTextConstraint bare:
                return TextDistance(Text(entry.Name, settings), advanced ? new(bare.Values, []) : new([], bare.Values));
            case TextParametersConstraint parameters:
                return TextDistance(Text(entry.Name, settings), parameters);
            default:
                return 0;
        }
    }

    private static double NumberDistance(double? actual, NumberRangeConstraint constraint)
    {
        if (constraint.Min is not null || constraint.Max is not null || constraint.Exact is not null)
        {
            if (actual is not { } value || value < constraint.Min || value > constraint.Max
                || (constraint.Exact is { } exact && value != exact))
            {
                return double.PositiveInfinity;
            }
        }

        if (actual is not { } current)
        {
            return 1;
        }

        if (constraint.Ideal is not { } ideal || current == ideal)
        {
            return 0;
        }

        return Math.Abs(current - ideal) / Math.Max(Math.Abs(current), Math.Abs(ideal));
    }

    private static double TextDistance(string? actual, TextParametersConstraint constraint)
    {
        if (constraint.Exact.Count > 0 && (actual is null || !constraint.Exact.Contains(actual)))
        {
            return double.PositiveInfinity;
        }

        if (actual is null)
        {
            return 1;
        }

        return constraint.Ideal.Count == 0 || constraint.Ideal.Contains(actual) ? 0 : 1;
    }

    private static double? Number(string name, MediaTrackSettings settings) => name switch
    {
        "width" => settings.Width,
        "height" => settings.Height,
        "aspectRatio" => settings.AspectRatio,
        "frameRate" => settings.FrameRate,
        "sampleRate" => settings.SampleRate,
        "sampleSize" => settings.SampleSize,
        "channelCount" => settings.ChannelCount,
        _ => null,
    };

    private static string? Text(string name, MediaTrackSettings settings) => name switch
    {
        "deviceId" => settings.DeviceId,
        "groupId" => settings.GroupId,
        _ => null,
    };
}
