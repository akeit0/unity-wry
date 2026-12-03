//! Observe the top-level URL and back/forward availability, including same-document navigation.

pub(super) use engine::{Observation, observe};

#[cfg(target_os = "windows")]
mod engine {
    use webview2_com::{
        HistoryChangedEventHandler, Microsoft::Web::WebView2::Win32::ICoreWebView2,
        SourceChangedEventHandler, take_pwstr,
    };
    use wry::{WebView, WebViewExtWindows};

    pub(crate) struct Observation {
        browser: ICoreWebView2,
        history_token: i64,
        source_token: Option<i64>,
    }

    pub(crate) fn observe(
        view: &WebView,
        changed: impl Fn(bool, bool) + 'static,
        url_changed: impl Fn(String) + 'static,
    ) -> Result<Observation, String> {
        let browser = view.webview();
        let initial = (
            view.can_go_back().map_err(|e| e.to_string())?,
            view.can_go_forward().map_err(|e| e.to_string())?,
        );
        changed(initial.0, initial.1);
        let handler = HistoryChangedEventHandler::create(Box::new(move |sender, _| {
            if let Some(sender) = sender {
                let mut back = Default::default();
                let mut forward = Default::default();
                unsafe {
                    sender.CanGoBack(&mut back)?;
                    sender.CanGoForward(&mut forward)?;
                }
                changed(back.as_bool(), forward.as_bool());
            }
            Ok(())
        }));
        let mut token = 0;
        unsafe { browser.add_HistoryChanged(&handler, &mut token) }.map_err(|e| e.to_string())?;
        let mut observation = Observation {
            browser,
            history_token: token,
            source_token: None,
        };
        if let Ok(url) = view.url() {
            url_changed(url);
        }
        let source = SourceChangedEventHandler::create(Box::new(move |sender, _| {
            if let Some(sender) = sender {
                let mut address = Default::default();
                unsafe {
                    sender.Source(&mut address)?;
                }
                url_changed(take_pwstr(address));
            }
            Ok(())
        }));
        let mut source_token = 0;
        unsafe {
            observation
                .browser
                .add_SourceChanged(&source, &mut source_token)
        }
        .map_err(|e| e.to_string())?;
        observation.source_token = Some(source_token);
        Ok(observation)
    }

    impl Drop for Observation {
        fn drop(&mut self) {
            unsafe {
                if let Some(token) = self.source_token {
                    let _ = self.browser.remove_SourceChanged(token);
                }
                let _ = self.browser.remove_HistoryChanged(self.history_token);
            }
        }
    }
}

#[cfg(target_os = "macos")]
mod engine {
    use objc2::{
        DeclaredClass, MainThreadOnly, define_class, msg_send,
        rc::Retained,
        runtime::{AnyObject, NSObject},
    };
    use objc2_foundation::{
        NSKeyValueObservingOptions, NSObjectNSKeyValueObserverRegistration, NSString, ns_string,
    };
    use objc2_web_kit::WKWebView;
    use std::ffi::c_void;
    use wry::{WebView, WebViewExtMacOS, WryWebView};

    struct Callbacks {
        history: Box<dyn Fn(bool, bool)>,
        url: Box<dyn Fn(String)>,
    }

    define_class!(
        #[unsafe(super(NSObject))]
        #[thread_kind = MainThreadOnly]
        #[ivars = Callbacks]
        struct UnityWryNavigationObserver;

        impl UnityWryNavigationObserver {
            #[unsafe(method(observeValueForKeyPath:ofObject:change:context:))]
            fn changed(&self, key: &NSString, view: &WKWebView, _: Option<&AnyObject>, _: *mut c_void) {
                if key == ns_string!("URL") {
                    if let Some(url) = unsafe { view.URL() }.and_then(|url| url.absoluteString()) {
                        (self.ivars().url)(url.to_string());
                    }
                } else {
                    (self.ivars().history)(unsafe { view.canGoBack() }, unsafe { view.canGoForward() });
                }
            }
        }
    );

    pub(crate) struct Observation(Retained<WryWebView>, Retained<UnityWryNavigationObserver>);

    pub(crate) fn observe(
        view: &WebView,
        changed: impl Fn(bool, bool) + 'static,
        url_changed: impl Fn(String) + 'static,
    ) -> Result<Observation, String> {
        let view = view.webview();
        let observer = view
            .mtm()
            .alloc::<UnityWryNavigationObserver>()
            .set_ivars(Callbacks {
                history: Box::new(changed),
                url: Box::new(url_changed),
            });
        unsafe {
            let observer: Retained<UnityWryNavigationObserver> = msg_send![super(observer), init];
            for key in [
                ns_string!("canGoBack"),
                ns_string!("canGoForward"),
                ns_string!("URL"),
            ] {
                view.addObserver_forKeyPath_options_context(
                    &observer,
                    key,
                    NSKeyValueObservingOptions::Initial,
                    std::ptr::null_mut(),
                );
            }
            Ok(Observation(view, observer))
        }
    }

    impl Drop for Observation {
        fn drop(&mut self) {
            for key in [
                ns_string!("canGoBack"),
                ns_string!("canGoForward"),
                ns_string!("URL"),
            ] {
                unsafe { self.0.removeObserver_forKeyPath(&self.1, key) };
            }
        }
    }
}
