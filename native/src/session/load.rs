//! Browser completion callbacks distinguish a successful document from a
//! transport failure. An HTTP error response is still a loaded document, and
//! its status code is reported with the completion.
pub(super) use engine::{Observation, observe};

/// The end of a main-document load, or a failure of the page's browser processes.
pub(crate) enum Outcome {
    /// `status` is the main document's HTTP status, when it had an HTTP response.
    Finished {
        url: String,
        status: Option<u16>,
    },
    Failed {
        url: String,
        message: String,
    },
    /// "terminated", "unresponsive", or "browser". See `SessionEvent::ProcessFailed`.
    ProcessFailed(&'static str),
}

#[cfg(target_os = "macos")]
mod engine {
    use std::cell::{Cell, RefCell};

    use block2::{DynBlock, RcBlock};
    use objc2::{
        DeclaredClass, MainThreadOnly, Message, define_class, msg_send,
        rc::Retained,
        runtime::{AnyObject, NSObject, NSObjectProtocol, ProtocolObject, Sel},
        sel,
    };
    use objc2_foundation::{NSError, NSHTTPURLResponse, NSString, NSURL, ns_string};
    use objc2_web_kit::{
        WKNavigation, WKNavigationAction, WKNavigationActionPolicy, WKNavigationDelegate,
        WKNavigationResponse, WKNavigationResponsePolicy, WKWebView,
    };
    use wry::{WebView, WebViewExtMacOS, WryWebView};

    use super::Outcome;

    struct ProvisionalNavigation {
        navigation: Retained<WKNavigation>,
        blocked_url: Option<String>,
    }

    struct Callbacks {
        original: Retained<ProtocolObject<dyn WKNavigationDelegate>>,
        allow_navigation: Box<dyn Fn(&str) -> bool>,
        provisional: RefCell<Option<ProvisionalNavigation>>,
        provisional_url: RefCell<String>,
        // The main-frame response status of the navigation in progress.
        status: Cell<Option<u16>>,
        report: Box<dyn Fn(Outcome)>,
    }

