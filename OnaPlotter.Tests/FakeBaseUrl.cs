using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>A server address that changes only when a test sets it.</summary>
internal sealed class FakeBaseUrl(string url = "http://test.local") : ISignalKBaseUrl
{
    private string _url = url;
    public string BaseUrl
    {
        get => _url;
        set
        {
            _url = value;
            OnBaseUrlChanged?.Invoke();
        }
    }
    public event Action? OnBaseUrlChanged;
    public Uri StreamUri(string subscribe = "none") => SignalKUrls.StreamWs(BaseUrl, subscribe);
    public string Combine(string path) => BaseUrl + path;
}
