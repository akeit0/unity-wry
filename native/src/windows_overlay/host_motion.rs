use std::{cell::Cell, ptr::null_mut};
use windows_sys::Win32::{
    Foundation::{HWND, LPARAM, LRESULT, RECT, WPARAM},
    UI::{
        Shell::{DefSubclassProc, RemoveWindowSubclass, SetWindowSubclass},
        WindowsAndMessaging::{
            GetWindowRect, IsIconic, IsWindowVisible, SWP_NOACTIVATE, SWP_NOMOVE,
            SWP_NOOWNERZORDER, SWP_NOSIZE, SWP_NOZORDER, SetWindowPos, WINDOWPOS, WM_NCDESTROY,
            WM_WINDOWPOSCHANGED,
        },
    },
};

/// Moves the existing overlay during Win32's move loop, when Unity cannot update its layout.
pub(super) struct HostMotion(Box<MotionState>);

struct MotionState {
    overlay: HWND,
    host: Cell<HWND>,
    offset: Cell<(i32, i32)>,
}

impl HostMotion {
    // The subclass holds a pointer to this allocation until stop or host destruction.
    pub(super) fn new(overlay: HWND) -> Self {
        Self(Box::new(MotionState {
            overlay,
            host: Cell::new(null_mut()),
            offset: Cell::new((0, 0)),
        }))
    }

    pub(super) fn track(&self, host: HWND, x: i32, y: i32) {
        let mut bounds = RECT::default();
        if unsafe { GetWindowRect(host, &mut bounds) } == 0 {
            return;
        }
        let state = self.0.as_ref();
        state.offset.set((x - bounds.left, y - bounds.top));
        if state.host.get() != host {
            self.stop();
            let installed = unsafe {
                SetWindowSubclass(
                    host,
                    Some(host_message),
                    state.overlay as usize,
                    state as *const MotionState as usize,
                )
            };
            if installed != 0 {
                state.host.set(host);
            }
        }
    }

    pub(super) fn stop(&self) {
        let host = self.0.host.replace(null_mut());
        if !host.is_null() {
            unsafe { RemoveWindowSubclass(host, Some(host_message), self.0.overlay as usize) };
        }
    }
}

impl Drop for HostMotion {
    fn drop(&mut self) {
        self.stop();
    }
}

unsafe extern "system" fn host_message(
    host: HWND,
    message: u32,
    wparam: WPARAM,
    lparam: LPARAM,
    id: usize,
    reference: usize,
) -> LRESULT {
    unsafe {
        if message == WM_NCDESTROY {
            let motion = &*(reference as *const MotionState);
            motion.host.set(null_mut());
            RemoveWindowSubclass(host, Some(host_message), id);
        } else if message == WM_WINDOWPOSCHANGED && lparam != 0 {
            let position = &*(lparam as *const WINDOWPOS);
            let overlay = id as HWND;
            if position.flags & SWP_NOMOVE == 0
                && IsWindowVisible(overlay) != 0
                && IsIconic(host) == 0
            {
                let (x, y) = (*(reference as *const MotionState)).offset.get();
                // Preserve the clip and WebView dimensions until Unity can lay the pane out again.
                SetWindowPos(
                    overlay,
                    null_mut(),
                    position.x.saturating_add(x),
                    position.y.saturating_add(y),
                    0,
                    0,
                    SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOZORDER | SWP_NOOWNERZORDER,
                );
            }
        }
        DefSubclassProc(host, message, wparam, lparam)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::window_overlay::Overlay;
    use windows_sys::Win32::UI::WindowsAndMessaging::{SW_SHOWNOACTIVATE, ShowWindow};

    fn place(window: HWND, x: i32, y: i32, width: i32, height: i32) {
        assert_ne!(
            unsafe {
                SetWindowPos(
                    window,
                    null_mut(),
                    x,
                    y,
                    width,
                    height,
                    SWP_NOACTIVATE | SWP_NOZORDER,
                )
            },
            0
        );
    }

    fn bounds(window: HWND) -> (i32, i32, i32, i32) {
        let mut rect = RECT::default();
        assert_ne!(unsafe { GetWindowRect(window, &mut rect) }, 0);
        (
            rect.left,
            rect.top,
            rect.right - rect.left,
            rect.bottom - rect.top,
        )
    }

    #[test]
    fn overlay_follows_native_position_changes_without_an_editor_update() {
        let host = Overlay::new(false).unwrap();
        let overlay = Overlay::new(false).unwrap();
        let host_window = host.parent() as HWND;
        let overlay_window = overlay.parent() as HWND;
        place(host_window, -20_000, -20_000, 20, 20);
        place(overlay_window, -19_995, -19_994, 3, 4);
        overlay.motion.track(host_window, -19_995, -19_994);
        unsafe { ShowWindow(overlay_window, SW_SHOWNOACTIVATE) };

        place(host_window, -19_970, -19_940, 20, 20);
        assert_eq!(bounds(overlay_window), (-19_965, -19_934, 3, 4));

        place(overlay_window, -19_964, -19_932, 3, 4);
        overlay.motion.track(host_window, -19_964, -19_932);
        place(host_window, -19_960, -19_930, 20, 20);
        assert_eq!(bounds(overlay_window), (-19_954, -19_922, 3, 4));

        overlay.motion.stop();
        place(host_window, -19_950, -19_920, 20, 20);
        assert_eq!(bounds(overlay_window), (-19_954, -19_922, 3, 4));
    }
}
