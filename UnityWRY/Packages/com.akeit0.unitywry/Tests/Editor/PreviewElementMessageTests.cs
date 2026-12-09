using System.Collections;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;
using UnityWry.Editor;

namespace UnityWry.Tests
{
    public sealed class PreviewElementMessageTests
    {
        private sealed class PreviewWindow : EditorWindow { }
        private PreviewWindow _window;

        private void Attach(WryPreviewElement page)
        {
            if (_window == null)
            {
                _window = ScriptableObject.CreateInstance<PreviewWindow>();
                _window.ShowUtility();
            }
            _window.rootVisualElement.Add(page);
        }

        [TearDown]
        public void RemovePreview()
        {
            // Release each browser while keeping the utility window's native owner stable between tests.
            if (_window != null) _window.rootVisualElement.Clear();
        }

        [OneTimeTearDown]
        public void CloseWindow()
        {
            if (_window != null) _window.Close();
            _window = null;
        }

        private static IEnumerator WaitFor(System.Func<bool> ready, string description, System.Action poll = null)
        {
            double deadline = EditorApplication.timeSinceStartup + 15;
            while (!ready())
            {
                if (EditorApplication.timeSinceStartup >= deadline) Assert.Fail("Timed out waiting for " + description);
                poll?.Invoke();
                yield return null;
            }
        }

        [Test]
        public void EditorTextureSessionsAreStandaloneOnly()
        {
            Assert.Throws<System.NotSupportedException>(() =>
                WebViewSession.OpenTextureHtml("<title>Texture</title>", new Vector2Int(160, 100)));
        }

        [UnityTest, Explicit("Requires a desktop Editor and the native browser plugin.")]
        public IEnumerator StandaloneSessionDeliversResultsThroughPoll()
        {
            using var session = WebViewSession.OpenHtml("<title>session</title>", new RectInt(0, 0, 160, 100),
                new WebViewOptions { Incognito = true, DisableBridge = true });
            yield return WaitFor(() => !session.IsLoading, "session load", session.Poll);
            var media = WebPermissionKind.Camera | WebPermissionKind.Microphone;
            Assert.AreEqual(media, session.SupportedPermissions & media);
            var title = session.EvalAsync<string>("document.title");
            yield return WaitFor(() => title.IsCompleted, "evaluation", session.Poll);
            Assert.AreEqual("session", title.Result);
            var pending = session.EvalJsonAsync("1");
            session.Dispose();
            Assert.AreEqual(WebPermissionKind.None, session.SupportedPermissions);
            yield return WaitFor(() => pending.IsCompleted, "request cancellation");
            Assert.IsTrue(pending.IsCanceled);
        }

        [UnityTest, Explicit("Requires a desktop Editor and the native browser plugin.")]
        public IEnumerator ClearAllCookiesRemovesCookiesAcrossSites()
        {
            using var session = WebViewSession.OpenHtml("<title>Cookies</title>", new RectInt(0, 0, 160, 100),
                new WebViewOptions { Incognito = true });
            var sites = new[] { "https://one.example.test/account", "https://two.example.test/account" };
            async System.Threading.Tasks.Task CheckCookies()
            {
                foreach (var site in sites)
                {
                    await session.Cookies.SetAsync(site, new WebCookie("session", "test", "/account", httpOnly: true));
                    Assert.AreEqual(1, (await session.Cookies.GetAsync(site)).Length);
                }
                await session.Cookies.ClearAllAsync();
                foreach (var site in sites)
                    Assert.IsEmpty(await session.Cookies.GetAsync(site));
            }
            var check = CheckCookies();
            yield return WaitFor(() => check.IsCompleted, "profile cookie operations", session.Poll);
            check.GetAwaiter().GetResult();
        }

        [UnityTest, Explicit("Requires a desktop Editor and the native browser plugin.")]
        public IEnumerator ReportsFailedNavigationAndCanLoadAnotherDocument()
        {
            var page = new WryPreviewElement();
            var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            server.Start();
            string url = "https://127.0.0.1:" + ((System.Net.IPEndPoint)server.LocalEndpoint).Port + "/missing";
            using var stopped = new System.Threading.CancellationTokenSource();
            var serving = RejectTls(server, stopped.Token);
            WebLoadError failure = null;
            page.LoadFailed += error => failure = error;
            try
            {
                page.Source = url;
                Attach(page);

                yield return WaitFor(() => failure != null, "load failure");
                Assert.AreEqual(url, failure.Url);
                Assert.IsNotEmpty(failure.Message);
                Assert.IsFalse(page.IsLoading);
                Assert.AreSame(failure, page.LastLoadError);
                Assert.IsTrue(page.LoadHtml("<title>Recovered</title>"));
                yield return WaitFor(() => !page.IsLoading, "page load");
                Assert.IsNull(page.LastLoadError);
                var title = page.EvalAsync<string>("document.title");
                yield return WaitFor(() => title.IsCompleted, "page title");
                Assert.AreEqual("Recovered", title.Result);
            }
            finally { stopped.Cancel(); server.Stop(); }
            yield return WaitFor(() => serving.IsCompleted, "test server shutdown");
            Assert.IsFalse(serving.IsFaulted);
        }

