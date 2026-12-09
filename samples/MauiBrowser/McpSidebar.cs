// SPDX-License-Identifier: Apache-2.0
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Layouts;
using Starling.Mcp;
using Starling.Mcp.Browser;

namespace Starling.Samples.MauiBrowser;

/// <summary>
/// The MCP server panel at the right of the page: the endpoint, client access, clients, activity and tools.
/// Call it on the UI thread. While it is open and the server runs, it reads the server's status every second.
/// </summary>
internal sealed class McpSidebar : Grid
{
    private const string Masked = "••••••••";
    private const string ToolPrefix = "browser_";
    private const string CopyConfigText = "Copy client config";
    private static readonly TimeSpan RecentlySeen = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CopiedFor = TimeSpan.FromMilliseconds(1200);
    private static readonly string[] s_schemes = ["http", "https", "data", "about:blank"];

    private readonly BrowserHost _host;
    private readonly Func<Task<bool>> _confirmAnonymous;
    private readonly IDispatcherTimer _poll;
    private readonly IDispatcherTimer _tokenCopied;
    private readonly IDispatcherTimer _configCopied;
    private readonly Microsoft.Maui.Controls.Shapes.Path _logo = Icons.Make(Icons.Mcp, Theme.Text2);
    private readonly ToggleSwitch _server = new("Server") { VerticalOptions = LayoutOptions.Center };
    private readonly Label _endpoint = new()
    {
        Text = BrowserHost.McpUrl,
        FontFamily = Theme.Mono,
        FontSize = 12,
        LineBreakMode = LineBreakMode.TailTruncation,
        VerticalOptions = LayoutOptions.Center,
    };
    private readonly TextButton _tokenTab = Segment("Token");
    private readonly TextButton _anonymousTab = Segment("Anonymous");
    private readonly Border _tokenCard = Card(Theme.Surface, Colors.Transparent);
    private readonly Border _anonymousCard = Card(Theme.ErrFill, Theme.ErrEdge);
    private readonly Label _token = new()
    {
        FontFamily = Theme.Mono,
        FontSize = 14,
        TextColor = Theme.Text,
        LineBreakMode = LineBreakMode.NoWrap,
        VerticalOptions = LayoutOptions.Center,
    };
    private readonly IconButton _copyToken = SmallButton(Icons.Copy, "Copy token");
    private readonly Label _source = Value("", Theme.Sans);
    private readonly Label _refused = Value("0", Theme.Mono);
    private readonly VerticalStackLayout _rollConfirmation = new() { Spacing = 10, IsVisible = false };
    private readonly Label _oldToken = Value("", Theme.Mono);
    private readonly Label _affected = Value("0", Theme.Mono);
    private readonly Label _clientCount = Caption("0");
    private readonly VerticalStackLayout _clients = new() { Spacing = 10, IsVisible = false };
    private readonly VerticalStackLayout _activity = new() { Spacing = 10, IsVisible = false };
    private readonly TextButton _copyConfig = new(CopyConfigText, Icons.Copy, 13) { HeightRequest = 34 };
    private IReadOnlyList<McpActivityEntry> _shownActivity = [];
    private bool _confirmingRoll;

    public event EventHandler? CloseRequested;

