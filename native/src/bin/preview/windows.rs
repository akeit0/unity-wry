use super::{
    Button, Command, Input, MAX_FRAME_HEIGHT, MAX_FRAME_WIDTH, Mouse, MouseKind, Open,
    PreviewError, PreviewEvent, Size, open_session, send,
};
use serde::Deserialize;
use serde_json::Value;
use std::{
    cell::RefCell,
    rc::Rc,
    time::{Duration, Instant},
};
use tao::{
    dpi::{PhysicalPosition, PhysicalSize},
    event_loop::{EventLoopProxy, EventLoopWindowTarget},
    platform::windows::{WindowBuilderExtWindows, WindowExtWindows},
    window::{Window, WindowBuilder},
};
use unity_wry::WebViewSession;
use webview2_com::{
    CallDevToolsProtocolMethodCompletedHandler, DevToolsProtocolEventReceivedEventHandler,
    Microsoft::Web::WebView2::Win32::{
        ICoreWebView2, ICoreWebView2Controller, ICoreWebView2Controller3,
        ICoreWebView2DevToolsProtocolEventReceiver,
    },
    take_pwstr,
};
use windows::{
    Win32::{
        Foundation::{HWND, POINT, RECT},
        Graphics::Gdi::ClientToScreen,
        UI::WindowsAndMessaging::{
            GA_ROOT, GW_OWNER, GWL_EXSTYLE, GWLP_HWNDPARENT, GetAncestor, GetForegroundWindow,
            GetWindow, GetWindowLongPtrW, SW_HIDE, SW_SHOWNOACTIVATE, SWP_NOACTIVATE, SWP_NOZORDER,
            SetForegroundWindow, SetWindowLongPtrW, SetWindowPos, ShowWindow, WS_EX_APPWINDOW,
            WS_EX_TOOLWINDOW,
        },
    },
    core::{HSTRING, Interface, PWSTR},
};
use wry::WebViewExtWindows;

#[path = "windows_capture.rs"]
mod windows_capture;
use windows_capture::{CaptureStatus, GraphicsCapture};

const WHEEL_NOTCH_PIXELS: f64 = 120.0;
const WHEEL_FRAME_INTERVAL: Duration = Duration::from_millis(15);
const WHEEL_SETTLE_TIME: Duration = Duration::from_millis(135);
const WHEEL_FRAME_STEP_PIXELS: f64 = 96.0;
const SCREENSHOT_FALLBACK_INTERVAL: Duration = Duration::from_millis(500);
const RAW_FRAME_TIMEOUT: Duration = Duration::from_millis(500);

struct WheelScroll {
    event: Mouse,
    next_frame: Instant,
    settle_at: Instant,
}

#[derive(Deserialize)]
pub(super) struct Placement {
    parent: isize,
    x: i32,
    y: i32,
    width: i32,
    height: i32,
    // Visible client rectangle in the child's own pixels.
    clip: [i32; 4],
    scale: f64,
}

pub(super) struct Preview {
    graphics_capture: Option<GraphicsCapture>,
    raw_frame_deadline: Option<Instant>,
    pending_readback: Option<Size>,
    screencast: Option<Screencast>,
    pub(super) session: WebViewSession,
    browser: ICoreWebView2,
    controller: ICoreWebView2Controller,
    size: Option<Size>,
    last_capture: Option<Instant>,
    wheel_scroll: Option<WheelScroll>,
    native_game_view: bool,
    attached_parent: Option<isize>,
    display_scale: f64,
    page_zoom: f64,
    owner: Window,
    // Drop the context after the browser and its owner window.
    _context: Box<wry::WebContext>,
}

