use super::{OverlayPlacement, OverlayRect};
use objc2::{
    ClassType, MainThreadMarker, MainThreadOnly, define_class, msg_send, rc::Retained,
    runtime::NSObjectProtocol,
};
use objc2_app_kit::{NSApplication, NSScreen, NSView, NSWindowOrderingMode};
use objc2_foundation::{NSIntersectsRect, NSPoint, NSRect, NSSize};
use std::cell::Cell;
use std::ptr::NonNull;
use wry::{WebView, WebViewExtMacOS};

impl OverlayRect {
    fn appkit(&self, top: f64) -> Option<NSRect> {
        ([self.x, self.y, self.width, self.height]
            .into_iter()
            .all(f64::is_finite)
            && self.width > 0.0
            && self.height > 0.0)
            .then(|| {
                NSRect::new(
                    NSPoint::new(self.x, top - self.y - self.height),
                    NSSize::new(self.width, self.height),
                )
            })
    }
}

define_class!(
    #[unsafe(super(NSView))]
    #[thread_kind = MainThreadOnly]
    struct ClippedOverlayView;

    impl ClippedOverlayView {
        #[unsafe(method(hitTest:))]
        fn hit_test(&self, point: NSPoint) -> *mut NSView {
            let hit: *mut NSView = unsafe { msg_send![super(self), hitTest: point] };
            // When the browser is hidden or click-through, pass the event to the host.
            if std::ptr::eq(hit, self as *const Self as *const NSView) {
                std::ptr::null_mut()
            } else {
                hit
            }
        }
    }
);

pub(crate) struct Overlay {
    clip: Retained<ClippedOverlayView>,
    page: Retained<ClippedOverlayView>,
    placement: Cell<Option<OverlayPlacement>>,
    visible: Cell<bool>,
}

impl Overlay {
    pub(crate) fn new(_: bool) -> Result<Self, String> {
        let mtm =
            MainThreadMarker::new().ok_or("window overlays require the AppKit main thread")?;
        let make_view = || unsafe {
            let view: Retained<ClippedOverlayView> = msg_send![
                super(mtm.alloc::<ClippedOverlayView>().set_ivars(())), initWithFrame: NSRect::ZERO
            ];
            view
        };
        let overlay = Self {
            clip: make_view(),
            page: make_view(),
            placement: Cell::new(None),
            visible: Cell::new(true),
        };
        overlay.clip.setClipsToBounds(true);
        overlay.clip.addSubview(&overlay.page);
        // WRY requires its parent to belong to an NSWindow before construction.
        let app = NSApplication::sharedApplication(mtm);
        let content = app
            .mainWindow()
            .and_then(|window| window.contentView())
            .or_else(|| {
                app.windows()
                    .iter()
                    .find(|window| window.isVisible())
                    .and_then(|window| window.contentView())
            })
            .ok_or("No host content view")?;
        overlay.clip.setHidden(true);
        content.addSubview(&overlay.clip);
        Ok(overlay)
    }

    pub(crate) fn configure(&self, _: &WebView) -> Result<(), String> {
        Ok(())
    }

    pub(crate) fn parent(&self) -> isize {
        NonNull::from(&*self.page).as_ptr() as isize
    }

    pub(crate) fn is_alive(&self) -> bool {
        // AppKit views are retained independently of their current host window.
        true
    }

