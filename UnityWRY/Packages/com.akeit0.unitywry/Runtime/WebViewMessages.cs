#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace UnityWry
{
    /// <summary>Typed page messaging shared by runtime WebViews and Editor elements.</summary>
    public sealed class WebViewMessages
    {
        private readonly Func<bool> _canSend;
        private readonly Func<string, bool> _deliver;
        private readonly Dictionary<ReadOnlyMemory<char>, WebViewMessageHandler> _handlers =
            new Dictionary<ReadOnlyMemory<char>, WebViewMessageHandler>(new NameComparer());
        private char[] _scratch = Array.Empty<char>();
        private readonly StringBuilder _entry = new StringBuilder();

        internal WebViewMessages(Func<bool> canSend, Func<string, bool> deliver)
        {
            _canSend = canSend;
            _deliver = deliver;
        }

        /// <summary>Observes raw and typed messages. Raw text is available through WebViewMessage.Raw.</summary>
        public event WebViewMessageHandler? Received;

        public bool Send(string type) => SendJson(type, "null");
        public bool Send<T>(string type, T payload) => _canSend() && DeliverJson(type, Json.Serialize(payload));
        public bool SendJson(string type, ReadOnlySpan<char> json) => _canSend() && DeliverJson(type, json);

        private bool DeliverJson(string type, ReadOnlySpan<char> json)
        {
            _entry.Clear();
            WebViewMessage.AppendEntry(_entry, type, json);
            return _deliver(_entry.ToString());
        }

        public bool SendBatch(WebViewMessageBatch batch)
        {
            if (batch == null) throw new ArgumentNullException(nameof(batch));
            return _canSend() && (batch.Count == 0 || _deliver(batch.Entries));
        }

        /// <summary>Receives a named signal, ignoring its payload. Dispose the returned handle to unsubscribe.</summary>
        public IDisposable Subscribe(string type, Action handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            return new Subscription(this, type, _ => handler());
        }

        /// <summary>Decodes each matching payload into T. Subscriptions survive closing and reopening a view.</summary>
        public IDisposable Subscribe<T>(string type, Action<T> handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            return new Subscription(this, type, message => handler(message.As<T>()));
        }

        /// <summary>Receives the JSON directly from the frame during the callback.</summary>
        public IDisposable SubscribeJson(string type, JsonPayloadHandler handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            return new Subscription(this, type, message => handler(message.Data));
        }

        internal bool HasListeners => Received != null || _handlers.Count != 0;

        internal void Dispatch(ReadOnlyMemory<char> frame, WebViewMessageHandler? trace = null)
        {
            // A nested dispatch must not overwrite an outer handler's decoded text.
            var scratch = _scratch;
            _scratch = Array.Empty<char>();
            try
            {
                var message = WebViewMessage.Parse(frame, ref scratch);
                trace?.Invoke(message);
                try { Received?.Invoke(message); }
                catch (Exception error) { Debug.LogException(error); }
                if (message.IsTyped && _handlers.TryGetValue(message.TypeKey, out var handler))
                    handler(message);
            }
            finally
            {
                if (scratch.Length >= _scratch.Length) _scratch = scratch;
            }
        }

        private sealed class NameComparer : IEqualityComparer<ReadOnlyMemory<char>>
        {
            public bool Equals(ReadOnlyMemory<char> x, ReadOnlyMemory<char> y) => x.Span.SequenceEqual(y.Span);
            public int GetHashCode(ReadOnlyMemory<char> name)
            {
                uint hash = 2166136261;
                foreach (char c in name.Span) hash = unchecked((hash ^ c) * 16777619);
                return unchecked((int)hash);
            }
        }

        private sealed class Subscription : IDisposable
        {
            private readonly ReadOnlyMemory<char> _type;
            private WebViewMessages? _owner;
            private WebViewMessageHandler? _handler;

            internal Subscription(WebViewMessages owner, string type, WebViewMessageHandler handler)
            {
                WebViewMessage.ValidateType(type);
                _owner = owner;
                _type = type.AsMemory();
                _handler = handler;
                owner._handlers.TryGetValue(_type, out var existing);
                owner._handlers[_type] = existing + Invoke;
            }

            private void Invoke(WebViewMessage message)
            {
                try { _handler?.Invoke(message); }
                catch (Exception error) { Debug.LogException(error); }
            }

            public void Dispose()
            {
                if (_owner == null) return;
                var remaining = _owner._handlers[_type] - Invoke;
                if (remaining == null) _owner._handlers.Remove(_type);
                else _owner._handlers[_type] = remaining;
                _handler = null;
                _owner = null;
            }
        }
    }
}