        private static async System.Threading.Tasks.Task RejectTls(System.Net.Sockets.TcpListener server, System.Threading.CancellationToken stopped)
        {
            byte[] response = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
            try
            {
                while (true)
                {
                    using var client = await server.AcceptTcpClientAsync().ConfigureAwait(false);
                    using var stream = client.GetStream();
                    stream.Write(response, 0, response.Length);
                }
            }
            catch (System.ObjectDisposedException) { }
            catch (System.Net.Sockets.SocketException) when (stopped.IsCancellationRequested) { }
            catch (System.InvalidOperationException) when (stopped.IsCancellationRequested) { }
        }

        [UnityTest, Explicit("Requires WebView2 and the native browser plugin.")]
        [UnityPlatform(RuntimePlatform.WindowsEditor)]
        public IEnumerator RepeatedNavigationTargetSettlesOnlyTheLastDocument()
        {
            var directory = Directory.CreateDirectory(Path.Combine(Application.temporaryCachePath, System.Guid.NewGuid().ToString("N")));
            try
            {
                string Page(string name)
                {
                    string path = Path.Combine(directory.FullName, name + ".html");
                    File.WriteAllText(path, "<title>" + name + "</title><script>window.marks=[];unity.on('mark',v=>marks.push(v))</script>");
                    return path;
                }
                var a = Page("A");
                var b = Page("B");
                var c = Page("C");
                using var session = WebViewSession.Open(a, new RectInt(0, 0, 160, 100));
                yield return WaitFor(() => !session.IsLoading, "initial page", session.Poll);
                var failures = new System.Collections.Generic.List<string>();
                session.LoadFailed += e => failures.Add(e.Url);

                foreach (var targets in new[] { new[] { c, b, c }, new[] { b, b }, new[] { c, c, b, c }, new[] { b, c, b, b } })
                {
                    string expected = Path.GetFileNameWithoutExtension(targets[targets.Length - 1]);
                    for (int i = 0; i < targets.Length; i++)
                    {
                        Assert.IsTrue(session.Navigate(targets[i]));
                        Assert.IsTrue(session.Messages.Send("mark", i.ToString()));
                    }
                    var result = session.EvalAsync<string>("document.title+'|'+marks.join(',')");
                    yield return WaitFor(() => result.IsCompleted, "final page and message", session.Poll);
                    CollectionAssert.IsEmpty(failures);
                    Assert.AreEqual(expected + "|" + (targets.Length - 1), result.GetAwaiter().GetResult());
                }

                var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                listener.Start();
                using var stopped = new System.Threading.CancellationTokenSource();
                var serving = RejectTls(listener, stopped.Token);
                try
                {
                    string bad = "https://127.0.0.1:" + ((System.Net.IPEndPoint)listener.LocalEndpoint).Port + "/unavailable";
                    Assert.IsTrue(session.Navigate(bad));
                    Assert.IsTrue(session.Navigate(c));
                    Assert.IsTrue(session.Navigate(bad));
                    var result = session.EvalAsync<string>("document.title");
                    yield return WaitFor(() => result.IsCompleted, "last navigation failure", session.Poll);
                    CollectionAssert.AreEqual(new[] { bad }, failures);
                    Assert.IsTrue(result.IsFaulted);
                    Assert.AreEqual(bad, session.LastLoadError?.Url);
                    Assert.IsFalse(session.IsLoading);
                    Assert.IsTrue(session.Navigate(a));
                    var recovery = session.EvalAsync<string>("document.title");
                    yield return WaitFor(() => recovery.IsCompleted, "recovery after repeated URL", session.Poll);
                    Assert.AreEqual("A", recovery.GetAwaiter().GetResult());
                    CollectionAssert.AreEqual(new[] { bad }, failures);
                }
                finally { stopped.Cancel(); listener.Stop(); }
                yield return WaitFor(() => serving.IsCompleted, "test server shutdown");
                serving.GetAwaiter().GetResult();
            }
            finally { directory.Delete(true); }
        }

