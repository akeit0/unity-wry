#nullable enable
using System;
using System.Globalization;
using System.Text;
#if UNITY_5_3_OR_NEWER
using WireField = UnityEngine.SerializeField;
#else
using WireField = System.Runtime.Serialization.DataMemberAttribute;
#endif

namespace UnityWry
{
    public enum WebCookieSameSite { Unspecified, Lax, Strict, None }

    /// <summary>A browser cookie. Reads report every attribute; writes create host-only cookies.</summary>
    [Serializable]
    public sealed class WebCookie
    {
        // Field names are the native cookie JSON names.
        [WireField] private string name, value, path;
        [WireField] private string? domain = null;
        [WireField] private bool secure, httpOnly;
        [WireField] private WebCookieSameSite sameSite;
        [WireField] private bool persistent;
        [WireField] private long expires;

        public string Name => name;
        public string Value => value;
        public string Path => path;
        /// <summary>The cookie's domain attribute when read. Null for a host-only cookie.</summary>
        public string? Domain => string.IsNullOrEmpty(domain) ? null : domain;
        public bool Secure => secure;
        public bool HttpOnly => httpOnly;
        public WebCookieSameSite SameSite => sameSite;
        public DateTimeOffset? Expires => persistent ? DateTimeOffset.FromUnixTimeSeconds(expires) : (DateTimeOffset?)null;

        /// <summary>Describe a host-only cookie. A null expiry creates a session cookie.</summary>
        public WebCookie(string name, string value, string path = "/", bool secure = false, bool httpOnly = false,
            WebCookieSameSite sameSite = WebCookieSameSite.Unspecified, DateTimeOffset? expires = null)
        {
            this.name = name ?? throw new ArgumentNullException(nameof(name));
            this.value = value ?? throw new ArgumentNullException(nameof(value));
            this.path = path ?? throw new ArgumentNullException(nameof(path));
            this.secure = secure;
            this.httpOnly = httpOnly;
            this.sameSite = sameSite;
            persistent = expires.HasValue;
            this.expires = expires?.ToUnixTimeSeconds() ?? 0;
        }

        internal const string GetOperation = "{\"operation\":\"get\"}";
        internal const string ClearAllOperation = "{\"operation\":\"clearAll\"}";

        internal static string DeleteOperation(string name, string path) =>
            "{\"operation\":\"delete\",\"name\":" + Json.String(name) + ",\"path\":" + Json.String(path) + "}";

        internal string SetOperation()
        {
            var json = new StringBuilder("{\"operation\":\"set\",\"cookie\":{\"name\":");
            Json.AppendString(json, name.AsSpan());
            json.Append(",\"value\":");
            Json.AppendString(json, value.AsSpan());
            json.Append(",\"path\":");
            Json.AppendString(json, path.AsSpan());
            json.Append(",\"secure\":").Append(secure ? "true" : "false")
                .Append(",\"httpOnly\":").Append(httpOnly ? "true" : "false")
                .Append(",\"sameSite\":").Append(((int)sameSite).ToString(CultureInfo.InvariantCulture))
                .Append(",\"persistent\":").Append(persistent ? "true" : "false")
                .Append(",\"expires\":").Append(expires.ToString(CultureInfo.InvariantCulture)).Append("}}");
            return json.ToString();
        }
    }
}
