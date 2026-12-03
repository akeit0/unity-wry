//! Popups would escape the Unity window, so every request is denied and
//! reported for the host to decide. Only popups the user started are reported:
//! WebKit already blocks script-only `window.open` by default, and WebView2
//! reports those requests with `IsUserInitiated` false.
use std::sync::Arc;

pub(super) use engine::{Observation, install, observe};

pub(super) type Report = Arc<dyn Fn(String) + Send + Sync>;

#[cfg(target_os = "windows")]
mod engine {
    use super::Report;
    use webview2_com::{
        Microsoft::Web::WebView2::Win32::ICoreWebView2, NewWindowRequestedEventHandler, take_pwstr,
    };
    use windows_core::{BOOL, PWSTR};
    use wry::{WebView, WebViewBuilder, WebViewExtWindows};

    pub(crate) struct Observation {
        browser: ICoreWebView2,
        token: i64,
    }

    // Without a WRY handler, WRY marks each request handled, so WebView2 opens
    // no window. This handler runs after it and reads the request's user flag.
    pub(crate) fn install(builder: WebViewBuilder<'_>, _: Report) -> WebViewBuilder<'_> {
        builder
    }

    pub(crate) fn observe(view: &WebView, report: Report) -> Result<Observation, String> {
        let browser = view.webview();
        let handler = NewWindowRequestedEventHandler::create(Box::new(move |_, args| {
            let Some(args) = args else { return Ok(()) };
            let mut user = BOOL::default();
            unsafe {
                args.SetHandled(true)?;
                args.IsUserInitiated(&mut user)?;
            }
            if user.as_bool() {
                let mut uri = PWSTR::null();
                unsafe { args.Uri(&mut uri)? };
                report(take_pwstr(uri));
            }
            Ok(())
        }));
        let mut token = 0;
        unsafe { browser.add_NewWindowRequested(&handler, &mut token) }
            .map_err(|e| e.to_string())?;
        Ok(Observation { browser, token })
    }

    impl Drop for Observation {
        fn drop(&mut self) {
            let _ = unsafe { self.browser.remove_NewWindowRequested(self.token) };
        }
    }
}

#[cfg(target_os = "macos")]
mod engine {
    use super::Report;
    use wry::{NewWindowResponse, WebView, WebViewBuilder};

    pub(crate) struct Observation;

    pub(crate) fn install(builder: WebViewBuilder<'_>, report: Report) -> WebViewBuilder<'_> {
        builder.with_new_window_req_handler(move |url, _| {
            report(url);
            NewWindowResponse::Deny
        })
    }

    pub(crate) fn observe(_: &WebView, _: Report) -> Result<Observation, String> {
        Ok(Observation)
    }
}