    /// <summary>Builds the panel, closed until <see cref="Open"/>. <paramref name="confirmAnonymous"/> asks the user
    /// before the server serves anonymous clients, and true allows them.</summary>
    public McpSidebar(BrowserHost host, Func<Task<bool>> confirmAnonymous)
    {
        _host = host;
        _confirmAnonymous = confirmAnonymous;

        _poll = Dispatcher.CreateTimer();
        _poll.Interval = TimeSpan.FromSeconds(1);
        _poll.Tick += (_, _) => Render();
        _tokenCopied = OneShot(() =>
        {
            _copyToken.SetIcon(Icons.Copy, "Copy token");
            _copyToken.IsOn = false;
        });
        _configCopied = OneShot(() => _copyConfig.Text = CopyConfigText);

        IsVisible = false;
        WidthRequest = 340;
        BackgroundColor = Theme.Sidebar;
        ColumnDefinitions = [new ColumnDefinition(1), new ColumnDefinition(GridLength.Star)];
        this.Add(new BoxView { Color = Theme.Hair }, 0);

        var body = new VerticalStackLayout();
        body.Add(Header());
        body.Add(Endpoint());
        body.Add(Section(Access()));
        body.Add(Section(Schemes()));
        body.Add(Section(Clients()));
        body.Add(Section(Activity()));
        body.Add(Section(Tools()));
        body.Add(Footer());
        this.Add(new ScrollView { Content = body }, 1);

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

    /// <summary>Stops the timers and the host events for good, for a page that goes away.</summary>
    public void Detach()
    {
        _host.McpChanged -= OnMcpChanged;
        _poll.Stop();
        _tokenCopied.Stop();
        _configCopied.Stop();
    }

    private Grid Header()
    {
        _server.Toggled += (_, _) => _ = SetServerAsync(!_host.IsMcpOn);
        var close = SmallButton(Icons.Close, "Close");
        close.Clicked += (_, _) => CloseRequested?.Invoke(this, EventArgs.Empty);

        var title = new Label
        {
            Text = "MCP server",
            FontFamily = Theme.Sans,
            FontSize = 14,
            FontAttributes = FontAttributes.Bold,
            TextColor = Theme.Text,
            VerticalOptions = LayoutOptions.Center,
        };
        SemanticProperties.SetHeadingLevel(title, SemanticHeadingLevel.Level2);

        var header = new Grid
        {
            Padding = new Thickness(20, 14, 12, 10),
            ColumnSpacing = 10,
            ColumnDefinitions =
            [
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto),
            ],
        };
        header.Add(_logo, 0);
        header.Add(title, 1);
        header.Add(_server, 2);
        header.Add(close, 3);
        return header;
    }

    private VerticalStackLayout Endpoint()
    {
        var copy = SmallButton(Icons.Copy, "Copy endpoint");
        copy.Clicked += (_, _) => _ = Clipboard.Default.SetTextAsync(BrowserHost.McpUrl);
        var row = new Grid
        {
            Padding = new Thickness(10, 3, 3, 3),
            ColumnSpacing = 6,
            ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
        };
        row.Add(_endpoint, 0);
        row.Add(copy, 1);

        var endpoint = new VerticalStackLayout { Padding = new Thickness(20, 4, 20, 16), Spacing = 10 };
        endpoint.Add(new Border
        {
            Content = row,
            BackgroundColor = Theme.Surface,
            StrokeThickness = 0,
            StrokeShape = new RoundRectangle { CornerRadius = 8 },
        });
        endpoint.Add(Rows(
            Theme.Caption,
            ("Protocol", Value(StarlingMcpServer.ProtocolVersion, Theme.Mono)),
            ("Transport", Value("Streamable HTTP", Theme.Sans)),
            ("Server", Value("starling", Theme.Mono))));
        return endpoint;
    }

