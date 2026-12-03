use std::ptr::NonNull;

use block2::RcBlock;
use objc2::{MainThreadMarker, rc::Retained, runtime::AnyObject, sel};
use objc2_app_kit::{NSEvent, NSEventMask, NSEventModifierFlags, NSMenu, NSView};
use objc2_foundation::NSString;
use wry::{WebView, WebViewExtMacOS, WryWebView};

/// Editing key equivalents normally supplied by a macOS browser's Edit menu.
pub fn macos_edit_menu(mtm: MainThreadMarker, view: &WryWebView) -> Retained<NSMenu> {
    let menu = NSMenu::new(mtm);
    for (title, key, action) in [
        ("Select All", "a", sel!(selectAll:)),
        ("Copy", "c", sel!(copy:)),
        ("Cut", "x", sel!(cut:)),
        ("Paste", "v", sel!(paste:)),
    ] {
        // These are standard one-argument editing actions on the WebView.
        unsafe {
            let item = menu.addItemWithTitle_action_keyEquivalent(
                &NSString::from_str(title),
                Some(action),
                &NSString::from_str(key),
            );
            item.setTarget(Some(view));
        }
    }
    menu
}

pub(crate) struct EditKeys(Retained<AnyObject>);

impl EditKeys {
    pub(crate) fn attach(browser: &WebView) -> Result<Self, String> {
        let mtm = MainThreadMarker::new().ok_or("WebView editing requires the main thread")?;
        let view = browser.webview();
        let menu = macos_edit_menu(mtm, &view);
        // Unity owns the player's main menu. Route editing equivalents only while this
        // particular WebView owns the first responder of the receiving window.
        let handler = RcBlock::new(move |raw: NonNull<NSEvent>| {
            let event = unsafe { raw.as_ref() };
            if event
                .modifierFlags()
                .contains(NSEventModifierFlags::Command)
                && let Some(window) = event.window(mtm)
                && window
                    .firstResponder()
                    .and_then(|r| r.downcast::<NSView>().ok())
                    .is_some_and(|r| r.isDescendantOf(&view))
                && menu.performKeyEquivalent(event)
            {
                return std::ptr::null_mut();
            }
            raw.as_ptr()
        });
        unsafe {
            NSEvent::addLocalMonitorForEventsMatchingMask_handler(NSEventMask::KeyDown, &handler)
        }
        .map(Self)
        .ok_or_else(|| "Could not register WebView editing shortcuts".into())
    }
}

impl Drop for EditKeys {
    fn drop(&mut self) {
        unsafe { NSEvent::removeMonitor(&self.0) }
    }
}
