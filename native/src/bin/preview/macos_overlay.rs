use super::{Anchor, Size};
use objc2::{
    MainThreadMarker, MainThreadOnly, define_class, msg_send, rc::Retained, runtime::NSObject,
};
use objc2_app_kit::{
    NSBackingStoreType, NSColor, NSPanel, NSView, NSWindowCollectionBehavior, NSWindowOrderingMode,
    NSWindowStyleMask, NSWorkspace,
};
use objc2_foundation::{
    NSArray, NSDictionary, NSIntersectsRect, NSNumber, NSPoint, NSRect, NSSize, NSString,
};
use raw_window_handle::{
    AppKitWindowHandle, HandleError, HasWindowHandle, RawWindowHandle, WindowHandle,
};
use std::{
    ptr::NonNull,
    time::{Duration, Instant},
};

#[derive(Clone, Copy, serde::Deserialize)]
pub(crate) struct Placement {
    pane: Anchor,
    window: Anchor,
    page: Anchor,
    viewport: Size,
}

define_class!(
    #[unsafe(super(NSPanel))]
    struct OverlayPanel;

    impl OverlayPanel {
        #[unsafe(method(canBecomeKeyWindow))]
        fn can_become_key(&self) -> bool {
            true
        }

        #[unsafe(method(canBecomeMainWindow))]
        fn can_become_main(&self) -> bool {
            false
        }
    }
);

pub(super) struct Overlay {
    panel: Retained<OverlayPanel>,
    // WRY needs a live content view handle during construction.
    initial_view: Retained<NSView>,
    editor_pid: i32,
    placement: Option<Placement>,
    parent: Option<isize>,
    next_order: Instant,
}

impl Overlay {
    pub(super) fn new(
        mtm: MainThreadMarker,
        editor_pid: i32,
        transparent: bool,
        background_rgba: Option<u32>,
    ) -> Self {
        let panel: Retained<OverlayPanel> = unsafe {
            msg_send![super(mtm.alloc::<OverlayPanel>().set_ivars(())),
                initWithContentRect: NSRect::new(NSPoint::ZERO, NSSize::new(1.0, 1.0)),
                styleMask: NSWindowStyleMask::Borderless | NSWindowStyleMask::NonactivatingPanel,
                backing: NSBackingStoreType::Buffered,
                defer: false]
        };
        panel.setTitle(objc2_foundation::ns_string!("UnityWRY Preview"));
        panel.setBecomesKeyOnlyIfNeeded(false);
        panel.setHidesOnDeactivate(false);
        panel.setHasShadow(false);
        panel.setAcceptsMouseMovedEvents(true);
        panel.setCollectionBehavior(
            NSWindowCollectionBehavior::CanJoinAllSpaces
                | NSWindowCollectionBehavior::FullScreenAuxiliary,
        );
        // WRY lets the window background show through before WebKit paints the page.
        let rgba = if transparent {
            0
        } else {
            background_rgba.unwrap_or(0xffff_ffff)
        };
        let [red, green, blue, alpha] = rgba.to_be_bytes().map(|c| f64::from(c) / 255.0);
        panel.setOpaque(alpha == 1.0);
        panel.setBackgroundColor(Some(&NSColor::colorWithSRGBRed_green_blue_alpha(
            red, green, blue, alpha,
        )));
        let initial_view = panel
            .contentView()
            .expect("AppKit created a panel without a content view");
        Self {
            panel,
            initial_view,
            editor_pid,
            placement: None,
            parent: None,
            next_order: Instant::now(),
        }
    }

    pub(super) fn place(&mut self, placement: Option<Placement>, page: &NSView, webview: &NSView) {
        let Some(placement) = placement else {
            self.placement = None;
            self.hide();
            return;
        };
        let Some(primary) = objc2_app_kit::NSScreen::screens(self.panel.mtm()).firstObject() else {
            self.placement = None;
            self.hide();
            return;
        };
        let frame = placement.window;
        let origin = NSPoint::new(frame.x, primary.frame().max().y - frame.y - frame.height);
        let requested = NSRect::new(origin, NSSize::new(frame.width, frame.height));
        let Some(clipped) = whole_points_inside(requested) else {
            self.placement = None;
            self.hide();
            return;
        };
        self.panel.setFrame_display(clipped, false);

        // Keep the page's position in the Editor when the panel clips fractional points.
        let child = placement.page;
        let child_origin = NSPoint::new(
            origin.x + child.x - clipped.origin.x,
            requested.max().y - child.y - child.height - clipped.origin.y,
        );
        let viewport = NSRect::new(
            NSPoint::ZERO,
            NSSize::new(
                f64::from(placement.viewport.width),
                f64::from(placement.viewport.height),
            ),
        );
        page.setFrame(NSRect::new(
            child_origin,
            NSSize::new(child.width, child.height),
        ));
        page.setBounds(viewport);
        webview.setFrame(viewport);
        self.panel.displayIfNeeded();
        self.placement = Some(placement);
        self.next_order = Instant::now();
        self.update_order();
    }

    pub(super) fn update_order(&mut self) -> Option<Instant> {
        let placement = self.placement?;
        let now = Instant::now();
        if now < self.next_order {
            return Some(self.next_order);
        }
        self.next_order = now + Duration::from_millis(80);
        let front = NSWorkspace::sharedWorkspace()
            .frontmostApplication()
            .map(|app| app.processIdentifier());
        if !front.is_some_and(|pid| pid == self.editor_pid || pid == std::process::id() as i32) {
            self.hide();
        } else if let Some((parent, level, already_above)) =
            editor_window(placement, self.editor_pid, self.panel.windowNumber() as u32)
        {
            let level_changed = self.panel.level() != level;
            if level_changed {
                self.panel.setLevel(level);
            }
            if level_changed
                || self.parent != Some(parent)
                || !already_above
                || !self.panel.isVisible()
            {
                self.panel
                    .orderWindow_relativeTo(NSWindowOrderingMode::Above, parent);
            }
            self.parent = Some(parent);
        } else {
            self.hide();
        }
        Some(self.next_order)
    }

