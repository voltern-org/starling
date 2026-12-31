// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Hosting;

/// <summary>HTML "The Window object": the members of one Window that belong to its browsing context and
/// user agent rather than to its document.</summary>
public sealed class WindowHost
{
    private readonly WindowState _state;

    public WindowHost(WindowState state, WindowNavigator navigator, TrustedTypePolicyFactory trustedTypes, bool originAgentCluster)
    {
        _state = state;
        OriginAgentCluster = originAgentCluster;
        Navigator = navigator;
        TrustedTypes = trustedTypes;
    }

    public WindowNavigator Navigator { get; }

    /// <summary>Legacy alias of <see cref="Navigator"/>.</summary>
    public WindowNavigator ClientInformation => Navigator;

    /// <summary>HTML BarProp: Starling opens no popups, so every bar is visible.</summary>
    public BarProp Locationbar { get; } = new();
    public BarProp Menubar { get; } = new();
    public BarProp Personalbar { get; } = new();
    public BarProp Scrollbars { get; } = new();
    public BarProp Statusbar { get; } = new();
    public BarProp Toolbar { get; } = new();

    public External External { get; } = new();

    public TrustedTypePolicyFactory TrustedTypes { get; }

    /// <summary>HTML window.status: the status bar text, which nothing displays.</summary>
    public string Status { get; set; } = "";

    /// <summary>HTML window.closed: "is closing" of the window's top-level traversable.</summary>
    public bool Closed { get; private set; }

    /// <summary>HTML window.close(): only a top-level traversable whose session history
    /// has one entry is script-closable.</summary>
    public void Close()
    {
        if (!_state.IsNested && _state.History.Count == 1)
        {
            Closed = true;
        }
    }

    /// <summary>The window's stop algorithm, including its navigation API and active parser.</summary>
    public Action? StopNavigable { get; init; }

    /// <summary>HTML window.stop(): stop loading the window's navigable.</summary>
    public void Stop() => (StopNavigable ?? _state.StopLoading)?.Invoke();

    /// <summary>HTML: the blur() method steps are to do nothing.</summary>
    public void Blur()
    {
    }

    /// <summary>HTML window.name of a top-level window: the navigable target name that the active session history
    /// entry keeps. A frame's window keeps its name on the frame instead.</summary>
    public string Name
    {
        get => _state.History.TargetName;
        set => _state.History.TargetName = value;
    }

    /// <summary>HTML window.originAgentCluster: whether the window's agent cluster is keyed by origin, which its browsing
    /// context group decided when the window was created.</summary>
    public bool OriginAgentCluster { get; }

    /// <summary>HTML window.crossOriginIsolated: false, since Starling isolates browsing context groups only
    /// logically. Concrete isolation needs a separate process per group.</summary>
    public bool CrossOriginIsolated => false;

    /// <summary>HTML obsolete features: captureEvents() must do nothing.</summary>
    public void CaptureEvents()
    {
    }

    /// <summary>HTML obsolete features: releaseEvents() must do nothing.</summary>
    public void ReleaseEvents()
    {
    }

    // HTML "cannot show simple dialogs" optionally returns true at step 3. Starling
    // has no host dialog surface, so alert(), confirm() and prompt() take that path.

    /// <summary>Returns false, the answer when simple dialogs cannot be shown.</summary>
    public bool Confirm(string message) => false;

    /// <summary>Returns null, the answer when simple dialogs cannot be shown.</summary>
    public string? Prompt(string message, string defaultValue) => null;

    /// <summary>HTML "printing steps" step 1: the user agent may return. Starling has
    /// no print surface.</summary>
    public void Print()
    {
    }
}

/// <summary>HTML BarProp.</summary>
public sealed class BarProp
{
    /// <summary>The negation of "is popup", which is false in Starling.</summary>
    public bool Visible => true;
}

/// <summary>HTML obsolete features, External: both methods must do nothing.</summary>
public sealed class External
{
    public void AddSearchProvider()
    {
    }

    public void IsSearchProviderInstalled()
    {
    }
}