impl Preview {
    pub(super) fn new(
        mut open: Open,
        target: &EventLoopWindowTarget<Command>,
        proxy: EventLoopProxy<Command>,
    ) -> Result<Self, PreviewError> {
        let owner = WindowBuilder::new()
            .with_visible(false)
            .with_title("")
            .with_decorations(false)
            .with_undecorated_shadow(false)
            .with_resizable(false)
            .with_focusable(open.native_game_view)
            // The desktop compositor can blend this owned window over the Unity swap chain.
            // A windowed WebView parented directly to the Game view blends against the pane background.
            .with_transparent(open.native_game_view && open.transparent)
            .with_skip_taskbar(true)
            .with_inner_size(PhysicalSize::new(open.size.width, open.size.height))
            .build(target)?;
        if open.native_game_view {
            let hwnd = HWND(owner.hwnd() as _);
            unsafe {
                let style = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
                SetWindowLongPtrW(
                    hwnd,
                    GWL_EXSTYLE,
                    (style & !(WS_EX_APPWINDOW.0 as isize)) | WS_EX_TOOLWINDOW.0 as isize,
                );
            }
        }
        let frame_buffer = open.frame_buffer.take();
        let size = open.size;
        let transparent = open.transparent;
        let native_game_view = open.native_game_view;
        let (session, context) = open_session(open, proxy.clone(), |builder| {
            if native_game_view {
                builder.with_visible(false).build_as_child(&owner)
            } else {
                builder.build(&owner)
            }
            .map_err(|error| error.to_string())
        })?;
        let controller = session.webview().controller();
        let browser = unsafe { controller.CoreWebView2()? };
        let controller3: ICoreWebView2Controller3 = controller.cast()?;
        unsafe {
            controller3.SetShouldDetectMonitorScaleChanges(false)?;
            controller3.SetRasterizationScale(1.0)?;
            // Texture previews have no visible WebView window to own a dialog.
            if !native_game_view {
                browser
                    .Settings()?
                    .SetAreDefaultScriptDialogsEnabled(false)?;
            }
        }
        let graphics_capture = frame_buffer.as_deref().and_then(|frame_buffer| {
            let hwnd = HWND(owner.hwnd() as *mut _);
            match GraphicsCapture::start(hwnd, frame_buffer, size, transparent, proxy) {
                Ok(capture) => Some(capture),
                Err(error) => {
                    unsafe {
                        let _ = ShowWindow(hwnd, SW_HIDE);
                    }
                    eprintln!("Windows Graphics Capture unavailable: {error}");
                    None
                }
            }
        });
        let screencast = if !native_game_view && graphics_capture.is_none() {
            Screencast::start(&browser).ok()
        } else {
            None
        };
        Ok(Self {
            graphics_capture,
            raw_frame_deadline: None,
            pending_readback: None,
            screencast,
            session,
            _context: context,
            browser,
            controller,
            size: None,
            last_capture: None,
            wheel_scroll: None,
            native_game_view,
            attached_parent: None,
            display_scale: 1.0,
            page_zoom: 1.0,
            owner,
        })
    }

    pub(super) fn place(&mut self, placement: Option<Placement>) -> Result<(), PreviewError> {
        if !self.native_game_view {
            return Ok(());
        }
        let view = self.session.webview();
        let overlay = HWND(self.owner.hwnd() as _);
        let Some(p) = placement else {
            unsafe {
                let _ = ShowWindow(overlay, SW_HIDE);
            }
            view.set_visible(false)?;
            self.attached_parent = None;
            return Ok(());
        };
        let [left, top, right, bottom] = p.clip;
        if p.width <= 0
            || p.height <= 0
            || right <= left
            || bottom <= top
            || !p.scale.is_finite()
            || p.scale <= 0.0
        {
            return Err("Invalid Game view placement".into());
        }
        if self.display_scale != p.scale {
            view.zoom(self.page_zoom * p.scale)?;
            self.display_scale = p.scale;
        }
        let pane = HWND(p.parent as _);
        let attach = self.attached_parent != Some(p.parent);
        unsafe {
            let root = GetAncestor(pane, GA_ROOT);
            if root.is_invalid() {
                return Err("Game view window is closed".into());
            }
            if GetWindow(overlay, GW_OWNER).ok() != Some(root) {
                SetWindowLongPtrW(overlay, GWLP_HWNDPARENT, root.0 as isize);
                if GetWindow(overlay, GW_OWNER)? != root {
                    return Err("Could not associate the WebView with the Editor window".into());
                }
            }
            let mut point = POINT {
                x: p.x + left,
                y: p.y + top,
            };
            ClientToScreen(pane, &mut point).ok()?;
            SetWindowPos(
                overlay,
                None,
                point.x,
                point.y,
                right - left,
                bottom - top,
                SWP_NOACTIVATE | SWP_NOZORDER,
            )?;
        }
        view.set_bounds(wry::Rect {
            position: PhysicalPosition::new(-left, -top).into(),
            size: PhysicalSize::new(p.width as u32, p.height as u32).into(),
        })?;
        unsafe {
            self.controller.NotifyParentWindowPositionChanged()?;
        }
        if attach {
            view.set_visible(true)?;
            unsafe {
                let _ = ShowWindow(overlay, SW_SHOWNOACTIVATE);
            }
        }
        self.attached_parent = Some(p.parent);
        Ok(())
    }

