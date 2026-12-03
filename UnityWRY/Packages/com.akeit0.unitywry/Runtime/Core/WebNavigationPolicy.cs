#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace UnityWry
{
    /// <summary>Permitted destinations for document navigation and popups. Rules apply when a view opens.</summary>
    public sealed class WebNavigationPolicy
    {
        private readonly HashSet<string> _origins = new HashSet<string>(StringComparer.Ordinal);
        internal string OriginsJson { get; }

        public WebNavigationPolicy(params string[] allowedOrigins)
        {
            if (allowedOrigins == null) throw new ArgumentNullException(nameof(allowedOrigins));
            foreach (string origin in allowedOrigins)
            {
                if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
                    uri.PathAndQuery != "/" || uri.Fragment.Length != 0 || Origin(uri) is not string key)
                    throw new ArgumentException($"Expected an HTTP(S) or UnityWRY origin: {origin}", nameof(allowedOrigins));
                _origins.Add(key);
            }
            var encoded = new List<string>(_origins.Count);
            foreach (string origin in _origins) encoded.Add(Json.String(origin));
            OriginsJson = "[" + string.Join(",", encoded) + "]";
        }

        internal bool Allows(string address)
        {
            if (address == "about:blank") return true;
            // A local page opens from its folder's site. See WebViewUrl.SiteOrigin.
            address = LocalSite.BrowserUrl(address) ?? address;
            return Uri.TryCreate(address, UriKind.Absolute, out var uri) && Origin(uri) is string key && _origins.Contains(key);
        }

        private static string? Origin(Uri uri)
        {
            if (uri.Scheme is not ("http" or "https" or "unitywry" or "unitywry-data") || uri.Host.Length == 0)
                return null;
            string host = uri.IdnHost.ToLowerInvariant();
            if (uri.HostNameType == UriHostNameType.IPv6) host = "[" + host.Trim('[', ']') + "]";
            string authority = uri.IsDefaultPort ? host : host + ":" + uri.Port;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && uri.Scheme is ("unitywry" or "unitywry-data"))
                return "http://" + uri.Scheme + "." + authority;
            return uri.Scheme + "://" + authority;
        }
    }
}
