// SPDX-License-Identifier: Apache-2.0

using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Bindings.Backend;
using Starling.Html;
using Starling.IdlGen.Parsing;
using Starling.IdlGen.Surface;
using Starling.Js.Hosting;
using Starling.Net;
using Starling.Url;

namespace Starling.BindingSurface.Tests;

// Whole-surface check. The expected surface is every interface and namespace
// that the vendored Web IDL in testdata/webref/idl exposes on Window. The test
// asks a real script session which of those objects and members exist where
// Web IDL places them, and compares the answer with the checked-in baseline.
//
// The baseline lists what exists today, so a lost member fails the test and a
// new member must be added to the baseline. The check is presence only. The
// shape of the core DOM members is checked by IdlRuntimeHarnessTests.
[TestClass]
public sealed class WindowSurfaceTests
{
    private const string UpdateVariable = "STARLING_UPDATE_SURFACE";

    [TestMethod]
    public void Exposed_surface_matches_the_baseline()
    {
        string root = FindRepoRoot();
        string idlDir = Path.Combine(root, "testdata", "webref", "idl");
        string baselinePath = Path.Combine(root, "testdata", "webref", "window-surface-baseline.txt");
        var surface = WindowSurface.Build(Directory.EnumerateFiles(idlDir, "*.idl")
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => IdlParser.Parse(File.ReadAllText(p))));

        string actual = Describe(surface, Probe(surface));

        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            File.WriteAllText(baselinePath, actual);
            return;
        }

        string baseline = File.ReadAllText(baselinePath);
        if (actual == baseline)
        {
            return;
        }

        var before = Entries(baseline);
        var after = Entries(actual);
        var lost = before.Except(after, StringComparer.Ordinal).ToList();
        var gained = after.Except(before, StringComparer.Ordinal).ToList();
        Assert.Fail(
            $"The exposed surface differs from {Path.GetFileName(baselinePath)}: {lost.Count} lost, {gained.Count} new.\n" +
            $"Lost: {Sample(lost)}\nNew: {Sample(gained)}\n" +
            $"A lost member is a regression. For an intended change, run {UpdateVariable}=1 dotnet test " +
            "tests/Starling.BindingSurface.Tests and commit the baseline.");
    }

    // One row for each surface object, in order: the first character says whether
    // the object exists, and each later character says whether that member exists.
    private static string[] Probe(IReadOnlyList<SurfaceObject> surface)
    {
        var doc = HtmlParser.Parse("<!doctype html><html><head><title>surface</title></head><body></body></html>");
        using var http = new StarlingHttpClient();
        var options = new ScriptSessionOptions(doc, UrlParser.Parse("https://example.test/").Value,
            (_, _) => Task.FromResult<string?>(null), http, null, NullLoggerFactory.Instance)
        {
            WindowState = WindowState.Create("https://example.test/"),
            ViewportWidth = 1280,
            ViewportHeight = 720,
        };
        using var session = new StarlingScriptEngineFactory().CreateSession(options);
        var lines = new List<string>();
        session.ConsoleSink = (_, message) => lines.Add(message);

        var input = surface.Select(o => new object[]
        {
            o.Name,
            o.IsNamespace ? 1 : 0,
            o.Members.Select(m => new object[] { m.Name, (int)m.Placement }).ToArray(),
        });
        session.RunClassicScript(ProbeScript.Replace("__SURFACE__", JsonSerializer.Serialize(input), StringComparison.Ordinal), "window-surface");

        lines.Should().ContainSingle("the probe logs one line");
        string[] rows = lines[0].Split(',');
        rows.Should().HaveCount(surface.Count);
        return rows;
    }

    // Placement codes follow SurfacePlacement: 0 prototype, 1 interface object, 2 instance.
    // A [Global] or [LegacyUnforgeable] member is looked up on an instance when the
    // probe can get one, and on the prototype otherwise.
    private const string ProbeScript = """
        console.log((function () {
          var surface = __SURFACE__;
          var has = Object.prototype.hasOwnProperty;
          var instances = {
            Window: function () { return globalThis; },
            Document: function () { return globalThis.document; },
            Location: function () { return globalThis.location; },
            Event: function () { return new globalThis.Event('x'); }
          };
          var rows = [];
          for (var i = 0; i < surface.length; i++) {
            var name = surface[i][0], isNamespace = surface[i][1], members = surface[i][2];
            var object;
            try { object = globalThis[name]; } catch (e) { object = undefined; }
            var isObject = typeof object === 'object' && object !== null;
            var present = isNamespace ? isObject : (typeof object === 'function' || isObject);
            var proto = null;
            try { proto = present ? object.prototype : null; } catch (e) { proto = null; }
            var row = present ? '1' : '0';
            for (var j = 0; j < members.length; j++) {
              var member = members[j][0], placement = members[j][1], found = false;
              try {
                if (placement === 1) {
                  found = present && has.call(object, member);
                } else {
                  var instance = null;
                  if (placement === 2 && instances[name]) {
                    try { instance = instances[name](); } catch (e) { instance = null; }
                  }
                  if (instance !== null && instance !== undefined) {
                    found = member in instance;
                  } else if (proto) {
                    found = has.call(proto, member);
                  }
                }
              } catch (e) { found = false; }
              row += found ? '1' : '0';
            }
            rows.push(row);
          }
          return rows.join(',');
        })());
        """;

    private static string Describe(IReadOnlyList<SurfaceObject> surface, string[] rows)
    {
        var entries = new List<string>();
        int objects = 0, members = 0, allMembers = 0;
        for (int i = 0; i < surface.Count; i++)
        {
            var o = surface[i];
            allMembers += o.Members.Count;
            if (rows[i][0] == '1')
            {
                objects++;
                entries.Add(o.Name);
            }

            for (int j = 0; j < o.Members.Count; j++)
            {
                if (rows[i][j + 1] == '1')
                {
                    members++;
                    entries.Add(o.Members[j].Placement switch
                    {
                        SurfacePlacement.InterfaceObject => $"{o.Name}.{o.Members[j].Name}",
                        SurfacePlacement.Instance => $"{o.Name}#{o.Members[j].Name}",
                        _ => $"{o.Name}.prototype.{o.Members[j].Name}",
                    });
                }
            }
        }

        entries.Sort(StringComparer.Ordinal);
        var text = new StringBuilder();
        text.Append("# The part of the Window surface in testdata/webref/idl that Starling exposes.\n");
        text.Append("# A line names an interface or namespace object that exists, or a member that\n");
        text.Append("# exists where Web IDL places it. \"Name#member\" is a member of each instance.\n");
        text.Append($"# Written by: {UpdateVariable}=1 dotnet test tests/Starling.BindingSurface.Tests\n");
        text.Append($"# objects: {objects} of {surface.Count}\n");
        text.Append($"# members: {members} of {allMembers}\n");
        foreach (string entry in entries)
        {
            text.Append(entry).Append('\n');
        }

        return text.ToString();
    }

    private static HashSet<string> Entries(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith('#'))
            .ToHashSet(StringComparer.Ordinal);

    private static string Sample(List<string> entries) =>
        entries.Count == 0 ? "none"
        : string.Join(", ", entries.Take(20)) + (entries.Count > 20 ? $", and {entries.Count - 20} more" : "");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Starling.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