    pub(super) fn zoom(&mut self, scale: f64) -> wry::Result<()> {
        self.page_zoom = scale;
        self.session.webview().zoom(scale * self.display_scale)
    }

    pub(super) fn set_click_through(&self, enabled: bool) {
        if self.native_game_view {
            if enabled {
                let _ = self.focus(false);
            }
            unsafe {
                windows_sys::Win32::UI::Input::KeyboardAndMouse::EnableWindow(
                    self.owner.hwnd() as _,
                    (!enabled).into(),
                );
            }
        }
    }

    pub(super) fn focus(&self, focused: bool) -> wry::Result<()> {
        let overlay = HWND(self.owner.hwnd() as _);
        if focused {
            unsafe {
                let _ = SetForegroundWindow(overlay);
            }
            self.session.webview().focus()
        } else {
            unsafe {
                let foreground = GetForegroundWindow();
                if (foreground == overlay || GetWindow(foreground, GW_OWNER).ok() == Some(overlay))
                    && let Ok(editor) = GetWindow(overlay, GW_OWNER)
                {
                    let _ = SetForegroundWindow(editor);
                }
            }
            Ok(())
        }
    }

    pub(super) fn capture(&mut self, size: Size, consumed: u64, needs_frame: bool) {
        // A retry may arrive while the GPU is still reading back the requested frame.
        if self.pending_readback.is_some() {
            return;
        }
        let result = (|| {
            if self.size != Some(size) {
                unsafe {
                    self.controller.SetBounds(RECT {
                        left: 0,
                        top: 0,
                        right: size.width,
                        bottom: size.height,
                    })?;
                }
                self.size = Some(size);
                self.last_capture = None;
                self.raw_frame_deadline = Some(Instant::now() + RAW_FRAME_TIMEOUT);
            }

            if let Some(capture) = &mut self.graphics_capture {
                match capture
                    .resize(size)
                    .and_then(|()| capture.frame(size, consumed, needs_frame))
                {
                    Ok(CaptureStatus::Frame(sequence)) => {
                        self.send_raw_frame(size, sequence);
                        return Ok(());
                    }
                    Ok(CaptureStatus::Pending) => {
                        self.pending_readback = Some(size);
                        return Ok(());
                    }
                    Ok(CaptureStatus::Idle)
                        if self
                            .raw_frame_deadline
                            .is_none_or(|deadline| Instant::now() < deadline) =>
                    {
                        send(PreviewEvent::Frame { value: None });
                        return Ok(());
                    }
                    Ok(CaptureStatus::Idle) => {
                        eprintln!("Windows Graphics Capture did not deliver a frame")
                    }
                    Err(error) => eprintln!("Windows Graphics Capture failed: {error}"),
                }
                self.fallback_to_png();
            }

            self.capture_png(size)
        })();
        if result.is_err() {
            send(PreviewEvent::Frame { value: None });
        }
    }

    pub(super) fn finish_readback(&mut self, result: Result<bool, String>) {
        let Some(size) = self.pending_readback.take() else {
            return;
        };
        let error = match result {
            Ok(true) => {
                if let Some(capture) = &mut self.graphics_capture {
                    let sequence = capture.publish(size);
                    self.send_raw_frame(size, sequence);
                }
                return;
            }
            Ok(false)
                if self
                    .raw_frame_deadline
                    .is_none_or(|deadline| Instant::now() < deadline) =>
            {
                send(PreviewEvent::Frame { value: None });
                return;
            }
            Ok(false) => "The captured texture did not match the requested size".into(),
            Err(error) => error,
        };
        eprintln!("Windows Graphics Capture readback failed: {error}");
        self.fallback_to_png();
        if self.capture_png(size).is_err() {
            send(PreviewEvent::Frame { value: None });
        }
    }

