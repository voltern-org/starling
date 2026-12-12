// Aspire AppHost: brings up the Starling dashboard (port printed on stdout —
// typically http://localhost:18888) and launches the registered resources.
// The dashboard surfaces stdout/stderr and (when the resource wires it via
// Starling.Telemetry) OpenTelemetry traces + metrics + logs.

var paintBackend = Env("STARLING_PAINT_BACKEND") ?? "vello-cpu";
var builder = DistributedApplication.CreateBuilder(args);

// Anchor everything to the repo root so relative paths in args don't blow up
// under Aspire's per-resource cwd (which defaults to each project's csproj
// directory).
var repoRoot = LocateRepoRoot();

// Headless CLI. Pre-baked to render the bundled hello.html fixture; the args
// are absolute paths because Aspire's default cwd for a project resource is
// the csproj directory (src/Starling.Headless/), not the repo root.
builder.AddProject<Projects.Starling_Headless>("headless")
    .WithArgs(
        "render",
        Path.Combine(repoRoot, "testdata", "hello.html"),
        "-o", Path.Combine(Path.GetTempPath(), "starling-headless-out.png"))
    .WithEnvironment("STARLING_PAINT_BACKEND", paintBackend)
    .WithOtlpExporter();

// Test sites. A YARP resource serves the testdata/sites/ directory as static
// files, so every subfolder is reachable at a stable localhost path
// (e.g. testdata/sites/todo/ -> http://localhost:8088/todo/). The browser engine can
// then load these like any HTTP page. The YARP integration runs as a container
// and copies the folder in at container start (not a live bind-mount), so adding
// or editing a site needs an AppHost (or "sites" resource) restart to take
// effect. The fixed host port keeps the URLs stable across runs; drop the
// WithHostPort call to let Aspire assign one (read it from the dashboard).
builder.AddYarp("sites")
    .WithStaticFiles(Path.Combine(repoRoot, "testdata", "sites"))
    .WithHostPort(8088);

builder.Build().Run();

// Walk up from this binary's location until we find Starling.slnx. AppContext.
// BaseDirectory points at AppHost's bin/, which is N levels below the repo
// root regardless of how the user launched `dotnet run`.
static string LocateRepoRoot()
{
    var dir = AppContext.BaseDirectory;
    while (!string.IsNullOrEmpty(dir) && !File.Exists(Path.Combine(dir, "Starling.slnx")))
    {
        dir = Path.GetDirectoryName(dir);
    }

    return string.IsNullOrEmpty(dir)
        ? throw new InvalidOperationException("Could not locate Starling.slnx from " + AppContext.BaseDirectory)
        : dir;
}

// Read an env var, normalizing unset/blank to null so `?? default` chains work.
static string? Env(string name)
{
    var value = Environment.GetEnvironmentVariable(name);
    return string.IsNullOrWhiteSpace(value) ? null : value;
}