    pub(crate) fn place(
        &self,
        placement: &OverlayPlacement,
        browser: &WebView,
    ) -> Result<(), String> {
        let attached = unsafe { self.clip.superview() };
        if self.placement.get() == Some(*placement)
            && let Some(content) = &attached
            && content.window().is_some_and(|window| {
                // A minimized host still owns the overlay even though AppKit marks it invisible.
                (window.isVisible() || window.isMiniaturized())
                    && window.contentView().as_deref() == Some(&**content)
            })
        {
            self.keep_above_host(content);
            return Ok(());
        }

        let mtm = self.clip.mtm();
        let top = NSScreen::screens(mtm)
            .firstObject()
            .ok_or("No AppKit screen for the window overlay")?
            .frame()
            .max()
            .y;
        let pane = placement.pane.appkit(top).ok_or("Invalid host pane")?;
        let clip = placement
            .clip
            .appkit(top)
            .ok_or("Invalid window overlay clip")?;
        let page = placement
            .page
            .appkit(top)
            .ok_or("Invalid window overlay bounds")?;

        // The caller reports the pane in screen points. Match the owning window by
        // containment so an unrelated focused or floating window stays separate.
        let windows = NSApplication::sharedApplication(mtm).windows();
        let window = windows
            .iter()
            .filter(|window| {
                let frame = window.frame();
                window.isVisible()
                    && frame.origin.x - 1.0 <= pane.origin.x
                    && frame.origin.y - 1.0 <= pane.origin.y
                    && frame.max().x + 1.0 >= pane.max().x
                    && frame.max().y + 1.0 >= pane.max().y
            })
            .min_by(|a, b| {
                let a = a.frame().size;
                let b = b.frame().size;
                (a.width * a.height).total_cmp(&(b.width * b.height))
            })
            .ok_or("No host window contains the host pane")?;
        let content = window
            .contentView()
            .ok_or("The host window has no content view")?;

        if attached.as_deref() != Some(&*content) {
            self.clip.removeFromSuperview();
            content.addSubview_positioned_relativeTo(&self.clip, NSWindowOrderingMode::Above, None);
        }
        self.clip
            .setFrame(content.convertRect_fromView(window.convertRectFromScreen(clip), None));
        self.page.setFrame(
            self.clip
                .convertRect_fromView(window.convertRectFromScreen(page), None),
        );
        self.page.setBounds(NSRect::new(
            NSPoint::ZERO,
            NSSize::new(
                f64::from(placement.viewport_width.max(1)),
                f64::from(placement.viewport_height.max(1)),
            ),
        ));
        browser.webview().setFrame(self.page.bounds());
        self.placement.set(Some(*placement));
        self.keep_above_host(&content);
        self.clip.setHidden(!self.visible.get());
        Ok(())
    }

    fn keep_above_host(&self, content: &NSView) {
        // Unity can insert its pane's Metal view above the overlay without moving the pane.
        // Leave other overlays and views outside the clip in their existing order.
        let clip: &NSView = &self.clip;
        let frame = clip.frame();
        let siblings = content.subviews();
        for index in (0..siblings.count()).rev() {
            let sibling = siblings.objectAtIndex(index);
            if std::ptr::eq(&*sibling, clip) {
                break;
            }
            if !sibling.isHidden()
                && !sibling.isKindOfClass(ClippedOverlayView::class())
                && NSIntersectsRect(frame, sibling.frame())
            {
                content.addSubview_positioned_relativeTo(
                    clip,
                    NSWindowOrderingMode::Above,
                    Some(&sibling),
                );
                break;
            }
        }
    }

    pub(crate) fn focus(&self, browser: &WebView, focused: bool) -> wry::Result<()> {
        if focused {
            browser.focus()
        } else {
            self.focus_host();
            Ok(())
        }
    }

    /// Returns keyboard focus to the Unity view under the overlay. WRY's `focus_parent`
    /// would focus the overlay's own container, which is outside Unity's responder
    /// chain, so key presses would reach neither the page nor Unity.
    pub(crate) fn focus_host(&self) {
        let Some(window) = self.clip.window() else {
            return;
        };
        let clip: &NSView = &self.clip;
        let owns_focus = window
            .firstResponder()
            .and_then(|responder| responder.downcast::<NSView>().ok())
            .is_some_and(|responder| responder.isDescendantOf(clip));
        if !owns_focus {
            return;
        }
        let host = unsafe { self.clip.superview() }.and_then(|content| {
            let frame = self.clip.frame();
            let center = frame.mid();
            // Later subviews draw on top, so search from the front.
            let views: Vec<_> = content.subviews().to_vec();
            views
                .into_iter()
                .rev()
                .filter(|view| &**view != clip && !view.isHidden())
                .find_map(|view| view.hitTest(center))
        });
        let mut responder = host;
        while let Some(view) = responder.take_if(|view| !view.acceptsFirstResponder()) {
            responder = unsafe { view.superview() };
        }
        // Without a Unity view underneath, the window itself takes the keys.
        window.makeFirstResponder(responder.as_deref().map(|view| view as _));
    }

    pub(crate) fn hide(&self) {
        self.focus_host();
        self.placement.set(None);
        self.clip.setHidden(true);
    }

    pub(crate) fn set_visible(&self, visible: bool, browser: &WebView) -> Result<(), String> {
        if !visible {
            self.focus_host();
        }
        browser
            .set_visible(visible)
            .map_err(|error| error.to_string())?;
        self.visible.set(visible);
        self.clip
            .setHidden(!visible || self.placement.get().is_none());
        Ok(())
    }
}

impl Drop for Overlay {
    fn drop(&mut self) {
        self.clip.removeFromSuperview();
    }
}