    fn send_raw_frame(&mut self, size: Size, sequence: u64) {
        self.raw_frame_deadline = None;
        send(PreviewEvent::RawFrame {
            sequence,
            width: size.width,
            height: size.height,
        });
    }

    fn fallback_to_png(&mut self) {
        self.graphics_capture = None;
        self.screencast = Screencast::start(&self.browser).ok();
    }

    fn capture_png(&mut self, size: Size) -> windows::core::Result<()> {
        if let Some(stream) = &self.screencast {
            // Keep one frame for Unity to pull, even when the browser renders faster.
            let mut latest = stream.latest.borrow_mut();
            if let Some(frame) = latest.as_mut().filter(|frame| frame.metadata.matches(size)) {
                if let Some(data) = frame.data.take() {
                    self.last_capture = Some(Instant::now());
                    send(PreviewEvent::Frame { value: Some(data) });
                    return Ok(());
                }
                if self
                    .last_capture
                    .is_some_and(|last| last.elapsed() < SCREENSHOT_FALLBACK_INTERVAL)
                {
                    send(PreviewEvent::Frame { value: None });
                    return Ok(());
                }
            }
        }

        self.last_capture = Some(Instant::now());
        devtools(
            &self.browser,
            "Page.captureScreenshot",
            r#"{"format":"png","captureBeyondViewport":false}"#,
            |result, response| {
                let value = result.ok().and_then(|_| {
                    let json: Value = serde_json::from_str(&response).ok()?;
                    Some(json.get("data")?.as_str()?.to_owned())
                });
                send(PreviewEvent::Frame { value });
                Ok(())
            },
        )
    }

    pub(super) fn input(&mut self, input: Input) -> Result<(), PreviewError> {
        let (method, params) = match input {
            Input::Mouse(mut value) => {
                if matches!(value.kind, MouseKind::MouseWheel) {
                    if value.modifiers == 0
                        && value.buttons == 0
                        && value.delta_x == 0.0
                        && value.delta_y != 0.0
                        && value.delta_y % WHEEL_NOTCH_PIXELS == 0.0
                    {
                        let now = Instant::now();
                        if let Some(scroll) = &mut self.wheel_scroll {
                            // Keep the scroll target for the burst and combine new notches
                            // into its remaining distance, including direction changes.
                            scroll.event.delta_y += value.delta_y;
                            scroll.settle_at = now + WHEEL_SETTLE_TIME;
                        } else {
                            self.wheel_scroll = Some(WheelScroll {
                                event: value,
                                next_frame: now,
                                settle_at: now + WHEEL_SETTLE_TIME,
                            });
                        }
                        return Ok(());
                    }
                    if value.modifiers != 0 || value.buttons != 0 {
                        self.cancel_wheel_scroll();
                    }
                } else if matches!(value.kind, MouseKind::MousePressed) {
                    self.cancel_wheel_scroll();
                }
                if matches!(value.kind, MouseKind::MouseMoved)
                    && matches!(value.button, Button::None)
                {
                    // Chromium cancels scrollbar drags on a move whose button is "none",
                    // even when the buttons bitmask still contains the pressed button.
                    value.button = match value.buttons & 7 {
                        buttons if buttons & 1 != 0 => Button::Left,
                        buttons if buttons & 2 != 0 => Button::Right,
                        buttons if buttons & 4 != 0 => Button::Middle,
                        _ => Button::None,
                    };
                }
                return self.dispatch_mouse(&value);
            }
            Input::Key(value) => ("Input.dispatchKeyEvent", serde_json::to_string(&value)?),
            Input::Text(value) => ("Input.insertText", serde_json::to_string(&value)?),
        };
        devtools(&self.browser, method, &params, |_, _| Ok(()))?;
        Ok(())
    }

    pub(super) fn cancel_wheel_scroll(&mut self) {
        self.wheel_scroll = None;
    }