    // WKWebView has one weak navigation delegate. Wrap WRY's delegate to apply
    // Unity's main-frame policy and report load failures.
    define_class!(
        #[unsafe(super(NSObject))]
        #[thread_kind = MainThreadOnly]
        #[ivars = Callbacks]
        struct UnityWryLoadDelegate;

        unsafe impl NSObjectProtocol for UnityWryLoadDelegate {
            #[unsafe(method(respondsToSelector:))]
            fn responds_to_selector(&self, selector: Sel) -> bool {
                let own: bool = unsafe { msg_send![super(self), respondsToSelector: selector] };
                own || self.ivars().original.respondsToSelector(selector)
            }
        }

        impl UnityWryLoadDelegate {
            #[unsafe(method(forwardingTargetForSelector:))]
            fn forward(&self, _: Sel) -> *const AnyObject {
                Retained::as_ptr(&self.ivars().original).cast()
            }
        }

        unsafe impl WKNavigationDelegate for UnityWryLoadDelegate {
            #[unsafe(method(webView:decidePolicyForNavigationAction:decisionHandler:))]
            unsafe fn decide_navigation(
                &self,
                view: &WKWebView,
                action: &WKNavigationAction,
                handler: &DynBlock<dyn Fn(WKNavigationActionPolicy)>,
            ) {
                let decide = |handler: &DynBlock<dyn Fn(WKNavigationActionPolicy)>| unsafe {
                    self.ivars().original.webView_decidePolicyForNavigationAction_decisionHandler(
                        view, action, handler,
                    );
                };
                // Subframes use WRY's default decision. Actions without a target
                // frame are handled separately by the popup delegate.
                if !unsafe { action.targetFrame().is_some_and(|frame| frame.isMainFrame()) } {
                    decide(handler);
                    return;
                }

                let url = unsafe { action.request().URL() }
                    .and_then(|url| url.absoluteString())
                    .map(|url| url.to_string());
                let delegate = self.retain();
                let handler = handler.copy();
                // Preserve WRY's download and cancel decisions and filter only
                // ordinary navigations.
                let filter = RcBlock::new(move |decision| {
                    let decision = if decision == WKNavigationActionPolicy::Allow
                        && !url.as_deref().is_some_and(|url| (delegate.ivars().allow_navigation)(url))
                    {
                        if let Some(active) = delegate.ivars().provisional.borrow_mut().as_mut() {
                            active.blocked_url.clone_from(&url);
                        }
                        WKNavigationActionPolicy::Cancel
                    } else {
                        decision
                    };
                    handler.call((decision,));
                });
                decide(&filter);
            }

            #[unsafe(method(webView:decidePolicyForNavigationResponse:decisionHandler:))]
            unsafe fn decide_response(
                &self,
                view: &WKWebView,
                response: &WKNavigationResponse,
                handler: &DynBlock<dyn Fn(WKNavigationResponsePolicy)>,
            ) {
                unsafe {
                    if response.isForMainFrame() {
                        let status = response
                            .response()
                            .downcast_ref::<NSHTTPURLResponse>()
                            .and_then(|http| u16::try_from(http.statusCode()).ok());
                        self.ivars().status.set(status);
                    }
                    if self.forwards(sel!(webView:decidePolicyForNavigationResponse:decisionHandler:)) {
                        self.ivars().original
                            .webView_decidePolicyForNavigationResponse_decisionHandler(view, response, handler);
                    } else {
                        handler.call((WKNavigationResponsePolicy::Allow,));
                    }
                }
            }

            #[unsafe(method(webView:didStartProvisionalNavigation:))]
            unsafe fn provisional(&self, view: &WKWebView, navigation: Option<&WKNavigation>) {
                self.ivars().provisional.replace(navigation.map(|navigation| ProvisionalNavigation {
                    navigation: navigation.retain(),
                    blocked_url: None,
                }));
                self.ivars().status.set(None);
                self.remember_url(view);
                if self.forwards(sel!(webView:didStartProvisionalNavigation:)) {
                    unsafe { self.ivars().original.webView_didStartProvisionalNavigation(view, navigation) };
                }
            }
            #[unsafe(method(webView:didFinishNavigation:))]
            unsafe fn did_finish(&self, view: &WKWebView, navigation: Option<&WKNavigation>) {
                self.take_provisional(navigation);
                let url = unsafe { view.URL() }
                    .and_then(|url| url.absoluteString())
                    .map_or_else(|| self.ivars().provisional_url.borrow().clone(), |url| url.to_string());
                (self.ivars().report)(Outcome::Finished { url, status: self.ivars().status.get() });
                if self.forwards(sel!(webView:didFinishNavigation:)) {
                    unsafe { self.ivars().original.webView_didFinishNavigation(view, navigation) };
                }
            }
            #[unsafe(method(webViewWebContentProcessDidTerminate:))]
            unsafe fn content_process_terminated(&self, view: &WKWebView) {
                self.ivars().provisional.replace(None);
                self.ivars().status.set(None);
                (self.ivars().report)(Outcome::ProcessFailed("terminated"));
                if self.forwards(sel!(webViewWebContentProcessDidTerminate:)) {
                    unsafe { self.ivars().original.webViewWebContentProcessDidTerminate(view) };
                }
            }
            #[unsafe(method(webView:didReceiveServerRedirectForProvisionalNavigation:))]
            unsafe fn redirected(&self, view: &WKWebView, navigation: Option<&WKNavigation>) {
                self.remember_url(view);
                if self.forwards(sel!(webView:didReceiveServerRedirectForProvisionalNavigation:)) {
                    unsafe {
                        self.ivars().original
                            .webView_didReceiveServerRedirectForProvisionalNavigation(view, navigation)
                    };
                }
            }
            #[unsafe(method(webView:didFailNavigation:withError:))]
            unsafe fn did_fail(&self, _: &WKWebView, navigation: Option<&WKNavigation>, error: &NSError) {
                self.failed(navigation, error);
            }
            #[unsafe(method(webView:didFailProvisionalNavigation:withError:))]
            unsafe fn did_fail_provisional(&self, _: &WKWebView, navigation: Option<&WKNavigation>, error: &NSError) {
                self.failed(navigation, error);
            }
        }
    );