    private VerticalStackLayout Access()
    {
        _tokenTab.Clicked += (_, _) => RequireToken();
        _anonymousTab.Clicked += (_, _) => _ = AllowAnonymousAsync();
        var tabs = new Grid
        {
            ColumnSpacing = 2,
            ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)],
        };
        tabs.Add(_tokenTab, 0);
        tabs.Add(_anonymousTab, 1);

        _copyToken.Clicked += (_, _) => _ = CopyTokenAsync();
        var roll = SmallButton(Icons.Reload, "Roll token");
        roll.Clicked += (_, _) =>
        {
            _confirmingRoll = true;
            Render();
        };
        var token = new Grid
        {
            ColumnSpacing = 2,
            ColumnDefinitions =
            [
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto),
            ],
        };
        token.Add(_token, 0);
        token.Add(_copyToken, 1);
        token.Add(roll, 2);

        var cancel = new TextButton("Cancel", null, 12) { HeightRequest = 30, Padding = new Thickness(12, 0) };
        cancel.SetColors(Colors.Transparent, Theme.Outline, Theme.Text);
        cancel.Clicked += (_, _) =>
        {
            _confirmingRoll = false;
            Render();
        };
        var confirm = new TextButton("Roll token", null, 12)
        {
            HeightRequest = 30,
            Padding = new Thickness(12, 0),
            FontAttributes = FontAttributes.Bold,
        };
        confirm.SetColors(Theme.Accent, Colors.Transparent, Theme.OnAccent);
        confirm.Clicked += (_, _) => RollToken();
        var actions = new HorizontalStackLayout { Spacing = 8, HorizontalOptions = LayoutOptions.End };
        actions.Add(cancel);
        actions.Add(confirm);
        _rollConfirmation.Add(Divider());
        _rollConfirmation.Add(Rows(Theme.Caption, ("Old token", _oldToken), ("Clients affected", _affected)));
        _rollConfirmation.Add(actions);

        var tokenCard = new VerticalStackLayout { Spacing = 8 };
        tokenCard.Add(token);
        tokenCard.Add(Rows(Theme.Caption, ("Source", _source), ("Refused", _refused)));
        tokenCard.Add(_rollConfirmation);
        _tokenCard.Content = tokenCard;

        _anonymousCard.Content = Rows(Theme.ErrText, ("Clients", Value("Any process on this Mac", Theme.Sans)));

        var access = new VerticalStackLayout { Spacing = 10 };
        access.Add(Heading("Access"));
        access.Add(new Border
        {
            Content = tabs,
            Padding = 2,
            BackgroundColor = Theme.Surface,
            StrokeThickness = 0,
            StrokeShape = new RoundRectangle { CornerRadius = 8 },
        });
        access.Add(_tokenCard);
        access.Add(_anonymousCard);
        return access;
    }

    private static VerticalStackLayout Schemes()
    {
        var chips = new FlexLayout { Wrap = FlexWrap.Wrap, Margin = new Thickness(0, 0, 0, -6) };
        foreach (var scheme in s_schemes)
        {
            var chip = Chip(scheme, Theme.AccentBg, Theme.AccentChipText);
            chip.Margin = new Thickness(0, 0, 6, 6);
            chips.Add(chip);
        }
        var label = Caption("Loads");
        label.VerticalOptions = LayoutOptions.Start;
        label.Margin = new Thickness(0, 2, 0, 0);
        var loads = new Grid { ColumnDefinitions = [new ColumnDefinition(62), new ColumnDefinition(GridLength.Star)] };
        loads.Add(label, 0);
        loads.Add(chips, 1);

        var navigation = new VerticalStackLayout { Spacing = 8 };
        var heading = Heading("Navigation");
        heading.Margin = new Thickness(0, 0, 0, 2);
        navigation.Add(heading);
        navigation.Add(loads);
        return navigation;
    }

    private VerticalStackLayout Clients()
    {
        var heading = new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
        };
        heading.Add(Heading("Clients"), 0);
        heading.Add(_clientCount, 1);

        var clients = new VerticalStackLayout { Spacing = 10 };
        clients.Add(heading);
        clients.Add(_clients);
        return clients;
    }

    private VerticalStackLayout Activity()
    {
        var activity = new VerticalStackLayout { Spacing = 10 };
        activity.Add(Heading("Activity"));
        activity.Add(_activity);
        return activity;
    }

    private static VerticalStackLayout Tools()
    {
        var heading = new Grid
        {
            Margin = new Thickness(0, 0, 0, 4),
            ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
        };
        heading.Add(Heading("Tools"), 0);
        heading.Add(Caption(BrowserTools.Groups.Sum(group => group.Tools.Count).ToString(CultureInfo.InvariantCulture)), 1);

        var tools = new VerticalStackLayout { Spacing = 4 };
        tools.Add(heading);
        foreach (var group in BrowserTools.Groups)
        {
            tools.Add(ToolGroup(group));
        }
        return tools;
    }

    private static VerticalStackLayout ToolGroup(BrowserToolGroup group)
    {
        var chevron = Icons.Make(Icons.Chevron, Theme.Caption);
        var header = new Grid
        {
            Padding = new Thickness(0, 6),
            ColumnSpacing = 6,
            BackgroundColor = Colors.Transparent,
            ColumnDefinitions =
            [
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
            ],
        };
        header.Add(chevron, 0);
        header.Add(new Label
        {
            Text = group.Name,
            FontFamily = Theme.Sans,
            FontSize = 13,
            TextColor = Theme.Text,
            VerticalOptions = LayoutOptions.Center,
        }, 1);
        header.Add(new Label
        {
            Text = group.Tools.Count.ToString(CultureInfo.InvariantCulture),
            FontFamily = Theme.Mono,
            FontSize = 12,
            TextColor = Theme.Caption,
            VerticalOptions = LayoutOptions.Center,
        }, 2);

        var chips = new FlexLayout { Wrap = FlexWrap.Wrap, Padding = new Thickness(0, 2, 0, 4), IsVisible = false };
        foreach (var tool in group.Tools)
        {
            var chip = Chip(ShortName(tool), Theme.Surface, Theme.TextSoft);
            chip.Margin = new Thickness(0, 0, 4, 4);
            chips.Add(chip);
        }

        var count = group.Tools.Count.ToString(CultureInfo.InvariantCulture);
        SemanticProperties.SetDescription(header, $"{group.Name}, {count} tools, collapsed");
        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, _) =>
        {
            chips.IsVisible = !chips.IsVisible;
            chevron.Rotation = chips.IsVisible ? 90 : 0;
            var state = chips.IsVisible ? "expanded" : "collapsed";
            SemanticProperties.SetDescription(header, $"{group.Name}, {count} tools, {state}");
        };
        header.GestureRecognizers.Add(tap);

        var view = new VerticalStackLayout();
        view.Add(header);
        view.Add(chips);
        return view;
    }

    private VerticalStackLayout Footer()
    {
        _copyConfig.SetColors(Theme.Surface, Theme.Outline, Theme.Text);
        _copyConfig.Clicked += (_, _) => _ = CopyConfigAsync();

        var footer = new VerticalStackLayout();
        footer.Add(Divider());
        footer.Add(new ContentView { Padding = new Thickness(20, 12, 20, 20), Content = _copyConfig });
        return footer;
    }

    private void OnMcpChanged(object? sender, McpStatus status)
    {
        Render();
        UpdatePolling();
    }

    private void UpdatePolling()
    {
        if (IsVisible && _host.IsMcpOn)
        {
            if (!_poll.IsRunning)
            {
                _poll.Start();
            }
            return;
        }

        _poll.Stop();
    }

    private async Task SetServerAsync(bool on)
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

    private async Task CopyTokenAsync()
    {
        await Clipboard.Default.SetTextAsync(_host.McpToken.Token);
        _copyToken.SetIcon(Icons.Check, "Token copied");
        _copyToken.IsOn = true;
        _tokenCopied.Stop();
        _tokenCopied.Start();
    }

    private async Task CopyConfigAsync()
    {
        await Clipboard.Default.SetTextAsync(ClientConfig());
        _copyConfig.Text = "Copied";
        _configCopied.Stop();
        _configCopied.Start();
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

        _logo.Stroke = on ? Theme.Accent : Theme.Text2;
        _server.IsOn = on;
        _endpoint.TextColor = on ? Theme.TextSoft : Theme.Caption;

        _tokenTab.SetColors(anonymous ? Colors.Transparent : Theme.Selected, Colors.Transparent, anonymous ? Theme.Text2 : Theme.Text);
        _anonymousTab.SetColors(anonymous ? Theme.ErrSelected : Colors.Transparent, Colors.Transparent, anonymous ? Theme.ErrText : Theme.Text2);
        _tokenCard.IsVisible = !anonymous;
        _anonymousCard.IsVisible = anonymous;

        var (head, tail) = Ends(_host.McpToken.Token);
        var token = new FormattedString();
        token.Spans.Add(new Span { Text = head });
        token.Spans.Add(new Span { Text = Masked, TextColor = Theme.Mask });
        token.Spans.Add(new Span { Text = tail });
        _token.FormattedText = token;
        _source.Text = _host.McpTokenSource switch
        {
            McpTokenSource.EnvironmentVariable => "STARLING_MCP_TOKEN",
            McpTokenSource.Rolled rolled => "Rolled " + Clock(rolled.Time),
            _ => "Generated at launch",
        };
        _source.FontFamily = _host.McpTokenSource is McpTokenSource.EnvironmentVariable ? Theme.Mono : Theme.Sans;
        _refused.Text = (status?.Refused ?? 0).ToString(CultureInfo.InvariantCulture);

        _rollConfirmation.IsVisible = _confirmingRoll && !anonymous;
        var oldToken = new FormattedString();
        oldToken.Spans.Add(new Span { Text = $"{head}…{tail} " });
        oldToken.Spans.Add(new Span { Text = "→ 401", TextColor = Theme.ErrSoft });
        _oldToken.FormattedText = oldToken;

        var count = clients.Count.ToString(CultureInfo.InvariantCulture);
        _affected.Text = count;
        _clientCount.Text = count;
        _clients.Clear();
        var now = DateTimeOffset.UtcNow;
        foreach (var client in clients)
        {
            _clients.Add(ClientRow(client, now));
        }
        _clients.IsVisible = clients.Count > 0;

        // Rows are rebuilt only when an entry arrives. The log keeps each entry as one object.
        IReadOnlyList<McpActivityEntry> activity = status?.Activity ?? [];
        if (!activity.SequenceEqual(_shownActivity))
        {
            _shownActivity = activity;
            _activity.Clear();
            foreach (var entry in activity)
            {
                _activity.Add(ActivityRow(entry));
            }
            _activity.IsVisible = activity.Count > 0;
        }
    }

    private static Grid ClientRow(McpClientSummary client, DateTimeOffset now)
    {
        var age = now - client.LastSeen;
        if (age < TimeSpan.Zero)
        {
            age = TimeSpan.Zero;
        }

        var name = new FormattedString();
        name.Spans.Add(new Span { Text = client.Name ?? "Unknown" });
        if (client.Version is { } version)
        {
            name.Spans.Add(new Span { Text = " " + version, FontFamily = Theme.Mono, FontSize = 11, TextColor = Theme.Caption });
        }

        var text = new VerticalStackLayout();
        text.Add(new Label
        {
            FormattedText = name,
            FontFamily = Theme.Sans,
            FontSize = 13,
            TextColor = Theme.Text,
            LineBreakMode = LineBreakMode.TailTruncation,
        });
        text.Add(Caption($"{Calls(client.Calls)} · last {Ago(age)}"));

        var dot = new BoxView
        {
            WidthRequest = 8,
            HeightRequest = 8,
            CornerRadius = 4,
            Color = age < RecentlySeen ? Theme.Accent : Theme.Faint,
            VerticalOptions = LayoutOptions.Start,
            Margin = new Thickness(0, 6, 0, 0),
        };
        var row = new Grid
        {
            ColumnSpacing = 10,
            ColumnDefinitions = [new ColumnDefinition(8), new ColumnDefinition(GridLength.Star)],
        };
        row.Add(dot, 0);
        row.Add(text, 1);
        return row;
    }

    private static Grid ActivityRow(McpActivityEntry entry)
    {
        var line = entry switch
        {
            McpActivityEntry.ToolCall call => new ActivityLine(
                call.Tool,
                Theme.Text,
                call.Summary,
                call.Failed ? "error" : Duration(call.Duration),
                call.Failed ? Theme.Err : Theme.Caption),
            McpActivityEntry.Refusal refusal => new ActivityLine("Refused", Theme.Err, RefusalDetail(refusal), "401", Theme.Err),
            _ => throw new UnreachableException(),
        };

        var text = new VerticalStackLayout();
        text.Add(new Label
        {
            Text = line.Tool,
            FontFamily = Theme.Mono,
            FontSize = 12,
            TextColor = line.ToolColor,
            LineBreakMode = LineBreakMode.TailTruncation,
        });
        if (line.Detail is { } detail)
        {
            var label = Caption(detail);
            label.LineBreakMode = LineBreakMode.TailTruncation;
            text.Add(label);
        }

        var row = new Grid
        {
            ColumnSpacing = 8,
            ColumnDefinitions =
            [
                new ColumnDefinition(54),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
            ],
        };
        row.Add(Small(Clock(entry.Time), Theme.Caption), 0);
        row.Add(text, 1);
        row.Add(Small(line.Result, line.ResultColor), 2);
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

    private IDispatcherTimer OneShot(Action done)
    {
        var timer = Dispatcher.CreateTimer();
        timer.Interval = CopiedFor;
        timer.IsRepeating = false;
        timer.Tick += (_, _) => done();
        return timer;
    }

    private static VerticalStackLayout Section(View content)
    {
        var section = new VerticalStackLayout();
        section.Add(Divider());
        section.Add(new ContentView { Padding = new Thickness(20, 16), Content = content });
        return section;
    }

    private static BoxView Divider() => new() { HeightRequest = 1, Color = Theme.Divider };

    private static Label Heading(string text)
    {
        var heading = new Label
        {
            Text = text,
            TextTransform = TextTransform.Uppercase,
            FontFamily = Theme.Sans,
            FontSize = 11,
            FontAttributes = FontAttributes.Bold,
            CharacterSpacing = 0.66,
            TextColor = Theme.Caption,
            VerticalOptions = LayoutOptions.Center,
        };
        SemanticProperties.SetHeadingLevel(heading, SemanticHeadingLevel.Level3);
        return heading;
    }

    private static Grid Rows(Color labelColor, params (string Label, View Value)[] rows)
    {
        var grid = new Grid
        {
            ColumnSpacing = 16,
            RowSpacing = 4,
            ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)],
        };
        for (var i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            grid.Add(new Label { Text = rows[i].Label, FontFamily = Theme.Sans, FontSize = 12, TextColor = labelColor }, 0, i);
            grid.Add(rows[i].Value, 1, i);
        }
        return grid;
    }

    private static Label Caption(string text) => new()
    {
        Text = text,
        FontFamily = Theme.Sans,
        FontSize = 12,
        TextColor = Theme.Caption,
        VerticalOptions = LayoutOptions.Center,
    };

    private static Label Value(string text, string font) => new()
    {
        Text = text,
        FontFamily = font,
        FontSize = 12,
        TextColor = Theme.Text,
    };

    // Mono 11 text that sits on the baseline of a 12 px line beside it.
    private static Label Small(string text, Color color) => new()
    {
        Text = text,
        FontFamily = Theme.Mono,
        FontSize = 11,
        TextColor = color,
        Margin = new Thickness(0, 1, 0, 0),
    };

    private static Border Chip(string text, Color fill, Color color) => new()
    {
        Content = new Label { Text = text, FontFamily = Theme.Mono, FontSize = 11, TextColor = color },
        Padding = new Thickness(7, 2),
        BackgroundColor = fill,
        StrokeThickness = 0,
        StrokeShape = new RoundRectangle { CornerRadius = 5 },
    };

    private static Border Card(Color fill, Color edge) => new()
    {
        Padding = 12,
        BackgroundColor = fill,
        Stroke = edge,
        StrokeThickness = 1,
        StrokeShape = new RoundRectangle { CornerRadius = 10 },
    };

    private static IconButton SmallButton(Icon icon, string name) => new(icon, name)
    {
        WidthRequest = 32,
        HeightRequest = 32,
        StrokeShape = new RoundRectangle { CornerRadius = 6 },
        VerticalOptions = LayoutOptions.Center,
    };

    private static TextButton Segment(string text) => new(text, null, 12)
    {
        HeightRequest = 28,
        StrokeShape = new RoundRectangle { CornerRadius = 6 },
    };

    private readonly record struct ActivityLine(string Tool, Color ToolColor, string? Detail, string Result, Color ResultColor);
}
