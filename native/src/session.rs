//! Platform-independent WebView session shared by the player plugin and the
//! Editor preview host.

use std::collections::BTreeMap;
use std::path::PathBuf;
use std::sync::Arc;

use wry::http::{HeaderMap, HeaderName, HeaderValue, Request};
use wry::{PageLoadEvent, WebView, WebViewBuilder};

use crate::assets;

mod bridge;
mod capture;
mod cookies;
mod dialogs;
mod evaluate;
mod focus;
mod load;
mod navigation;
mod permissions;
mod policy;
mod popups;
pub use permissions::{PermissionRules, supported_permissions};
mod resources;
pub(crate) use resources::MAX_RESPONSE_BYTES;

/// Events raised by a session. The numeric values are part of the C ABI.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum SessionEvent {
    Message(String),
    LoadStarted(String),
    LoadFinished(String),
    LoadFailed(String),
    PermissionRequested(String),
    DownloadChanged(String),
    CookieResult(String),
    TitleChanged(String),
    NewWindowRequested(String),
    HistoryChanged {
        back: bool,
        forward: bool,
    },
    UrlChanged(String),
    DocumentResult(String),
    NavigationBlocked(String),
    /// The main document's HTTP status code, raised just before its `LoadFinished`.
    HttpStatus(String),
    /// "terminated" or "unresponsive" for the page's content process, or "browser"
    /// when the whole browser process exited.
    ProcessFailed(String),
    ResourceExpired(String),
    ResourceRequest {
        id: u64,
        payload: String,
    },
}

impl SessionEvent {
    pub fn kind(&self) -> u32 {
        match self {
            Self::Message(_) => 1,
            Self::LoadStarted(_) => 2,
            Self::LoadFinished(_) => 3,
            Self::LoadFailed(_) => 12,
            Self::PermissionRequested(_) => 13,
            Self::DownloadChanged(_) => 14,
            Self::CookieResult(_) => 15,
            Self::TitleChanged(_) => 4,
            Self::NewWindowRequested(_) => 5,
            Self::HistoryChanged { .. } => 6,
            Self::UrlChanged(_) => 7,
            Self::DocumentResult(_) => 8,
            Self::NavigationBlocked(_) => 10,
            Self::HttpStatus(_) => 16,
            Self::ProcessFailed(_) => 17,
            Self::ResourceExpired(_) => 11,
            Self::ResourceRequest { .. } => 9,
        }
    }

    pub fn payload(&self) -> &str {
        match self {
            Self::ResourceRequest { payload, .. } => payload,
            Self::Message(value)
            | Self::LoadStarted(value)
            | Self::CookieResult(value)
            | Self::DownloadChanged(value)
            | Self::PermissionRequested(value)
            | Self::LoadFailed(value)
            | Self::LoadFinished(value)
            | Self::TitleChanged(value)
            | Self::NewWindowRequested(value)
            | Self::UrlChanged(value)
            | Self::ResourceExpired(value)
            | Self::NavigationBlocked(value)
            | Self::ProcessFailed(value)
            | Self::HttpStatus(value)
            | Self::DocumentResult(value) => value,
            Self::HistoryChanged { back, forward } => match (back, forward) {
                (false, false) => "none",
                (true, false) => "back",
                (false, true) => "forward",
                (true, true) => "both",
            },
        }
    }
}

pub(super) fn browser_headers(fields: BTreeMap<String, String>) -> Result<HeaderMap, String> {
    let mut headers = HeaderMap::new();
    for (name, value) in fields {
        let name = HeaderName::from_bytes(name.as_bytes()).map_err(|e| e.to_string())?;
        if matches!(
            name.as_str(),
            "content-length"
                | "content-type"
                | "transfer-encoding"
                | "connection"
                | "upgrade"
                | "trailer"
        ) {
            return Err(format!("The browser transport owns the {name} header"));
        }
        let value = HeaderValue::from_str(&value).map_err(|e| e.to_string())?;
        if headers.insert(name, value).is_some() {
            return Err("Duplicate HTTP header".into());
        }
    }
    Ok(headers)
}

pub type CancelNavigation = Box<dyn Fn(&str) -> bool>;

