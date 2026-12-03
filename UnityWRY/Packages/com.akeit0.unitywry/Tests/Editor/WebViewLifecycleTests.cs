#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;

namespace UnityWry.Tests
{
    public sealed class WebViewLifecycleTests
    {
        private readonly RecordingBackend _backend = new RecordingBackend();
        private WebViewBackendFactory? _originalFactory;
        private Action<string?>? _closed;
        private WebView _view = null!;
        private bool _createdWithHtml;
        private bool _createdWithFocus;
        private string? _createdSource;
        private string? _createdHeaders;

        [SetUp]
        public void SetUp()
        {
            _originalFactory = WebViewSession.EditorFactory;
            WebViewSession.EditorFactory = (source, isHtml, _, options, headersJson, closed) =>
            {
                _closed = closed;
                _createdWithHtml = isHtml;
                _createdWithFocus = options.FocusOnCreate;
                _createdHeaders = headersJson;
                _createdSource = source;
                return (_backend, null);
            };
            _view = new GameObject("WebView test").AddComponent<WebView>();
            _view.InitialHtml = "<title>First</title>";
        }

        [TearDown]
        public void TearDown()
        {
            _view.Close();
            UnityEngine.Object.DestroyImmediate(_view.gameObject);
            WebViewSession.EditorFactory = _originalFactory;
            _backend.Scripts.Clear();
        }

        [Test]
        public void PermissionsReflectTheActiveBackendAndReportTheNativeDecision()
        {
            Assert.AreEqual(WebPermissionKind.None, _view.SupportedPermissions);
            Assert.Throws<ArgumentException>(() => new WebPermissionPolicy(WebPermissionKind.Camera, WebPermissionKind.Camera));
            _view.Options.PermissionPolicy = new WebPermissionPolicy(deny: WebPermissionKind.Camera);
            Assert.IsTrue(_view.Open());
            Assert.AreEqual(WebPermissionKind.Camera | WebPermissionKind.Microphone, _view.SupportedPermissions);
            WebPermissionRequest? observed = null;
            _view.PermissionRequested += request => observed = request;
            PageEvent(WebViewEventKind.PermissionRequested, "{\"kind\":1,\"decision\":2}");
            Assert.AreEqual(WebPermissionKind.Camera, observed!.Kind);
            Assert.AreEqual(WebPermissionDecision.Deny, observed.Decision);
            _view.Close();
            Assert.AreEqual(WebPermissionKind.None, _view.SupportedPermissions);
        }

        [Test]
        public void NavigationHeadersBelongToOneRequest()
        {
            var headers = new Dictionary<string, string> { ["X-App"] = "example" };
            Assert.IsTrue(_view.Navigate("https://example.test/start", headers));
            Assert.AreEqual("https://example.test/start", _view.Url);
            Assert.AreEqual("{\"X-App\":\"example\"}", _createdHeaders);
            Assert.IsTrue(_view.Navigate("https://example.test/second", headers));
            Assert.AreEqual(_createdHeaders, _backend.HeadersJson);
            Assert.IsTrue(_view.Navigate("https://example.test/third"));
            Assert.IsNull(_backend.HeadersJson);
            _view.Close();
            Assert.IsTrue(_view.Open());
            Assert.IsNull(_createdHeaders);
        }

        [Test]
        public void BlockedInitialNavigationReportsAnOpenError()
        {
            const string blockedUrl = "https://outside.example.test/page";
            const string allowedUrl = "https://inside.example.test/page";
            _view.InitialHtml = string.Empty;
            _view.InitialUrl = blockedUrl;
            _view.Options.NavigationPolicy = new WebNavigationPolicy("https://inside.example.test");
            string? reportedUrl = null;
            _view.NavigationBlocked += url => reportedUrl = url;

            Assert.IsFalse(_view.Open());
            Assert.AreEqual(blockedUrl, reportedUrl);
            StringAssert.Contains(blockedUrl, _view.LastError);
            Assert.IsFalse(_view.IsOpen);

            _view.InitialUrl = allowedUrl;
            Assert.IsTrue(_view.Open());
            Assert.IsNull(_view.LastError);
        }

