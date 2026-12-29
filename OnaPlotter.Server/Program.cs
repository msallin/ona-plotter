// Kestrel host for the OnaPlotter Blazor WebAssembly bundle. Two
// shapes consume this entry point:
//
//   1. Docker: the multi-stage Dockerfile publishes this project
//      as a NativeAOT-compiled, self-contained native binary that
//      runs on the chiseled mcr.microsoft.com/dotnet/runtime-deps
//      image.
//
//   2. Local dev: `dotnet run --project OnaPlotter.Server` is a
//      fast iteration path that exercises the Docker-shape
//      hosting (env-driven appsettings, base-href templating,
//      SPA fallback) without spinning up a container. NativeAOT is
//      gated on Release publish, so dev runs use the regular JIT.
//
// Standalone WASM dev (`dotnet run --project OnaPlotter`) still
// works unchanged; that path runs the Blazor app's own dev server,
// which is faster for tight UI iteration. This Server is for
// end-to-end testing of the deployable shape.
//
// Runtime configuration via env vars:
//
//   SK_SERVER_URL  - written into wwwroot/appsettings.json as
//                    SignalK:ServerUrl. Without it the build's
//                    http://localhost:3000 stays, which reaches a
//                    server on the browser's own device only
//                    (Settings can still override at runtime).
//
//   BASE_HREF      - written into wwwroot/index.html's <base href>.
//                    Default "/". Set to "/onaplotter/" if hosting
//                    behind a reverse proxy at that subpath.
//
//   ASPNETCORE_URLS - standard ASP.NET Core; Dockerfile sets it to
//                     http://+:8080 to bind all interfaces on 8080.

using System.IO.Compression;
using Microsoft.AspNetCore.ResponseCompression;
using OnaPlotter.Server;

// CreateBuilder, not CreateSlimBuilder: the slim variant skips the
// configuration sources that wire in the static-web-asset dev
// manifest, which the SPA fallback to index.html depends on under
// `dotnet run`. NativeAOT is compatible with CreateBuilder;
// CreateSlimBuilder is a startup-time / binary-size optimisation,
// not a hard requirement.
var builder = WebApplication.CreateBuilder(args);

// Over https too: the host serves public files only, so there is no secret
// a compressed length could give away.
builder.Services.AddResponseCompression(options => options.EnableForHttps = true);
// Not the default Fastest: on a boat's wifi the bytes cost more than the
// processor time. Gzip too, all a browser asks for over plain http.
builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Optimal);
builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Optimal);

var app = builder.Build();

// Template the static bundle from env vars before the first request.
// Idempotent: re-running with the same env produces byte-identical
// files, so a container restart is safe and a hot-reload of env vars
// is one restart away. Writing on every cold start avoids the
// surprise of stale files when the deployer flips an env var.
ApplyRuntimeConfig(app.Environment.WebRootPath, app.Logger);

// UseStaticFiles rather than MapStaticAssets: MapStaticAssets serves
// from the build-time endpoint manifest (ETag, Content-Length and the
// .br/.gz variants of each file), but ApplyRuntimeConfig rewrites
// index.html and appsettings.json on startup. MapStaticAssets would
// keep handing out the publish-time base href and SignalK URL in the
// compressed variants and mismatched headers for the identity bytes.
app.UseBlazorFrameworkFiles();
// After the framework files, which are sent as the publish compressed them.
app.UseResponseCompression();
app.UseStaticFiles();

// SPA fallback: any GET that doesn't match a static file gets
// index.html so the Blazor client-side router can take over. The
// browser then loads /map, /settings etc. via in-app routing rather
// than a server-side 404 on reload.
app.MapFallbackToFile("index.html");

app.Run();

static void ApplyRuntimeConfig(string? webRootPath, ILogger logger)
{
    var skServerUrl = Environment.GetEnvironmentVariable("SK_SERVER_URL");
    var baseHref    = Environment.GetEnvironmentVariable("BASE_HREF");
    if (string.IsNullOrWhiteSpace(skServerUrl) && string.IsNullOrWhiteSpace(baseHref))
    {
        // Neither env var set; nothing to template. Skip silently so
        // the `dotnet run` path stays log-quiet for defaults.
        return;
    }

    if (!Directory.Exists(webRootPath))
    {
        // Reached in `dotnet run` if either env var is set: dev mode
        // serves the Blazor files from the WASM project's wwwroot via
        // the static web asset manifest, not from the Server's own
        // wwwroot, so there's nothing physical to template here.
        // Surface a warning so the operator notices the env vars
        // aren't being applied; the deployed (publish) shape is
        // where templating actually runs.
        logger.LogWarning(
            "Env-driven config requested but wwwroot is not materialized at {Path}; " +
            "this is normal under `dotnet run`. The published Docker image will template " +
            "settings as expected.",
            webRootPath);
        return;
    }

    if (!string.IsNullOrWhiteSpace(skServerUrl))
    {
        File.WriteAllText(
            Path.Combine(webRootPath, "appsettings.json"), RuntimeConfig.AppSettingsJson(skServerUrl));
        logger.LogInformation(
            "Wrote SignalK:ServerUrl = {Url} to appsettings.json", skServerUrl.Trim());
    }

    if (!string.IsNullOrWhiteSpace(baseHref))
    {
        PatchIndex(Path.Combine(webRootPath, "index.html"), RuntimeConfig.NormalizeBaseHref(baseHref), logger);
    }
}

static void PatchIndex(string indexPath, string baseHref, ILogger logger)
{
    if (!File.Exists(indexPath))
    {
        logger.LogWarning("BASE_HREF set but there is no {Path}", indexPath);
        return;
    }

    if (RuntimeConfig.PatchBaseHref(File.ReadAllText(indexPath), baseHref) is not { } patched)
    {
        logger.LogWarning("BASE_HREF set but no whole <base href=\"...\"> tag found in index.html");
        return;
    }

    File.WriteAllText(indexPath, patched);
    logger.LogInformation("Patched <base href> in index.html to {BaseHref}", baseHref);
}
