use std::cell::{Cell, RefCell};

use objc2::{
    DeclaredClass, MainThreadMarker, MainThreadOnly, define_class, msg_send,
    rc::Retained,
    runtime::{NSObject, NSObjectProtocol, ProtocolObject},
    sel,
};
use objc2_app_kit::{
    NSApplication, NSApplicationActivationOptions, NSColorPanel, NSPopover,
    NSPopoverDidCloseNotification, NSPopoverWillShowNotification, NSRunningApplication,
    NSWindowWillCloseNotification, NSWorkspace,
};
use objc2_foundation::{NSNotification, NSNotificationCenter, NSNumber, NSString, ns_string};
use objc2_web_kit::{
    WKContentWorld, WKScriptMessage, WKScriptMessageHandler, WKUserContentController, WKUserScript,
    WKUserScriptInjectionTime, WKWebViewConfiguration,
};

#[derive(Default)]
pub(super) struct State {
    editor_pid: Cell<i32>,
    editing: Cell<bool>,
    popover: RefCell<Option<Retained<NSPopover>>>,
    previous_app: RefCell<Option<Retained<NSRunningApplication>>>,
}

define_class!(
    #[unsafe(super(NSObject))]
    #[thread_kind = MainThreadOnly]
    #[ivars = State]
    pub(super) struct PreviewFocus;

    unsafe impl NSObjectProtocol for PreviewFocus {}

    unsafe impl WKScriptMessageHandler for PreviewFocus {
        #[unsafe(method(userContentController:didReceiveScriptMessage:))]
        fn text_input(&self, _: &WKUserContentController, message: &WKScriptMessage) {
            self.update_text_input(message);
        }
    }

    impl PreviewFocus {
        #[unsafe(method(popoverWillShow:))]
        fn will_show(&self, notification: &NSNotification) {
            let Some(popover) = notification.object().and_then(|obj| obj.downcast::<NSPopover>().ok()) else { return };
            self.ivars().popover.replace(Some(popover));
            let app = NSApplication::sharedApplication(self.mtm());
            if !app.isActive() {
                // An inactive accessory process can display the palette but its first click is lost.
                self.activate(NSWorkspace::sharedWorkspace().frontmostApplication());
            }
        }

        #[unsafe(method(popoverDidClose:))]
        fn did_close(&self, notification: &NSNotification) {
            let Some(closed) = notification.object().and_then(|obj| obj.downcast::<NSPopover>().ok()) else { return };
            if self.ivars().popover.borrow().as_deref() != Some(&*closed) { return; }
            self.ivars().popover.take();
            self.release_if_idle();
        }

        #[unsafe(method(windowWillClose:))]
        fn window_closing(&self, n: &NSNotification) {
            if !self.ivars().editing.get() && n.object().is_some_and(|obj| obj.downcast::<NSColorPanel>().is_ok()) {
                self.release_focus();
            }
        }
    }
);

impl PreviewFocus {
    pub(super) fn observe(mtm: MainThreadMarker) -> Retained<Self> {
        let observer = mtm.alloc::<Self>().set_ivars(State::default());
        unsafe {
            let observer: Retained<Self> = msg_send![super(observer), init];
            let center = NSNotificationCenter::defaultCenter();
            // Each selector accepts the NSNotification sent by AppKit on the main thread.
            for (name, selector) in [
                (NSPopoverWillShowNotification, sel!(popoverWillShow:)),
                (NSPopoverDidCloseNotification, sel!(popoverDidClose:)),
                (NSWindowWillCloseNotification, sel!(windowWillClose:)),
            ] {
                center.addObserver_selector_name_object(&observer, selector, Some(name), None);
            }
            observer
        }
    }

    pub(super) fn install_text_input(&self, config: &WKWebViewConfiguration, owner: i32) {
        self.ivars().editor_pid.set(owner);
        let mtm = self.mtm();
        unsafe {
            let world = WKContentWorld::worldWithName(ns_string!("UnityWRY Text Input"), mtm);
            let controller = config.userContentController();
            controller.addScriptMessageHandler_contentWorld_name(
                ProtocolObject::from_ref(self),
                &world,
                ns_string!("unityWryTextInput"),
            );
            controller.addUserScript(
                &WKUserScript::initWithSource_injectionTime_forMainFrameOnly_inContentWorld(
                    mtm.alloc(),
                    &NSString::from_str(include_str!("macos_text_input.js")),
                    WKUserScriptInjectionTime::AtDocumentStart,
                    false,
                    &world,
                ),
            );
        }
    }

    fn update_text_input(&self, message: &WKScriptMessage) {
        let Ok(editable) = (unsafe { message.body() }).downcast::<NSNumber>() else {
            return;
        };
        if !editable.boolValue() {
            self.end_text_input();
            return;
        }
        let Some(view) = (unsafe { message.webView() }) else {
            return;
        };
        let Some(window) = view.window() else { return };
        if !window.isVisible() {
            return;
        }
        if !NSApplication::sharedApplication(self.mtm()).isActive() {
            let previous = NSWorkspace::sharedWorkspace().frontmostApplication();
            // An asynchronous message from a background Editor must not steal focus.
            if previous.as_ref().map(|app| app.processIdentifier())
                != Some(self.ivars().editor_pid.get())
            {
                return;
            }
            self.activate(previous);
        }
        self.ivars().editing.set(true);
        window.makeKeyAndOrderFront(None);
        window.makeFirstResponder(Some(&view));
    }

    fn activate(&self, previous: Option<Retained<NSRunningApplication>>) {
        self.ivars().previous_app.replace(previous);
        #[allow(deprecated)]
        NSApplication::sharedApplication(self.mtm()).activateIgnoringOtherApps(true);
    }

    pub(super) fn end_text_input(&self) {
        if self.ivars().editing.replace(false) {
            self.release_if_idle();
        }
    }

    fn release_if_idle(&self) {
        if !self.ivars().editing.get()
            && self.ivars().popover.borrow().is_none()
            && (!NSColorPanel::sharedColorPanelExists(self.mtm())
                || !NSColorPanel::sharedColorPanel(self.mtm()).isVisible())
        {
            self.release_focus();
        }
    }

    pub(super) fn dismiss(&self) {
        self.ivars().editing.set(false);
        let open = self.ivars().popover.take();
        if let Some(popover) = open {
            popover.close();
        }
        if NSColorPanel::sharedColorPanelExists(self.mtm()) {
            let panel = NSColorPanel::sharedColorPanel(self.mtm());
            if panel.isVisible() {
                panel.close();
            }
        }
        self.release_focus();
    }

    fn release_focus(&self) {
        let Some(previous) = self.ivars().previous_app.take() else {
            return;
        };
        let app = NSApplication::sharedApplication(self.mtm());
        if app.isActive() {
            if objc2::available!(macos = 14.0) {
                app.yieldActivationToApplication(&previous);
            }
            previous.activateWithOptions(NSApplicationActivationOptions::empty());
        }
    }
}
