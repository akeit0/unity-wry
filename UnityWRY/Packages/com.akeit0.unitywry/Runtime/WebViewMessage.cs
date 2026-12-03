#nullable enable
using System;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace UnityWry
{
    public delegate void WebViewMessageHandler(WebViewMessage message);
    public delegate void JsonPayloadHandler(ReadOnlySpan<char> json);

    /// <summary>Borrowed text from the page, valid during the receiving callback.</summary>
    public readonly ref struct WebViewMessage
    {
        private const string Prefix = "\u001euw:";
        internal ReadOnlyMemory<char> TypeKey { get; }
        public ReadOnlySpan<char> Raw { get; }
        public ReadOnlySpan<char> Type => TypeKey.Span;
        public ReadOnlySpan<char> Data { get; }
        public bool IsTyped => !TypeKey.IsEmpty;

        private WebViewMessage(ReadOnlySpan<char> raw, ReadOnlyMemory<char> type = default, ReadOnlySpan<char> data = default)
        {
            Raw = raw;
            TypeKey = type;
            Data = data;
        }

        public T As<T>() => IsTyped ? Json.Deserialize<T>(Data) : throw new InvalidOperationException("Raw messages have no JSON payload.");

        public override string ToString() => IsTyped ? string.Concat(Type.ToString(), ": ", Data.ToString()) : Raw.ToString();

        // The browser host wraps entries in a bridge call that carries the view's
        // receive token. Each entry is a ["type", "json"] array literal with a trailing comma.
        internal static void AppendEntry(StringBuilder builder, string type, ReadOnlySpan<char> json)
        {
            ValidateType(type);
            builder.Append('[');
            Json.AppendString(builder, type.AsSpan());
            builder.Append(',');
            Json.AppendString(builder, json);
            builder.Append("],");
        }

        internal static void ValidateType(string type)
        {
            if (string.IsNullOrEmpty(type)) throw new ArgumentException("Expected a nonempty message type.", nameof(type));
        }

        internal static WebViewMessage Parse(ReadOnlyMemory<char> frame, ref char[] scratch)
        {
            var raw = frame.Span;
            if (raw.StartsWith(Prefix.AsSpan(), StringComparison.Ordinal))
            {
                var body = frame.Slice(Prefix.Length);
                int end = body.Span.IndexOf('\n');
                if (end >= 0 && end < body.Length - 1)
                {
                    var literal = end == 0 ? body.Slice(1) : body.Slice(0, end);
                    if (literal.Length >= 2 && literal.Span[0] == '"' && literal.Span[literal.Length - 1] == '"' &&
                        Json.TryUnquote(literal, ref scratch, out var decoded))
                    {
                        if (end == 0) return new WebViewMessage(decoded.Span);
                        if (!decoded.IsEmpty) return new WebViewMessage(raw, decoded, body.Span.Slice(end + 1));
                    }
                }
            }
            return new WebViewMessage(raw);
        }
    }

    /// <summary>Small JSON helpers that avoid a dependency on a JSON library.</summary>
    public static partial class Json
    {
        [Serializable]
        private sealed class ArrayPayload<T> { public T items = default!; }

        private static class Payload<T>
        {
            internal static readonly Type Type = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
            internal static readonly bool Collection = (Type.IsArray && Type.GetArrayRank() == 1) ||
                (Type.IsGenericType && Type.GetGenericTypeDefinition() == typeof(System.Collections.Generic.List<>));
        }

        // Mono has no span-based String.Concat. Fill the final string directly.
        internal static unsafe string Wrap(string prefix, ReadOnlySpan<char> value, string suffix)
        {
            fixed (char* chars = value)
            {
                var state = (prefix, address: (IntPtr)chars, length: value.Length, suffix);
                return string.Create(checked(prefix.Length + value.Length + suffix.Length), state, static (dest, parts) =>
                {
                    parts.prefix.AsSpan().CopyTo(dest);
                    new ReadOnlySpan<char>((void*)parts.address, parts.length).CopyTo(dest.Slice(parts.prefix.Length));
                    parts.suffix.AsSpan().CopyTo(dest.Slice(parts.prefix.Length + parts.length));
                });
            }
        }

        internal static T Deserialize<T>(ReadOnlySpan<char> json)
        {
            Type type = Payload<T>.Type;
            if (json.SequenceEqual("null".AsSpan()) && default(T) is null) return default!;
            if (json.Length > 0)
            {
                if (json[0] == '"' && type == typeof(char))
                {
                    string character = Deserialize<string>(json);
                    if (character.Length == 1) return (T)(object)character[0];
                }
                if (json[0] == '"' && type == typeof(string) && json.Length >= 2 && json[json.Length - 1] == '"')
                {
                    var inner = json.Slice(1, json.Length - 2);
                    if (inner.IndexOf('\\') < 0) return (T)(object)inner.ToString();
                    char[] buffer = System.Buffers.ArrayPool<char>.Shared.Rent(inner.Length);
                    try
                    {
                        if (TryUnescape(inner, buffer, out int length)) return (T)(object)new string(buffer, 0, length);
                    }
                    finally { System.Buffers.ArrayPool<char>.Shared.Return(buffer); }
                }
                if (type == typeof(bool))
                {
                    if (json.SequenceEqual("true".AsSpan())) return (T)(object)true;
                    if (json.SequenceEqual("false".AsSpan())) return (T)(object)false;
                }
                if (json[0] == '-' || (json[0] >= '0' && json[0] <= '9'))
                {
                    if (type.IsEnum)
                        return (T)Enum.ToObject(type, Convert.ChangeType(json.ToString(), Enum.GetUnderlyingType(type), CultureInfo.InvariantCulture));
                    if ((type.IsPrimitive && type != typeof(bool) && type != typeof(char)) || type == typeof(decimal))
                        return (T)Convert.ChangeType(json.ToString(), type, CultureInfo.InvariantCulture);
                }
                if (json[0] == '[' && Payload<T>.Collection)
                    return JsonUtility.FromJson<ArrayPayload<T>>(Json.Wrap("{\"items\":", json, "}")).items;
                if (json[0] == '{' && !type.IsPrimitive && !type.IsEnum && type != typeof(string) &&
                    type != typeof(decimal) && !Payload<T>.Collection)
                    return JsonUtility.FromJson<T>(json.ToString());
            }
            throw new FormatException($"Cannot read this JSON payload as {typeof(T).Name}.");
        }

        /// <summary>
        /// Serializes strings, characters, numbers, booleans, and numeric enums as JSON
        /// literals. Arrays, lists, and serializable objects use <see cref="JsonUtility"/>.
        /// </summary>
        /// <exception cref="NotSupportedException">Unity cannot serialize the supplied type.</exception>
        public static string Serialize<T>(T value) => value switch
        {
            null => "null",
            string s => String(s),
            char c => String(c.ToString()),
            bool b => b ? "true" : "false",
            Enum e => e.ToString("D"),
            float f when float.IsFinite(f) => f.ToString("R", CultureInfo.InvariantCulture),
            double d when double.IsFinite(d) => d.ToString("R", CultureInfo.InvariantCulture),
            float or double => throw new ArgumentOutOfRangeException(nameof(value), "JSON numbers must be finite."),
            IFormattable n when value is int or long or short or byte or uint or ulong or ushort or sbyte or decimal
                => n.ToString(null, CultureInfo.InvariantCulture),
            _ when Payload<T>.Collection => SerializeCollection(value),
            _ => SerializeObject(value),
        };

        private static string SerializeObject(object value)
        {
            Type type = value.GetType();
            if ((!type.IsSerializable && value is not MonoBehaviour && value is not ScriptableObject) ||
                type.IsArray || value is System.Collections.IDictionary)
                throw new NotSupportedException($"JsonUtility cannot serialize {type.Name}.");

            string json = SerializeUnityValue(value);
            if (json == "{}")
            {
                const System.Reflection.BindingFlags fields = System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.DeclaredOnly;
                for (Type? current = type; current != null; current = current.BaseType)
                    if (current.GetFields(fields).Length != 0)
                        throw new NotSupportedException($"JsonUtility serialized no fields of {type.Name}.");
            }
            return json;
        }

        private static string SerializeUnityValue(object value)
        {
            string json = JsonUtility.ToJson(value);
            // JsonUtility writes bare NaN and Infinity tokens in DTOs and collections.
            if (!json.Contains("NaN") && !json.Contains("Infinity")) return json;
            bool inString = false;
            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];
                if (inString && c == '\\') i++;
                else if (c == '"') inString = !inString;
                else if (!inString && (c == 'N' || c == 'I'))
                    throw new ArgumentOutOfRangeException(nameof(value), "JSON numbers must be finite.");
            }
            return json;
        }

        private static string SerializeCollection<T>(T value)
        {
            const string prefix = "{\"items\":";
            string wrapped = SerializeUnityValue(new ArrayPayload<T> { items = value });
            if (!wrapped.StartsWith(prefix + "[", StringComparison.Ordinal))
                throw new NotSupportedException($"JsonUtility cannot serialize {typeof(T).Name}.");
            return wrapped.Substring(prefix.Length, wrapped.Length - prefix.Length - 1);
        }

        internal static bool TryUnquote(ReadOnlyMemory<char> literal, ref char[] scratch, out ReadOnlyMemory<char> value)
        {
            value = literal.Slice(1, literal.Length - 2);
            if (value.Span.IndexOf('\\') < 0) return true;
            if (scratch.Length < value.Length) scratch = new char[value.Length];
            if (!TryUnescape(value.Span, scratch, out int length)) return false;
            value = scratch.AsMemory(0, length);
            return true;
        }

        private static bool TryUnescape(ReadOnlySpan<char> text, Span<char> buffer, out int written)
        {
            written = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\\')
                {
                    if (++i >= text.Length) return false;
                    switch (text[i])
                    {
                        case 'n': c = '\n'; break;
                        case 'r': c = '\r'; break;
                        case 't': c = '\t'; break;
                        case 'b': c = '\b'; break;
                        case 'f': c = '\f'; break;
                        case '"': case '/': case '\\': c = text[i]; break;
                        case 'u':
                            if (i + 4 >= text.Length || !ushort.TryParse(text.Slice(i + 1, 4),
                                NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort code)) return false;
                            c = (char)code;
                            i += 4;
                            break;
                        default: return false;
                    }
                }
                buffer[written++] = c;
            }
            return true;
        }
    }
}
