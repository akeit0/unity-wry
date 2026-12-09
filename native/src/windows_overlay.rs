use super::OverlayPlacement;
use crate::player_input::{HitRegions, cursor};
use std::{
    cell::{Cell, RefCell},
    ptr::null_mut,
};
use webview2_com::Microsoft::Web::WebView2::Win32::ICoreWebView2Controller3;
use windows_core::Interface;
use windows_sys::{
    Win32::{
        Foundation::{HWND, LPARAM, LRESULT, WPARAM},
        Graphics::{
            Dwm::{DWM_BB_BLURREGION, DWM_BB_ENABLE, DWM_BLURBEHIND, DwmEnableBlurBehindWindow},
            Gdi::{CreateRectRgn, DeleteObject},
        },
        System::LibraryLoader::GetModuleHandleW,
        UI::{
            Input::KeyboardAndMouse::{
                EnableWindow, GetActiveWindow, GetFocus, SetActiveWindow, SetFocus,
            },
            WindowsAndMessaging::{
                CreateWindowExW, DefWindowProcW, DestroyWindow, GA_ROOT, GCW_ATOM, GW_HWNDPREV,
                GW_OWNER, GWL_EXSTYLE, GWLP_HWNDPARENT, GetAncestor, GetClassWord, GetWindow,
                GetWindowLongPtrW, IsChild, IsWindow, IsWindowVisible, LWA_ALPHA, PostMessageW,
                RegisterClassW, SW_HIDE, SW_SHOWNOACTIVATE, SWP_NOACTIVATE, SWP_NOMOVE,
                SWP_NOOWNERZORDER, SWP_NOSIZE, SWP_NOZORDER, SetLayeredWindowAttributes,
                SetWindowLongPtrW, SetWindowPos, ShowWindow, WM_ACTIVATE, WM_APP, WNDCLASSW,
                WS_CLIPCHILDREN, WS_EX_LAYERED, WS_EX_TOOLWINDOW, WS_EX_TOPMOST, WS_EX_TRANSPARENT,
                WS_POPUP,
            },
        },
    },
    w,
};
use wry::{
    WebView, WebViewExtWindows,
    dpi::{PhysicalPosition, PhysicalSize},
};

#[path = "windows_overlay/host_motion.rs"]
mod host_motion;
use host_motion::HostMotion;
#[path = "windows_overlay/owner_watch.rs"]
mod owner_watch;
use owner_watch::OwnerWatch;

const RESTORE_HOST_ORDER: u32 = WM_APP + 1;

unsafe extern "system" fn overlay_message(
    window: HWND,
    message: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    unsafe {
        if message == WM_ACTIVATE && wparam & 0xffff != 0 {
            // Activation finishes changing the owned popup's Z order after this callback.
            PostMessageW(window, RESTORE_HOST_ORDER, 0, 0);
        } else if message == RESTORE_HOST_ORDER {
            if GetActiveWindow() == window {
                restore_host_order(window);
            }
            return 0;
        }
        DefWindowProcW(window, message, wparam, lparam)
    }
}

// Unity floating panes are themselves owned by the main Editor window. Keep a
// main-window overlay below these panes while retaining WebView2 keyboard focus.
unsafe fn restore_host_order(window: HWND) {
    unsafe {
        let owner = GetWindow(window, GW_OWNER);
        if owner.is_null() {
            return;
        }
        let overlay_class = GetClassWord(window, GCW_ATOM);
        let mut behind: HWND = null_mut();
        let mut previous = GetWindow(owner, GW_HWNDPREV);
        while !previous.is_null() && previous != window {
            if behind.is_null()
                && GetWindow(previous, GW_OWNER) == owner
                && IsWindowVisible(previous) != 0
                && GetClassWord(previous, GCW_ATOM) != overlay_class
                && GetWindowLongPtrW(previous, GWL_EXSTYLE) & WS_EX_TOPMOST as isize == 0
            {
                behind = previous;
            }
            previous = GetWindow(previous, GW_HWNDPREV);
        }
        if previous == window && !behind.is_null() {
            SetWindowPos(
                window,
                behind,
                0,
                0,
                0,
                0,
                SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOMOVE | SWP_NOSIZE,
            );
        }
    }
}

pub(crate) struct Overlay {
    window: HWND,
    motion: HostMotion,
    owner_watch: OwnerWatch,
    visible: Cell<bool>,
    display_scale: Cell<f64>,
    page_zoom: Cell<f64>,
    click_through: Cell<bool>,
    regions: RefCell<HitRegions>,
    tracker: RefCell<Option<cursor::Tracker>>,
}

