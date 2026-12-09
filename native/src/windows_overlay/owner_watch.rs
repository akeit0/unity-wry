use std::{
    cell::{Cell, RefCell},
    ptr::null_mut,
    rc::Rc,
};
use windows_sys::Win32::{
    Foundation::{HWND, LPARAM, LRESULT, WPARAM},
    UI::WindowsAndMessaging::{
        CallNextHookEx, GW_OWNER, GWLP_HWNDPARENT, GetWindow, GetWindowThreadProcessId,
        HCBT_DESTROYWND, HHOOK, SW_HIDE, SetWindowLongPtrW, SetWindowsHookExW, ShowWindow,
        UnhookWindowsHookEx, WH_CBT,
    },
};

struct ThreadWatch {
    hook: HHOOK,
    overlays: Vec<(HWND, Rc<Cell<HWND>>)>,
}

thread_local! {
    static WATCH: RefCell<ThreadWatch> = const { RefCell::new(ThreadWatch {
        hook: null_mut(), overlays: Vec::new(),
    }) };
}

pub(super) struct OwnerWatch {
    popup: HWND,
    pub(super) pane: Rc<Cell<HWND>>,
}

impl OwnerWatch {
    pub(super) fn new(popup: HWND) -> Result<Self, String> {
        WATCH.with_borrow_mut(|watch| {
            if watch.overlays.is_empty() {
                let thread = unsafe { GetWindowThreadProcessId(popup, null_mut()) };
                watch.hook =
                    unsafe { SetWindowsHookExW(WH_CBT, Some(owner_event), null_mut(), thread) };
                if watch.hook.is_null() {
                    return Err(std::io::Error::last_os_error().to_string());
                }
            }
            let pane = Rc::new(Cell::new(null_mut()));
            watch.overlays.push((popup, pane.clone()));
            Ok(Self { popup, pane })
        })
    }
}

impl Drop for OwnerWatch {
    fn drop(&mut self) {
        WATCH.with_borrow_mut(|watch| {
            watch.overlays.retain(|(popup, _)| *popup != self.popup);
            if watch.overlays.is_empty() {
                unsafe { UnhookWindowsHookEx(watch.hook) };
                watch.hook = null_mut();
            }
        });
    }
}

unsafe extern "system" fn owner_event(code: i32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
    unsafe {
        if code == HCBT_DESTROYWND as i32 {
            let owner = wparam as HWND;
            // WM_DESTROY on the owner is already too late for its owned popups.
            // Release the thread registry before calling APIs that dispatch window messages.
            let owned: Vec<_> = WATCH.with_borrow(|watch| {
                watch
                    .overlays
                    .iter()
                    .filter(|(popup, _)| GetWindow(*popup, GW_OWNER) == owner)
                    .cloned()
                    .collect()
            });
            for (popup, pane) in owned {
                if GetWindow(popup, GW_OWNER) == owner {
                    pane.set(null_mut());
                    SetWindowLongPtrW(popup, GWLP_HWNDPARENT, 0);
                    ShowWindow(popup, SW_HIDE);
                }
            }
        }
        CallNextHookEx(null_mut(), code, wparam, lparam)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::window_overlay::Overlay;
    use windows_sys::Win32::UI::WindowsAndMessaging::{
        IsWindow, IsWindowVisible, SW_SHOWNOACTIVATE,
    };

    #[test]
    fn destroying_a_floating_owner_detaches_only_its_overlays() {
        let floating = Overlay::new(false).unwrap();
        let main = Overlay::new(false).unwrap();
        let first = Overlay::new(false).unwrap();
        let second = Overlay::new(false).unwrap();
        let other = Overlay::new(false).unwrap();
        for (overlay, owner) in [(&first, &floating), (&second, &floating), (&other, &main)] {
            let popup = overlay.parent() as HWND;
            let owner = owner.parent() as HWND;
            unsafe {
                SetWindowLongPtrW(popup, GWLP_HWNDPARENT, owner as isize);
                assert_eq!(GetWindow(popup, GW_OWNER), owner);
                overlay.owner_watch.pane.set(owner);
                ShowWindow(popup, SW_SHOWNOACTIVATE);
            }
        }
        drop(floating);
        for overlay in [&first, &second] {
            let popup = overlay.parent() as HWND;
            unsafe {
                assert_ne!(IsWindow(popup), 0);
                assert!(GetWindow(popup, GW_OWNER).is_null());
                assert_eq!(IsWindowVisible(popup), 0);
            }
            assert!(overlay.owner_watch.pane.get().is_null());
        }
        assert_eq!(
            unsafe { GetWindow(other.parent() as HWND, GW_OWNER) },
            main.parent() as HWND
        );
        assert_eq!(other.owner_watch.pane.get(), main.parent() as HWND);
    }
}