    impl UnityWryLoadDelegate {
        // Methods this delegate implements hide WRY's, so each forwards when WRY has one.
        fn forwards(&self, selector: Sel) -> bool {
            self.ivars().original.respondsToSelector(selector)
        }

        fn remember_url(&self, view: &WKWebView) {
            if let Some(url) = unsafe { view.URL() }.and_then(|u| u.absoluteString()) {
                self.ivars().provisional_url.replace(url.to_string());
            }
        }

        fn take_provisional(
            &self,
            navigation: Option<&WKNavigation>,
        ) -> Option<ProvisionalNavigation> {
            let navigation = navigation?;
            let mut active = self.ivars().provisional.borrow_mut();
            if active
                .as_ref()
                .is_some_and(|active| std::ptr::eq(&*active.navigation, navigation))
            {
                active.take()
            } else {
                None
            }
        }

        fn failed(&self, navigation: Option<&WKNavigation>, error: &NSError) {
            let active = self.take_provisional(navigation);
            let domain = error.domain();
            if &*domain == ns_string!("NSURLErrorDomain") && error.code() == -999 {
                return; // A newer navigation superseded this one.
            }
            let info = error.userInfo();
            let url = info
                .objectForKey(ns_string!("NSErrorFailingURLKey"))
                .and_then(|value| value.downcast::<NSURL>().ok())
                .and_then(|url| url.absoluteString())
                .or_else(|| {
                    info.objectForKey(ns_string!("NSErrorFailingURLStringKey"))
                        .and_then(|value| value.downcast::<NSString>().ok())
                })
                .map(|url| url.to_string());
            if &*domain == ns_string!("WebKitErrorDomain") && error.code() == 102 {
                // A redirect denied by our policy interrupts the same provisional
                // navigation. Other policy interruptions can occur for downloads.
                let blocked_url = active.and_then(|active| active.blocked_url);
                if blocked_url.is_none() || blocked_url != url {
                    return;
                }
            }
            (self.ivars().report)(Outcome::Failed {
                url: url.unwrap_or_else(|| self.ivars().provisional_url.borrow().clone()),
                message: error.localizedDescription().to_string(),
            });
        }
    }

    pub(crate) struct Observation(Retained<WryWebView>, Retained<UnityWryLoadDelegate>);

    pub(crate) fn observe(
        view: &WebView,
        allow_navigation: impl Fn(&str) -> bool + 'static,
        report: impl Fn(Outcome) + 'static,
    ) -> Result<Observation, String> {
        let view = view.webview();
        unsafe {
            let original = view
                .navigationDelegate()
                .ok_or("Missing WebKit navigation delegate")?;
            let delegate = view
                .mtm()
                .alloc::<UnityWryLoadDelegate>()
                .set_ivars(Callbacks {
                    original,
                    allow_navigation: Box::new(allow_navigation),
                    provisional: Default::default(),
                    provisional_url: Default::default(),
                    status: Cell::new(None),
                    report: Box::new(report),
                });
            let delegate: Retained<UnityWryLoadDelegate> = msg_send![super(delegate), init];
            view.setNavigationDelegate(Some(ProtocolObject::from_ref(&*delegate)));
            Ok(Observation(view, delegate))
        }
    }

