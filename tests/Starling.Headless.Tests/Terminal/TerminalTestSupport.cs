// SPDX-License-Identifier: Apache-2.0
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Engine.Accessibility;
using Starling.Headless.Browse;
using Starling.Headless.Browse.Terminal;

namespace Starling.Headless.Tests.Terminal;

internal static class SampleOutlines
{
    public static OutlineRow Row(AccessibilityRole role, string name, RowKind? kind = null, int depth = 0) =>
        new(depth, role, name, kind ?? RowKind.Text.Instance);

    /// <summary>Rows 0..9: heading, text, link, heading, field, checkbox, radio, button, text, heading.</summary>
    public static PageOutline Page(string url = "https://example.test/") =>
        new(
            "Example",
            url,
            [
                Row(AccessibilityRole.Heading, "Welcome", new RowKind.Heading(1)),
                Row(AccessibilityRole.Paragraph, "Intro text", depth: 1),
                Row(AccessibilityRole.Link, "About us", RowKind.Link.Instance, depth: 1),
                Row(AccessibilityRole.Heading, "Sign up", new RowKind.Heading(2)),
                Row(AccessibilityRole.TextField, "Email", new RowKind.Field("a@b.test"), depth: 1),
                Row(AccessibilityRole.CheckBox, "Subscribe", new RowKind.Toggle(true), depth: 1),
                Row(AccessibilityRole.RadioButton, "Weekly", new RowKind.Toggle(false), depth: 1),
                Row(AccessibilityRole.Button, "Send", RowKind.Button.Instance, depth: 1),
                Row(AccessibilityRole.Paragraph, "Fine print"),
                Row(AccessibilityRole.Heading, "Footer", new RowKind.Heading(3)),
            ],
            HttpStatus: 200);

    public static PageOutline Numbered(int count, string url = "https://example.test/") =>
        new("Numbers", url, [.. Enumerable.Range(0, count).Select(static i => Row(AccessibilityRole.Paragraph, $"Row {i}"))], HttpStatus: 200);
}

internal static class TestKeys
{
    public static BrowseKey Named(NamedKey key) => new BrowseKey.Named(key);

    public static BrowseKey Char(char c) => new BrowseKey.Text(c);
}

/// <summary>Where the last picture was drawn: its top screen row (0-based) and its size in cells.</summary>
internal readonly record struct ShownPicture(int TopRow, int Columns, int Rows);

/// <summary>Replays the bytes a <see cref="TerminalScreen"/> wrote, the way a terminal would show them.</summary>
internal sealed class ScreenReplay
{
    private const char Esc = '\u001B';
    private readonly List<StringBuilder> _lines = [];
    private readonly List<string> _statusReports = [];
    private int _row;
    private int _column;

    public ScreenReplay(string output)
    {
        var i = 0;
        while (i < output.Length)
        {
            var c = output[i];
            if (c == Esc && i + 1 < output.Length && output[i + 1] == '[')
            {
                var end = i + 2;
                while (output[end] is < '@' or > '~')
                {
                    end++;
                }

                Csi(output[(i + 2)..end], output[end]);
                i = end + 1;
            }
            else if (c == Esc && i + 2 < output.Length && output[i + 1] == '_' && output[i + 2] == 'G')
            {
                var end = output.IndexOf(Esc + "\\", i, StringComparison.Ordinal);
                Graphics(output[(i + 3)..end]);
                i = end + 2;
            }
            else if (c == Esc && i + 1 < output.Length && output[i + 1] == ']')
            {
                var end = output.IndexOf(Esc + "\\", i, StringComparison.Ordinal);
                _statusReports.Add(output[i..(end + 2)]);
                i = end + 2;
            }
            else
            {
                Print(c);
                i++;
            }
        }
    }

    /// <summary>The Program Status Protocol reports written, in order.</summary>
    public IReadOnlyList<string> StatusReports => _statusReports;

    public bool InAlternateScreen { get; private set; }

    public bool ReportsPointer { get; private set; }

    /// <summary>The picture on screen; null when none is shown.</summary>
    public ShownPicture? Picture { get; private set; }

    /// <summary>The last picture drawn, even if it has since been cleared.</summary>
    public ShownPicture? LastPicture { get; private set; }

    public IReadOnlyList<string> Lines => [.. _lines.Select(static l => l.ToString())];

    public string Text => string.Join("\n", Lines);

    private void Csi(string parameters, char final)
    {
        switch (final)
        {
            case 'H':
                var parts = parameters.Split(';');
                _row = parts[0].Length == 0 ? 0 : int.Parse(parts[0], CultureInfo.InvariantCulture) - 1;
                _column = parts.Length < 2 ? 0 : int.Parse(parts[1], CultureInfo.InvariantCulture) - 1;
                break;
            case 'K':
                var line = Line(_row);
                if (line.Length > _column)
                {
                    line.Length = _column;
                }

                break;
            case 'J':
                _lines.Clear();
                break;
            case 'h' or 'l':
                var on = final == 'h';
                foreach (var mode in parameters.TrimStart('?').Split(';'))
                {
                    if (mode == "1049")
                    {
                        InAlternateScreen = on;
                    }
                    else if (mode == "1003")
                    {
                        ReportsPointer = on;
                    }
                }

                break;
        }
    }