    pub(super) fn set_click_through(&self, enabled: bool) {
        self.panel.setIgnoresMouseEvents(enabled);
    }

    pub(super) fn focus(&self, focused: bool, webview: &NSView) {
        let Some(parent) = self.parent else { return };
        if focused {
            self.panel.makeKeyWindow();
            self.panel.makeFirstResponder(Some(webview));
        } else if self.panel.isKeyWindow() {
            // Ordering out releases the keyboard focus acquired by a nonactivating panel.
            self.panel.orderOut(None);
            self.panel
                .orderWindow_relativeTo(NSWindowOrderingMode::Above, parent);
        }
    }

    fn hide(&mut self) {
        self.parent = None;
        if self.panel.isVisible() {
            self.panel.orderOut(None);
        }
    }
}

// AppKit rounds window frames to whole points. Keep every edge inside the
// viewport so that rounding cannot expose the panel background or cover a scrollbar.
fn whole_points_inside(frame: NSRect) -> Option<NSRect> {
    let min = NSPoint::new(frame.origin.x.ceil(), frame.origin.y.ceil());
    let max = frame.max();
    let size = NSSize::new(max.x.floor() - min.x, max.y.floor() - min.y);
    (size.width > 0.0 && size.height > 0.0).then(|| NSRect::new(min, size))
}

impl HasWindowHandle for Overlay {
    fn window_handle(&self) -> Result<WindowHandle<'_>, HandleError> {
        let view = NonNull::from(&*self.initial_view).cast();
        Ok(unsafe {
            WindowHandle::borrow_raw(RawWindowHandle::AppKit(AppKitWindowHandle::new(view)))
        })
    }
}

type WindowInfo = NSDictionary<NSString, NSObject>;

#[link(name = "CoreGraphics", kind = "framework")]
unsafe extern "C" {
    // CFArray, CFDictionary and CFString are toll-free bridged to these Foundation types.
    fn CGWindowListCopyWindowInfo(option: u32, relative_to: u32) -> *mut NSArray<WindowInfo>;
    fn CGRectMakeWithDictionaryRepresentation(dict: &NSObject, rect: &mut NSRect) -> bool;
    static kCGWindowOwnerPID: &'static NSString;
    static kCGWindowLayer: &'static NSString;
    static kCGWindowBounds: &'static NSString;
    static kCGWindowNumber: &'static NSString;
}

fn window_number(window: &WindowInfo, key: &NSString) -> Option<Retained<NSNumber>> {
    window.objectForKey(key)?.downcast().ok()
}

fn editor_window(
    placement: Placement,
    editor_pid: i32,
    panel_number: u32,
) -> Option<(isize, isize, bool)> {
    const ON_SCREEN_ONLY: u32 = 1;
    const EXCLUDE_DESKTOP: u32 = 1 << 4;
    let windows = unsafe {
        Retained::from_raw(CGWindowListCopyWindowInfo(
            ON_SCREEN_ONLY | EXCLUDE_DESKTOP,
            0,
        ))?
    };
    let frame = placement.window;
    let browser_rect = NSRect::new(
        NSPoint::new(frame.x, frame.y),
        NSSize::new(frame.width, frame.height),
    );
    let mut panel_above = false;
    let mut lowest_overlap = isize::MAX;
    for window in windows.iter() {
        let Some(number) = (unsafe { window_number(&window, kCGWindowNumber) }) else {
            continue;
        };
        let number = number.unsignedIntValue();
        if number == panel_number {
            panel_above = true;
        }
        if unsafe { window_number(&window, kCGWindowOwnerPID) }
            .is_some_and(|pid| pid.intValue() == editor_pid)
            && let (Some(bounds), Some(level)) = unsafe {
                (
                    window.objectForKey(kCGWindowBounds),
                    window_number(&window, kCGWindowLayer),
                )
            }
        {
            let mut rect = NSRect::ZERO;
            if !unsafe { CGRectMakeWithDictionaryRepresentation(&bounds, &mut rect) } {
                continue;
            }
            let level = level.integerValue();
            if placement.pane.contained_by(rect) {
                // A click raises Unity's window. Stay above it without waiting for the
                // next order check, unless another Editor window needs to cover the page.
                let panel_level = if lowest_overlap <= level {
                    level
                } else {
                    level + 1
                };
                return Some((number as isize, panel_level, panel_above));
            }
            if NSIntersectsRect(browser_rect, rect) {
                lowest_overlap = lowest_overlap.min(level);
                panel_above = false;
            }
        }
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn panel_rounding_stays_within_the_viewport() {
        let requested = NSRect::new(NSPoint::new(1093.5, 533.0), NSSize::new(370.5, 154.0));
        let clipped = NSRect::new(NSPoint::new(1094.0, 533.0), NSSize::new(370.0, 154.0));
        assert_eq!(whole_points_inside(requested), Some(clipped));

        let sliver = NSRect::new(NSPoint::new(-10.5, 3.5), NSSize::new(0.5, 20.0));
        assert_eq!(whole_points_inside(sliver), None);
    }
}