    impl Drop for Observation {
        fn drop(&mut self) {
            unsafe {
                self.0.setNavigationDelegate(Some(&self.1.ivars().original));
            }
        }
    }
}

#[cfg(target_os = "windows")]
mod engine {
    use std::{cell::RefCell, collections::VecDeque, rc::Rc};
    use webview2_com::{
        Microsoft::Web::WebView2::Win32::{
            COREWEBVIEW2_PROCESS_FAILED_KIND_BROWSER_PROCESS_EXITED,
            COREWEBVIEW2_PROCESS_FAILED_KIND_RENDER_PROCESS_EXITED,
            COREWEBVIEW2_PROCESS_FAILED_KIND_RENDER_PROCESS_UNRESPONSIVE,
            COREWEBVIEW2_WEB_ERROR_STATUS_OPERATION_CANCELED, ICoreWebView2,
            ICoreWebView2NavigationCompletedEventArgs2,
        },
        NavigationCompletedEventHandler, NavigationStartingEventHandler, ProcessFailedEventHandler,
        take_pwstr,
    };
    use windows_core::Interface;
    use wry::{WebView, WebViewExtWindows};

    use super::Outcome;

    pub(crate) struct Observation {
        browser: ICoreWebView2,
        requests: Rc<RefCell<VecDeque<url::Url>>>,
        latest: Rc<RefCell<Option<Navigation>>>,
        starting: i64,
        completed: Option<i64>,
        process_failed: Option<i64>,
    }

    struct Navigation {
        id: u64,
        url: String,
        blocked_redirect: bool,
        superseded: bool,
    }

