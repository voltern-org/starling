// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Starling.Mcp;
using Starling.Mcp.Browser;

namespace Starling.Samples.AvaloniaBrowser;

/// <summary>
/// The MCP server panel at the right of the page: the server switch, endpoint, client access, clients, activity and
/// tools. Call it on the UI thread. While it is open and the server runs, it reads the server's status every second.
/// </summary>
internal sealed class McpPanel : Border
{
    private const string Masked = "••••••••";
    private const string ToolPrefix = "browser_";
    private const string CopyConfigText = "Copy client config";
    private static readonly TimeSpan RecentlySeen = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CopiedFor = TimeSpan.FromMilliseconds(1200);
    private static readonly string[] s_schemes = ["http", "https", "data", "about:blank"];

    private readonly BrowserHost _host;
    private readonly Func<Task<bool>> _confirmAnonymous;
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _endpointCopied = new() { Interval = CopiedFor };
    private readonly DispatcherTimer _tokenCopied = new() { Interval = CopiedFor };
    private readonly DispatcherTimer _configCopied = new() { Interval = CopiedFor };
    private readonly Path _logo = Icons.Make(Icons.Mcp, Palette.Text2);
    private readonly ToggleSwitch _server = new()
    {
        OnContent = "",
        OffContent = "",
        MinWidth = 0,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock _endpoint = new()
    {
        Text = BrowserHost.McpUrl,
        FontFamily = Palette.Mono,
        FontSize = 12,
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Button _copyEndpoint = SmallButton(Icons.Copy, "Copy endpoint");
    private readonly Button _tokenTab = Segment("Token", danger: false);
    private readonly Button _anonymousTab = Segment("Anonymous", danger: true);
    private readonly Border _tokenCard = Card(Palette.Surface, Brushes.Transparent);
    private readonly Border _anonymousCard = Card(Palette.ErrFill, Palette.ErrEdge);
    private readonly TextBlock _token = new()
    {
        FontFamily = Palette.Mono,
        FontSize = 14,
        Foreground = Palette.Text,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Button _copyToken = SmallButton(Icons.Copy, "Copy token");
    private readonly TextBlock _source = Value("", Palette.Sans);
    private readonly TextBlock _refused = Value("0", Palette.Mono);
    private readonly StackPanel _rollConfirmation = new() { Spacing = 10, IsVisible = false };
    private readonly TextBlock _oldToken = Value("", Palette.Mono);
    private readonly TextBlock _affected = Value("0", Palette.Mono);
    private readonly TextBlock _clientCount = Caption("0");
    private readonly StackPanel _clients = new() { Spacing = 10 };
    private readonly StackPanel _activity = new() { Spacing = 10 };
    private readonly Button _copyConfig = new() { Classes = { "text" }, HorizontalAlignment = HorizontalAlignment.Stretch };
    private IReadOnlyList<McpActivityEntry> _shownActivity = [];
    private bool _confirmingRoll;

    public event Action? CloseRequested;

    /// <summary>The panel's own failures, such as a failed start, or null after a start or stop succeeds.</summary>
    public event Action<string?>? ErrorChanged;

    /// <summary>Builds the panel, closed until <see cref="Open"/>. <paramref name="confirmAnonymous"/> asks the user
    /// before the server serves anonymous clients, and true allows them.</summary>
    public McpPanel(BrowserHost host, Func<Task<bool>> confirmAnonymous)
    {
        _host = host;
        _confirmAnonymous = confirmAnonymous;
        _poll.Tick += (_, _) => Render();
        _endpointCopied.Tick += (_, _) =>
        {
            _endpointCopied.Stop();
            SetIcon(_copyEndpoint, Icons.Copy, Palette.Text2, "Copy endpoint");
        };
        _tokenCopied.Tick += (_, _) =>
        {
            _tokenCopied.Stop();
            SetIcon(_copyToken, Icons.Copy, Palette.Text2, "Copy token");
        };
        _configCopied.Tick += (_, _) =>
        {
            _configCopied.Stop();
            _copyConfig.Content = ConfigLabel(CopyConfigText);
        };

        IsVisible = false;
        Width = 340;
        Background = Palette.Sidebar;
        BorderBrush = Palette.Hair;
        BorderThickness = new Thickness(1, 0, 0, 0);
        AutomationProperties.SetName(this, "MCP server");

        var body = new StackPanel
        {
            Children =
            {
                Header(),
                Endpoint(),
                Section(Access()),
                Section(Schemes()),
                Section(Clients()),
                Section(Activity()),
                Section(Tools()),
                Footer(),
            },
        };
        Child = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };

        _host.McpChanged += OnMcpChanged;
    }

    public void Open()
    {
        IsVisible = true;
        Render();
        UpdatePolling();
    }

    public void Close()
    {
        IsVisible = false;
        _confirmingRoll = false;
        UpdatePolling();
    }

    /// <summary>Stops the timers and the host events for good, for a window that closes.</summary>
    public void Detach()
    {
        _host.McpChanged -= OnMcpChanged;
        _poll.Stop();
        _endpointCopied.Stop();
        _tokenCopied.Stop();
        _configCopied.Stop();
    }

    /// <summary>Starts or stops the server. The switch stays off until the change ends.</summary>
    public async Task SetServerAsync(bool on)
    {
        _server.IsEnabled = false;
        try
        {
            await (on ? _host.StartMcpAsync() : _host.StopMcpAsync());
        }
        finally
        {
            _server.IsEnabled = true;
            Render();
        }
    }

    private Grid Header()
    {
        // A click changes the switch before the server does, so the switch shows the server's state again.
        _server.Click += (_, _) => _ = SetServerAsync(!_host.IsMcpOn);
        AutomationProperties.SetName(_server, "MCP server");
        var close = SmallButton(Icons.Close, "Close");
        close.Click += (_, _) => CloseRequested?.Invoke();

        var title = new TextBlock
        {
            Text = "MCP server",
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = Palette.Text,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var header = new Grid
        {
            Margin = new Thickness(20, 14, 12, 10),
            ColumnSpacing = 10,
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
        };
        Place(header, _logo, 0);
        Place(header, title, 1);
        Place(header, _server, 2);
        Place(header, close, 3);
        return header;
    }

    private StackPanel Endpoint()
    {
        _copyEndpoint.Click += async (_, _) =>
        {
            await CopyAsync(BrowserHost.McpUrl);
            SetIcon(_copyEndpoint, Icons.Check, Palette.Accent, "Endpoint copied");
            Restart(_endpointCopied);
        };
        var row = new Grid { ColumnSpacing = 6, ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Place(row, _endpoint, 0);
        Place(row, _copyEndpoint, 1);

        return new StackPanel
        {
            Margin = new Thickness(20, 4, 20, 16),
            Spacing = 10,
            Children =
            {
                new Border
                {
                    Child = row,
                    Padding = new Thickness(10, 3, 3, 3),
                    Background = Palette.Surface,
                    CornerRadius = new CornerRadius(8),
                },
                Rows(
                    Palette.Caption,
                    ("Protocol", Value(StarlingMcpServer.ProtocolVersion, Palette.Mono)),
                    ("Transport", Value("Streamable HTTP", Palette.Sans)),
                    ("Server", Value("starling", Palette.Mono))),
            },
        };
    }

    private StackPanel Access()
    {
        _tokenTab.Click += (_, _) => RequireToken();
        _anonymousTab.Click += (_, _) => _ = AllowAnonymousAsync();
        var tabs = new Grid { ColumnSpacing = 2, ColumnDefinitions = new ColumnDefinitions("*,*") };
        Place(tabs, _tokenTab, 0);
        Place(tabs, _anonymousTab, 1);

        _copyToken.Click += async (_, _) =>
        {
            await CopyAsync(_host.McpToken.Token);
            SetIcon(_copyToken, Icons.Check, Palette.Accent, "Token copied");
            Restart(_tokenCopied);
        };
        var roll = SmallButton(Icons.Reload, "Roll token");
        roll.Click += (_, _) =>
        {
            _confirmingRoll = true;
            Render();
        };
        var token = new Grid { ColumnSpacing = 2, ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        Place(token, _token, 0);
        Place(token, _copyToken, 1);
        Place(token, roll, 2);

        var cancel = new Button { Content = "Cancel", Classes = { "text" }, Height = 30, FontSize = 12 };
        cancel.Click += (_, _) =>
        {
            _confirmingRoll = false;
            Render();
        };
        var confirm = new Button { Content = "Roll token", Classes = { "text", "primary" }, Height = 30, FontSize = 12 };
        confirm.Click += (_, _) => RollToken();
        _rollConfirmation.Children.Add(Rule());
        _rollConfirmation.Children.Add(Rows(Palette.Caption, ("Old token", _oldToken), ("Clients affected", _affected)));
        _rollConfirmation.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, confirm },
        });

        _tokenCard.Child = new StackPanel
        {
            Spacing = 8,
            Children = { token, Rows(Palette.Caption, ("Source", _source), ("Refused", _refused)), _rollConfirmation },
        };
        _anonymousCard.Child = Rows(Palette.ErrText, ("Clients", Value("Any process on this machine", Palette.Sans)));

        return new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Heading("Access"),
                new Border { Child = tabs, Padding = new Thickness(2), Background = Palette.Surface, CornerRadius = new CornerRadius(8) },
                _tokenCard,
                _anonymousCard,
            },
        };
    }

