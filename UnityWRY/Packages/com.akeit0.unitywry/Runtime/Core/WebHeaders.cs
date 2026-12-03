#nullable enable
using System;
using System.Collections.Generic;

namespace UnityWry
{
    internal static class WebHeaders
    {
        private const string TokenPunctuation = "!#$%&'*+-.^_`|~";

        internal static string? Encode(IReadOnlyDictionary<string, string>? headers)
        {
            if (headers == null || headers.Count == 0) return null;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var fields = new List<string>(headers.Count);
            foreach (var pair in headers)
            {
                string name = pair.Key;
                if (string.IsNullOrEmpty(name) || !names.Add(name))
                    throw new ArgumentException("Expected a unique HTTP header name.", nameof(headers));
                foreach (char c in name)
                    if (!(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9') && TokenPunctuation.IndexOf(c) < 0)
                        throw new ArgumentException("Invalid HTTP header name.", nameof(headers));
                if (name.ToLowerInvariant() is "content-type" or "content-length" or "transfer-encoding" or "connection" or "upgrade" or "trailer")
                    throw new ArgumentException($"The browser transport owns the {name} header.", nameof(headers));
                if (pair.Value == null) throw new ArgumentException("Expected a header value.", nameof(headers));
                foreach (char c in pair.Value)
                    if ((c < ' ' && c != '\t') || c > '~') throw new ArgumentException("Expected an ASCII HTTP header value.", nameof(headers));
                fields.Add(Json.String(name) + ":" + Json.String(pair.Value));
            }
            return "{" + string.Join(",", fields) + "}";
        }
    }
}