        [Test]
        public void FailedLoadDiscardsMessagesAndIgnoresLateFinish()
        {
            const string url = "https://example.test/document";
            Assert.IsTrue(_view.Navigate(url));
            Assert.IsTrue(_view.Messages.Send("old"));
            int finishes = 0;
            _view.LoadFinished += _ => finishes++;
            PageEvent(WebViewEventKind.LoadFailed, "{\"url\":\"https://example.test/document\",\"message\":\"TLS error\"}");
            PageEvent(WebViewEventKind.LoadFinished, url);
            Assert.AreEqual(0, finishes);
            Assert.AreEqual(url, _view.LastLoadError?.Url);
            Assert.IsFalse(_view.IsLoading);
            Assert.IsFalse(_view.Messages.Send("afterFailure"));
            Assert.IsTrue(_view.LoadHtml("<title>Next</title>"));
            PageEvent(WebViewEventKind.LoadStarted, "about:blank");
            PageEvent(WebViewEventKind.LoadFinished, "about:blank");
            Assert.IsEmpty(_backend.Scripts);
            Assert.AreEqual(1, finishes);
        }

        [Test]
        public void HttpStatusIsReadableWhenTheLoadFinishes()
        {
            const string url = "https://example.test/missing";
            Assert.IsTrue(_view.Navigate(url));
            int seen = -1;
            _view.LoadFinished += _ => seen = _view.HttpStatusCode;
            PageEvent(WebViewEventKind.LoadStarted, url);
            PageEvent(WebViewEventKind.HttpStatus, "404");
            Assert.AreEqual(0, _view.HttpStatusCode, "The status applies when the load finishes.");
            PageEvent(WebViewEventKind.LoadFinished, url);
            Assert.AreEqual(404, seen);
            Assert.IsNull(_view.LastLoadError);

            // A document without an HTTP response reports zero.
            Assert.IsTrue(_view.LoadHtml("<title>Inline</title>"));
            PageEvent(WebViewEventKind.LoadStarted, "about:blank");
            PageEvent(WebViewEventKind.LoadFinished, "about:blank");
            Assert.AreEqual(0, seen);

            Assert.IsTrue(_view.Navigate(url));
            PageEvent(WebViewEventKind.LoadStarted, url);
            PageEvent(WebViewEventKind.LoadFailed, "{\"url\":\"https://example.test/missing\",\"message\":\"offline\"}");
            Assert.AreEqual(0, _view.HttpStatusCode);
        }

        [Test]
        public void ContentProcessFailureCancelsPendingResults()
        {
            const string url = "https://example.test/page";
            Assert.IsTrue(_view.Navigate(url));
            PageEvent(WebViewEventKind.LoadStarted, url);
            PageEvent(WebViewEventKind.LoadFinished, url);
            var failures = new List<WebProcessFailure>();
            _view.ProcessFailed += failures.Add;
            var pending = _view.EvalJsonAsync("new Promise(() => {})");

            PageEvent(WebViewEventKind.ProcessFailed, "unresponsive");
            Assert.IsFalse(pending.IsCompleted, "A hung page may recover.");
            PageEvent(WebViewEventKind.ProcessFailed, "future-reason");
            PageEvent(WebViewEventKind.ProcessFailed, "terminated");
            CollectionAssert.AreEqual(new[] { WebProcessFailure.ContentUnresponsive, WebProcessFailure.ContentTerminated }, failures);
            AssertCanceled(pending);
            Assert.IsTrue(_view.IsOpen);
            Assert.IsFalse(_view.IsLoading);
        }

        [Test]
        public void TypedEventSubscriptionsSurviveReopening()
        {
            string? title = null;
            _view.TitleChanged += value => title = value;
            Assert.IsTrue(_view.Open());
            _view.Close();
            Assert.IsTrue(_view.Open());
            PageEvent(WebViewEventKind.TitleChanged, "Reopened");
            Assert.AreEqual("Reopened", title);
            Assert.AreEqual("Reopened", _view.Title);
        }

