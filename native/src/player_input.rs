//! Pointer routing for a native browser view: whole-view click-through and hit regions.
//!
//! Hit regions are rectangles in normalized view coordinates (top-left origin) where the
//! page receives the pointer. Elsewhere the pointer reaches Unity. macOS answers each hit
//! test exactly. Windows cannot intercept WebView2's hit testing, which runs in the
//! browser process, so it follows the cursor and switches pass-through at region edges.

/// Normalized `[x, y, width, height]` rectangles. `None` makes the whole view interactive.
pub(crate) type HitRegions = Option<Vec<[f64; 4]>>;

/// Reads `count` rectangles of four floats.
///
/// # Safety
/// `rects` must point to `count * 4` readable floats. It may be null when `count` is 0.
pub(crate) unsafe fn read_hit_regions(
    rects: *const f32,
    count: usize,
) -> Result<Vec<[f64; 4]>, String> {
    if count == 0 {
        return Ok(Vec::new());
    }
    if rects.is_null() {
        return Err("Hit regions must not be null when count is nonzero".into());
    }
    let values = unsafe {
        std::slice::from_raw_parts(rects, count.checked_mul(4).ok_or("Too many hit regions")?)
    };
    values
        .as_chunks::<4>()
        .0
        .iter()
        .map(|r| {
            let rect = r.map(f64::from);
            if rect.iter().all(|v| v.is_finite()) && rect[2] >= 0.0 && rect[3] >= 0.0 {
                Ok(rect)
            } else {
                Err("Hit regions need finite values and nonnegative sizes".to_string())
            }
        })
        .collect()
}

/// Whether the page receives the pointer at a normalized point.
pub(crate) fn page_hit(regions: &HitRegions, x: f64, y: f64) -> bool {
    regions.as_ref().is_none_or(|regions| {
        regions
            .iter()
            .any(|r| x >= r[0] && x < r[0] + r[2] && y >= r[1] && y < r[1] + r[3])
    })
}

#[cfg(target_os = "macos")]
mod macos {
    use super::{HitRegions, page_hit};
    use objc2::{DefinedClass, MainThreadOnly, define_class, msg_send, rc::Retained};
    use objc2_app_kit::{NSAutoresizingMaskOptions, NSView};
    use objc2_foundation::NSPoint;
    use std::cell::{Cell, RefCell};
    use std::rc::Rc;
    use wry::WebViewExtMacOS;

    #[derive(Default)]
    struct Filter {
        click_through: Cell<bool>,
        regions: RefCell<HitRegions>,
    }

    define_class!(
        // Wraps the browser and answers AppKit hit tests for it. A nil answer sends the
        // event to the Unity view underneath.
        #[unsafe(super(NSView))]
        #[thread_kind = MainThreadOnly]
        #[ivars = Rc<Filter>]
        struct PointerFilterView;

        impl PointerFilterView {
            #[unsafe(method(hitTest:))]
            fn hit_test(&self, point: NSPoint) -> *mut NSView {
                let filter = self.ivars();
                if filter.click_through.get() {
                    return std::ptr::null_mut();
                }
                let hit: *mut NSView = unsafe { msg_send![super(self), hitTest: point] };
                if hit.is_null() || std::ptr::eq(hit, self as *const Self as *const NSView) {
                    return std::ptr::null_mut();
                }
                let regions = filter.regions.borrow();
                if regions.is_none() {
                    return hit;
                }
                let Some(browser) = self.subviews().firstObject() else {
                    return std::ptr::null_mut();
                };
                // hitTest: receives the point in the superview's coordinates.
                let local = browser.convertPoint_fromView(point, unsafe { self.superview() }.as_deref());
                let bounds = browser.bounds();
                if bounds.size.width <= 0.0 || bounds.size.height <= 0.0 {
                    return std::ptr::null_mut();
                }
                let x = (local.x - bounds.origin.x) / bounds.size.width;
                let mut y = (local.y - bounds.origin.y) / bounds.size.height;
                if !browser.isFlipped() {
                    y = 1.0 - y;
                }
                if page_hit(&regions, x, y) { hit } else { std::ptr::null_mut() }
            }
        }
    );

    #[derive(Default)]
    pub(crate) struct PlayerInput {
        filter: Rc<Filter>,
        wrapper: RefCell<Option<Retained<PointerFilterView>>>,
    }

    impl PlayerInput {
        pub(crate) fn set_click_through(
            &self,
            view: &wry::WebView,
            enabled: bool,
        ) -> Result<(), String> {
            self.filter.click_through.set(enabled);
            self.sync(view)
        }

