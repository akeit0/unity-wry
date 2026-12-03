#nullable enable
using System.Runtime.InteropServices;
using NUnit.Framework;

namespace UnityWry.Tests
{
    public sealed class LocalSiteTests
    {
        [Test]
        public void KeyMatchesTheNativeImplementation()
        {
            // native/src/assets.rs asserts the same key for this folder text.
            Assert.AreEqual("ab205815e82858e39d0f4f437cc3875f", LocalSite.Key("C:/Game/StreamingAssets/demo/"));
        }

        [Test]
        public void PagesInOneFolderShareASiteAndKeepTheirSuffix()
        {
            string page = LocalSite.BrowserUrl("unitywry://file/C:/Game/My%20Page/index.html?v=1#top")!;
            string sibling = LocalSite.BrowserUrl("unitywry://file/C:/Game/My%20Page/other.html")!;
            string other = LocalSite.BrowserUrl("unitywry://file/C:/Game/Else/index.html")!;
            string prefix = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "http://unitywry." : "unitywry://";
            StringAssert.StartsWith(prefix, page);
            StringAssert.EndsWith("/index.html?v=1#top", page);
            Assert.AreEqual(page.Substring(0, page.LastIndexOf('/')), sibling.Substring(0, sibling.LastIndexOf('/')));
            Assert.AreNotEqual(page.Substring(0, page.LastIndexOf('/')), other.Substring(0, other.LastIndexOf('/')));
            Assert.IsNull(LocalSite.BrowserUrl("https://example.test/index.html"));
        }

        [Test]
        public void PoliciesNameTheSiteOrigin()
        {
            const string page = "unitywry://file/C:/Game/demo/index.html";
            string origin = LocalSite.Origin(page)!;
            StringAssert.StartsWith("unitywry://", origin);
            var policy = new WebNavigationPolicy(origin);
            Assert.IsTrue(policy.Allows(page));
            Assert.IsTrue(policy.Allows(LocalSite.BrowserUrl(page)!));
            Assert.IsFalse(policy.Allows("unitywry://file/C:/Game/other/index.html"));
        }
    }
}