        [Test]
        public void HostFailureClosesBeforeNotificationAndCanBeRetried()
        {
            Assert.IsTrue(_view.Open());
            string? reported = null;
            _view.HostFailed += reason =>
            {
                Assert.IsFalse(_view.IsOpen);
                Assert.AreEqual(reason, _view.LastError);
                reported = reason;
                Assert.IsTrue(_view.Open());
            };
            PageEvent(WebViewEventKind.HistoryChanged, "back");
            int resets = 0;
            _view.HistoryChanged += () =>
            {
                Assert.IsFalse(_view.CanGoBack);
                resets++;
            };
            _closed!("Preview host exited");
            Assert.AreEqual(1, resets);
            Assert.AreEqual("Preview host exited", reported);
            Assert.IsTrue(_view.IsOpen);
            Assert.IsNull(_view.LastError);
        }

        [Test]
        public void NewWindowRequestLeavesTheCurrentDocumentOpen()
        {
            Assert.IsTrue(_view.Open());
            ulong document = _view.DocumentId;
            string? requested = null;
            _view.NewWindowRequested += url => requested = url;
            PageEvent(WebViewEventKind.NewWindowRequested, "https://example.test/help");
            Assert.AreEqual("https://example.test/help", requested);
            Assert.AreEqual(document, _view.DocumentId);
        }

        [Test]
        public void NavigationQueuesMessagesUntilTheDestinationFinishes()
        {
            const string destination = "https://example.test/next";
            Assert.IsTrue(_view.Open());
            PageEvent(WebViewEventKind.LoadStarted, "about:blank");
            PageEvent(WebViewEventKind.LoadFinished, "about:blank");
            Assert.IsTrue(_view.Navigate(Encoding.UTF8.GetBytes(destination)));
            Assert.IsTrue(_view.IsLoading);
            Assert.IsTrue(_view.Messages.Send("init"));
            PageEvent(WebViewEventKind.LoadFinished, "about:blank");
            Assert.IsEmpty(_backend.Scripts);
            PageEvent(WebViewEventKind.LoadStarted, destination);
            PageEvent(WebViewEventKind.LoadFinished, destination);
            Assert.That(_backend.Scripts, Has.Count.EqualTo(1));
            Assert.IsFalse(_view.IsLoading);
        }

        [Test]
        public void WebView2LocalFragmentKeepsTheCurrentDocumentReady()
        {
            // A local page opens from its folder's site, under the address the browser reports.
            string current = LocalSite.BrowserUrl("unitywry://file/C:/page/index.html")!;
            StringAssert.Contains("unitywry", current);
            Assert.IsTrue(_view.Open());
            PageEvent(WebViewEventKind.LoadStarted, current);
            PageEvent(WebViewEventKind.LoadFinished, current);
            foreach (string hash in new[] { "#section", "#section", "#next", "#" })
            {
                Assert.IsTrue(_view.Navigate(Encoding.UTF8.GetBytes("unitywry://file/C:/page/index.html" + hash)));
                Assert.AreEqual(current + hash, _view.Url);
                Assert.IsFalse(_view.IsLoading);
                Assert.IsTrue(_view.Messages.Send("refresh"));
            }
            Assert.That(_backend.Scripts, Has.Count.EqualTo(4));

            Assert.IsTrue(_view.Navigate(Encoding.UTF8.GetBytes("unitywry://file/C:/page/index.html")));
            Assert.IsTrue(_view.IsLoading);
            Assert.IsTrue(_view.Messages.Send("init"));
            Assert.That(_backend.Scripts, Has.Count.EqualTo(4));
            PageEvent(WebViewEventKind.LoadStarted, current);
            PageEvent(WebViewEventKind.LoadFinished, current);
            Assert.That(_backend.Scripts, Has.Count.EqualTo(5));
        }

        [Test]
        public void BrowserNavigationCancelsMessagesForTheSupersededPage()
        {
            Assert.IsTrue(_view.Open());
            PageEvent(WebViewEventKind.LoadStarted, "https://example.test/first");
            Assert.IsTrue(_view.Messages.Send("first"));
            PageEvent(WebViewEventKind.LoadStarted, "https://example.test/second");
            Assert.IsTrue(_view.Messages.Send("second"));
            PageEvent(WebViewEventKind.LoadFinished, "https://example.test/second");
            Assert.That(_backend.Scripts, Has.Count.EqualTo(1));
            Assert.That(_backend.Scripts[0], Does.Contain("second").And.Not.Contain("first"));
        }

