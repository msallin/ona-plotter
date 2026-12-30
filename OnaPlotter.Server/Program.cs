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

RuntimeConfig.Apply(
    Environment.GetEnvironmentVariable("SK_SERVER_URL"),
    Environment.GetEnvironmentVariable("BASE_HREF"),
    app.Environment.WebRootPath,
    app.Logger);

// Not MapStaticAssets: it serves the publish's sizes and compressed copies,
// and index.html and appsettings.json are rewritten at start.
app.UseBlazorFrameworkFiles();
// After the framework files, which are sent as the publish compressed them.
app.UseResponseCompression();
app.UseStaticFiles();

// A client route (/map) survives a reload.
app.MapFallbackToFile("index.html");

app.Run();