impl Overlay {
    pub(crate) fn new(transparent: bool) -> Result<Self, String> {
        let class = w!("UnityWRYWindowOverlay");
        let window = unsafe {
            let instance = GetModuleHandleW(null_mut());
            RegisterClassW(&WNDCLASSW {
                lpfnWndProc: Some(overlay_message),
                hInstance: instance,
                lpszClassName: class,
                ..Default::default()
            });
            CreateWindowExW(
                WS_EX_TOOLWINDOW,
                class,
                w!(""),
                WS_POPUP | WS_CLIPCHILDREN,
                0,
                0,
                1,
                1,
                null_mut(),
                null_mut(),
                instance,
                null_mut(),
            )
        };
        if window.is_null() {
            return Err(std::io::Error::last_os_error().to_string());
        }
        if transparent {
            unsafe {
                let region = CreateRectRgn(0, 0, -1, -1);
                DwmEnableBlurBehindWindow(
                    window,
                    &DWM_BLURBEHIND {
                        dwFlags: DWM_BB_ENABLE | DWM_BB_BLURREGION,
                        fEnable: 1,
                        hRgnBlur: region,
                        fTransitionOnMaximized: 0,
                    },
                );
                DeleteObject(region);
            }
        }
        let owner_watch = OwnerWatch::new(window).inspect_err(|_| unsafe {
            DestroyWindow(window);
        })?;
        Ok(Self {
            window,
            motion: HostMotion::new(window),
            owner_watch,
            visible: Cell::new(true),
            display_scale: Cell::new(1.0),
            page_zoom: Cell::new(1.0),
            click_through: Cell::new(false),
            regions: RefCell::default(),
            tracker: RefCell::default(),
        })
    }

    pub(crate) fn parent(&self) -> isize {
        self.window as isize
    }

    pub(crate) fn is_alive(&self) -> bool {
        unsafe { IsWindow(self.window) != 0 }
    }

    pub(crate) fn configure(&self, view: &WebView) -> Result<(), String> {
        let controller: ICoreWebView2Controller3 = view
            .controller()
            .cast()
            .map_err(|error| error.to_string())?;
        unsafe {
            controller
                .SetShouldDetectMonitorScaleChanges(false)
                .map_err(|error| error.to_string())?;
            controller
                .SetRasterizationScale(1.0)
                .map_err(|error| error.to_string())
        }
    }

    pub(crate) fn place(&self, placement: &OverlayPlacement, view: &WebView) -> Result<(), String> {
        let pane = placement.parent as HWND;
        let root = unsafe { GetAncestor(pane, GA_ROOT) };
        if root.is_null() {
            return Err("The host pane is closed".into());
        }
        let clip = &placement.clip;
        let page = &placement.page;
        if [clip, page].into_iter().any(|rect| {
            ![rect.x, rect.y, rect.width, rect.height]
                .into_iter()
                .all(f64::is_finite)
                || rect.width < 1.0
                || rect.height < 1.0
        }) || !placement.scale.is_finite()
            || placement.scale <= 0.0
        {
            return Err("Invalid window overlay bounds or scale".into());
        }
        unsafe {
            let owner_changed = GetWindow(self.window, GW_OWNER) != root;
            if owner_changed {
                SetWindowLongPtrW(self.window, GWLP_HWNDPARENT, root as isize);
                if GetWindow(self.window, GW_OWNER) != root {
                    return Err("Could not associate the WebView with the host window".into());
                }
            }
            // On docking, place the overlay immediately above its new host in the window stack.
            let above_host = if owner_changed {
                GetWindow(root, GW_HWNDPREV)
            } else {
                null_mut()
            };
            let order = if owner_changed && above_host != self.window {
                SWP_NOOWNERZORDER
            } else {
                SWP_NOZORDER
            };
            if SetWindowPos(
                self.window,
                above_host,
                clip.x as i32,
                clip.y as i32,
                clip.width as i32,
                clip.height as i32,
                SWP_NOACTIVATE | order,
            ) == 0
            {
                return Err(std::io::Error::last_os_error().to_string());
            }
        }
        self.motion.track(root, clip.x as i32, clip.y as i32);
        if self.display_scale.get() != placement.scale {
            view.zoom(self.page_zoom.get() * placement.scale)
                .map_err(|error| error.to_string())?;
            self.display_scale.set(placement.scale);
        }
        view.set_bounds(wry::Rect {
            position: PhysicalPosition::new((page.x - clip.x) as i32, (page.y - clip.y) as i32)
                .into(),
            size: PhysicalSize::new(page.width as u32, page.height as u32).into(),
        })
        .map_err(|error| error.to_string())?;
        unsafe {
            view.controller()
                .NotifyParentWindowPositionChanged()
                .map_err(|error| error.to_string())?;
            if self.owner_watch.pane.replace(pane).is_null() && self.visible.get() {
                ShowWindow(self.window, SW_SHOWNOACTIVATE);
            }
        }
        Ok(())
    }

