// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices.WebAssembly;

namespace WasmWidgetPlugin;

internal static partial class WidgetsExports
{
    private const string RemoveAction = "remove";
    private const string RestoreAction = "restore";
    private const string OpenPrefix = "open:";

    private static readonly Bookmark[] All =
    [
        new("Starling on GitHub", "https://github.com/voltern-org/starling"),
        new("NetWasm documentation", "https://www.netwasm.com/"),
        new("Starling website", "https://starlingbrowser.com/"),
    ];

    private static readonly List<Bookmark> s_saved = [.. All];
    private static Bookmark? s_opened;

    public static partial Node[] View()
    {
        const uint Root = 0;
        var nodes = new List<Node>
        {
            new(WitOption<uint>.None, Widget.Column()),
            Child(Root, Widget.Text(new Text("Bookmarks", TextRole.Title))),
            Child(Root, Widget.Text(new Text($"{s_saved.Count} saved", TextRole.Caption))),
        };

        var section = (uint)nodes.Count;
        nodes.Add(Child(Root, Widget.Section("Saved")));
        foreach (var bookmark in s_saved)
        {
            nodes.Add(Child(section, Widget.ListItem(new ListItem(
                bookmark.Url,
                bookmark.Title,
                new WitOption<string>(bookmark.Url),
                new WitOption<string>(OpenPrefix + bookmark.Url)))));
        }

        nodes.Add(Child(Root, Widget.Text(new Text(s_opened is null ? "Nothing opened" : $"Opened: {s_opened.Title}", TextRole.Body))));

        var buttons = (uint)nodes.Count;
        nodes.Add(Child(Root, Widget.Row()));
        if (s_opened is not null)
        {
            nodes.Add(Child(buttons, Widget.Button(new Button(RemoveAction, "Remove", ButtonRole.Destructive))));
        }

        if (s_saved.Count < All.Length)
        {
            nodes.Add(Child(buttons, Widget.Button(new Button(RestoreAction, "Restore all", ButtonRole.Normal))));
        }

        return [.. nodes];
    }

    public static partial void Press(string action)
    {
        if (action == RemoveAction)
        {
            if (s_opened is not null)
            {
                s_saved.Remove(s_opened);
                s_opened = null;
            }
        }
        else if (action == RestoreAction)
        {
            s_saved.Clear();
            s_saved.AddRange(All);
        }
        else if (action.StartsWith(OpenPrefix, StringComparison.Ordinal))
        {
            var url = action[OpenPrefix.Length..];
            s_opened = s_saved.Find(bookmark => bookmark.Url == url);
            if (s_opened is not null)
            {
                HostImports.OpenUrl(url);
            }
        }
    }

    private static Node Child(uint parent, Widget widget) => new(new WitOption<uint>(parent), widget);

    private sealed record Bookmark(string Title, string Url);
}