        pub(crate) fn set_hit_regions(
            &self,
            view: &wry::WebView,
            regions: HitRegions,
        ) -> Result<(), String> {
            *self.filter.regions.borrow_mut() = regions;
            self.sync(view)
        }

        /// Installs the filter view while any rule applies and removes it otherwise.
        fn sync(&self, view: &wry::WebView) -> Result<(), String> {
            let needed = self.filter.click_through.get() || self.filter.regions.borrow().is_some();
            let mut wrapper = self.wrapper.borrow_mut();
            if wrapper.is_some() == needed {
                return Ok(());
            }
            let browser = view.webview();
            let parent = unsafe { browser.superview() }.ok_or("The WebView has no parent")?;
            let frame = browser.frame();
            if needed {
                let mtm = browser.mtm();
                let container: Retained<PointerFilterView> = unsafe {
                    msg_send![
                        super(mtm.alloc::<PointerFilterView>().set_ivars(Rc::clone(&self.filter))),
                        initWithFrame: parent.bounds()
                    ]
                };
                container.setAutoresizingMask(
                    NSAutoresizingMaskOptions::ViewWidthSizable
                        | NSAutoresizingMaskOptions::ViewHeightSizable,
                );
                parent.replaceSubview_with(&browser, &container);
                container.addSubview(&browser);
                *wrapper = Some(container);
            } else {
                let host =
                    unsafe { parent.superview() }.ok_or("The WebView container has no parent")?;
                browser.removeFromSuperview();
                host.replaceSubview_with(&parent, &browser);
                wrapper.take();
            }
            browser.setFrame(frame);
            Ok(())
        }
    }

    impl Drop for PlayerInput {
        fn drop(&mut self) {
            if let Some(container) = self.wrapper.get_mut().take() {
                container.removeFromSuperview();
            }
        }
    }
}
#[cfg(target_os = "macos")]
pub(crate) use macos::PlayerInput;

/// Follows the cursor over a page and reports when it crosses a hit-region edge.
#[cfg(target_os = "windows")]
pub(crate) mod cursor {
    use super::{HitRegions, page_hit};
    use std::{
        cell::{Cell, RefCell},
        collections::HashMap,
        ptr::null_mut,
        rc::Rc,
    };
    use windows_sys::Win32::{
        Foundation::{HWND, POINT, RECT},
        UI::{
            Input::KeyboardAndMouse::{
                GetAsyncKeyState, VK_LBUTTON, VK_MBUTTON, VK_RBUTTON, VK_XBUTTON1, VK_XBUTTON2,
            },
            WindowsAndMessaging::{GetCursorPos, GetWindowRect, KillTimer, SetTimer},
        },
    };

    const INTERVAL_MS: u32 = 16;

    struct State {
        page: HWND,
        regions: HitRegions,
        interactive: Cell<Option<bool>>,
        apply: Box<dyn Fn(bool)>,
    }

    thread_local! {
        static TIMERS: RefCell<HashMap<usize, Rc<State>>> = RefCell::new(HashMap::new());
    }

    pub(crate) struct Tracker(usize);

    impl Tracker {
        /// Calls `apply(true)` when the cursor is over a region or outside the page, and
        /// `apply(false)` over a gap. The timer runs on the thread that creates the tracker.
        pub(crate) fn new(page: HWND, regions: HitRegions, apply: impl Fn(bool) + 'static) -> Self {
            let state = Rc::new(State {
                page,
                regions,
                interactive: Cell::new(None),
                apply: Box::new(apply),
            });
            state.update();
            let timer = unsafe { SetTimer(null_mut(), 0, INTERVAL_MS, Some(tick)) };
            if timer != 0 {
                TIMERS.with(|timers| timers.borrow_mut().insert(timer, state));
            }
            Self(timer)
        }
    }

    impl Drop for Tracker {
        fn drop(&mut self) {
            if self.0 != 0 {
                unsafe { KillTimer(null_mut(), self.0) };
                TIMERS.with(|timers| timers.borrow_mut().remove(&self.0));
            }
        }
    }

    unsafe extern "system" fn tick(_: HWND, _: u32, id: usize, _: u32) {
        // KillTimer leaves already queued messages behind. Look up only active timers.
        if let Some(state) = TIMERS.with(|timers| timers.borrow().get(&id).cloned()) {
            state.update();
        }
    }