    pub(crate) fn zoom(&self, view: &WebView, scale: f64) -> wry::Result<()> {
        view.zoom(scale * self.display_scale.get())?;
        self.page_zoom.set(scale);
        Ok(())
    }

    pub(crate) fn focus(&self, view: &WebView, focused: bool) -> wry::Result<()> {
        if focused {
            unsafe { SetActiveWindow(self.window) };
            view.focus()
        } else {
            self.focus_parent();
            Ok(())
        }
    }

    fn focus_parent(&self) {
        let pane = self.owner_watch.pane.get();
        unsafe {
            let current = GetFocus();
            if !pane.is_null() && (current == self.window || IsChild(self.window, current) != 0) {
                SetFocus(pane);
            }
        }
    }

    pub(crate) fn set_click_through(&self, view: &WebView, enabled: bool) -> Result<(), String> {
        let previous = self.click_through.replace(enabled);
        self.sync(view)
            .inspect_err(|_| self.click_through.set(previous))
    }

    pub(crate) fn set_hit_regions(
        &self,
        view: &WebView,
        regions: HitRegions,
    ) -> Result<(), String> {
        let previous = self.regions.replace(regions);
        self.sync(view).inspect_err(|_| {
            self.regions.replace(previous);
        })
    }

    /// Applies click-through or hit regions. A transparent layered window is omitted from
    /// OS hit testing while remaining visible. Hit regions keep the window layered and let
    /// the cursor tracker switch transparency at region edges.
    fn sync(&self, view: &WebView) -> Result<(), String> {
        self.tracker.borrow_mut().take();
        let passive = self.click_through.get();
        let regions = self.regions.borrow().clone();
        let tracking = !passive && regions.is_some();
        set_ex_style(self.window, passive || tracking, passive)?;
        if passive {
            self.focus_parent();
        }
        // A disabled top-level window can swallow clicks, so a passive one is also disabled.
        unsafe { EnableWindow(self.window, (!passive).into()) };
        if tracking {
            let window = self.window;
            let page = view.hwnd().0 as HWND;
            *self.tracker.borrow_mut() =
                Some(cursor::Tracker::new(page, regions, move |interactive| {
                    // Only the transparency changes, so a failure leaves the previous routing.
                    let _ = set_ex_style(window, true, !interactive);
                }));
        }
        Ok(())
    }

    pub(crate) fn hide(&self) {
        self.motion.stop();
        self.focus_parent();
        self.owner_watch.pane.set(null_mut());
        unsafe {
            ShowWindow(self.window, SW_HIDE);
            // Unity may destroy a floating host while moving its tab into another pane.
            SetWindowLongPtrW(self.window, GWLP_HWNDPARENT, 0);
        }
    }

    pub(crate) fn set_visible(&self, visible: bool, view: &WebView) -> Result<(), String> {
        if !self.is_alive() {
            return Err("The native overlay window closed with its owner.".into());
        }
        if !visible {
            self.focus_parent();
        }
        view.set_visible(visible)
            .map_err(|error| error.to_string())?;
        self.visible.set(visible);
        let show = visible && !self.owner_watch.pane.get().is_null();
        unsafe { ShowWindow(self.window, if show { SW_SHOWNOACTIVATE } else { SW_HIDE }) };
        Ok(())
    }
}

/// Sets or clears `WS_EX_LAYERED` and `WS_EX_TRANSPARENT`, keeping the other styles.
fn set_ex_style(window: HWND, layered: bool, transparent: bool) -> Result<(), String> {
    unsafe {
        let style = GetWindowLongPtrW(window, GWL_EXSTYLE);
        let mut next = style & !((WS_EX_LAYERED | WS_EX_TRANSPARENT) as isize);
        if layered {
            next |= WS_EX_LAYERED as isize;
        }
        if transparent {
            next |= WS_EX_TRANSPARENT as isize;
        }
        if next == style {
            return Ok(());
        }
        if SetWindowLongPtrW(window, GWL_EXSTYLE, next) == 0 {
            return Err(std::io::Error::last_os_error().to_string());
        }
        // A layered window draws nothing until its attributes are set.
        if layered
            && style & WS_EX_LAYERED as isize == 0
            && SetLayeredWindowAttributes(window, 0, 255, LWA_ALPHA) == 0
        {
            let error = std::io::Error::last_os_error().to_string();
            SetWindowLongPtrW(window, GWL_EXSTYLE, style);
            return Err(error);
        }
    }
    Ok(())
}

impl Drop for Overlay {
    fn drop(&mut self) {
        self.motion.stop();
        self.tracker.get_mut().take();
        unsafe { DestroyWindow(self.window) };
    }
}
