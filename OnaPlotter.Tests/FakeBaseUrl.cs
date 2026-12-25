using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>A server address that never changes.</summary>
internal sealed class FakeBaseUrl(string url = "http://test.local") : ISignalKBaseUrl
{
    public string BaseUrl { get; set; } = url;
    public event Action? OnBaseUrlChanged { add { } remove { } }
    public Uri StreamUri(string subscribe = "none") => SignalKUrls.StreamWs(BaseUrl, subscribe);
    public string Combine(string path) => BaseUrl + path;
}