pub struct SessionOptions {
    pub cancel_navigation: Option<CancelNavigation>,
    pub url: Option<String>,
    pub html: Option<String>,
    pub initialization_script: Option<String>,
    pub disable_bridge: bool,
    #[cfg(target_os = "windows")]
    pub browser_shortcuts: bool,
    pub context_menu: bool,
    pub permissions: Option<PermissionRules>,
    pub download_directory: Option<String>,
    pub bridge_origins: Option<Vec<String>>,
    pub resource_host: Option<String>,
    pub navigation_origins: Option<Vec<String>>,
    pub headers: BTreeMap<String, String>,
}

pub struct WebViewSession {
    // Disconnect the observer before releasing the underlying view.
    _navigation: navigation::Observation,
    _load: load::Observation,
    _popups: popups::Observation,
    _dialogs: dialogs::Observation,
    policy: Arc<policy::NavigationPolicy>,
    /// The page bridge, unless Unity messaging is disabled.
    ///
    /// ```js
    /// unity.send("score", { value: 10 });         // -> WebView.Messages.Subscribe<Score>(...)
    /// unity.on("health", hp => render(hp));       // <- WebView.Messages.Send("health", hp)
    /// unity.postMessage("raw text");              // -> WebView.Messages.Received
    /// ```
    bridge: Option<Arc<bridge::Bridge>>,
    // Complete pending protocol requests before the browser is released.
    resources: Option<Arc<resources::Resources>>,
    webview: WebView,
    sites: assets::Sites,
    on_event: Arc<dyn Fn(SessionEvent) + Send + Sync>,
}

fn blocked_error(message: impl Into<String>) -> wry::Error {
    std::io::Error::new(std::io::ErrorKind::PermissionDenied, message.into()).into()
}

/// Maps a local page address to its site's browser address after checking the
/// policy, and lets this browser serve that folder. Other addresses pass through.
fn browser_address(
    sites: &assets::Sites,
    policy: &policy::NavigationPolicy,
    address: &str,
) -> Result<String, String> {
    let page = assets::local_page(address);
    let url = page.as_ref().map_or(address, |page| page.url.as_str());
    if !policy.allows(url) {
        return Err(format!("Navigation blocked: {url}"));
    }
    if let Some(page) = &page {
        assets::register(sites, page)?;
    }
    Ok(url.to_owned())
}

impl WebViewSession {
    pub fn has_keyboard_focus(&self) -> bool {
        focus::has_keyboard_focus(&self.webview)
    }

    pub fn webview(&self) -> &WebView {
        &self.webview
    }