    #[cfg(test)]
    #[test]
    fn a_queued_callback_can_run_after_the_tracker_drops() {
        let tracker = Tracker::new(null_mut(), None, |_| {});
        let timer = tracker.0;
        assert_ne!(timer, 0);
        let state = TIMERS.with(|timers| Rc::downgrade(&timers.borrow()[&timer]));
        drop(tracker);
        assert!(state.upgrade().is_none());
        unsafe { tick(null_mut(), 0, timer, 0) };
    }

    impl State {
        fn update(&self) {
            // A press stays with whichever side received it until every button is up.
            let pressed = [VK_LBUTTON, VK_RBUTTON, VK_MBUTTON, VK_XBUTTON1, VK_XBUTTON2]
                .into_iter()
                .any(|key| unsafe { GetAsyncKeyState(key.into()) } < 0);
            if pressed && self.interactive.get().is_some() {
                return;
            }
            let mut cursor = POINT::default();
            let mut rect = RECT::default();
            let interactive = unsafe {
                GetCursorPos(&mut cursor) == 0 || GetWindowRect(self.page, &mut rect) == 0
            } || {
                let width = f64::from(rect.right - rect.left);
                let height = f64::from(rect.bottom - rect.top);
                let x = f64::from(cursor.x - rect.left) / width;
                let y = f64::from(cursor.y - rect.top) / height;
                let inside = width > 0.0
                    && height > 0.0
                    && (0.0..1.0).contains(&x)
                    && (0.0..1.0).contains(&y);
                !inside || page_hit(&self.regions, x, y)
            };
            if self.interactive.replace(Some(interactive)) != Some(interactive) {
                (self.apply)(interactive);
            }
        }
    }
}

#[cfg(target_os = "windows")]
#[derive(Default)]
pub(crate) struct PlayerInput {
    click_through: std::cell::Cell<bool>,
    regions: std::cell::RefCell<HitRegions>,
    tracker: std::cell::RefCell<Option<cursor::Tracker>>,
}

#[cfg(target_os = "windows")]
impl PlayerInput {
    pub(crate) fn set_click_through(
        &self,
        view: &wry::WebView,
        enabled: bool,
    ) -> Result<(), String> {
        self.click_through.set(enabled);
        self.sync(view);
        Ok(())
    }

    pub(crate) fn set_hit_regions(
        &self,
        view: &wry::WebView,
        regions: HitRegions,
    ) -> Result<(), String> {
        *self.regions.borrow_mut() = regions;
        self.sync(view);
        Ok(())
    }

    /// A disabled child window passes the pointer to Unity's window behind it.
    fn sync(&self, view: &wry::WebView) {
        use windows_sys::Win32::UI::Input::KeyboardAndMouse::EnableWindow;
        use wry::WebViewExtWindows;
        let page = view.hwnd().0 as windows_sys::Win32::Foundation::HWND;
        self.tracker.borrow_mut().take();
        let regions = self.regions.borrow().clone();
        if self.click_through.get() || regions.is_none() {
            unsafe { EnableWindow(page, (!self.click_through.get()).into()) };
        } else {
            *self.tracker.borrow_mut() = Some(cursor::Tracker::new(
                page,
                regions,
                move |interactive| unsafe {
                    EnableWindow(page, interactive.into());
                },
            ));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn regions_decide_where_the_page_receives_the_pointer() {
        assert!(page_hit(&None, 0.5, 0.5));
        assert!(!page_hit(&Some(vec![]), 0.5, 0.5));
        let regions = Some(vec![[0.0, 0.0, 0.25, 1.0], [0.5, 0.5, 0.5, 0.5]]);
        assert!(page_hit(&regions, 0.1, 0.9));
        assert!(
            !page_hit(&regions, 0.25, 0.1),
            "right and bottom edges are exclusive"
        );
        assert!(!page_hit(&regions, 0.4, 0.4));
        assert!(page_hit(&regions, 0.75, 0.75));
    }

    #[test]
    fn regions_are_read_from_float_quads() {
        assert_eq!(unsafe { read_hit_regions(std::ptr::null(), 0) }, Ok(vec![]));
        assert!(unsafe { read_hit_regions(std::ptr::null(), 1) }.is_err());
        let values = [0.0f32, 0.25, 0.5, 0.75];
        assert_eq!(
            unsafe { read_hit_regions(values.as_ptr(), 1) },
            Ok(vec![[0.0, 0.25, 0.5, 0.75]])
        );
        let bad = [0.0f32, 0.0, -1.0, 1.0];
        assert!(unsafe { read_hit_regions(bad.as_ptr(), 1) }.is_err());
        let nan = [f32::NAN, 0.0, 1.0, 1.0];
        assert!(unsafe { read_hit_regions(nan.as_ptr(), 1) }.is_err());
    }
}