    impl Observation {
        // Navigate returns before WebView2 delivers NavigationStarting. Match accepted
        // URLs in order so an aborted earlier request cannot finish the next document.
        pub(crate) fn requested(&self, address: &str) {
            if let Ok(target) = url::Url::parse(address) {
                // Fragment changes on the current page need not produce NavigationStarting.
                if target.fragment().is_some() {
                    let mut source = Default::default();
                    if unsafe { self.browser.Source(&mut source) }.is_ok()
                        && let Ok(current) = url::Url::parse(&take_pwstr(source))
                        && current[..url::Position::AfterQuery]
                            == target[..url::Position::AfterQuery]
                    {
                        return;
                    }
                }
                if let Some(active) = self.latest.borrow_mut().as_mut() {
                    active.superseded = true;
                }
                // WebView2 can coalesce consecutive requests for the same URL. Keep
                // a separate entry when another destination intervenes (C, B, C).
                let mut requests = self.requests.borrow_mut();
                if requests.back() != Some(&target) {
                    requests.push_back(target);
                }
            }
        }
    }
    pub(crate) fn observe(
        view: &WebView,
        report: impl Fn(Outcome) + 'static,
    ) -> Result<Observation, String> {
        let browser = view.webview();
        let latest = Rc::new(RefCell::new(None));
        let requests = Rc::new(RefCell::new(VecDeque::new()));
        let accepted = Rc::clone(&requests);
        let starting_url = latest.clone();
        let report = Rc::new(report);
        let report_blocked = report.clone();
        let starting = NavigationStartingEventHandler::create(Box::new(move |_, args| {
            if let Some(args) = args {
                let mut uri = Default::default();
                let mut id = 0;
                let mut redirected = Default::default();
                let mut canceled = Default::default();
                unsafe {
                    args.NavigationId(&mut id)?;
                    args.IsRedirected(&mut redirected)?;
                    args.Cancel(&mut canceled)?;
                    args.Uri(&mut uri)?;
                }
                // WRY's navigation handler runs first and sets Cancel. A denied
                // redirect can end the original navigation without a completion event.
                let url = take_pwstr(uri);
                let superseded = if redirected.as_bool() {
                    starting_url
                        .borrow()
                        .as_ref()
                        .is_some_and(|n: &Navigation| n.id == id && n.superseded)
                } else {
                    let mut accepted = accepted.borrow_mut();
                    url::Url::parse(&url)
                        .ok()
                        .and_then(|target| accepted.iter().position(|u| *u == target))
                        .is_some_and(|at| {
                            accepted.drain(..=at);
                            !accepted.is_empty()
                        })
                };
                let blocked_redirect = redirected.as_bool() && canceled.as_bool();
                if blocked_redirect && !superseded {
                    report_blocked(Outcome::Failed {
                        url: url.clone(),
                        message: "The browser blocked a redirect for this navigation.".into(),
                    });
                }
                *starting_url.borrow_mut() = Some(Navigation {
                    id,
                    url,
                    blocked_redirect,
                    superseded,
                });
            }
            Ok(())
        }));
        let mut token = 0;
        unsafe { browser.add_NavigationStarting(&starting, &mut token) }
            .map_err(|e| e.to_string())?;
        let mut observation = Observation {
            browser,
            requests,
            latest: latest.clone(),
            starting: token,
            completed: None,
            process_failed: None,
        };
        let report_process = report.clone();
        let completed = NavigationCompletedEventHandler::create(Box::new(move |sender, args| {
            let (Some(sender), Some(args)) = (sender, args) else {
                return Ok(());
            };
            let mut id = 0;
            let mut success = Default::default();
            unsafe {
                args.NavigationId(&mut id)?;
                args.IsSuccess(&mut success)?;
            }
            let latest = latest.borrow();
            let latest = latest.as_ref();
            if latest.is_some_and(|last| last.id != id || last.blocked_redirect || last.superseded)
            {
                return Ok(());
            }
            let mut source = Default::default();
            unsafe {
                sender.Source(&mut source)?;
            }
            let source = take_pwstr(source);
            let status = args
                .cast::<ICoreWebView2NavigationCompletedEventArgs2>()
                .ok()
                .and_then(|args| {
                    let mut code = 0;
                    unsafe { args.HttpStatusCode(&mut code) }.ok()?;
                    u16::try_from(code).ok().filter(|&code| code != 0)
                });
            let mut error = Default::default();
            if !success.as_bool() {
                unsafe {
                    args.WebErrorStatus(&mut error)?;
                }
                if error == COREWEBVIEW2_WEB_ERROR_STATUS_OPERATION_CANCELED {
                    return Ok(());
                }
            }
            // WebView2 can report an HTTP error page as unsuccessful. It is still a loaded document.
            if success.as_bool() || status.is_some() {
                report(Outcome::Finished {
                    url: source,
                    status,
                });
            } else {
                report(Outcome::Failed {
                    url: latest.map_or(source, |last| last.url.clone()),
                    message: format!("WebView2 WebErrorStatus {}", error.0),
                });
            }
            Ok(())
        }));
        unsafe {
            observation
                .browser
                .add_NavigationCompleted(&completed, &mut token)
        }
        .map_err(|e| e.to_string())?;
        observation.completed = Some(token);

        let failed = ProcessFailedEventHandler::create(Box::new(move |_, args| {
            let Some(args) = args else {
                return Ok(());
            };
            let mut kind = Default::default();
            unsafe {
                args.ProcessFailedKind(&mut kind)?;
            }
            // Subframe, GPU, and utility process failures recover without the app.
            let reason = if kind == COREWEBVIEW2_PROCESS_FAILED_KIND_RENDER_PROCESS_EXITED {
                "terminated"
            } else if kind == COREWEBVIEW2_PROCESS_FAILED_KIND_RENDER_PROCESS_UNRESPONSIVE {
                "unresponsive"
            } else if kind == COREWEBVIEW2_PROCESS_FAILED_KIND_BROWSER_PROCESS_EXITED {
                "browser"
            } else {
                return Ok(());
            };
            report_process(Outcome::ProcessFailed(reason));
            Ok(())
        }));
        unsafe { observation.browser.add_ProcessFailed(&failed, &mut token) }
            .map_err(|e| e.to_string())?;
        observation.process_failed = Some(token);
        Ok(observation)
    }

    impl Drop for Observation {
        fn drop(&mut self) {
            unsafe {
                if let Some(token) = self.completed {
                    let _ = self.browser.remove_NavigationCompleted(token);
                }
                if let Some(token) = self.process_failed {
                    let _ = self.browser.remove_ProcessFailed(token);
                }
                let _ = self.browser.remove_NavigationStarting(self.starting);
            }
        }
    }
}