    /// Adds the bridge, asset protocol and event handlers to `builder`, then
    /// lets `build` attach it to a window.
    pub fn new<'a>(
        mut builder: WebViewBuilder<'a>,
        options: SessionOptions,
        on_event: impl Fn(SessionEvent) + Send + Sync + 'static,
        build: impl FnOnce(WebViewBuilder<'a>) -> Result<WebView, String>,
    ) -> Result<Self, String> {
        let SessionOptions {
            cancel_navigation,
            url,
            html,
            initialization_script,
            disable_bridge,
            #[cfg(target_os = "windows")]
            browser_shortcuts,
            context_menu,
            permissions,
            download_directory,
            bridge_origins,
            resource_host,
            navigation_origins,
            headers,
        } = options;
        #[cfg(target_os = "windows")]
        {
            use wry::WebViewBuilderExtWindows;
            builder = builder
                .with_browser_accelerator_keys(browser_shortcuts)
                .with_default_context_menus(context_menu);
        }
        #[cfg(target_os = "macos")]
        if !context_menu {
            // WKWebView's default page menu is the default action of this event.
            // Install in subframes too, and leave custom page listeners intact.
            builder = builder.with_initialization_script_for_main_only(
                "window.addEventListener('contextmenu', event => event.preventDefault(), true);",
                false,
            );
        }
        let policy = Arc::new(policy::NavigationPolicy::new(navigation_origins)?);
        let sites = assets::Sites::default();
        let url = url
            .map(|url| browser_address(&sites, &policy, &url))
            .transpose()?;
        let popup_policy = Arc::clone(&policy);
        let navigation_policy = Arc::clone(&policy);
        let on_event: Arc<dyn Fn(SessionEvent) + Send + Sync> = Arc::new(on_event);
        if let Some(directory) = download_directory {
            let directory = PathBuf::from(directory);
            let save = !directory.as_os_str().is_empty();
            if save && !(directory.is_absolute() && directory.is_dir()) {
                return Err("Downloads require an existing absolute directory".into());
            }
            let started = Arc::clone(&on_event);
            builder = builder.with_download_started_handler(move |url, path| {
                let name = path
                    .file_name()
                    .map(|name| name.to_string_lossy().into_owned());
                // The remote filename is metadata. Let the app choose the final name.
                let target = save.then(|| directory.join(uuid::Uuid::new_v4().to_string()));
                started(SessionEvent::DownloadChanged(
                    serde_json::json!({
                        "url": url, "suggestedFileName": name, "filePath": target,
                        "state": if save { 1 } else { 0 }
                    })
                    .to_string(),
                ));
                if let Some(target) = target {
                    *path = target;
                }
                save
            });
            if save {
                let finished = Arc::clone(&on_event);
                builder = builder.with_download_completed_handler(move |url, path, success| {
                    finished(SessionEvent::DownloadChanged(
                        serde_json::json!({
                            "url": url, "filePath": path, "state": if success { 2 } else { 3 }
                        })
                        .to_string(),
                    ));
                });
            }
        }
        if let Some(rules) = permissions {
            rules.validate()?;
            builder = rules.install(builder, Arc::clone(&on_event));
        }
        let (ipc, load, title, popup) = (
            Arc::clone(&on_event),
            Arc::clone(&on_event),
            Arc::clone(&on_event),
            Arc::clone(&on_event),
        );
        let report_popup: popups::Report = Arc::new(move |url: String| {
            popup(if popup_policy.allows(&url) {
                SessionEvent::NewWindowRequested(url)
            } else {
                SessionEvent::NavigationBlocked(url)
            })
        });

        let resources = if let Some(host) = resource_host {
            let resources = Arc::new(resources::Resources::new(
                host,
                url.as_deref(),
                Arc::clone(&policy),
            )?);
            builder = resources.install(builder, Arc::clone(&on_event));
            Some(resources)
        } else {
            None
        };
        // Without an explicit list, trust the opened page's origin and the app's own content.
        let opened_origins = [
            url.as_deref().and_then(policy::address_origin),
            resources.as_ref().map(|r| r.own_origin().to_owned()),
        ];
        let bridge = (!disable_bridge)
            .then(|| {
                bridge::Bridge::new(bridge_origins, opened_origins.into_iter().flatten())
                    .map(Arc::new)
            })
            .transpose()?;
        if let Some(bridge) = &bridge {
            let rules = Arc::clone(bridge);
            builder = builder
                .with_initialization_script(bridge.install_script())
                .with_ipc_handler(move |request: Request<String>| {
                    if let Some(message) = rules.message(request) {
                        ipc(SessionEvent::Message(message));
                    }
                });
        }
        let blocked = Arc::clone(&on_event);
        let allow_navigation = move |url: &str| {
            if navigation_policy.allows(url)
                && !cancel_navigation.as_ref().is_some_and(|cancel| cancel(url))
            {
                return true;
            }
            blocked(SessionEvent::NavigationBlocked(url.to_owned()));
            false
        };
        #[cfg(target_os = "windows")]
        {
            builder = builder.with_navigation_handler(move |url| allow_navigation(&url));
        }
        let serving = Arc::clone(&sites);
        builder = builder
            .with_asynchronous_custom_protocol(
                assets::SCHEME.into(),
                move |_id, request, responder| {
                    let folder = request.uri().host().and_then(|key| {
                        serving
                            .lock()
                            .ok()
                            .and_then(|sites| sites.get(key).cloned())
                    });
                    assets::serve_async(request, folder, responder);
                },
            )
            .with_on_page_load_handler(move |event, url| {
                // The load observer reports completion with the response status.
                if matches!(event, PageLoadEvent::Started) {
                    load(SessionEvent::LoadStarted(url))
                }
            })
            .with_document_title_changed_handler(move |value| {
                title(SessionEvent::TitleChanged(value))
            });
        builder = popups::install(builder, Arc::clone(&report_popup));

        if let Some(script) = initialization_script.filter(|script| !script.is_empty()) {
            // WebView2 installs document scripts in subframes as well.
            builder = builder.with_initialization_script(format!(
                "if (window === window.top) {{ (() => {{\n{script}\n}})(); }}"
            ));
        }
        if let Some(url) = url {
            let navigation = assets::navigation_url(&url).into_owned();
            builder = if headers.is_empty() {
                builder.with_url(navigation)
            } else {
                builder.with_url_and_headers(navigation, browser_headers(headers)?)
            };
        } else if let Some(html) = html {
            builder = builder.with_html(html);
        }

        let webview = build(builder)?;
        let popup_observation = popups::observe(&webview, report_popup)?;
        let dialog_observation = dialogs::observe(&webview)?;
        let outcome = Arc::clone(&on_event);
        let load_observation = load::observe(
            &webview,
            #[cfg(target_os = "macos")]
            allow_navigation,
            move |result| match result {
                load::Outcome::Finished { url, status } => {
                    if let Some(status) = status {
                        outcome(SessionEvent::HttpStatus(status.to_string()));
                    }
                    outcome(SessionEvent::LoadFinished(url));
                }
                load::Outcome::Failed { url, message } => outcome(SessionEvent::LoadFailed(
                    serde_json::json!({"url":url, "message":message}).to_string(),
                )),
                load::Outcome::ProcessFailed(reason) => {
                    outcome(SessionEvent::ProcessFailed(reason.into()))
                }
            },
        )?;
        let previous = std::cell::Cell::new(None);
        let location = Arc::clone(&on_event);
        let history = Arc::clone(&on_event);
        let observation = navigation::observe(
            &webview,
            move |back, forward| {
                let state = Some((back, forward));
                if previous.replace(state) != state {
                    history(SessionEvent::HistoryChanged { back, forward });
                }
            },
            move |url| {
                if !url.is_empty() {
                    location(SessionEvent::UrlChanged(url));
                }
            },
        )?;
        Ok(Self {
            _navigation: observation,
            _load: load_observation,
            _popups: popup_observation,
            _dialogs: dialog_observation,
            policy,
            bridge,
            resources,
            webview,
            sites,
            on_event,
        })
    }

