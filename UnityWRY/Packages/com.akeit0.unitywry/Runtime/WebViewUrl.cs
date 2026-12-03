#nullable enable
using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace UnityWry
{
    /// <summary>Maps user-facing addresses to URLs the webview can load.</summary>
    public static class WebViewUrl
    {
        private static readonly char[] SuffixDelimiters = { '?', '#' };
        public const string Scheme = "unitywry";

        // An absolute non-file URL can go directly to the browser. Drive letters
        // and file URLs still need the file resolver and its custom protocol.
        internal static bool IsDirectUrl(ReadOnlySpan<byte> address)
        {
            if (address.IsEmpty || address[address.Length - 1] <= (byte)' ') return false;
            int colon = address.IndexOf((byte)':');
            if (colon < 2 || !IsAsciiLetter(address[0])) return false;
            if (colon == 4 && (address[0] | 32) == 'f' && (address[1] | 32) == 'i' &&
                (address[2] | 32) == 'l' && (address[3] | 32) == 'e') return false;
            // Local page addresses map to their folder's site, which the document tracks as text.
            if (colon == Scheme.Length && Encoding.ASCII.GetString(address.Slice(0, colon)).Equals(Scheme, StringComparison.OrdinalIgnoreCase))
                return false;
            foreach (byte value in address.Slice(1, colon - 1))
            {
                if (!IsAsciiLetter(value) && (value < '0' || value > '9') &&
                    value != '+' && value != '-' && value != '.') return false;
            }
            return true;
        }

        private static bool IsAsciiLetter(byte value) => (uint)((value | 32) - 'a') <= 'z' - 'a';

        /// <summary>
        /// Resolves <paramref name="address"/>:
        /// <list type="bullet">
        /// <item><c>https://…</c>, <c>data:…</c>, etc. pass through.</item>
        /// <item><c>file://…</c> and absolute paths map to <c>unitywry://file/…</c>.</item>
        /// <item>Relative paths start at <see cref="Application.streamingAssetsPath"/>.</item>
        /// <item>Directories load their <c>index.html</c>.</item>
        /// </list>
        /// A local page opens from its own origin, which serves its directory: the page can
        /// read files in that directory and below, and root-relative URLs such as
        /// <c>/assets/app.js</c> resolve inside it. See <see cref="SiteOrigin"/>.
        /// </summary>
        public static bool TryResolve(string? address, out string resolved, out string? error)
        {
            resolved = string.Empty;
            address = address?.Trim();
            if (string.IsNullOrEmpty(address))
            {
                error = "Enter a URL or a path to a local page.";
                return false;
            }

            if (address.IndexOf('\0') >= 0)
            {
                error = "The address contains a NUL character.";
                return false;
            }

            try
            {
                string path;
                string suffix = string.Empty;
                bool isUri = Uri.TryCreate(address, UriKind.Absolute, out Uri? uri);
                if (isUri && !uri!.IsFile)
                {
                    resolved = address;
                    error = null;
                    return true;
                }

                if (isUri && address.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                {
                    path = uri!.LocalPath;
                    suffix = uri.Query + uri.Fragment;
                }
                else
                {
                    // A literal filename can contain '#', and on Unix also '?'.
                    // Prefer the longest existing path before treating the rest as a URL suffix.
                    int end = address.Length;
                    while (true)
                    {
                        string candidate = end == address.Length ? address : address.Substring(0, end);
                        path = Path.IsPathRooted(candidate)
                            ? candidate
                            : Path.Combine(Application.streamingAssetsPath, candidate);
                        if (end == 0) break;
                        int cut = address.LastIndexOfAny(SuffixDelimiters, end - 1);
                        if (cut < 0 || File.Exists(path) || Directory.Exists(path)) break;
                        end = cut;
                    }
                    suffix = address.Substring(end);
                }

                string full = Path.GetFullPath(path);
                if (Directory.Exists(full)) full = Path.Combine(full, "index.html");
                if (!File.Exists(full))
                {
                    error = $"Local page not found: {(suffix.Length == 0 ? full : address)}";
                    return false;
                }

                resolved = ToProtocolUrl(full) + suffix;
                error = null;
                return true;
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException or UriFormatException)
            {
                error = exception.Message;
                return false;
            }
        }

        /// <summary>
        /// The origin of the site that serves a local page's directory, such as <c>unitywry://&lt;key&gt;</c>.
        /// Use it in <see cref="WebNavigationPolicy"/> or <see cref="WebViewOptions.TrustedBridgeOrigins"/>.
        /// The key is derived from the directory path, so it is stable across launches. Returns null
        /// for an address that is not a local page.
        /// </summary>
        public static string? SiteOrigin(string address) =>
            TryResolve(address, out string resolved, out _) ? LocalSite.Origin(resolved) : null;

        internal static string ToProtocolUrl(string fullPath)
        {
            string path = new Uri(fullPath).AbsolutePath.TrimStart('/');
            return $"{Scheme}://file/{path}";
        }
    }
}
