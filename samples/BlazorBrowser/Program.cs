// SPDX-License-Identifier: Apache-2.0
using BlazorBrowser;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseStaticWebAssets();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

var app = builder.Build();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapGet("/logo.svg", () => Results.Stream(typeof(App).Assembly.GetManifestResourceStream(typeof(App), "logo.svg")!, "image/svg+xml"));
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
await app.RunAsync();