        [Test]
        public void ObservedFragmentNavigationKeepsTheDocumentReady()
        {
            const string url = "https://example.test/page#first";
            var document = new WebViewDocument(null, _ => true);
            document.ObserveUrl(url);
            document.Finished(url);
            document.RequestedUtf8(Utf8Slice("https://example.test/page#next"));
            Assert.IsFalse(document.IsLoading);
            Assert.AreSame(url, document.Url);
            document.RequestedUtf8(Utf8Slice("https://example.test/other#next"));
            Assert.IsTrue(document.IsLoading);
        }

        [Test]
        public void EmptyHtmlOpensABlankDocumentAndCloseResetsState()
        {
            _view.InitialUrl = "https://example.test/previous";
            Assert.IsTrue(_view.LoadHtml(ReadOnlySpan<byte>.Empty));
            Assert.IsTrue(_createdWithHtml);
            Assert.IsEmpty(_createdSource);
            PageEvent(WebViewEventKind.TitleChanged, "Old title");
            _view.Close();
            Assert.IsFalse(_view.IsVisible);
            Assert.IsEmpty(_view.Title);
            Assert.IsEmpty(_view.Url);
        }

        [Test]
        public void Utf8SpansPassOnlyTheSpecifiedBytes()
        {
            Assert.IsTrue(_view.Open());
            const string url = "https://example.test/日本語";
            const string html = "<title>日本語</title>";
            const string script = "document.title = '日本語';";
            Assert.IsTrue(_view.Navigate(Utf8Slice(url)));
            Assert.AreEqual(url, _backend.Utf8Address);
            Assert.IsTrue(_view.LoadHtml(Utf8Slice(html)));
            Assert.AreEqual(html, _backend.Utf8Html);
            Assert.AreEqual("<title>First</title>", _view.InitialHtml);
            Assert.IsTrue(_view.Eval(Utf8Slice(script)));
            Assert.AreEqual(script, _backend.Scripts[0]);
            Assert.IsFalse(_view.LoadHtml(new byte[] { 0xFF }));
            Assert.AreEqual(html, _backend.Utf8Html);
            _view.Close();
            Assert.IsTrue(_view.LoadHtml(Utf8Slice(html)));
            Assert.AreEqual(html, _createdSource);
        }

        [Test]
        public void TextOverloadsPreserveSourceAndRejectEmbeddedNul()
        {
            Assert.IsFalse(_view.Eval("0"));
            const string html = "<title>日本語</title>";
            Assert.IsTrue(_view.LoadHtml(html));
            Assert.AreSame(html, _createdSource);
            Assert.IsTrue(_view.LoadHtml(string.Empty));
            Assert.AreEqual(string.Empty, _backend.Utf8Html);
            Assert.IsTrue(_view.Eval("document.title"));
            Assert.IsFalse(_view.Eval("x\0y"));
            Assert.IsFalse(_view.LoadHtml("x\0y"));
            Assert.That(_backend.Scripts, Is.EqualTo(new[] { "document.title" }));
        }