    private static StackPanel Schemes()
    {
        var chips = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        foreach (var scheme in s_schemes)
        {
            chips.Children.Add(Chip(scheme, Palette.AccentBg, Palette.AccentChipText));
        }
        var label = Caption("Loads");
        label.VerticalAlignment = VerticalAlignment.Top;
        label.Margin = new Thickness(0, 2, 0, 0);
        var loads = new Grid { ColumnDefinitions = new ColumnDefinitions("62,*") };
        Place(loads, label, 0);
        Place(loads, chips, 1);
        return new StackPanel { Spacing = 10, Children = { Heading("Navigation"), loads } };
    }

    private StackPanel Clients()
    {
        var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Place(heading, Heading("Clients"), 0);
        Place(heading, _clientCount, 1);
        return new StackPanel { Spacing = 10, Children = { heading, _clients } };
    }

    private StackPanel Activity() => new() { Spacing = 10, Children = { Heading("Activity"), _activity } };

    private static StackPanel Tools()
    {
        var heading = new Grid { Margin = new Thickness(0, 0, 0, 4), ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Place(heading, Heading("Tools"), 0);
        Place(heading, Caption(BrowserTools.Groups.Sum(group => group.Tools.Count).ToString(CultureInfo.InvariantCulture)), 1);

        var tools = new StackPanel { Spacing = 4, Children = { heading } };
        foreach (var group in BrowserTools.Groups)
        {
            tools.Children.Add(ToolGroup(group));
        }
        return tools;
    }

    private static Expander ToolGroup(BrowserToolGroup group)
    {
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Place(header, new TextBlock { Text = group.Name, FontSize = 13, Foreground = Palette.Text }, 0);
        Place(header, new TextBlock
        {
            Text = group.Tools.Count.ToString(CultureInfo.InvariantCulture),
            FontFamily = Palette.Mono,
            FontSize = 12,
            Foreground = Palette.Caption,
        }, 1);

        var chips = new WrapPanel { ItemSpacing = 4, LineSpacing = 4 };
        foreach (var tool in group.Tools)
        {
            chips.Children.Add(Chip(ShortName(tool), Palette.Surface, Palette.TextSoft));
        }
        return new Expander
        {
            Classes = { "tools" },
            Header = header,
            Content = chips,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
    }

    private StackPanel Footer()
    {
        _copyConfig.Content = ConfigLabel(CopyConfigText);
        _copyConfig.Height = 34;
        _copyConfig.Click += async (_, _) =>
        {
            await CopyAsync(ClientConfig());
            _copyConfig.Content = ConfigLabel("Copied");
            Restart(_configCopied);
        };
        return new StackPanel
        {
            Children =
            {
                Rule(),
                new Border { Padding = new Thickness(20, 12, 20, 20), Child = _copyConfig },
            },
        };
    }

    private void OnMcpChanged(McpStatus status)
    {
        ErrorChanged?.Invoke(status is McpStatus.Failed failed ? $"MCP server: {failed.Message}" : null);
        Render();
        UpdatePolling();
    }

    private void UpdatePolling()
    {
        if (IsVisible && _host.IsMcpOn)
        {
            _poll.Start();
        }
        else
        {
            _poll.Stop();
        }
    }

    private void RequireToken()
    {
        if (!_host.McpAllowsAnonymous)
        {
            return;
        }
        _host.RequireMcpToken();
        Render();
    }

    private async Task AllowAnonymousAsync()
    {
        if (_host.McpAllowsAnonymous || !await _confirmAnonymous())
        {
            return;
        }
        _host.AllowAnonymousMcp();
        _confirmingRoll = false;
        Render();
    }

    private void RollToken()
    {
        _host.RollMcpToken();
        _confirmingRoll = false;
        Render();
    }

    private async Task CopyAsync(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    // The .mcp.json entry for this server.
    private string ClientConfig()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var options = new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        using (var json = new Utf8JsonWriter(buffer, options))
        {
            json.WriteStartObject();
            json.WriteStartObject("mcpServers");
            json.WriteStartObject("starling");
            json.WriteString("url", BrowserHost.McpUrl);
            if (!_host.McpAllowsAnonymous)
            {
                json.WriteStartObject("headers");
                json.WriteString("Authorization", "Bearer " + _host.McpToken.Token);
                json.WriteEndObject();
            }
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private void Render()
    {
        if (!IsVisible)
        {
            return;
        }

        var on = _host.IsMcpOn;
        var anonymous = _host.McpAllowsAnonymous;
        var status = _host.GetMcpStatus();
        IReadOnlyList<McpClientSummary> clients = on && status is not null ? status.Clients : [];

        _logo.Stroke = on ? Palette.Accent : Palette.Text2;
        _server.IsChecked = on;
        _endpoint.Foreground = on ? Palette.TextSoft : Palette.Caption;

        _tokenTab.Classes.Set("selected", !anonymous);
        _anonymousTab.Classes.Set("selected", anonymous);
        _tokenCard.IsVisible = !anonymous;
        _anonymousCard.IsVisible = anonymous;

        var (head, tail) = Ends(_host.McpToken.Token);
        _token.Inlines = [new Run(head), new Run(Masked) { Foreground = Palette.Mask }, new Run(tail)];
        AutomationProperties.SetName(_token, head.Length > 0 ? $"Token, starts {head}, ends {tail}" : "Token");
        _source.Text = _host.McpTokenSource switch
        {
            McpTokenSource.EnvironmentVariable => "STARLING_MCP_TOKEN",
            McpTokenSource.Rolled rolled => "Rolled " + Clock(rolled.Time),
            _ => "Generated for this tab",
        };
        _source.FontFamily = _host.McpTokenSource is McpTokenSource.EnvironmentVariable ? Palette.Mono : Palette.Sans;
        _refused.Text = (status?.Refused ?? 0).ToString(CultureInfo.InvariantCulture);

        _rollConfirmation.IsVisible = _confirmingRoll && !anonymous;
        _oldToken.Inlines = [new Run($"{head}…{tail} "), new Run("→ 401") { Foreground = Palette.ErrSoft }];

        var count = clients.Count.ToString(CultureInfo.InvariantCulture);
        _affected.Text = count;
        _clientCount.Text = count;
        _clients.Children.Clear();
        var now = DateTimeOffset.UtcNow;
        foreach (var client in clients)
        {
            _clients.Children.Add(ClientRow(client, now));
        }
        _clients.IsVisible = clients.Count > 0;

        // Rows are rebuilt only when an entry arrives. The log keeps each entry as one object.
        IReadOnlyList<McpActivityEntry> activity = status?.Activity ?? [];
        if (!activity.SequenceEqual(_shownActivity))
        {
            _shownActivity = activity;
            _activity.Children.Clear();
            foreach (var entry in activity)
            {
                _activity.Children.Add(ActivityRow(entry));
            }
        }
        _activity.IsVisible = activity.Count > 0;
    }

    private static Grid ClientRow(McpClientSummary client, DateTimeOffset now)
    {
        var age = now - client.LastSeen;
        if (age < TimeSpan.Zero)
        {
            age = TimeSpan.Zero;
        }

        var name = new TextBlock { FontSize = 13, Foreground = Palette.Text, TextTrimming = TextTrimming.CharacterEllipsis };
        name.Inlines = [new Run(client.Name ?? "Unknown")];
        if (client.Version is { } version)
        {
            name.Inlines.Add(new Run(" " + version) { FontFamily = Palette.Mono, FontSize = 11, Foreground = Palette.Caption });
        }

        var dot = new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = age < RecentlySeen ? Palette.Accent : Palette.Faint,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 6, 0, 0),
        };
        var row = new Grid { ColumnSpacing = 10, ColumnDefinitions = new ColumnDefinitions("8,*") };
        Place(row, dot, 0);
        Place(row, new StackPanel { Children = { name, Caption($"{Calls(client.Calls)} · last {Ago(age)}") } }, 1);
        return row;
    }

    private static Grid ActivityRow(McpActivityEntry entry)
    {
        var line = entry switch
        {
            McpActivityEntry.ToolCall call => new ActivityLine(
                call.Tool,
                Palette.Text,
                call.Summary,
                call.Failed ? "error" : Duration(call.Duration),
                call.Failed ? Palette.Err : Palette.Caption),
            McpActivityEntry.Refusal refusal => new ActivityLine("Refused", Palette.Err, RefusalDetail(refusal), "401", Palette.Err),
            _ => throw new UnreachableException(),
        };

        var text = new StackPanel
        {
            Children =
            {
                new TextBlock
                {
                    Text = line.Tool,
                    FontFamily = Palette.Mono,
                    FontSize = 12,
                    Foreground = line.ToolColor,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            },
        };
        if (line.Detail is { } detail)
        {
            var label = Caption(detail);
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            text.Children.Add(label);
        }

        var row = new Grid { ColumnSpacing = 8, ColumnDefinitions = new ColumnDefinitions("54,*,Auto") };
        Place(row, Small(Clock(entry.Time), Palette.Caption), 0);
        Place(row, text, 1);
        Place(row, Small(line.Result, line.ResultColor), 2);
        return row;
    }

    private static string? RefusalDetail(McpActivityEntry.Refusal refusal)
    {
        var reason = refusal.Reason switch
        {
            McpRefusalReason.NoToken => "No token",
            McpRefusalReason.WrongToken => "Wrong token",
            _ => null,
        };
        var detail = (reason, refusal.UserAgent) switch
        {
            ({ } why, { } agent) => $"{why} · {agent}",
            ({ } why, null) => why,
            (null, { } agent) => agent,
            _ => "",
        };
        if (refusal.Count > 1)
        {
            detail = detail.Length > 0 ? $"{detail} ×{refusal.Count}" : $"×{refusal.Count}";
        }
        return detail.Length > 0 ? detail : null;
    }

    private static string Duration(TimeSpan duration) => duration < TimeSpan.FromSeconds(1)
        ? $"{duration.TotalMilliseconds:0} ms"
        : $"{duration.TotalSeconds:0.0} s";

    private static string Calls(int calls) => calls == 1 ? "1 call" : $"{calls} calls";

    private static string Ago(TimeSpan age) => age < TimeSpan.FromMinutes(1) ? $"{(int)age.TotalSeconds} s ago"
        : age < TimeSpan.FromHours(1) ? $"{(int)age.TotalMinutes} min ago"
        : age < TimeSpan.FromDays(1) ? $"{(int)age.TotalHours} h ago"
        : $"{(int)age.TotalDays} d ago";

    private static string Clock(DateTimeOffset time) => time.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private static string ShortName(string tool)
        => tool.StartsWith(ToolPrefix, StringComparison.Ordinal) ? tool[ToolPrefix.Length..] : tool;

    // A token shows its first and last four characters only when at least four more stay hidden.
    private static (string Head, string Tail) Ends(string token)
        => token.Length >= 12 ? (token[..4], token[^4..]) : ("", "");

    private static void Restart(DispatcherTimer timer)
    {
        timer.Stop();
        timer.Start();
    }

    private static void Place(Grid grid, Control child, int column)
    {
        Grid.SetColumn(child, column);
        grid.Children.Add(child);
    }

    private static StackPanel Section(Control content) => new()
    {
        Children = { Rule(), new Border { Padding = new Thickness(20, 16), Child = content } },
    };

    private static Rectangle Rule() => new() { Height = 1, Fill = Palette.Divider };

    private static TextBlock Heading(string text)
    {
        var heading = new TextBlock
        {
            Text = text.ToUpperInvariant(),
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            LetterSpacing = 0.66,
            Foreground = Palette.Caption,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(heading, text);
        AutomationProperties.SetHeadingLevel(heading, 3);
        return heading;
    }

    private static Grid Rows(IBrush labelColor, params (string Label, Control Value)[] rows)
    {
        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 4, ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        for (var i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var label = new TextBlock { Text = rows[i].Label, FontSize = 12, Foreground = labelColor };
            Grid.SetRow(label, i);
            grid.Children.Add(label);
            Grid.SetRow(rows[i].Value, i);
            Grid.SetColumn(rows[i].Value, 1);
            grid.Children.Add(rows[i].Value);
        }
        return grid;
    }

    private static TextBlock Caption(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Foreground = Palette.Caption,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static TextBlock Value(string text, FontFamily font) => new()
    {
        Text = text,
        FontFamily = font,
        FontSize = 12,
        Foreground = Palette.Text,
    };

    // Mono 11 text that sits on the baseline of a 12 px line beside it.
    private static TextBlock Small(string text, IBrush color) => new()
    {
        Text = text,
        FontFamily = Palette.Mono,
        FontSize = 11,
        Foreground = color,
        Margin = new Thickness(0, 1, 0, 0),
    };

    private static Border Chip(string text, IBrush fill, IBrush color) => new()
    {
        Child = new TextBlock { Text = text, FontFamily = Palette.Mono, FontSize = 11, Foreground = color },
        Padding = new Thickness(7, 2),
        Background = fill,
        CornerRadius = new CornerRadius(5),
    };

    private static Border Card(IBrush fill, IBrush edge) => new()
    {
        Padding = new Thickness(12),
        Background = fill,
        BorderBrush = edge,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10),
    };

    private static StackPanel ConfigLabel(string text) => new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 8,
        Children = { Icons.Make(Icons.Copy, Palette.Text2), new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center } },
    };

    private static Button SmallButton(Icon icon, string name)
    {
        var button = new Button { Classes = { "chrome", "small" }, VerticalAlignment = VerticalAlignment.Center };
        SetIcon(button, icon, Palette.Text2, name);
        return button;
    }

    private static void SetIcon(Button button, Icon icon, IBrush stroke, string name)
    {
        button.Content = Icons.Make(icon, stroke);
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
    }

    private static Button Segment(string text, bool danger)
    {
        var button = new Button { Content = text, Classes = { "segment" } };
        button.Classes.Set("danger", danger);
        return button;
    }

    private readonly record struct ActivityLine(string Tool, IBrush ToolColor, string? Detail, string Result, IBrush ResultColor);
}
