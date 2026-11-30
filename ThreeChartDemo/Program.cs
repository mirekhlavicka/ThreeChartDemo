using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using SpawnDev.BlazorJS;
using SpawnDev.BlazorJS.WebWorkers;
using ThreeChartDemo;

var builder = WebAssemblyHostBuilder.CreateDefault(args);

// SpawnDev.BlazorJS (needed by the web workers library)
builder.Services.AddBlazorJSRuntime(out var JS);

if (JS.IsWindow)
{
    builder.RootComponents.Add<App>("#app");
}

// Web workers: every worker is another copy of this app running in a Worker thread.
builder.Services.AddWebWorkerService(webWorkerService =>
{
    // The TaskPool grows on demand up to this many workers (-1 = navigator.hardwareConcurrency).
    webWorkerService.TaskPool.MaxPoolSize = 8;

    // Optional: start the workers right at startup instead of on first use.
    // webWorkerService.TaskPool.PoolSize = JS.IsWindow ? 4 : 0;
});

// BlazorJSRunAsync replaces RunAsync (required by SpawnDev.BlazorJS)
await builder.Build().BlazorJSRunAsync();
