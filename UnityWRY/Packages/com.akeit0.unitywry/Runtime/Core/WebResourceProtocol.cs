#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
#if UNITY_5_3_OR_NEWER
using WireField = UnityEngine.SerializeField;
#else
using WireField = System.Runtime.Serialization.DataMemberAttribute;
#endif

namespace UnityWry
{
    /// <summary>A private browser origin served by the host. Assign it to Options.ResourceProtocol before opening the view.</summary>
    public sealed class WebResourceProtocol
    {
        private readonly Action<WebResourceRequest, WebResourceResponder> _handler;
        internal string Host { get; } = Guid.NewGuid().ToString("N") + ".localhost";

        /// <summary>The platform's fetchable resource URL, including a trailing slash.</summary>
        public string BaseUrl => RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? "http://unitywry-data." + Host + "/"
            : "unitywry-data://" + Host + "/";

        public WebResourceProtocol(Action<WebResourceRequest, WebResourceResponder> handler) =>
            _handler = handler ?? throw new ArgumentNullException(nameof(handler));

        internal WebResourceRequests Bind(ResourceReply reply) => new WebResourceRequests(_handler, reply);
    }

    // A protocol can be shared by several views. Each native session numbers its own requests.
    internal sealed class WebResourceRequests
    {
        internal const uint RequestEvent = 9;
        internal const uint ExpiredEvent = 11;
        private readonly Action<WebResourceRequest, WebResourceResponder> _handler;
        private readonly ResourceReply _submit;
        private readonly ResourceReply _reply;
        private readonly Dictionary<ulong, WebResourceResponder> _pending = new Dictionary<ulong, WebResourceResponder>();

        internal WebResourceRequests(Action<WebResourceRequest, WebResourceResponder> handler, ResourceReply submit)
        {
            _handler = handler;
            _submit = submit;
            _reply = Reply;
        }

        private ResourceReplyResult Reply(ulong id, ushort status, string mime, string? headersJson, ReadOnlySpan<byte> body)
        {
            var result = _submit(id, status, mime, headersJson, body);
            if (result != ResourceReplyResult.QueueFull) _pending.Remove(id);
            return result;
        }

        internal void Expire(ulong id)
        {
            if (_pending.Remove(id, out var responder)) responder.Cancel();
        }

        internal void Close()
        {
            var requests = new List<WebResourceResponder>(_pending.Values);
            _pending.Clear();
            foreach (var request in requests) request.Cancel();
        }

        internal void Dispatch(string payload)
        {
            var request = BrowserHost.ParseResourceRequest(payload);
            var responder = new WebResourceResponder(request.Id, _reply);
            _pending.Add(request.Id, responder);
            request.CancellationToken = responder.Token;
            try
            {
                request.DecodeBody();
                _handler(request, responder);
            }
            catch (Exception error)
            {
                BrowserHost.LogException(error);
                responder.Respond(500, "text/plain", ReadOnlySpan<byte>.Empty);
            }
        }
    }

    /// <summary>An owned request. Path and Query retain URL escaping. Query omits the leading question mark.</summary>
    [Serializable, DataContract]
    public sealed class WebResourceRequest
    {
        // Created by the event parser.
        internal WebResourceRequest() { }

        [WireField] private ulong id = 0;
        [WireField] private string method = string.Empty;
        [WireField] private string path = string.Empty;
        [WireField] private string query = string.Empty;
        [WireField] private WebResourceHeader[] headers = Array.Empty<WebResourceHeader>();
        [WireField] private string body = string.Empty;

        internal ulong Id => id;
        public string Method => method;
        public string Path => path;
        public string Query => query;
        public IReadOnlyList<WebResourceHeader> Headers => headers;
        public ReadOnlyMemory<byte> Body { get; private set; }
        /// <summary>Canceled on the browser's UI thread when this unanswered request expires or its view closes.</summary>
        public CancellationToken CancellationToken { get; internal set; }

        internal void DecodeBody()
        {
            Body = Convert.FromBase64String(body);
            body = string.Empty;
        }
    }

    [Serializable, DataContract]
    public struct WebResourceHeader
    {
#pragma warning disable CS0649 // The wire serializer fills these fields.
        [WireField] private string name;
        [WireField] private string value;
#pragma warning restore CS0649
        public string Name => name;
        public string Value => value;
    }

    internal enum ResourceReplyResult { Submitted, QueueFull, Ended }
    internal delegate ResourceReplyResult ResourceReply(ulong id, ushort status, string contentType, string? headersJson, ReadOnlySpan<byte> body);

    /// <summary>Replies to one browser request on the browser's UI thread. May be retained for asynchronous asset loading.</summary>
    public sealed class WebResourceResponder
    {
        private readonly ulong _id;
        private readonly int _thread = Thread.CurrentThread.ManagedThreadId;
        private ResourceReply? _reply;
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        internal CancellationToken Token { get; }

        internal WebResourceResponder(ulong id, ResourceReply reply)
        {
            _id = id;
            Token = _cancellation.Token;
            _reply = reply;
        }

        internal void Cancel()
        {
            if (Token.IsCancellationRequested) return;
            _reply = null;
            try { _cancellation.Cancel(); }
            catch (AggregateException error) { BrowserHost.LogException(error); }
            finally { _cancellation.Dispose(); }
        }

        /// <summary>Submits status, MIME type, and bytes. The supplied buffer may be reused immediately.</summary>
        public bool Respond(int statusCode, string contentType, ReadOnlySpan<byte> body,
            IReadOnlyDictionary<string, string>? headers = null)
        {
            if (Thread.CurrentThread.ManagedThreadId != _thread)
                throw new InvalidOperationException("Reply on the browser's UI thread.");
            var reply = _reply;
            if (reply == null) return false;
            if (statusCode < 200 || statusCode > 599) throw new ArgumentOutOfRangeException(nameof(statusCode));
            if (body.Length > 16 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(body));
            if (string.IsNullOrWhiteSpace(contentType)) throw new ArgumentException("Expected a MIME type.", nameof(contentType));
            foreach (char c in contentType)
                if (c < ' ' || c > '~') throw new ArgumentException("Expected an ASCII MIME type.", nameof(contentType));
            string? headersJson = WebHeaders.Encode(headers);
            _reply = null;
            var result = reply(_id, (ushort)statusCode, contentType, headersJson, body);
            if (result == ResourceReplyResult.Submitted) _cancellation.Dispose();
            else if (result == ResourceReplyResult.Ended) Cancel();
            else if (!Token.IsCancellationRequested) _reply = reply;
            return result == ResourceReplyResult.Submitted;
        }

        public bool RespondText(string text, string contentType = "text/plain; charset=utf-8", int statusCode = 200,
            IReadOnlyDictionary<string, string>? headers = null) =>
            Respond(statusCode, contentType, Encoding.UTF8.GetBytes(text), headers);
    }
}