    /// Loads a URL. A local page address, `unitywry://file/<absolute path>`,
    /// opens the page from its folder's site.
    pub fn navigate(&self, url: &str, headers: BTreeMap<String, String>) -> wry::Result<()> {
        let address = match browser_address(&self.sites, &self.policy, url) {
            Ok(address) => address,
            Err(error) => {
                let address = assets::local_page(url).map_or_else(|| url.to_owned(), |p| p.url);
                if !self.policy.allows(&address) {
                    (self.on_event)(SessionEvent::NavigationBlocked(address));
                    return Err(blocked_error("Navigation blocked"));
                }
                return Err(std::io::Error::new(std::io::ErrorKind::NotFound, error).into());
            }
        };
        let address = assets::navigation_url(&address);
        if headers.is_empty() {
            self.webview.load_url(&address)?;
        } else {
            let headers = browser_headers(headers)
                .map_err(|e| std::io::Error::new(std::io::ErrorKind::InvalidInput, e))?;
            self.webview.load_url_with_headers(&address, headers)?;
        }
        #[cfg(target_os = "windows")]
        self._load.requested(&address);
        Ok(())
    }

    pub fn load_html(&self, html: &str) -> wry::Result<()> {
        self.webview.load_html(html)
    }

    pub fn go_back(&self) -> wry::Result<()> {
        self.webview.go_back()
    }

    pub fn go_forward(&self) -> wry::Result<()> {
        self.webview.go_forward()
    }

    /// Evaluates an expression in the page's main world, awaits a returned Promise,
    /// and reports its JSON text or an error as a `DocumentResult` with this ID.
    pub fn eval_json(&self, id: u64, expression: &str) {
        let complete = self.complete_request(id, SessionEvent::DocumentResult);
        if let Err(error) = evaluate::submit(&self.webview, expression, complete.clone()) {
            complete(Err(error));
        }
    }

