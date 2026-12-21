using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace Fish.Precursor.Kernel.Network;

public interface IPrecursorHttpClientProvider : IDisposable
{
    HttpClient Client { get; }
}

public sealed class PrecursorHttpClientProvider : IPrecursorHttpClientProvider
{
    private readonly SocketsHttpHandler _handler;
    public HttpClient Client { get; }

    public PrecursorHttpClientProvider(TimeSpan? timeout = null, string? userAgent = null)
    {
        _handler = new SocketsHttpHandler
        {
            UseProxy = true,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(8)
        };

        Client = new HttpClient(_handler, disposeHandler: true)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(12)
        };
        Client.DefaultRequestHeaders.UserAgent.ParseAdd(
            string.IsNullOrWhiteSpace(userAgent) ? "FishPrecursorKernel/1.0" : userAgent);
        Client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public void Dispose()
    {
        Client.Dispose();
    }
}
