#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace UnityWry
{
    /// <summary>
    /// Maps a local page address, <c>unitywry://file/&lt;absolute path&gt;</c>, to the origin
    /// the browser serves its folder from. Keep in sync with <c>local_page</c> in native/src/assets.rs.
    /// </summary>
    internal static class LocalSite
    {
        private const string InputPrefix = "unitywry://file/";
        private static readonly char[] SuffixDelimiters = { '?', '#' };
        // RFC 4122 URL namespace, in network byte order.
        private static readonly byte[] UrlNamespace =
        {
            0x6b, 0xa7, 0xb8, 0x11, 0x9d, 0xad, 0x11, 0xd1, 0x80, 0xb4, 0x00, 0xc0, 0x4f, 0xd4, 0x30, 0xc8,
        };

        private static bool Windows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        /// <summary>The site's origin as configured in policies, such as <c>unitywry://&lt;key&gt;</c>.</summary>
        internal static string? Origin(string address) =>
            TryParse(address, out string key, out _) ? "unitywry://" + key : null;

        /// <summary>The address the browser reports for a local page, or null for other addresses.</summary>
        internal static string? BrowserUrl(string address)
        {
            if (!TryParse(address, out string key, out string rest)) return null;
            return (Windows ? "http://unitywry." : "unitywry://") + key + "/" + rest;
        }

        private static bool TryParse(string address, out string key, out string rest)
        {
            key = rest = string.Empty;
            if (!address.StartsWith(InputPrefix, StringComparison.OrdinalIgnoreCase)) return false;
            string tail = address.Substring(InputPrefix.Length);
            int end = tail.IndexOfAny(SuffixDelimiters);
            if (end < 0) end = tail.Length;
            string path = tail.Substring(0, end);
            int split = path.LastIndexOf('/') + 1;
            string folder = path.Substring(0, split);
            string file = path.Substring(split);
            // An address naming a folder serves that folder, not its parent.
            if (file.Length != 0 && Directory.Exists(Absolute(path)))
            {
                folder = path;
                file = string.Empty;
            }
            string folderText = Absolute(folder);
            if (!folderText.EndsWith("/", StringComparison.Ordinal)) folderText += "/";
            key = Key(folderText);
            rest = file + tail.Substring(end);
            return true;
        }

        private static string Absolute(string encoded)
        {
            string decoded = Uri.UnescapeDataString(encoded);
            return Windows ? decoded : "/" + decoded;
        }

        // A name-based (version 5) UUID of the folder text, as 32 lowercase hex digits.
        internal static string Key(string folder)
        {
            byte[] name = Encoding.UTF8.GetBytes(folder);
            byte[] input = new byte[UrlNamespace.Length + name.Length];
            Buffer.BlockCopy(UrlNamespace, 0, input, 0, UrlNamespace.Length);
            Buffer.BlockCopy(name, 0, input, UrlNamespace.Length, name.Length);
            byte[] hash;
            using (var sha1 = SHA1.Create()) hash = sha1.ComputeHash(input);
            hash[6] = (byte)((hash[6] & 0x0f) | 0x50);
            hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
            var hex = new StringBuilder(32);
            for (int i = 0; i < 16; i++) hex.Append(hash[i].ToString("x2"));
            return hex.ToString();
        }
    }
}
