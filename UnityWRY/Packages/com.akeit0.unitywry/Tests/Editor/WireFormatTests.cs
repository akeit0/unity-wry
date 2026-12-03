#nullable enable
using System;
using NUnit.Framework;
using UnityEngine;

namespace UnityWry.Tests
{
    public sealed class WireFormatTests
    {
        [Test]
        public void EventDataParsesWithoutPublicConstructors()
        {
            var error = JsonUtility.FromJson<WebLoadError>("{\"url\":\"https://example.test/\",\"message\":\"offline\"}");
            Assert.AreEqual("https://example.test/", error.Url);
            Assert.AreEqual("offline", error.Message);
            var download = JsonUtility.FromJson<WebDownload>("{\"url\":\"https://example.test/a.zip\",\"state\":2,\"filePath\":\"/tmp/a.zip\"}");
            Assert.AreEqual(WebDownloadState.Succeeded, download.State);
            Assert.AreEqual("/tmp/a.zip", download.FilePath);
            var permission = JsonUtility.FromJson<WebPermissionRequest>("{\"kind\":1,\"decision\":2}");
            Assert.AreEqual(WebPermissionKind.Camera, permission.Kind);
            Assert.AreEqual(WebPermissionDecision.Deny, permission.Decision);
            var request = BrowserHost.ParseResourceRequest("{\"id\":7,\"method\":\"GET\",\"path\":\"/a\",\"query\":\"b=1\",\"headers\":[{\"name\":\"Accept\",\"value\":\"*/*\"}],\"body\":\"\"}");
            Assert.AreEqual("/a", request.Path);
            Assert.AreEqual("Accept", request.Headers[0].Name);
        }

        [Test]
        public void CookieOperationsMatchTheNativeSchema()
        {
            var expires = DateTimeOffset.FromUnixTimeSeconds(1_900_000_000);
            var cookie = new WebCookie("session", "abc", "/app", secure: true, httpOnly: true, WebCookieSameSite.Strict, expires);
            Assert.AreEqual("{\"operation\":\"set\",\"cookie\":{\"name\":\"session\",\"value\":\"abc\",\"path\":\"/app\"," +
                "\"secure\":true,\"httpOnly\":true,\"sameSite\":2,\"persistent\":true,\"expires\":1900000000}}", cookie.SetOperation());

            // The fields are the ones JsonUtility reads back from the browser.
            string json = cookie.SetOperation();
            int start = json.IndexOf("\"cookie\":", StringComparison.Ordinal) + "\"cookie\":".Length;
            var parsed = JsonUtility.FromJson<WebCookie>(json.Substring(start, json.Length - start - 1));
            Assert.AreEqual("session", parsed.Name);
            Assert.AreEqual(WebCookieSameSite.Strict, parsed.SameSite);
            Assert.AreEqual(expires, parsed.Expires);
            Assert.IsNull(parsed.Domain);
            Assert.AreEqual("{\"operation\":\"delete\",\"name\":\"a\\\"b\",\"path\":\"/\"}", WebCookie.DeleteOperation("a\"b", "/"));
        }
    }
}
