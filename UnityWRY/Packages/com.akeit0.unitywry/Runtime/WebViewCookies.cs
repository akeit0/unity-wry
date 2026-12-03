#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace UnityWry
{
    /// <summary>Access to an open browser profile’s cookie store. Call on Unity's main thread.</summary>
    public sealed class WebViewCookies
    {
        private readonly Func<ulong, string, string, bool> _submit;
        private readonly WebViewRequests _requests = new WebViewRequests();

        internal WebViewCookies(Func<ulong, string, string, bool> submit) => _submit = submit;
        internal void Close() => _requests.Cancel();
        internal void Complete(string payload) => _requests.Complete(payload);

        /// <summary>Read cookies applicable to an HTTP(S) URL, including HttpOnly cookies.</summary>
        public async Task<WebCookie[]> GetAsync(string url, CancellationToken cancellationToken = default) =>
            Json.Deserialize<WebCookie[]>((await Request(url, WebCookie.GetOperation, cancellationToken)).AsSpan());

        /// <summary>Create or replace a host-only cookie for the URL's exact host.</summary>
        public Task SetAsync(string url, WebCookie cookie, CancellationToken cancellationToken = default)
        {
            if (cookie == null) throw new ArgumentNullException(nameof(cookie));
            return Request(url, cookie.SetOperation(), cancellationToken);
        }

        /// <summary>Remove the host-only cookie with this name and exact cookie path.</summary>
        public Task DeleteAsync(string url, string name, string path = "/", CancellationToken cancellationToken = default) =>
            Request(url, WebCookie.DeleteOperation(name, path), cancellationToken);

        /// <summary>Remove cookies for every site in this browser profile. Other website data is preserved.</summary>
        public Task ClearAllAsync(CancellationToken cancellationToken = default) =>
            _requests.RunAsync(id => _submit(id, string.Empty, WebCookie.ClearAllOperation), cancellationToken);

        private Task<string> Request(string url, string operation, CancellationToken token)
        {
            if (string.IsNullOrEmpty(url) || url.IndexOf('\0') >= 0) throw new ArgumentException("Expected a cookie URL.", nameof(url));
            return _requests.RunAsync(id => _submit(id, url, operation), token);
        }
    }
}