        [UnityTest, Explicit("Requires a desktop Editor and the native browser plugin.")]
        [UnityPlatform(RuntimePlatform.WindowsEditor, RuntimePlatform.OSXEditor)]
        public IEnumerator BlockedRedirectSettlesTheDocumentAndAllowsRecovery()
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            string allowed = "http://127.0.0.1:" + port;
            string blocked = "http://localhost:" + port + "/blocked";
            // WebKit can open idle speculative TCP connections. Use the resource
            // protocol for recovery so the fixture only serves the actual HTTP redirect.
            var recovery = new WebResourceProtocol((_, reply) =>
                reply.RespondText("<title>Recovered</title>", "text/html"));
            var serving = Redirect(listener, blocked);

            static async System.Threading.Tasks.Task Redirect(System.Net.Sockets.TcpListener server, string target)
            {
                using var client = await server.AcceptTcpClientAsync().ConfigureAwait(false);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream);
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync().ConfigureAwait(false))) { }
                var response = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 302 Found\r\nLocation: " + target +
                    "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(response, 0, response.Length).ConfigureAwait(false);
            }

            try
            {
                using var session = WebViewSession.Open(allowed + "/start", new RectInt(0, 0, 160, 100),
                    new WebViewOptions
                    {
                        Incognito = true,
                        NavigationPolicy = new WebNavigationPolicy(allowed, recovery.BaseUrl),
                        ResourceProtocol = recovery
                    });
                string denied = null;
                session.NavigationBlocked += url => denied = url;
                var evaluation = session.EvalJsonAsync("document.title");
                var capture = session.CapturePngAsync();
                yield return WaitFor(() => denied != null && evaluation.IsCompleted && capture.IsCompleted,
                    "blocked redirect completion", session.Poll);
                serving.GetAwaiter().GetResult();
                Assert.AreEqual(blocked, denied);
                Assert.IsFalse(session.IsLoading);
                Assert.AreEqual(blocked, session.LastLoadError?.Url);
                Assert.Throws<System.InvalidOperationException>(() => evaluation.GetAwaiter().GetResult());
                Assert.Throws<System.InvalidOperationException>(() => capture.GetAwaiter().GetResult());
                Assert.IsTrue(session.Navigate(recovery.BaseUrl + "recovery"));
                var recovered = session.EvalJsonAsync("document.title");
                yield return WaitFor(() => recovered.IsCompleted, "evaluation after recovery", session.Poll);
                Assert.AreEqual("\"Recovered\"", recovered.GetAwaiter().GetResult());
                Assert.IsNull(session.LastLoadError);
            }
            finally
            {
                listener.Stop();
            }
        }

        [UnityTest, Explicit("Requires a desktop Editor and the native browser plugin.")]
        public IEnumerator NavigationPolicyAndInterceptionApplyToMainFrame()
        {
            var page = new WryPreviewElement();
            const string callbackPath = "/return?checkout=42#complete";
            string html = "<title>Allowed</title>" +
                "<iframe id='inline' srcdoc='<title>Inline frame</title>'></iframe>" +
                $"<iframe id='callback' src='{callbackPath}'></iframe>";
            var resources = new WebResourceProtocol((request, reply) => reply.RespondText(request.Path switch
            {
                "/" => html,
                "/recovery" => "<title>Recovery</title>",
                _ => "<title>Callback frame</title>"
            }, "text/html"));
            page.Options.ResourceProtocol = resources;
            page.Options.NavigationPolicy = new WebNavigationPolicy(resources.BaseUrl);
            var blocked = new List<string>();
            page.NavigationBlocked += blocked.Add;
            const string outside = "https://outside.invalid/blocked";
            string callback = resources.BaseUrl.TrimEnd('/') + callbackPath;
            page.Options.InterceptNavigation = url => url == callback;
            page.Source = resources.BaseUrl;
            Attach(page);

            yield return WaitFor(() => !page.IsLoading, "page load");
            Assert.IsTrue(page.IsOpen, page.LastError);
            var frameTitles = page.EvalAsync<string>(
                "document.getElementById('inline').contentDocument.title + '/' + " +
                "document.getElementById('callback').contentDocument.title");
            yield return WaitFor(() => frameTitles.IsCompleted, "frame titles");
            Assert.AreEqual("Inline frame/Callback frame", frameTitles.Result);
            Assert.IsEmpty(blocked);
            ulong id = page.DocumentId;
            Assert.IsTrue(page.Eval("location.href = " + Json.String(outside)));
            yield return WaitFor(() => blocked.Count > 0, "blocked navigation");
            Assert.IsTrue(page.Eval("location.href = " + Json.String(callback)));
            yield return WaitFor(() => blocked.Count == 2, "intercepted same-origin callback");
            CollectionAssert.AreEqual(new[] { outside, callback }, blocked);
            Assert.AreEqual(id, page.DocumentId);
            Assert.IsFalse(page.IsLoading);
            var title = page.EvalAsync<string>("document.title");
            yield return WaitFor(() => title.IsCompleted, "page title");
            Assert.AreEqual("Allowed", title.Result);
            string recovery = resources.BaseUrl.TrimEnd('/') + "/recovery";
            page.NavigationBlocked += _ =>
            {
                Assert.AreEqual(resources.BaseUrl, page.Source);
                Assert.IsTrue(page.Navigate(recovery));
            };
            Assert.IsFalse(page.Navigate(outside));
            yield return WaitFor(() => page.Title == "Recovery", "navigation from the blocked callback");
            page.RemoveFromHierarchy();
            Attach(page);
            yield return WaitFor(() => page.Title == "Recovery", "reattached recovery page");
        }

        [UnityTest, Explicit("Requires a desktop Editor and the native browser plugin.")]
        public IEnumerator DeferredNavigationKeepsHeadersUntilFirstOpen()
        {
            var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            server.Start();
            string url = "http://127.0.0.1:" + ((System.Net.IPEndPoint)server.LocalEndpoint).Port + "/preview";
            var page = new WryPreviewElement();
            page.Options.Incognito = true;

            async System.Threading.Tasks.Task<string> Respond()
            {
                using var client = await server.AcceptTcpClientAsync().ConfigureAwait(false);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream);
                string requestLine = await reader.ReadLineAsync().ConfigureAwait(false);
                bool marked = false;
                string line;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync().ConfigureAwait(false)))
                    marked |= string.Equals(line, "X-Preview-Probe: first", System.StringComparison.OrdinalIgnoreCase);
                string body = "<link rel='icon' href='data:,'><title>" + (marked ? "marked" : "plain") + "</title>";
                var response = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nCache-Control: no-store\r\nConnection: close\r\nContent-Length: " + body.Length + "\r\n\r\n" + body);
                await stream.WriteAsync(response, 0, response.Length).ConfigureAwait(false);
                return requestLine;
            }

            IEnumerator ExpectPage(string path, string expected)
            {
                var serving = Respond();
                Attach(page);
                yield return WaitFor(() => serving.IsCompleted && page.IsOpen && !string.IsNullOrEmpty(page.Title), "HTTP response title");
                StringAssert.StartsWith("GET " + path + " ", serving.GetAwaiter().GetResult());
                Assert.AreEqual(expected, page.Title);
            }

            try
            {
                var headers = new Dictionary<string, string> { ["X-Preview-Probe"] = "first" };
                Assert.IsTrue(page.Navigate(url, headers));
                Attach(page);
                Assert.IsFalse(page.IsOpen);
                Assert.IsFalse(page.Navigate(Path.Combine(Path.GetTempPath(), System.Guid.NewGuid() + ".html")));
                Assert.AreEqual(url, page.Source);
                page.RemoveFromHierarchy();
                yield return ExpectPage("/preview", "marked");
                page.RemoveFromHierarchy();
                yield return ExpectPage("/preview", "plain");
                page.RemoveFromHierarchy();
                Assert.IsTrue(page.Navigate(url, headers));
                Attach(page);
                Assert.IsTrue(page.Navigate(url + "?replacement"));
                page.RemoveFromHierarchy();
                yield return ExpectPage("/preview?replacement", "plain");
            }
            finally
            {
                page.Close();
                server.Stop();
            }
        }

        [UnityTest, Explicit("Requires a desktop Editor and the native browser plugin.")]
        public IEnumerator RejectedNavigationDoesNotReplaceTheConfiguredPage()
        {
            var page = new WryPreviewElement();
            Assert.IsTrue(page.LoadHtml("<title>Original</title>"));
            Attach(page);
            yield return WaitFor(() => page.Title == "Original", "original page");
            ulong id = page.DocumentId;
            string missing = Path.Combine(Path.GetTempPath(), System.Guid.NewGuid() + ".html");
            Assert.IsFalse(page.Navigate(missing));
            Assert.AreEqual(id, page.DocumentId);
            StringAssert.Contains(Path.GetFileName(missing), page.LastError);
            page.RemoveFromHierarchy();
            Attach(page);
            yield return WaitFor(() => page.Title == "Original" || page.LastError != null, "reattached page");
            Assert.AreEqual("Original", page.Title, page.LastError);
        }

        [UnityTest, Explicit("Requires a desktop Editor and the native browser plugin.")]
        public IEnumerator RetainedPreviewProcessesRequestsWhileDetachedAndSurvivesReattachment()
        {
            var page = new WryPreviewElement(keepAliveWhenDetached: true);
            page.Options.Incognito = true;
            page.LoadHtml("<title>Retained preview</title><script>window.counter = 0</script>");
            try
            {
                Attach(page);
                yield return WaitFor(() => page.IsOpen && !page.IsLoading, "initial page load");
                ulong documentId = page.DocumentId;
                page.RemoveFromHierarchy();
                Assert.IsNull(page.panel);
                Assert.IsTrue(page.IsOpen);

                var detached = page.EvalAsync<int>("++window.counter");
                yield return WaitFor(() => detached.IsCompleted, "detached evaluation");
                Assert.AreEqual(1, detached.GetAwaiter().GetResult());

                Attach(page);
                var reattached = page.EvalAsync<int>("++window.counter");
                yield return WaitFor(() => reattached.IsCompleted, "reattached evaluation");
                Assert.AreEqual(2, reattached.GetAwaiter().GetResult());
                Assert.AreEqual(documentId, page.DocumentId);

                page.RemoveFromHierarchy();
                page.Close();
                Assert.IsFalse(page.IsOpen);
            }
            finally { page.Close(); }
        }

        [UnityTest, Explicit("Requires a desktop Editor and the native browser plugin.")]
        public IEnumerator DetachedNavigationSnapshotsHeadersOnlyForTheFirstLoad()
        {
            var page = new WryPreviewElement();
            var observed = new List<string>();
            var protocol = new WebResourceProtocol((request, reply) =>
            {
                if (request.Path == "/page")
                {
                    string value = null;
                    foreach (var field in request.Headers)
                        if (string.Equals(field.Name, "x-example", System.StringComparison.OrdinalIgnoreCase)) value = field.Value;
                    observed.Add(value);
                }
                reply.RespondText("<title>OK</title>", "text/html");
            });
            page.Options.ResourceProtocol = protocol;
            var headers = new Dictionary<string, string> { ["X-Example"] = "first" };
            Assert.IsTrue(page.Navigate(protocol.BaseUrl + "page", headers));
            headers["X-Example"] = "changed";
            Attach(page);

            yield return WaitFor(() => !page.IsLoading && observed.Count > 0, "first request");
            Assert.IsTrue(page.ReloadSource());
            yield return WaitFor(() => observed.Count >= 2, "reloaded request");
            CollectionAssert.AreEqual(new string[] { "first", null }, observed);
        }

        [UnityTest, Explicit("Requires a desktop Editor and the native browser plugin.")]
        public IEnumerator DefaultBridgeIsAvailableOnlyInTheTopDocument()
        {
            var page = new WryPreviewElement();
            string frameBridgeType = null;
            using var subscription = page.Messages.Subscribe<string>("frame", value => frameBridgeType = value);
            page.LoadHtml("<script>addEventListener('message', event => unity.send('frame', event.data));</script>" +
                "<iframe sandbox='allow-scripts' srcdoc=\"<script>parent.postMessage(typeof window.unity,'*')</script>\"></iframe>");
            Attach(page);

            yield return WaitFor(() => frameBridgeType != null, "top-level bridge message");
            Assert.AreEqual("undefined", frameBridgeType);
        }

        [UnityTest, Explicit("Requires a desktop Editor and the native browser plugin.")]
        public IEnumerator RestrictedBridgeFollowsTheReceivingDocument()
        {
            var page = new WryPreviewElement();
            var received = new List<string>();
            page.Messages.Received += message => received.Add(message.Raw.ToString());
            var protocol = new WebResourceProtocol((_, reply) => reply.RespondText(
                "<script>unity.on('ping', () => unity.postMessage('pong')); unity.postMessage('ready');" +
                "addEventListener('message', () => unity.postMessage('frame ready'), {once:true})</script>" +
                "<iframe sandbox='allow-scripts' srcdoc=\"<script>window.ipc?.postMessage('frame'); parent.postMessage('loaded','*')</script>\"></iframe>", "text/html"));
            page.Options.ResourceProtocol = protocol;
            page.Options.TrustedBridgeOrigins = new[] { protocol.BaseUrl };
            page.Source = protocol.BaseUrl;
            Attach(page);

            yield return WaitFor(() => !page.IsLoading && received.Count >= 2, "bridge initialization");
            Assert.IsTrue(page.Messages.Send("ping"));
            yield return WaitFor(() => received.Count >= 3, "bridge reply");
            CollectionAssert.AreEqual(new[] { "ready", "frame ready", "pong" }, received);

            Assert.IsTrue(page.LoadHtml("<script>window.bridgeType = typeof window.unity; window.delivered = 0;" +
                "window.unity = {__receive(){window.delivered++}}; window.ipc.postMessage('outside')</script>"));
            Assert.IsTrue(page.Messages.Send("queued"));
            yield return WaitFor(() => !page.IsLoading, "page load");
            var result = page.EvalAsync<string>("bridgeType + '/' + delivered");
            yield return WaitFor(() => result.IsCompleted, "evaluation");
            Assert.AreEqual("undefined/0", result.Result);
            CollectionAssert.AreEqual(new[] { "ready", "frame ready", "pong" }, received);
        }

        [Test]
        public void ResourceReplyCanRetryAfterQueueFull()
        {
            int attempts = 0;
            var responder = new WebResourceResponder(42, (id, status, mime, headersJson, body) =>
            {
                Assert.AreEqual(42UL, id);
                Assert.AreEqual(200, status);
                CollectionAssert.AreEqual(new byte[] { 0, 255 }, body.ToArray());
                return ++attempts == 1 ? ResourceReplyResult.QueueFull : ResourceReplyResult.Submitted;
            });
            byte[] bytes = { 0, 255 };
            Assert.IsFalse(responder.Respond(200, "application/octet-stream", bytes));
            Assert.IsTrue(responder.Respond(200, "application/octet-stream", bytes));
            Assert.IsFalse(responder.Respond(200, "application/octet-stream", bytes));
            Assert.AreEqual(2, attempts);
        }

        [UnityTest, Explicit("Requires a desktop Editor and the native browser plugin.")]
        public IEnumerator FetchesUnityResourcesAndRejectsRepliesAfterClose()
        {
            var page = new WryPreviewElement();
            WebResourceResponder echo = null, missing = null, abandoned = null;
            WebResourceRequest posted = null, held = null;
            const string html = @"<script>
                window.result = '';
                Promise.all([
                    fetch('echo?x=%2F', {method:'POST', body:new Uint8Array([0,255,3])})
                        .then(async r => [r.status, r.headers.get('Content-Type'), [...new Uint8Array(await r.arrayBuffer())]]),
                    fetch('missing').then(async r => [r.status, r.headers.get('Cache-Control'), await r.text()])
                ]).then(v => {window.result = JSON.stringify(v); fetch('abandoned')})
                  .catch(e => window.result = String(e));</script>";
            var protocol = new WebResourceProtocol((request, responder) =>
            {
                switch (request.Path)
                {
                    case "/": responder.RespondText(html, "text/html"); break;
                    case "/echo": posted = request; echo = responder; break;
                    case "/missing": missing = responder; break;
                    case "/abandoned": held = request; abandoned = responder; break;
                }
            });
            page.Options.ResourceProtocol = protocol;
            page.Options.DisableBridge = true;
            page.Source = protocol.BaseUrl;
            Attach(page);

            yield return WaitFor(() => echo != null && missing != null, "resource requests");

            Assert.AreEqual("POST", posted.Method);
            Assert.AreEqual("x=%2F", posted.Query);
            CollectionAssert.AreEqual(new byte[] { 0, 255, 3 }, posted.Body.ToArray());
            Assert.Throws<System.ArgumentException>(() => missing.RespondText("bad", headers: new Dictionary<string, string> { ["Content-Length"] = "1" }));
            Assert.IsTrue(missing.RespondText("見つかりません", statusCode: 404, headers: new Dictionary<string, string> { ["Cache-Control"] = "no-cache" }));
            Assert.IsTrue(echo.Respond(201, "application/octet-stream", posted.Body.Span));
            Assert.IsFalse(echo.RespondText("duplicate"));
            yield return WaitFor(() => abandoned != null, "pending request");
            var result = page.EvalAsync<string>("window.result");
            yield return WaitFor(() => result.IsCompleted, "evaluation");
            Assert.AreEqual("[[201,\"application/octet-stream\",[0,255,3]],[404,\"no-cache\",\"見つかりません\"]]", result.Result);

            Assert.IsFalse(held.CancellationToken.IsCancellationRequested);
            page.Close();
            Assert.IsTrue(held.CancellationToken.IsCancellationRequested);
            Assert.IsFalse(posted.CancellationToken.IsCancellationRequested);
            Assert.IsFalse(abandoned.RespondText("late"));
        }

        [UnityTest, Explicit("Requires a desktop Editor and the native browser plugin.")]
        public IEnumerator NavigatingToAnotherOriginDoesNotGrantResourceAccess()
        {
            var page = new WryPreviewElement();
            bool receivedPost = false;
            var resources = new WebResourceProtocol((request, reply) =>
            {
                if (request.Method == "POST") receivedPost = true;
                reply.RespondText("<title>Resource page</title>", "text/html");
            });
            string result = null;
            using var subscription = page.Messages.Subscribe<string>("result", value => result = value);
            string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),
                "unitywry-resource-" + System.Guid.NewGuid().ToString("N"))).FullName;
            string otherPage = Path.Combine(directory, "index.html");
            try
            {
                File.WriteAllText(otherPage, "<script>fetch(" + Json.String(resources.BaseUrl + "private") +
                    ", {method: 'POST', body: 'test'}).then(r => r.text()).then(" +
                    "text => unity.send('result', text), () => unity.send('result', 'blocked'));</script>");
                page.Options.ResourceProtocol = resources;
                page.Source = resources.BaseUrl;
                Attach(page);
                yield return WaitFor(() => !page.IsLoading, "resource page");
                Assert.IsTrue(page.IsOpen, page.LastError);
                Assert.IsTrue(page.Navigate(otherPage));
                yield return WaitFor(() => result != null, "cross-origin request outcome");
                Assert.AreEqual("blocked", result);
                Assert.IsFalse(receivedPost);
            }
            finally
            {
                page.Close();
                File.Delete(otherPage);
                Directory.Delete(directory);
            }
        }

        [UnityTest, Explicit("Requires a desktop Editor and the native browser plugin.")]
        public IEnumerator EvaluatesExpressionsWithTheMessageBridgeDisabled()
        {
            var page = new WryPreviewElement();
            page.Options.DisableBridge = true;
            page.LoadHtml("<title>日本語</title><script>window.value = 42</script>");
            Attach(page);

            yield return WaitFor(() => !page.IsLoading, "page load");
            Assert.IsTrue(page.IsOpen, page.LastError);
            Assert.IsFalse(page.IsLoading);
            var snapshot = page.CapturePngAsync();
            var title = page.EvalAsync<string>("document.title");
            var json = page.EvalJsonAsync("[typeof window.unity, value]");
            var settled = page.EvalAsync<int>("new Promise(resolve => setTimeout(() => resolve(value + 1), 50))");
            var awaited = page.EvalJsonAsync("(await Promise.resolve(), [value])");
            var rejected = page.EvalJsonAsync("Promise.reject(new Error('nope'))");
            var syntax = page.EvalJsonAsync("1 +");
            var unsettled = page.EvalJsonAsync("new Promise(() => {})");

            yield return WaitFor(() => snapshot.IsCompleted && title.IsCompleted && json.IsCompleted && settled.IsCompleted &&
                awaited.IsCompleted && rejected.IsCompleted && syntax.IsCompleted, "capture and evaluation results");
            var texture = new Texture2D(2, 2);
            try
            {
                Assert.IsTrue(texture.LoadImage(snapshot.Result));
                Assert.Greater(texture.width, 2);
                Assert.Greater(texture.height, 2);
            }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
            Assert.AreEqual("日本語", title.Result);
            Assert.AreEqual("[\"undefined\",42]", json.Result);
            Assert.AreEqual(43, settled.Result);
            Assert.AreEqual("[42]", awaited.Result);
            Assert.That(rejected.Exception?.GetBaseException().Message, Does.Contain("nope"));
            Assert.IsTrue(syntax.IsFaulted);
            // Replacing the document cancels a Promise that never settles.
            Assert.IsFalse(unsettled.IsCompleted);
            Assert.IsTrue(page.LoadHtml("<title>next</title>"));
            yield return WaitFor(() => unsettled.IsCompleted, "canceled evaluation");
            Assert.IsTrue(unsettled.IsCanceled);
        }

        [UnityTest, Explicit("Requires a desktop Editor and the native browser plugin.")]
        public IEnumerator HistoryFollowsTheBrowserInBothDirections()
        {
            string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),
                "unitywry-history-#" + System.Guid.NewGuid().ToString("N"))).FullName;
            string first = Path.Combine(directory, "first.html");
            string second = Path.Combine(directory, "second.html");
            var page = new WryPreviewElement { Source = first };
            string title = string.Empty;
            bool receivedHistory = false;
            string lastAddress = null;
            page.UrlChanged += url => lastAddress = url;
            page.HistoryChanged += () => receivedHistory = true;
            page.TitleChanged += value => title = value;
            IEnumerator WaitForHistory(string expectedTitle, bool back, bool forward) =>
                WaitFor(() => receivedHistory && (expectedTitle == null || title == expectedTitle) &&
                    page.CanGoBack == back && page.CanGoForward == forward, $"history ({expectedTitle}, {back}, {forward})");

            IEnumerator WaitForAddress(string suffix)
            {
                yield return WaitFor(() => lastAddress?.EndsWith(suffix, System.StringComparison.Ordinal) == true, suffix);
                Assert.AreEqual(lastAddress, page.Url);
            }
            try
            {
                File.WriteAllText(first, "<title>First</title>");
                File.WriteAllText(second, "<title>Second</title>");
                Attach(page);
                yield return WaitForHistory("First", false, false);
                Assert.IsFalse(page.Eval((string)null));
                Assert.IsFalse(page.Eval("1\0+2"));
                Assert.IsFalse(page.LoadHtml("hello\0world"));
                Assert.IsFalse(page.Navigate("https://example.test/a\0b"));
                Assert.AreEqual(first, page.Source);
                ulong firstDocument = page.DocumentId;
                Assert.IsFalse(page.Navigate(Path.Combine(directory, "missing.html")));
                StringAssert.Contains("missing.html", page.LastError);
                Assert.IsTrue(page.IsOpen);
                Assert.AreEqual(firstDocument, page.DocumentId);
                page.Source = second;
                Assert.IsNull(page.LastError);
                yield return WaitForHistory("Second", true, false);
                Assert.IsTrue(page.GoBack());
                yield return WaitForHistory("First", false, true);
                Assert.IsTrue(page.GoForward());
                yield return WaitForHistory("Second", true, false);
                Assert.IsTrue(page.Eval("history.pushState({}, '', '#details'); document.title = 'Details';"));
                yield return WaitForHistory("Details", true, false);
                yield return WaitForAddress("second.html#details");
                Assert.IsTrue(page.Eval("history.replaceState({}, '', '?tab=2#settings');"));
                yield return WaitForAddress("second.html?tab=2#settings");
                Assert.IsTrue(page.GoBack());
                yield return WaitForHistory(null, true, true);
                yield return WaitForAddress("second.html");
                Assert.IsTrue(page.GoForward());
                yield return WaitForAddress("second.html?tab=2#settings");
                page.Close();
                Assert.IsEmpty(page.Url);
                Assert.IsFalse(page.CanGoBack);
                Assert.IsFalse(page.CanGoForward);
            }
            finally
            {
                page.Close();
                Directory.Delete(directory, recursive: true);
            }
        }

        [UnityTest, Explicit("Requires a desktop Editor and the native browser plugin.")]
        public IEnumerator ImmediateMessagesReachTheConfiguredDocument()
        {
            var page = new WryPreviewElement();
            var replies = new List<string>();
            using var subscription = page.Messages.Subscribe<string>("ack", replies.Add);
            string Html(string name) => "<script>unity.on('value', p => unity.send('ack', '" + name +
                ":' + Object.hasOwn(p, '__proto__') + ':' + p.text));</script>";

            IEnumerator SendImmediately(string name)
            {
                replies.Clear();
                Assert.IsTrue(page.Messages.SendJson("value", "{\"__proto__\":0,\"text\":\"日本語\"}"));
                Assert.IsTrue(page.Messages.SendJson("value", "invalid JSON"));
                var batch = new WebViewMessageBatch();
                batch.AddJson("value", "{\"__proto__\":0,\"text\":\"batch\"}");
                Assert.IsTrue(page.Messages.SendBatch(batch));

                return ExpectReplies(name);
            }

            IEnumerator ExpectReplies(string name)
            {
                yield return WaitFor(() => replies.Count >= 2, "message replies");
                Assert.That(replies, Is.EqualTo(new[] { name + ":true:日本語", name + ":true:batch" }));
            }

            Assert.IsTrue(page.LoadHtml(Html("initial")));
            Attach(page);
            yield return SendImmediately("initial");
            Assert.IsTrue(page.LoadHtml(Html("replacement")));
            yield return SendImmediately("replacement");
            page.RemoveFromHierarchy();
            Assert.IsFalse(page.Messages.Send("closed"));
            Attach(page);
            yield return SendImmediately("replacement");

            replies.Clear();
            Assert.IsTrue(page.Eval("unity.on('*', (_, type) => unity.send('ack', type));"));
            var signals = new WebViewMessageBatch();
            signals.Add("*");
            signals.AddJson("invalid", "invalid JSON");
            signals.Add("done");
            Assert.IsTrue(page.Messages.SendBatch(signals));

            yield return WaitFor(() => replies.Contains("done"), "batch completion");
            Assert.That(replies, Is.EqualTo(new[] { "*", "done" }));
        }
    }
}