    pub fn capture_png(&self, id: u64) {
        let complete = self.complete_request(id, SessionEvent::DocumentResult);
        if let Err(error) = capture::png(&self.webview, complete.clone()) {
            complete(Err(error));
        }
    }

    pub fn cookies(&self, id: u64, url: &str, operation: &str) {
        let complete = self.complete_request(id, SessionEvent::CookieResult);
        if let Err(error) = cookies::submit(&self.webview, url, operation, complete.clone()) {
            complete(Err(error));
        }
    }

    fn complete_request(
        &self,
        id: u64,
        event: fn(String) -> SessionEvent,
    ) -> impl Fn(Result<String, String>) + Clone + use<> {
        let receive = Arc::clone(&self.on_event);
        move |result| {
            let envelope = match result {
                Ok(value) => serde_json::json!({"value": value}),
                Err(error) => serde_json::json!({"error": error}),
            };
            receive(event(format!("{id}\n{envelope}")));
        }
    }

    pub fn respond_resource(
        &self,
        id: u64,
        status: u16,
        mime: &str,
        headers: std::collections::BTreeMap<String, String>,
        body: Vec<u8>,
    ) -> Result<(), String> {
        self.resources
            .as_ref()
            .ok_or("No resource handler registered")?
            .respond(id, status, mime, headers, body)
    }

    /// Ends a pending request with 500 when its reply cannot be decoded.
    pub fn fail_resource(&self, id: u64) {
        if let Some(resources) = &self.resources {
            resources.fail(id);
        }
    }

    pub fn expire_resources(&self) -> Option<std::time::Instant> {
        self.resources.as_ref().and_then(|r| {
            r.expire(|id| (self.on_event)(SessionEvent::ResourceExpired(id.to_string())))
        })
    }

    pub(crate) fn resource_pending(&self, id: u64) -> bool {
        self.resources.as_ref().is_some_and(|r| r.contains(id))
    }

    /// Delivers messages to the page's bridge. `entries` is a comma-separated
    /// list of `["type", "json"]` array literals, and a trailing comma is allowed.
    pub fn deliver_message(&self, entries: &str) -> wry::Result<()> {
        let bridge = self
            .bridge
            .as_ref()
            .ok_or_else(|| blocked_error("Unity messaging is disabled"))?;
        self.eval(&bridge.delivery(entries))
    }

    pub fn eval(&self, script: &str) -> wry::Result<()> {
        self.webview.evaluate_script(script)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn local_addresses_register_their_folder_and_remote_ones_pass_through() {
        let dir = std::env::temp_dir().join(format!("unity_wry_site_{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let page = dir.join("index.html");
        std::fs::write(&page, "<p>hi</p>").unwrap();
        let path = page.to_string_lossy().replace('\\', "/");
        let path = path.trim_start_matches('/');
        let address = format!("unitywry://file/{path}#top");
        let sites = assets::Sites::default();
        let open = policy::NavigationPolicy::new(None).unwrap();

        let url = browser_address(&sites, &open, &address).unwrap();
        let key = assets::local_page(&address).unwrap().key;
        assert_eq!(url, format!("unitywry://{key}/index.html#top"));
        assert_eq!(
            sites.lock().unwrap().get(&key),
            Some(&dir.canonicalize().unwrap())
        );
        assert_eq!(
            browser_address(&sites, &open, "https://example.test/a").unwrap(),
            "https://example.test/a"
        );
        let missing = format!("unitywry://file/{path}/missing/index.html");
        assert!(browser_address(&sites, &open, &missing).is_err());

        // A policy names the site origin, and a blocked page is not registered.
        let other = format!("unitywry://file/{path}/../other/index.html");
        let site = format!("unitywry://{key}");
        let only_site = policy::NavigationPolicy::new(Some(vec![site])).unwrap();
        assert!(browser_address(&sites, &only_site, &address).is_ok());
        assert!(browser_address(&sites, &only_site, &other).is_err());
        assert_eq!(sites.lock().unwrap().len(), 1);
        let _ = std::fs::remove_dir_all(dir);
    }
}
