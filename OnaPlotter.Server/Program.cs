// Kestrel host of the published app: the Docker image (NativeAOT), and
// `dotnet run --project OnaPlotter.Server` to try that shape locally.
//
// Environment, written into wwwroot at each start:
//   SK_SERVER_URL  SignalK:ServerUrl in appsettings.json. Without it the
//                  build's http://localhost:3000 stays, which reaches a
//                  server on the browser's own device only.
//   BASE_HREF      index.html's <base href>, default "/", for a reverse
//                  proxy at a subpath.

using System.IO.Compression;
using Microsoft.AspNetCore.ResponseCompression;
using OnaPlotter.Server;

// Not CreateSlimBuilder: it leaves out the static web asset manifest,
// which serves index.html under `dotnet run`.
var builder = WebApplication.CreateBuilder(args);

// Over https too: the host serves public files only, so there is no secret
// a compressed length could give away.
builder.Services.AddResponseCompression(options => options.EnableForHttps = true);
// Not the default Fastest: on a boat's wifi the bytes cost more than the
// processor time. Gzip too, all a browser asks for over plain http.
builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Optimal);
builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Optimal);

var app = builder.Build();

ApplyRuntimeConfig(app.Environment.WebRootPath, app.Logger);

// Not MapStaticAssets: it serves the publish's sizes and compressed copies,
// and index.html and appsettings.json are rewritten at start.
app.UseBlazorFrameworkFiles();
// After the framework files, which are sent as the publish compressed them.
app.UseResponseCompression();
app.UseStaticFiles();

// A client route (/map) survives a reload.
app.MapFallbackToFile("index.html");

app.Run();

static void ApplyRuntimeConfig(string? webRootPath, ILogger logger)
{
    var skServerUrl = Environment.GetEnvironmentVariable("SK_SERVER_URL");
    var baseHref    = Environment.GetEnvironmentVariable("BASE_HREF");
    if (string.IsNullOrWhiteSpace(skServerUrl) && string.IsNullOrWhiteSpace(baseHref))
    {
        return;
    }

    if (!Directory.Exists(webRootPath))
    {
        // `dotnet run` serves the WASM project's files, not a wwwroot of
        // the Server's own.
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
