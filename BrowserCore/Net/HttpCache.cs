using System;
using System.Threading.Tasks;
using Windows.Storage.Streams;

namespace BrowserCore.Net
{
    /// <summary>
    /// Minimal placeholder HTTP cache used by Engine components.
    /// For now it returns null so callers fall back to a normal fetch.
    /// Implementations can later add on-disk or in-memory caching without changing call sites.
    /// </summary>
    public sealed class HttpCache
    {
        private static readonly HttpCache _instance = new HttpCache();
        public static HttpCache Instance { get { return _instance; } }

        private HttpCache() { }

        /// <summary>
        /// Optional fast path for managed HttpClient string requests.
        /// Return null to indicate cache miss and let caller send the request.
        /// </summary>
        public Task<string> GetStringAsync(System.Net.Http.HttpClient client, System.Net.Http.HttpRequestMessage request)
        {
            return Task.FromResult<string>(null);
        }

        /// <summary>
        /// Optional fast path for WinRT HttpClient buffer requests.
        /// Return null to indicate cache miss and let caller read the response content.
        /// </summary>
        public Task<IBuffer> GetBufferWinRtAsync(Windows.Web.Http.HttpClient client, Windows.Web.Http.HttpRequestMessage request)
        {
            return Task.FromResult<IBuffer>(null);
        }
    }
}