    pub(super) fn update_wheel_scroll(&mut self) -> Option<Instant> {
        let mut scroll = self.wheel_scroll.take()?;
        let now = Instant::now();
        if now >= scroll.next_frame {
            let remaining = scroll.event.delta_y;
            if remaining == 0.0 {
                return None;
            }
            let step = if remaining.abs() <= 4.0 || now >= scroll.settle_at {
                remaining
            } else {
                (remaining * 0.30).round()
            };
            // Bound the jump when Unity delivers several notches in one event.
            // Scale the limit for unusually large bursts so they can still drain quickly.
            let limit = WHEEL_FRAME_STEP_PIXELS.max((remaining.abs() / 8.0).ceil());
            let step = step.clamp(-limit, limit);
            scroll.event.delta_y = step;
            if let Err(error) = self.dispatch_mouse(&scroll.event) {
                eprintln!("Preview wheel scroll failed: {error}");
                return None;
            }
            scroll.event.delta_y = remaining - step;
            if scroll.event.delta_y == 0.0 {
                return None;
            }
            scroll.next_frame = now + WHEEL_FRAME_INTERVAL;
        }
        let next_frame = scroll.next_frame;
        self.wheel_scroll = Some(scroll);
        Some(next_frame)
    }

    fn dispatch_mouse(&self, event: &Mouse) -> Result<(), PreviewError> {
        let params = serde_json::to_string(event)?;
        devtools(
            &self.browser,
            "Input.dispatchMouseEvent",
            &params,
            |_, _| Ok(()),
        )?;
        Ok(())
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ScreencastFrame {
    data: Option<String>,
    session_id: i64,
    metadata: FrameMetadata,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct FrameMetadata {
    device_width: f64,
    device_height: f64,
    timestamp: f64,
}

impl FrameMetadata {
    fn matches(&self, size: Size) -> bool {
        self.device_width == f64::from(size.width) && self.device_height == f64::from(size.height)
    }
}

struct Screencast {
    latest: Rc<RefCell<Option<ScreencastFrame>>>,
    receiver: ICoreWebView2DevToolsProtocolEventReceiver,
    token: i64,
}

impl Screencast {
    fn start(browser: &ICoreWebView2) -> windows::core::Result<Self> {
        let receiver = unsafe {
            browser.GetDevToolsProtocolEventReceiver(&HSTRING::from("Page.screencastFrame"))?
        };
        let latest = Rc::new(RefCell::new(None::<ScreencastFrame>));
        let stream = Rc::clone(&latest);
        let handler =
            DevToolsProtocolEventReceivedEventHandler::create(Box::new(move |sender, args| {
                let (Some(sender), Some(args)) = (sender, args) else {
                    return Ok(());
                };
                let mut raw = PWSTR::null();
                unsafe { args.ParameterObjectAsJson(&mut raw)? };
                let Ok(frame) = serde_json::from_str::<ScreencastFrame>(&take_pwstr(raw)) else {
                    return Ok(());
                };
                let ack = serde_json::json!({ "sessionId": frame.session_id });
                let mut latest = stream.borrow_mut();
                if latest
                    .as_ref()
                    .is_none_or(|last| last.metadata.timestamp < frame.metadata.timestamp)
                {
                    *latest = Some(frame);
                }
                drop(latest);
                devtools(
                    &sender,
                    "Page.screencastFrameAck",
                    &ack.to_string(),
                    |_, _| Ok(()),
                )
            }));
        let mut token = 0;
        unsafe { receiver.add_DevToolsProtocolEventReceived(&handler, &mut token)? };
        let stream = Self {
            latest,
            receiver,
            token,
        };
        devtools(
            browser,
            "Page.startScreencast",
            r#"{"format":"png"}"#,
            |_, _| Ok(()),
        )?;
        Ok(stream)
    }
}

impl Drop for Screencast {
    fn drop(&mut self) {
        let _ = unsafe {
            self.receiver
                .remove_DevToolsProtocolEventReceived(self.token)
        };
    }
}

fn devtools(
    browser: &ICoreWebView2,
    method: &str,
    params: &str,
    callback: impl FnOnce(windows::core::Result<()>, String) -> windows::core::Result<()> + 'static,
) -> windows::core::Result<()> {
    unsafe {
        browser.CallDevToolsProtocolMethod(
            &HSTRING::from(method),
            &HSTRING::from(params),
            &CallDevToolsProtocolMethodCompletedHandler::create(Box::new(callback)),
        )
    }
}
