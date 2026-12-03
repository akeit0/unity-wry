//! The page bridge. Unity delivers messages with a per-view token that page code
//! never sees, so a page cannot fake a message from Unity.
//!
//! The top document receives a per-view IPC token before page code runs. Only
//! trusted documents receive the bridge, and native IPC also checks the sender.
//! Without an explicit origin list, a view trusts the origin of the page it
//! opened and the app's own content: inline HTML, local page sites, and its
//! resource protocol. Other sites need an explicit list.
use super::policy::{LOCAL_SITE_ORIGIN_PREFIX, normalize_origins, origin};
use wry::http::Request;

const SCRIPT: &str = include_str!("bridge.js");
/// The document address engines use for host-supplied inline HTML.
const INLINE_HTML: &str = "about:blank";

pub(super) struct Bridge {
    receive_token: String,
    ipc_token: String,
    origins: Vec<String>,
    /// Whether the app's own content is trusted: `about:blank` documents, which hold
    /// host-supplied inline HTML, and local page sites.
    app_content: bool,
    delivery_marker: String,
}

fn token() -> String {
    uuid::Uuid::new_v4().simple().to_string()
}

impl Bridge {
    /// `origins` restricts the bridge to top documents with these origins. Without
    /// a list, the bridge trusts `opened` (normalized origins) and the app's own content.
    pub fn new(
        origins: Option<Vec<String>>,
        opened: impl IntoIterator<Item = String>,
    ) -> Result<Self, String> {
        let (origins, app_content) = match origins {
            Some(origins) => (normalize_origins(origins)?, false),
            None => (opened.into_iter().collect(), true),
        };
        Ok(Self {
            receive_token: token(),
            ipc_token: token(),
            origins,
            app_content,
            delivery_marker: token(),
        })
    }

    pub fn install_script(&self) -> String {
        let origins = serde_json::to_string(&self.origins).expect("string array");
        format!(
            r#"(() => {{
            if (window !== window.top) return;
            const effectiveOrigin = window.origin;
            const appContent = {app_content};
            const inlineHtml = appContent && location.href === "{INLINE_HTML}";
            const localSite = appContent && effectiveOrigin.startsWith("{LOCAL_SITE_ORIGIN_PREFIX}");
            if (!inlineHtml && (effectiveOrigin !== location.protocol + "//" + location.host ||
                !(localSite || {origins}.includes(effectiveOrigin)))) return;
            Object.defineProperty(window, "__unityWryBridgeGrant", {{value: "{marker}"}});
            ({SCRIPT})(text => window.ipc.postMessage("{ipc}" + text), "{receive}");
        }})();"#,
            app_content = self.app_content,
            marker = self.delivery_marker,
            ipc = self.ipc_token,
            receive = self.receive_token
        )
    }

    pub fn message(&self, request: Request<String>) -> Option<String> {
        let text = request.body().strip_prefix(&self.ipc_token)?;
        let source = request.uri().to_string();
        if !(self.app_content && source == INLINE_HTML) {
            let source = origin(&url::Url::parse(&source).ok()?)?;
            let local_site = self.app_content && source.starts_with(LOCAL_SITE_ORIGIN_PREFIX);
            if !local_site && !self.origins.contains(&source) {
                return None;
            }
        }
        Some(text.to_owned())
    }

    /// Wraps `entries`, a comma-separated list of `[type, json]` array literals.
    pub fn delivery(&self, entries: &str) -> String {
        // Check inside the receiving document: navigation can race a queued eval.
        format!(
            "if (window.__unityWryBridgeGrant === \"{}\") {{\nwindow.unity&&window.unity.__receive(\"{}\",[{entries}]);\n}}",
            self.delivery_marker, self.receive_token
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::session::policy::address_origin;

    fn request(url: &str, body: String) -> Request<String> {
        Request::builder().uri(url).body(body).unwrap()
    }

    fn opened(urls: &[&str]) -> Vec<String> {
        urls.iter().filter_map(|url| address_origin(url)).collect()
    }

    #[test]
    fn default_bridge_trusts_the_opened_origin_and_app_content_only() {
        let bridge = Bridge::new(None, opened(&["https://app.test/start?x=1"])).unwrap();
        let accepts = |url: &str| {
            bridge
                .message(request(url, format!("{}hello", bridge.ipc_token)))
                .is_some()
        };
        assert!(accepts("https://app.test/other"));
        assert!(accepts("about:blank"));
        // Any local page site is app content.
        assert!(accepts(&format!(
            "{LOCAL_SITE_ORIGIN_PREFIX}0123abcd/index.html"
        )));
        // A link to another site loses the bridge, even with a leaked token.
        assert!(!accepts("https://other.test/"));
        assert!(!accepts("http://app.test/"));
        assert!(
            bridge
                .message(request("https://app.test/", "hello".into()))
                .is_none()
        );
        let script = bridge.install_script();
        assert!(script.contains(r#"["https://app.test"]"#));
        assert!(script.contains("const appContent = true;"));
        assert!(script.contains(LOCAL_SITE_ORIGIN_PREFIX));
    }

    #[test]
    fn default_bridge_trusts_the_resource_protocol_it_was_given() {
        let resource = address_origin("unitywry-data://res.localhost/").unwrap();
        let bridge = Bridge::new(None, [resource.clone()]).unwrap();
        assert_eq!(bridge.origins, std::slice::from_ref(&resource));
        assert!(
            bridge
                .message(request(
                    &format!("{resource}/page"),
                    format!("{}x", bridge.ipc_token)
                ))
                .is_some()
        );
        assert!(!resource.starts_with(LOCAL_SITE_ORIGIN_PREFIX));
        let inline = Bridge::new(None, []).unwrap();
        assert!(
            inline
                .message(request(
                    &format!("{resource}/"),
                    format!("{}x", inline.ipc_token)
                ))
                .is_none()
        );
    }

    #[test]
    fn explicit_origins_replace_the_default_and_exclude_app_content() {
        let bridge = Bridge::new(
            Some(vec!["https://example.test".into()]),
            opened(&["https://app.test/"]),
        )
        .unwrap();
        let accepts = |url: &str| {
            bridge
                .message(request(url, format!("{}hello", bridge.ipc_token)))
                .is_some()
        };
        assert!(accepts("https://example.test/doc"));
        assert!(!accepts("https://app.test/"));
        assert!(!accepts("about:blank"));
        assert!(!accepts(&format!("{LOCAL_SITE_ORIGIN_PREFIX}0123abcd/")));
        assert!(
            bridge
                .message(request(
                    "https://example.test/doc",
                    format!("{}hello", bridge.delivery_marker)
                ))
                .is_none()
        );
        assert!(
            bridge
                .install_script()
                .contains("const appContent = false;")
        );
    }

    #[test]
    fn deliveries_require_the_grant_and_carry_the_receive_token() {
        let bridge = Bridge::new(None, []).unwrap();
        let delivery = bridge.delivery(r#"["a","1"],"#);
        assert!(delivery.starts_with(&format!(
            "if (window.__unityWryBridgeGrant === \"{}\")",
            bridge.delivery_marker
        )));
        assert!(delivery.contains(&format!(
            "__receive(\"{}\",[[\"a\",\"1\"],]",
            bridge.receive_token
        )));
        assert!(bridge.install_script().contains(&bridge.receive_token));
        assert_ne!(bridge.ipc_token, bridge.receive_token);
    }
}
