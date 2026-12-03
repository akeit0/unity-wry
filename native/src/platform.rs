use raw_window_handle::{HandleError, HasWindowHandle, RawWindowHandle, WindowHandle};
use wry::{WebView, WebViewBuilder};

struct ParentWindow(RawWindowHandle);

impl HasWindowHandle for ParentWindow {
    fn window_handle(&self) -> Result<WindowHandle<'_>, HandleError> {
        // The platform backend keeps the parent alive while WRY attaches its child view.
        Ok(unsafe { WindowHandle::borrow_raw(self.0) })
    }
}

#[cfg(target_os = "windows")]
pub(super) fn build_child(builder: WebViewBuilder<'_>, hwnd: isize) -> Result<WebView, String> {
    use raw_window_handle::Win32WindowHandle;
    use std::num::NonZeroIsize;

    let hwnd = NonZeroIsize::new(hwnd)
        .or_else(|| NonZeroIsize::new(find_win32_player_window()))
        .ok_or("No visible Unity player HWND in this process")?;
    let window = ParentWindow(RawWindowHandle::Win32(Win32WindowHandle::new(hwnd)));
    builder
        .build_as_child(&window)
        .map_err(|error| error.to_string())
}

#[cfg(target_os = "windows")]
fn find_win32_player_window() -> isize {
    use windows_sys::Win32::Foundation::{HWND, LPARAM, RECT};
    use windows_sys::Win32::UI::WindowsAndMessaging::{
        EnumWindows, GW_OWNER, GetClientRect, GetWindow, GetWindowThreadProcessId, IsWindowVisible,
    };
    use windows_sys::core::BOOL;

    struct Candidate {
        hwnd: isize,
        score: (bool, i64),
    }

    unsafe extern "system" fn find_window(hwnd: HWND, data: LPARAM) -> BOOL {
        unsafe {
            let mut pid = 0;
            GetWindowThreadProcessId(hwnd, &mut pid);
            if pid == std::process::id() && GetWindow(hwnd, GW_OWNER).is_null() {
                let mut rect = RECT::default();
                if GetClientRect(hwnd, &mut rect) != 0 {
                    let area =
                        i64::from(rect.right - rect.left) * i64::from(rect.bottom - rect.top);
                    let score = (IsWindowVisible(hwnd) != 0, area);
                    let best = &mut *(data as *mut Candidate);
                    if area > 0 && score > best.score {
                        *best = Candidate {
                            hwnd: hwnd as isize,
                            score,
                        };
                    }
                }
            }
            1
        }
    }

    let mut best = Candidate {
        hwnd: 0,
        score: (false, 0),
    };
    unsafe { EnumWindows(Some(find_window), &mut best as *mut Candidate as LPARAM) };
    best.hwnd
}

#[cfg(target_os = "macos")]
pub(super) fn build_child(builder: WebViewBuilder<'_>, parent: isize) -> Result<WebView, String> {
    use objc2::MainThreadMarker;
    use objc2_app_kit::NSApplication;
    use raw_window_handle::AppKitWindowHandle;
    use std::ptr::NonNull;

    let mtm =
        MainThreadMarker::new().ok_or("WKWebView must be created on the AppKit main thread")?;
    if let Some(view) = NonNull::new(parent as *mut std::ffi::c_void) {
        // An embedding host supplies a live NSView and retains it until the child is destroyed.
        let window = ParentWindow(RawWindowHandle::AppKit(AppKitWindowHandle::new(view)));
        return builder.build_as_child(&window).map_err(|e| e.to_string());
    }
    let app = NSApplication::sharedApplication(mtm);
    let view = app
        .mainWindow()
        .or_else(|| {
            app.windows()
                .to_vec()
                .into_iter()
                .find(|window| window.isVisible() && window.canBecomeMainWindow())
        })
        .and_then(|window| window.contentView())
        .ok_or("No Unity player content view")?;
    let view_ptr = NonNull::from(&*view).cast();
    let window = ParentWindow(RawWindowHandle::AppKit(AppKitWindowHandle::new(view_ptr)));
    builder
        .build_as_child(&window)
        .map_err(|error| error.to_string())
}
