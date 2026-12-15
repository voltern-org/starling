// SPDX-License-Identifier: Apache-2.0
using System.Globalization;

namespace Starling.Dom;

/// <summary>
/// The user agent's media controls (HTML §4.8.11.13 user interface): what a press or a key on the controls of an
/// <c>&lt;audio&gt;</c> or <c>&lt;video&gt;</c> element with a <c>controls</c> attribute does, and when they need
/// painting again. Each action runs the same steps as the matching IDL member, so the element fires the same events.
/// </summary>
public static class HtmlMediaControls
{
    /// <summary>The seconds that ArrowLeft and ArrowRight seek.</summary>
    public const double SeekStepSeconds = 5;

    /// <summary>The volume that ArrowUp and ArrowDown add or remove.</summary>
    public const double VolumeStep = 0.1;

    // Paint shows the position to a quarter second between other changes.
    private const double PositionSteps = 4;

    /// <summary>True when <paramref name="element"/> shows the user agent's controls.</summary>
    public static bool Shows(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return HtmlMediaElements.IsMedia(element) && element.HasAttribute("controls");
    }

    /// <summary>Plays a paused or ended element, as <c>play()</c> does, and pauses a playing one.</summary>
    public static void TogglePlayback(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (HtmlMediaElements.IsPaused(element) || HtmlMediaElements.IsEnded(element))
        {
            HtmlMediaElements.Play(element, static _ => { });
        }
        else
        {
            HtmlMediaElements.Pause(element);
        }
    }

    /// <summary>Seeks to <paramref name="fraction"/> of the duration, from 0 to 1. Does nothing without a finite
    /// duration.</summary>
    public static void SeekToFraction(Element element, double fraction)
    {
        ArgumentNullException.ThrowIfNull(element);
        var duration = HtmlMediaElements.Duration(element);
        if (double.IsFinite(duration))
        {
            HtmlMediaElements.SetCurrentTime(element, Math.Clamp(fraction, 0, 1) * duration);
        }
    }

    /// <summary>Mutes an unmuted element and unmutes a muted one.</summary>
    public static void ToggleMuted(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        HtmlMediaElements.SetMuted(element, !HtmlMediaElements.IsMuted(element));
    }

    /// <summary>
    /// Runs the default action of <paramref name="key"/> at a focused element that shows controls, as Chrome and
    /// Firefox do: Space plays or pauses, ArrowLeft and ArrowRight seek by <see cref="SeekStepSeconds"/>, ArrowUp
    /// and ArrowDown change the volume by <see cref="VolumeStep"/>, and M mutes or unmutes. Returns true when the
    /// key had an action.
    /// </summary>
    public static bool RunKey(Element element, string key)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(key);
        if (!Shows(element))
        {
            return false;
        }

        switch (key)
        {
            case " ":
                TogglePlayback(element);
                return true;
            case "ArrowLeft" or "ArrowRight":
                if (HtmlMediaElements.ReadyState(element) == HtmlMediaElements.HaveNothing)
                {
                    return true;
                }

                var step = key == "ArrowLeft" ? -SeekStepSeconds : SeekStepSeconds;
                HtmlMediaElements.SetCurrentTime(element, Math.Max(0, HtmlMediaElements.CurrentTime(element) + step));
                return true;
            case "ArrowUp" or "ArrowDown":
                var change = key == "ArrowUp" ? VolumeStep : -VolumeStep;
                // Whole tenths, so repeated steps reach 0 and 1 exactly.
                HtmlMediaElements.SetVolume(element, Math.Clamp(Math.Round(HtmlMediaElements.Volume(element) + change, 2), 0, 1));
                return true;
            case "m" or "M":
                ToggleMuted(element);
                return true;
            default:
                return false;
        }
    }

    /// <summary>The elapsed time and duration that the controls show, such as <c>0:05 / 1:30</c>, as
    /// <c>M:SS</c>, or <c>H:MM:SS</c> from an hour. Only the elapsed time while the duration is infinite, and a
    /// duration of 0:00 while it is unknown.</summary>
    public static string Readout(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var elapsed = Clock(HtmlMediaElements.CurrentTime(element));
        var duration = HtmlMediaElements.Duration(element);
        return double.IsPositiveInfinity(duration) ? elapsed : $"{elapsed} / {Clock(double.IsNaN(duration) ? 0 : duration)}";
    }

    private static string Clock(double seconds)
    {
        var whole = (long)Math.Floor(Math.Max(0, seconds));
        var (hours, minutes, rest) = (whole / 3600, whole / 60 % 60, whole % 60);
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{minutes:00}:{rest:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes}:{rest:00}");
    }

    /// <summary>Changes whenever the controls of a media element of <paramref name="document"/> would paint
    /// differently: play state, muted state, volume, duration, buffered data, or the position by a quarter second,
    /// which also moves the readout by whole seconds.
    /// </summary>
    public static int Version(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var hash = new HashCode();
        Add(ref hash, document, "audio");
        Add(ref hash, document, "video");
        return hash.ToHashCode();
    }

    private static void Add(ref HashCode hash, Document document, string tag)
    {
        foreach (var element in document.ElementsByTagName(tag))
        {
            if (!Shows(element))
            {
                continue;
            }

            var buffered = HtmlMediaElements.Buffered(element);
            hash.Add(element);
            hash.Add(HtmlMediaElements.IsPaused(element));
            hash.Add(HtmlMediaElements.OutputVolume(element));
            hash.Add(HtmlMediaElements.Duration(element));
            hash.Add(Math.Floor(HtmlMediaElements.CurrentTime(element) * PositionSteps));
            hash.Add(buffered.Length);
            hash.Add(buffered.Length > 0 ? buffered.End(buffered.Length - 1) : 0);
        }
    }
}