        [Test]
        public void EvaluationsAreMatchedToRequestsAndCanceledWithTheirDocument()
        {
            const string url = "https://example.test/page";
            _view.Options.DisableBridge = true;
            Assert.IsTrue(_view.Open());
            ulong first = _view.DocumentId;
            // A request made while the page loads runs when it finishes.
            ulong before = _backend.EvaluationId;
            var early = _view.EvalJsonAsync("0");
            Assert.IsFalse(early.IsCompleted);
            Assert.AreEqual(before, _backend.EvaluationId);
            PageEvent(WebViewEventKind.LoadStarted, url);
            PageEvent(WebViewEventKind.LoadFinished, url);
            Assert.AreNotEqual(before, _backend.EvaluationId);
            Assert.IsFalse(early.IsCompleted);
            Assert.IsFalse(_view.Messages.Send("hello"));
            var old = _view.EvalJsonAsync("1");
            ulong oldId = _backend.EvaluationId;
            var current = _view.EvalJsonAsync("2");
            PageEvent(WebViewEventKind.DocumentResult, _backend.EvaluationId + "\n{\"value\":\"2\"}");
            Assert.IsTrue(current.Wait(2000));
            Assert.AreEqual("2", current.Result);
            Assert.IsFalse(old.IsCompleted);
            Assert.IsTrue(_view.Navigate(url + "#section"));
            Assert.AreEqual(first, _view.DocumentId);

            Assert.IsTrue(_view.Reload());
            Assert.AreNotEqual(first, _view.DocumentId);
            AssertCanceled(old);
            AssertCanceled(early);
            PageEvent(WebViewEventKind.DocumentResult, oldId + "\n{\"value\":\"1\"}");
            ulong next = _view.DocumentId;
            PageEvent(WebViewEventKind.LoadStarted, url);
            PageEvent(WebViewEventKind.LoadFinished, url);
            Assert.AreEqual(next, _view.DocumentId);
            using var token = new CancellationTokenSource();
            var canceled = _view.EvalJsonAsync("3", token.Token);
            token.Cancel();
            AssertCanceled(canceled);
            var closing = _view.EvalJsonAsync("4");
            _view.Close();
            AssertCanceled(closing);
            Assert.AreEqual(0UL, _view.DocumentId);
            Assert.IsTrue(_view.Open());
            Assert.AreNotEqual(next, _view.DocumentId);
        }

        [Test]
        public void CookieRequestsSurviveNavigationAndCancelOnClose()
        {
            const string url = "https://example.test/app";
            Assert.IsTrue(_view.Open());
            var write = _view.Cookies.SetAsync(url, new WebCookie("lang", "ja"));
            ulong id = _backend.EvaluationId;
            Assert.IsTrue(_view.Navigate(url));
            PageEvent(WebViewEventKind.CookieResult, id + "\n{\"value\":\"null\"}");
            Assert.IsTrue(write.Wait(2000));
            var delete = _view.Cookies.DeleteAsync(url, "lang");
            _view.Close();
            AssertCanceled(delete);
        }

        [Test]
        public void ClickThroughKeepsTheViewVisibleAndResetsOnClose()
        {
            Assert.IsFalse(_view.SetClickThrough(true));
            Assert.IsTrue(_view.Open());
            Assert.IsTrue(_view.Focus());
            Assert.IsTrue(_view.HasKeyboardFocus);
            Assert.IsTrue(_view.SetClickThrough(true));
            Assert.IsTrue(_view.IsVisible);
            Assert.IsFalse(_view.HasKeyboardFocus);
            Assert.IsFalse(_view.Focus());
            _view.Close();
            Assert.IsFalse(_view.ClickThrough);
        }

        [Test]
        public void HitRegionsDecideWhereTheViewBlocksThePointer()
        {
            Assert.IsFalse(_view.SetHitRegions(new[] { new Rect(0, 0, 1, 1) }));
            Assert.IsTrue(_view.Open());
            RectInt b = _view.Bounds;
            Vector2 At(float x, float y) => new Vector2(b.x + x * b.width, Screen.height - (b.y + y * b.height));

            // The left half and a strip at the bottom right take the pointer.
            Assert.IsTrue(_view.SetHitRegions(new[] { new Rect(0, 0, .5f, 1), new Rect(.5f, .75f, .5f, .25f) }));
            CollectionAssert.AreEqual(new[] { 0f, 0f, .5f, 1f, .5f, .75f, .5f, .25f }, _backend.HitRegionQuads);
            Assert.AreEqual(2, _view.HitRegions!.Count);
            Assert.IsTrue(_view.BlocksPointerAt(At(.25f, .1f)));
            Assert.IsFalse(_view.BlocksPointerAt(At(.75f, .1f)), "Rows count from the top of the view.");
            Assert.IsTrue(_view.BlocksPointerAt(At(.75f, .9f)));

            Assert.IsTrue(_view.SetClickThrough(true));
            Assert.IsFalse(_view.BlocksPointerAt(At(.25f, .1f)), "Click-through takes precedence.");
            Assert.IsTrue(_view.SetClickThrough(false));

            Assert.IsTrue(_view.SetHitRegions(Array.Empty<Rect>()));
            CollectionAssert.IsEmpty(_backend.HitRegionQuads);
            Assert.IsFalse(_view.BlocksPointerAt(At(.25f, .1f)));

            Assert.IsTrue(_view.SetHitRegions(null));
            Assert.IsNull(_backend.HitRegionQuads);
            Assert.IsNull(_view.HitRegions);
            Assert.IsTrue(_view.BlocksPointerAt(At(.75f, .1f)));

            Assert.Throws<ArgumentException>(() => _view.SetHitRegions(new[] { new Rect(0, 0, -1, 1) }));
            Assert.IsTrue(_view.SetHitRegions(new[] { new Rect(0, 0, .5f, .5f) }));
            _view.Close();
            Assert.IsNull(_view.HitRegions);
            Assert.IsTrue(_view.Open());
            Assert.IsNull(_view.HitRegions, "Regions belong to the page and reset when the view reopens.");
        }

