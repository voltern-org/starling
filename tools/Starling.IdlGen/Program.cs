using Starling.IdlGen.Emit;
using Starling.IdlGen.Merging;
using Starling.IdlGen.Model;
using Starling.IdlGen.Parsing;

namespace Starling.IdlGen;

// Starling.IdlGen — generates Starling.Bindings glue from Web IDL.
//
// Commands:
//   parse   Parse every vendored IDL file and print a per-file summary. A smoke
//           test for the parser. Exits non-zero if any file fails to parse.
//           Takes an optional directory, to check a webref checkout before a
//           refresh.
//
// Run from the repo root:
//   dotnet run --project tools/Starling.IdlGen -- parse
public static class Program
{
    public static int Main(string[] args)
    {
        string repoRoot = FindRepoRoot();
        string idlDir = Path.Combine(repoRoot, "testdata", "webref", "idl");

        string command = args.Length > 0 ? args[0] : "help";
        return command switch
        {
            "parse" => RunParse(args.Length > 1 ? args[1] : idlDir),
            "model" => RunModel(idlDir),
            "emit" => RunEmit(idlDir, repoRoot),
            "manifest" => RunManifest(idlDir, repoRoot),
            _ => Help(),
        };
    }

    private static int Help()
    {
        Console.WriteLine("usage: starling-idlgen <parse|model|emit|manifest>");
        return 0;
    }

    private static int RunEmit(string idlDir, string repoRoot)
    {
        var model = LoadModel(idlDir);

        string genDir = Path.Combine(repoRoot, "src", "Starling.Bindings", "Generated");
        Directory.CreateDirectory(genDir);

        string manifestPath = WriteSurfaceManifest(model, repoRoot);

        string declarative = EmitDeclarativeMembers(idlDir, repoRoot, out var members);
        string declarativePath = Path.Combine(genDir, "DeclarativeMembers.g.cs");
        File.WriteAllText(declarativePath, declarative);
        Console.WriteLine($"Wrote {declarativePath}");
        foreach (var group in members.GroupBy(m => m.Kind).OrderBy(g => g.Key))
        {
            Console.WriteLine($"  {group.Key,-13} {group.Count(),5}");
        }

        Console.WriteLine($"  {"all members",-13} {members.Count,5}");

        foreach (var (fileName, interfaceBindings, boundMembers) in EmitInterfaceBindings(idlDir, repoRoot))
        {
            string interfaceBindingsPath = Path.Combine(genDir, fileName);
            File.WriteAllText(interfaceBindingsPath, interfaceBindings);
            Console.WriteLine($"Wrote {interfaceBindingsPath}");
            foreach (var group in boundMembers.GroupBy(m => m.Kind).OrderBy(g => g.Key))
            {
                Console.WriteLine($"  {group.Key,-14} {group.Count(),5}");
            }
        }

        Console.WriteLine($"Wrote {manifestPath}");
        return 0;
    }

    private static int RunManifest(string idlDir, string repoRoot)
    {
        var model = LoadModel(idlDir);
        string manifestPath = WriteSurfaceManifest(model, repoRoot);
        Console.WriteLine($"Wrote {manifestPath}");
        return 0;
    }

    private static string WriteSurfaceManifest(WebIdlModel model, string repoRoot)
    {
        string manifest = SurfaceManifestEmitter.ForCoreDom(model, repoRoot).Emit();
        string manifestPath = Path.Combine(repoRoot, "testdata", "webref", "core-dom-surface.json");
        File.WriteAllText(manifestPath, manifest);
        return manifestPath;
    }

