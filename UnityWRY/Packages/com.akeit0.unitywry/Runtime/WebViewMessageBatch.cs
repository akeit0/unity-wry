#nullable enable
using System;
using System.Text;

namespace UnityWry
{
    /// <summary>Collects messages for <see cref="WebViewMessages.SendBatch"/> in insertion order.
    /// Payloads are serialized when added. Sending leaves the batch available for reuse.</summary>
    public sealed class WebViewMessageBatch
    {
        private readonly StringBuilder _entries = new StringBuilder();
        private string? _snapshot;

        public int Count { get; private set; }

        /// <summary>Adds a message with a JSON null payload.</summary>
        public void Add(string type) => AddJson(type, "null");

        /// <summary>Adds a payload using the same serialization as <see cref="WebViewMessages.Send{T}"/>.</summary>
        public void Add<T>(string type, T payload) => AddJson(type, Json.Serialize(payload));

        /// <summary>Adds a payload supplied as a complete JSON value.</summary>
        public void AddJson(string type, ReadOnlySpan<char> json)
        {
            WebViewMessage.AppendEntry(_entries, type, json);
            Count++;
            _snapshot = null;
        }

        public void Clear()
        {
            _entries.Clear();
            Count = 0;
            _snapshot = null;
        }

        internal string Entries => _snapshot ??= _entries.ToString();
    }
}