    private void Graphics(string command)
    {
        var control = command.Split(';')[0];
        var keys = control.Split(',').Select(static k => k.Split('=')).Where(static k => k.Length == 2).ToDictionary(static k => k[0], static k => k[1]);
        // A strip changes pixels inside the picture without changing its bounds.
        if (keys.GetValueOrDefault("i") == "3")
        {
            return;
        }

        if (keys.GetValueOrDefault("a") == "d")
        {
            Picture = null;
        }
        else if (keys.GetValueOrDefault("a") == "T")
        {
            Picture = LastPicture = new ShownPicture(
                _row,
                int.Parse(keys["c"], CultureInfo.InvariantCulture),
                int.Parse(keys["r"], CultureInfo.InvariantCulture));
        }
    }

    private void Print(char c)
    {
        switch (c)
        {
            case '\r':
                _column = 0;
                return;
            case '\n':
                _row++;
                return;
        }

        var line = Line(_row);
        while (line.Length < _column)
        {
            line.Append(' ');
        }

        if (_column < line.Length)
        {
            line[_column] = c;
        }
        else
        {
            line.Append(c);
        }

        _column++;
    }

    private StringBuilder Line(int row)
    {
        while (_lines.Count <= row)
        {
            _lines.Add(new StringBuilder());
        }

        return _lines[row];
    }
}

/// <summary>Runs <see cref="BrowseLoop"/> with a real <see cref="PageDriver"/> on fixture pages and queued input.</summary>
internal sealed class BrowseRun : IDisposable
{
    // The toolbar cuts the address to the terminal width, and tests assert the
    // whole page URL there. macOS's per-user temp folder is too long to fit.
    private readonly string _dir = Path.Combine(
        OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp",
        $"starling-browse-{Guid.NewGuid():N}");
    private readonly BrowseLoop _loop;
    private readonly TerminalOutput _output = new();

    private sealed class TerminalOutput : MemoryStream
    {
        public Action? OnFlush { get; set; }

        public override void Flush() => OnFlush?.Invoke();
    }

    public void QuitWhenShown(string text)
    {
        _output.OnFlush = () =>
        {
            if (Output.Contains(text, StringComparison.Ordinal))
            {
                _output.OnFlush = null;
                Keys(TestKeys.Char('q'));
            }
        };
    }

    public BrowseRun(TerminalSize size)
    {
        Directory.CreateDirectory(_dir);
        _loop = new BrowseLoop(size);
    }

    public PageDriver Driver { get; } = new(NullLoggerFactory.Instance, Starling.Net.LocalFileAccess.Strict, touch: false);

    public string Output => Encoding.UTF8.GetString(_output.ToArray());

    public ScreenReplay Screen => new(Output);

    /// <summary>The screen as it was just before the browser left the alternate screen.</summary>
    public ScreenReplay ScreenBeforeLeave
    {
        get
        {
            var output = Output;
            var leave = output.LastIndexOf(AnsiFrame.LeaveSequence, StringComparison.Ordinal);
            var clear = output.LastIndexOf(AnsiFrame.ClearPicturesSequence + AnsiFrame.LeaveSequence, StringComparison.Ordinal);
            return new(output[..(clear >= 0 ? clear : leave)]);
        }
    }

    public string Page(string name, string html)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, html);
        return "file://" + path.Replace('\\', '/');
    }

    public BrowseRun Keys(params BrowseKey[] keys)
    {
        foreach (var key in keys)
        {
            _loop.Post(new TerminalInput.Key(key));
        }

        return this;
    }

    public BrowseRun Type(string text) => Keys([.. text.Select(TestKeys.Char)]);

    public BrowseRun Pointers(params PointerInput[] pointers)
    {
        foreach (var pointer in pointers)
        {
            _loop.Post(new TerminalInput.Pointer(pointer));
        }

        return this;
    }

    public BrowseRun Paste(string text)
    {
        _loop.Post(new TerminalInput.Paste(text));
        return this;
    }

    public BrowseRun Resize(TerminalSize size)
    {
        _loop.Post(new TerminalInput.Resized(size));
        return this;
    }

    public async Task<int> RunAsync(string startUrl, BrowseView startView, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        return await _loop.RunAsync(Driver, new TerminalScreen(_output), startUrl, startView, timeout.Token);
    }

    public void Dispose()
    {
        Driver.Dispose();
        _output.Dispose();
        Directory.Delete(_dir, recursive: true);
    }
}
