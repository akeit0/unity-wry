#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace UnityWry
{
    /// <summary>A main-document navigation that failed in the browser engine.</summary>
    [Serializable]
    public sealed class WebLoadError
    {
        // Created by the event parser.
        internal WebLoadError() { }

        [SerializeField] private string url = string.Empty;
        [SerializeField] private string message = string.Empty;
        public string Url => url;
        public string Message => message;
    }

    // Owns messages queued for the document in one open browser.
    internal sealed class WebViewDocument
    {
        private const int MaxPendingCharacters = 4 * 1024 * 1024;
        private readonly Func<string, bool> _eval;
        private readonly List<string> _pending = new List<string>();
        private int _pendingCharacters;
        private readonly bool _hasNavigationPredicate;
        private bool _awaitingStart;
        private bool _receivedStart;
        private bool _hasObservedUrl;
        private static long _nextDocumentId;
        private WebViewRequests? _requests;
        internal ulong Id { get; private set; } = NextDocumentId();
        internal bool BridgeEnabled { get; }
        internal WebNavigationPolicy? NavigationPolicy { get; }

        private static ulong NextDocumentId() => unchecked((ulong)Interlocked.Increment(ref _nextDocumentId));

        internal WebViewDocument(string? initialUrl, Func<string, bool> eval, bool bridgeEnabled = true, WebNavigationPolicy? navigationPolicy = null, bool hasNavigationPredicate = false)
        {
            Url = initialUrl ?? string.Empty;
            _eval = eval;
            BridgeEnabled = bridgeEnabled;
            NavigationPolicy = navigationPolicy;
            _hasNavigationPredicate = hasNavigationPredicate;
        }

        internal string Url { get; private set; }
        internal string Title { get; private set; } = string.Empty;
        // The browser reports the main response's status just before the load finishes.
        private int _responseStatus;
        internal int HttpStatusCode { get; private set; }
        internal WebLoadError? LastLoadError { get; private set; }
        internal bool IsLoading { get; private set; } = true;
        internal string? History { get; set; }
        internal bool CanGoBack => History is "back" or "both";
        internal bool CanGoForward => History is "forward" or "both";

        // Apply the browser event before notifying any owner. Stale finishes and duplicate
        // locations are suppressed. Async replies complete their task directly.
        internal bool Apply(WebViewEventKind kind, string value)
        {
            switch (kind)
            {
                case WebViewEventKind.DocumentResult: CompleteRequest(value); return false;
                case WebViewEventKind.NavigationBlocked:
                    if (_hasNavigationPredicate && (_awaitingStart || !_receivedStart) && NavigationPolicy?.Allows(value) != false)
                    {
                        _awaitingStart = false;
                        IsLoading = false;
                        ClearPending();
                        RunWaiting(canceled: true);
                        if (!_receivedStart && !_hasObservedUrl) Url = string.Empty;
                    }
                    break;
                case WebViewEventKind.LoadStarted: Started(value); break;
                case WebViewEventKind.LoadFinished: return Finished(value);
                case WebViewEventKind.LoadFailed: Failed(value); break;
                case WebViewEventKind.UrlChanged: return ObserveUrl(value);
                case WebViewEventKind.HistoryChanged: History = value; break;
                case WebViewEventKind.TitleChanged: Title = value; break;
                case WebViewEventKind.HttpStatus:
                    int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _responseStatus);
                    return false;
                case WebViewEventKind.ProcessFailed:
                    if (WebProcessFailures.Parse(value) is not { } failure) return false;
                    if (failure != WebProcessFailure.ContentUnresponsive) ProcessEnded();
                    break;
            }
            return true;
        }

        internal bool ObserveUrl(string url)
        {
            if (_hasObservedUrl && Url == url) return false;
            _hasObservedUrl = true;
            Url = url;
            return true;
        }

        internal bool Deliver(string script)
        {
            if (LastLoadError != null) return false;
            if (!IsLoading) return _eval(script);
            if (script.Length > MaxPendingCharacters - _pendingCharacters) return false;
            _pending.Add(script);
            _pendingCharacters += script.Length;
            return true;
        }

        // The native backend has validated the bytes. Most navigation only needs a state change.
        internal void RequestedUtf8(ReadOnlySpan<byte> url)
        {
            int hash = Url.Length == 0 ? -1 : url.IndexOf((byte)'#');
            if (hash < 0)
            {
                Requested(null);
                return;
            }

            // Browser URL events own the displayed address. If only the fragment changed,
            // the document stays ready and there is no managed URL to update.
            if (_hasObservedUrl && HasSameAsciiBase(url.Slice(0, hash))) return;
            Requested(Encoding.UTF8.GetString(url));
        }

        private bool HasSameAsciiBase(ReadOnlySpan<byte> address)
        {
            int hash = Url.IndexOf('#');
            if (address.Length == 0 || address.Length != (hash < 0 ? Url.Length : hash)) return false;
            for (int i = 0; i < address.Length; i++)
                if (address[i] > 0x7f || address[i] != Url[i]) return false;
            return true;
        }

        internal void Requested(string? url)
        {
            // Same-document fragment navigation can complete without load events.
            if (url != null && url.IndexOf('#') >= 0)
            {
                // A local page opens from its folder's site under the address the browser reports.
                url = LocalSite.BrowserUrl(url) ?? url;
                if (Uri.TryCreate(Url, UriKind.Absolute, out var current) &&
                    Uri.TryCreate(url, UriKind.Absolute, out var next) && current.Equals(next))
                {
                    if (!_hasObservedUrl) Url = url;
                    return;
                }
            }

            ReplaceDocument(changeId: !_hasNavigationPredicate);
            _awaitingStart = true;
            IsLoading = true;
        }

        internal void Started(string url)
        {
            // The browser can replace a loading document without a Unity navigation request.
            // Keep early sends for the initial or explicitly requested document.
            if (_awaitingStart && _hasNavigationPredicate) Id = NextDocumentId();
            if (!_awaitingStart && (_receivedStart || !IsLoading)) ReplaceDocument();
            LastLoadError = null;
            HttpStatusCode = _responseStatus = 0;
            _receivedStart = true;
            _awaitingStart = false;
            IsLoading = true;
            if (!_hasObservedUrl) Url = url;
        }

        private void ReplaceDocument(bool changeId = true)
        {
            LastLoadError = null;
            if (changeId) Id = NextDocumentId();
            CancelRequests();
            ClearPending();
        }

        internal void CancelRequests()
        {
            _requests?.Cancel();
            RunWaiting(canceled: true);
        }
        internal void CompleteRequest(string payload) => _requests?.Complete(payload);

        internal async Task<string> EvalJsonAsync(string expression, Func<ulong, string, bool> submit, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(expression) || expression.IndexOf('\0') >= 0)
                throw new ArgumentException("Expected a nonempty JavaScript expression without NUL characters.", nameof(expression));

            return await RequestAsync(id => submit(id, expression), token).ConfigureAwait(false);
        }

        internal async Task<byte[]> CapturePngAsync(Func<ulong, bool> submit, CancellationToken token) =>
            Convert.FromBase64String(await RequestAsync(submit, token).ConfigureAwait(false));

        // Requests made while a page loads are submitted when it finishes, on the main thread
        // that applies the load event. Awaiting the load instead could resume on the thread pool.
        private List<Action<bool>>? _waiting;

        private Task<string> RequestAsync(Func<ulong, bool> submit, CancellationToken token)
        {
            if (token.IsCancellationRequested) return Task.FromCanceled<string>(token);
            if (!IsLoading) return Submit(submit, token);
            var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var registration = token.Register(() => result.TrySetCanceled(token));
            (_waiting ??= new List<Action<bool>>()).Add(canceled =>
            {
                registration.Dispose();
                if (result.Task.IsCompleted) return;
                if (canceled)
                {
                    result.TrySetCanceled();
                    return;
                }
                Submit(submit, token).ContinueWith(run =>
                {
                    if (run.IsCanceled) result.TrySetCanceled();
                    else if (run.IsFaulted) result.TrySetException(run.Exception!.InnerExceptions);
                    else result.TrySetResult(run.Result);
                }, TaskContinuationOptions.ExecuteSynchronously);
            });
            return result.Task;
        }

        private Task<string> Submit(Func<ulong, bool> submit, CancellationToken token)
        {
            if (LastLoadError != null) return Task.FromException<string>(new InvalidOperationException(LastLoadError.Message));
            try { return (_requests ??= new WebViewRequests()).RunAsync(submit, token); }
            catch (Exception error) { return Task.FromException<string>(error); }
        }

        private void RunWaiting(bool canceled)
        {
            var waiting = _waiting;
            if (waiting == null) return;
            _waiting = null;
            foreach (var resume in waiting) resume(canceled);
        }

        private void Ready() => RunWaiting(canceled: false);

        private void ClearPending()
        {
            _pending.Clear();
            _pendingCharacters = 0;
        }

        internal WebLoadError Failed(string payload)
        {
            var error = JsonUtility.FromJson<WebLoadError>(payload);
            IsLoading = false;
            _awaitingStart = false;
            HttpStatusCode = _responseStatus = 0;
            ClearPending();
            _requests?.Cancel();
            LastLoadError = error;
            Ready();
            return error;
        }

        // The page's process is gone. Its scripts and pending results will not run.
        private void ProcessEnded()
        {
            IsLoading = false;
            _awaitingStart = false;
            _responseStatus = 0;
            ClearPending();
            CancelRequests();
        }

        internal bool Finished(string url)
        {
            if (_awaitingStart || LastLoadError != null)
            {
                _responseStatus = 0;
                return false;
            }
            IsLoading = false;
            HttpStatusCode = _responseStatus;
            _responseStatus = 0;
            // A page may already have changed its route while this document was loading.
            if (!_hasObservedUrl) Url = url;
            if (_pending.Count > 0)
            {
                string entries = string.Concat(_pending);
                ClearPending();
                if (!_eval(entries)) Debug.LogWarning("[UnityWRY] Could not deliver queued messages after the page loaded.");
            }
            Ready();
            return true;
        }
    }
}