    // The declarative members of the Window surface: see DeclarativeMembersEmitter.
    public static string EmitDeclarativeMembers(string idlDir, string repoRoot, out List<DeclarativeMember> members)
    {
        var docs = Directory.EnumerateFiles(idlDir, "*.idl")
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => IdlParser.Parse(File.ReadAllText(p)))
            .ToList();
        var tags = DeclarativeMembersEmitter.LoadTags(
            Path.Combine(repoRoot, "testdata", "webref", "elements", "html.json"),
            Path.Combine(repoRoot, "tools", "Starling.IdlGen", "Data", "html-obsolete-elements.json"));
        return new DeclarativeMembersEmitter(IdlMerger.Merge(docs), Surface.WindowSurface.Build(docs)).Emit(tags, out members);
    }

    // One generated file for each group of Data/interface-bindings: see InterfaceBindingsEmitter.
    public static List<(string FileName, string Code, List<BoundMember> Members)> EmitInterfaceBindings(string idlDir, string repoRoot)
    {
        var model = LoadModel(idlDir);
        var config = InterfaceBindingsConfig.Load(repoRoot);
        var files = new List<(string, string, List<BoundMember>)>();
        foreach (var group in config.Groups)
        {
            string code = new InterfaceBindingsEmitter(model, config, group).Emit(out var members);
            files.Add(($"{group.Name}Bindings.g.cs", code, members));
        }

        return files;
    }

    private static WebIdlModel LoadModel(string idlDir) =>
        IdlMerger.Merge(Directory.EnumerateFiles(idlDir, "*.idl")
            .OrderBy(p => p)
            .Select(p => IdlParser.Parse(File.ReadAllText(p))));

    private static int RunModel(string idlDir)
    {
        var docs = Directory.EnumerateFiles(idlDir, "*.idl")
            .OrderBy(p => p)
            .Select(p => IdlParser.Parse(File.ReadAllText(p)))
            .ToList();

        var model = IdlMerger.Merge(docs);
        Console.WriteLine("Merged model:");
        Console.WriteLine($"  interfaces={model.Interfaces.Count} mixins={model.Mixins.Count} " +
                          $"dictionaries={model.Dictionaries.Count} enums={model.Enums.Count} " +
                          $"callbacks={model.Callbacks.Count} namespaces={model.Namespaces.Count} " +
                          $"typedefs={model.Typedefs.Count}");
        Console.WriteLine($"  unresolved includes (external mixins): {model.UnresolvedIncludes.Count}");
        foreach (var u in model.UnresolvedIncludes.OrderBy(x => x, StringComparer.Ordinal))
        {
            Console.WriteLine($"    - {u}");
        }

        return 0;
    }

    private static int RunParse(string idlDir)
    {
        if (!Directory.Exists(idlDir))
        {
            Console.Error.WriteLine($"error: IDL data not found at {idlDir}");
            return 1;
        }

        int files = 0, failed = 0;
        int interfaces = 0, mixins = 0, dictionaries = 0, enums = 0, callbacks = 0,
            typedefs = 0, namespaces = 0, includes = 0, partials = 0;

        foreach (string path in Directory.EnumerateFiles(idlDir, "*.idl").OrderBy(p => p))
        {
            files++;
            string name = Path.GetFileName(path);
            try
            {
                var doc = IdlParser.Parse(File.ReadAllText(path));
                foreach (var d in doc.Definitions)
                {
                    if (d.Partial)
                    {
                        partials++;
                    }

                    switch (d)
                    {
                        case IdlInterface { Mixin: true }: mixins++; break;
                        case IdlInterface: interfaces++; break;
                        case IdlDictionary: dictionaries++; break;
                        case IdlEnum: enums++; break;
                        case IdlCallback: callbacks++; break;
                        case IdlTypedef: typedefs++; break;
                        case IdlNamespace: namespaces++; break;
                        case IdlIncludes: includes++; break;
                    }
                }
            }
            catch (IdlParseException ex)
            {
                failed++;
                Console.Error.WriteLine($"  FAIL {name}: {ex.Message}");
            }
        }

        Console.WriteLine($"Parsed {files - failed}/{files} IDL files.");
        Console.WriteLine($"  interfaces={interfaces} mixins={mixins} dictionaries={dictionaries} " +
                          $"enums={enums} callbacks={callbacks} typedefs={typedefs} " +
                          $"namespaces={namespaces} includes={includes} partials={partials}");
        return failed == 0 ? 0 : 1;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null
               && !File.Exists(Path.Combine(dir.FullName, "Starling.slnx"))
               && !File.Exists(Path.Combine(dir.FullName, "Starling.sln")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("Could not locate repo root.");
    }
}
