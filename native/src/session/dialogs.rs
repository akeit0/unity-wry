//! JavaScript `alert`, `confirm`, and `prompt` dialogs. WebView2 shows its
//! own dialogs. WKWebView needs its UI delegate to present them, and WRY's
//! delegate does not, so WebKit would dismiss every dialog at once. This
//! wraps WRY's delegate and shows each dialog as a standard alert.
pub(super) use engine::{Observation, observe};

#[cfg(target_os = "macos")]
mod engine {
    use std::cell::RefCell;

    use block2::{DynBlock, RcBlock};
    use objc2::{
        DeclaredClass, MainThreadMarker, MainThreadOnly, Message, define_class, msg_send,
        rc::Retained,
        runtime::{AnyObject, Bool, NSObject, NSObjectProtocol, ProtocolObject, Sel},
    };
    use objc2_app_kit::{
        NSAlert, NSAlertFirstButtonReturn, NSModalResponse, NSTextField, NSWindow,
    };
    use objc2_foundation::{NSPoint, NSRect, NSSize, NSString, ns_string};
    use objc2_web_kit::{WKFrameInfo, WKUIDelegate, WKWebView};
    use wry::{WebView, WebViewExtMacOS, WryWebView};

    struct State {
        original: Option<Retained<ProtocolObject<dyn WKUIDelegate>>>,
        // WebKit requires every completion handler to run, so a dialog still
        // showing when the view closes is dismissed rather than dropped.
        sheet: RefCell<Option<(Retained<NSWindow>, Retained<NSAlert>)>>,
    }

    define_class!(
        #[unsafe(super(NSObject))]
        #[thread_kind = MainThreadOnly]
        #[ivars = State]
        struct UnityWryDialogDelegate;

        unsafe impl NSObjectProtocol for UnityWryDialogDelegate {
            #[unsafe(method(respondsToSelector:))]
            fn responds_to_selector(&self, selector: Sel) -> bool {
                let own: bool = unsafe { msg_send![super(self), respondsToSelector: selector] };
                own || self.ivars().original.as_ref().is_some_and(|o| o.respondsToSelector(selector))
            }
        }

        impl UnityWryDialogDelegate {
            #[unsafe(method(forwardingTargetForSelector:))]
            fn forward(&self, _: Sel) -> *const AnyObject {
                self.ivars().original.as_ref().map_or(std::ptr::null(), |o| Retained::as_ptr(o).cast())
            }
        }

        unsafe impl WKUIDelegate for UnityWryDialogDelegate {
            #[unsafe(method(webView:runJavaScriptAlertPanelWithMessage:initiatedByFrame:completionHandler:))]
            unsafe fn alert(
                &self,
                view: &WKWebView,
                message: &NSString,
                _: &WKFrameInfo,
                handler: &DynBlock<dyn Fn()>,
            ) {
                let handler = handler.copy();
                self.present(view, message, &[ns_string!("OK")], None, move |_, _| handler.call(()));
            }

            #[unsafe(method(webView:runJavaScriptConfirmPanelWithMessage:initiatedByFrame:completionHandler:))]
            unsafe fn confirm(
                &self,
                view: &WKWebView,
                message: &NSString,
                _: &WKFrameInfo,
                handler: &DynBlock<dyn Fn(Bool)>,
            ) {
                let handler = handler.copy();
                let buttons = [ns_string!("OK"), ns_string!("Cancel")];
                self.present(view, message, &buttons, None, move |ok, _| {
                    handler.call((Bool::new(ok),))
                });
            }

            #[unsafe(method(webView:runJavaScriptTextInputPanelWithPrompt:defaultText:initiatedByFrame:completionHandler:))]
            unsafe fn prompt(
                &self,
                view: &WKWebView,
                prompt: &NSString,
                default_text: Option<&NSString>,
                _: &WKFrameInfo,
                handler: &DynBlock<dyn Fn(*mut NSString)>,
            ) {
                let handler = handler.copy();
                let field = NSTextField::initWithFrame(
                    view.mtm().alloc(),
                    NSRect::new(NSPoint::new(0.0, 0.0), NSSize::new(260.0, 24.0)),
                );
                field.setStringValue(default_text.unwrap_or(ns_string!("")));
                let buttons = [ns_string!("OK"), ns_string!("Cancel")];
                self.present(view, prompt, &buttons, Some(field), move |ok, field| {
                    // Null reports a canceled prompt. The string stays alive through the call.
                    let text = field.filter(|_| ok).map(|field| field.stringValue());
                    let text = text.as_ref().map_or(std::ptr::null_mut(), |t| Retained::as_ptr(t).cast_mut());
                    handler.call((text,))
                });
            }
        }
    );

    impl UnityWryDialogDelegate {
        fn present(
            &self,
            view: &WKWebView,
            message: &NSString,
            buttons: &[&NSString],
            field: Option<Retained<NSTextField>>,
            done: impl Fn(bool, Option<&NSTextField>) + 'static,
        ) {
            let alert = NSAlert::new(view.mtm());
            alert.setMessageText(message);
            for title in buttons {
                alert.addButtonWithTitle(title);
            }
            if let Some(field) = &field {
                alert.setAccessoryView(Some(field));
                alert.window().setInitialFirstResponder(Some(field));
            }
            let finish = move |response: NSModalResponse| {
                done(response == NSAlertFirstButtonReturn, field.as_deref())
            };
            // A sheet keeps Unity's loop running. Editor overlays are child windows, so the
            // sheet attaches to the window they float over.
            let Some(window) = view.window().map(top_level).filter(|window| {
                window.isVisible() && window.alphaValue() > 0.0 && window.attachedSheet().is_none()
            }) else {
                // A hidden texture-host window or another open sheet: answer as WebKit
                // does without a dialog, which dismisses it.
                finish(0);
                return;
            };
            let me = self.retain();
            let finish = RcBlock::new(move |response| {
                me.ivars().sheet.take();
                finish(response);
            });
            self.ivars()
                .sheet
                .replace(Some((window.clone(), alert.clone())));
            alert.beginSheetModalForWindow_completionHandler(&window, Some(&finish));
        }
    }

    fn top_level(mut window: Retained<NSWindow>) -> Retained<NSWindow> {
        while let Some(parent) = window.parentWindow() {
            window = parent;
        }
        window
    }

    pub(crate) struct Observation(Retained<WryWebView>, Retained<UnityWryDialogDelegate>);

    pub(crate) fn observe(view: &WebView) -> Result<Observation, String> {
        let view = view.webview();
        let mtm = MainThreadMarker::from(&*view);
        let delegate = mtm.alloc::<UnityWryDialogDelegate>().set_ivars(State {
            original: unsafe { view.UIDelegate() },
            sheet: RefCell::default(),
        });
        let delegate: Retained<UnityWryDialogDelegate> =
            unsafe { msg_send![super(delegate), init] };
        unsafe { view.setUIDelegate(Some(ProtocolObject::from_ref(&*delegate))) };
        Ok(Observation(view, delegate))
    }

    impl Drop for Observation {
        fn drop(&mut self) {
            unsafe { self.0.setUIDelegate(self.1.ivars().original.as_deref()) };
            // Ending the sheet runs its handler, which completes the page's dialog.
            let sheet = self.1.ivars().sheet.borrow().clone();
            if let Some((window, alert)) = sheet {
                window.endSheet(&alert.window());
            }
        }
    }
}

#[cfg(not(target_os = "macos"))]
mod engine {
    use wry::WebView;

    pub(crate) struct Observation;

    pub(crate) fn observe(_: &WebView) -> Result<Observation, String> {
        Ok(Observation)
    }
}