        [Test]
        public void OpenAsClickThroughSuppressesStartupFocusAndReappliesAfterClose()
        {
            _view.ClickThroughOnOpen = true;
            _view.Options.FocusOnCreate = true;
            Assert.IsTrue(_view.Open());
            Assert.IsFalse(_createdWithFocus);
            Assert.IsTrue(_view.Options.FocusOnCreate);

            var bounds = _view.Bounds;
            var point = new Vector2(bounds.x + 0.5f, Screen.height - bounds.y - 0.5f);
            Assert.IsTrue(_view.ContainsScreenPoint(point));
            Assert.IsFalse(_view.BlocksPointerAt(point));
            Assert.IsFalse(_view.Focus());
            Assert.IsTrue(_view.SetClickThrough(false));
            Assert.IsTrue(_view.BlocksPointerAt(point));
            Assert.IsTrue(_view.Focus());

            _view.Close();
            Assert.IsFalse(_view.ClickThrough);
            Assert.IsTrue(_view.Open());
            Assert.IsTrue(_view.ClickThrough);
            Assert.IsFalse(_view.HasKeyboardFocus);
        }

        private static void AssertCanceled(Task task)
        {
            Assert.IsTrue(SpinWait.SpinUntil(() => task.IsCompleted, 2000));
            Assert.IsTrue(task.IsCanceled);
        }

        private static ReadOnlySpan<byte> Utf8Slice(string text) =>
            Encoding.UTF8.GetBytes("[" + text + "]").AsSpan(1, Encoding.UTF8.GetByteCount(text));

        [Test]
        public void BrowserAddressChangesDoNotFinishLoadsOrGetReplacedByLateLoadEvents()
        {
            const string first = "https://example.test/app";
            const string route = first + "?tab=2#details";
            var addresses = new List<string>();
            _view.UrlChanged += url => { Assert.AreEqual(url, _view.Url); addresses.Add(url); };
            Assert.IsTrue(_view.Open());
            PageEvent(WebViewEventKind.LoadStarted, first);
            PageEvent(WebViewEventKind.UrlChanged, first);
            Assert.IsTrue(_view.Messages.Send("ready"));
            PageEvent(WebViewEventKind.UrlChanged, route);
            PageEvent(WebViewEventKind.UrlChanged, route);
            Assert.IsTrue(_view.IsLoading);
            Assert.IsEmpty(_backend.Scripts);
            PageEvent(WebViewEventKind.LoadFinished, first);
            Assert.AreEqual(route, _view.Url);
            Assert.IsFalse(_view.IsLoading);
            Assert.That(_backend.Scripts, Has.Count.EqualTo(1));
            Assert.That(addresses, Is.EqualTo(new[] { first, route }));
        }

        [Test]
        public void HistoryAvailabilityIsUpdatedBeforeNotificationAndResetsOnClose()
        {
            var received = new List<(bool, bool)>();
            _view.HistoryChanged += () => received.Add((_view.CanGoBack, _view.CanGoForward));
            Assert.IsTrue(_view.Open());
            foreach (string state in new[] { "none", "back", "both", "forward" })
                PageEvent(WebViewEventKind.HistoryChanged, state);
            _view.Close();
            Assert.That(received, Is.EqualTo(new[] {
                (false, false), (true, false), (true, true), (false, true), (false, false)
            }));
            Assert.IsFalse(_view.CanGoBack);
            Assert.IsFalse(_view.CanGoForward);
        }

