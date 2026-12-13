// SPDX-License-Identifier: Apache-2.0
using BlazorWasm;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<PageView>("#app");
await builder.Build().RunAsync();
