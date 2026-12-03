#nullable enable
using System;
using System.Text;

namespace UnityWry
{
    static partial class Json
    {
        /// <summary>Encodes <paramref name="value"/> as a JSON string literal, or <c>null</c>.</summary>
        public static string String(string? value)
        {
            if (value == null) return "null";
            foreach (char c in value)
            {
                if (c < ' ' || c == '"' || c == '\\' || char.IsSurrogate(c) || c == '\u2028' || c == '\u2029')
                {
                    var builder = new StringBuilder(value.Length + 2);
                    AppendString(builder, value.AsSpan());
                    return builder.ToString();
                }
            }
            return string.Concat("\"", value, "\"");
        }

        internal static void AppendString(StringBuilder builder, ReadOnlySpan<char> value)
        {
            builder.Append('"');
            foreach (char c in value)
            {
                switch (c)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\t': builder.Append("\\t"); break;
                    // U+2028/2029 are valid JSON but break JavaScript string literals in older engines.
                    case (char)0x2028: builder.Append("\\u2028"); break;
                    case (char)0x2029: builder.Append("\\u2029"); break;
                    default:
                        if (c < ' ' || char.IsSurrogate(c)) builder.Append("\\u").Append(((int)c).ToString("x4"));
                        else builder.Append(c);
                        break;
                }
            }

            builder.Append('"');
        }
    }
}