        [Test]
        public void ZoomRejectsNonfiniteInputBeforeSendingACommand()
        {
            Assert.IsTrue(_view.Open());
            Assert.IsFalse(_view.SetZoom(float.NaN));
            Assert.IsFalse(_view.SetZoom(float.PositiveInfinity));
            Assert.IsFalse(_view.SetZoom(float.NegativeInfinity));
            Assert.IsTrue(_view.SetZoom(1.25f));
        }

        [Test]
        public void FullyClippedViewHidesAndBecomesVisibleAgain()
        {
            _view.Layout = WebViewLayout.Normalized;
            _view.NormalizedRect = new Rect(2, 2, 1, 1);
            Assert.IsTrue(_view.Open());
            Assert.IsFalse(_view.IsVisible);
            Assert.IsFalse(_backend.Visible);
            Assert.That(_view.Bounds.size, Is.EqualTo(Vector2Int.zero));
            _view.NormalizedRect = new Rect(0, 0, 1, 1);
            _view.Update();
            Assert.IsTrue(_view.IsVisible);
            Assert.IsTrue(_backend.Visible);
        }

        private void PageEvent(WebViewEventKind kind, string value)
        {
            _backend.Next = (kind, value);
            _view.Update();
        }

        private sealed class RecordingBackend : IWebViewBackend
        {
            public readonly List<string> Scripts = new List<string>();
            public string? Utf8Address;
            public string? Utf8Html;
            public (WebViewEventKind Kind, string Value)? Next;
            public bool Visible = true;
            public Texture? Texture => null;
            public WebPermissionKind SupportedPermissions => WebPermissionKind.Microphone | WebPermissionKind.Camera;
            public void Poll(Action<WebViewEventKind, ReadOnlyMemory<char>> receive)
            {
                if (Next is { } evt)
                {
                    Next = null;
                    receive(evt.Kind, evt.Value.AsMemory());
                }
            }

            public ulong EvaluationId;
            public bool Cookies(ulong id, string url, string operation) { EvaluationId = id; return true; }
            public bool CapturePng(ulong id) { EvaluationId = id; return true; }
            public bool EvalJson(ulong id, string expression) { EvaluationId = id; return true; }
            public bool LoadHtmlText(string html) { Utf8Html = html; return true; }
            public bool DeliverMessage(string script) => EvalScript(script);
            public bool EvalScript(string script) { Scripts.Add(script); return true; }
            public bool Eval(ReadOnlySpan<byte> utf8) => EvalScript(Encoding.UTF8.GetString(utf8));
            public bool SetVisible(bool visible) { Visible = visible; return true; }
            public bool Navigate(ReadOnlySpan<byte> utf8) =>
                WebView.TryDecodeUtf8(utf8, out string url) && NavigateText(url);
            public string? HeadersJson;
            public bool NavigateText(string url, string? headersJson = null)
            {
                HeadersJson = headersJson;
                Utf8Address = url;
                return true;
            }
            public bool LoadHtml(ReadOnlySpan<byte> utf8)
            {
                if (!WebView.TryDecodeUtf8(utf8, out string html)) return false;
                Utf8Html = html;
                return true;
            }
            public bool Reload() => true;
            public bool GoBack() => false;
            public bool GoForward() => false;
            public bool SetBounds(RectInt bounds) => true;
            public bool SetZoom(float scale) => true;
            public bool SetClickThrough(bool enabled) { if (enabled) HasKeyboardFocus = false; return true; }
            public float[]? HitRegionQuads { get; private set; }
            public bool SetHitRegions(float[]? quads) { HitRegionQuads = quads; return true; }
            public bool HasKeyboardFocus { get; private set; }
            public bool SetFocus(bool focused) { HasKeyboardFocus = focused; return true; }
            public bool SetDevToolsOpen(bool open) => true;
            public bool ClearBrowsingData() => true;
            public bool HandleGuiEvent(Event evt, Rect rect) => false;
            public void Dispose() { }
        }
    }
}
