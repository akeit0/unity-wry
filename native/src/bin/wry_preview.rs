use serde::{Deserialize, Serialize};
use std::io::{self, Write};
use tao::event::{Event, WindowEvent};
use tao::event_loop::{ControlFlow, EventLoopBuilder, EventLoopProxy};
use unity_wry::{SessionEvent, SessionOptions, WebViewSession};
use wry::{WebView, WebViewBuilder};

#[cfg(target_os = "macos")]
#[path = "preview/macos.rs"]
mod platform;
#[cfg(target_os = "windows")]
#[path = "preview/windows.rs"]
mod platform;

type PreviewError = Box<dyn std::error::Error>;
// Keep the JSON-lines handshake independent of the standalone plugin ABI.
// Bump it with any change to the commands, events or the open message.
const PROTOCOL_VERSION: u32 = 5;
const MAX_FRAME_WIDTH: i32 = 1280;
const MAX_FRAME_HEIGHT: i32 = 960;

#[derive(Deserialize)]
struct Startup {
    open: Open,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Open {
    #[serde(default)]
    check_navigation: bool,
    #[serde(skip)]
    navigation_replies: Option<std::sync::mpsc::Receiver<(u64, bool)>>,
    url: Option<String>,
    html: Option<String>,
    initialization_script: Option<String>,
    #[serde(default)]
    disable_bridge: bool,
    #[cfg(target_os = "windows")]
    #[serde(default)]
    browser_shortcuts: bool,
    #[serde(default)]
    context_menu: bool,
    bridge_origins: Option<Vec<String>>,
    permissions: Option<unity_wry::PermissionRules>,
    download_directory: Option<String>,
    resource_host: Option<String>,
    #[serde(default)]
    headers: std::collections::BTreeMap<String, String>,
    navigation_origins: Option<Vec<String>>,
    user_agent: Option<String>,
    data_directory: Option<std::path::PathBuf>,
    background_rgba: Option<u32>,
    #[serde(default = "enabled")]
    autoplay: bool,
    #[serde(default = "enabled")]
    dev_tools: bool,
    #[serde(default)]
    incognito: bool,
    #[cfg(target_os = "macos")]
    text_input_owner: Option<i32>,
    #[cfg(target_os = "macos")]
    viewport: Option<Size>,
    #[serde(default)]
    transparent: bool,
    /// Shared BGRA frames. On Windows, the decimal value of an unnamed file
    /// mapping handle that Unity duplicated into this process. On macOS, the
    /// path of a mapped file that Unity unlinks once the host is ready.
    frame_buffer: Option<String>,
    #[cfg(target_os = "macos")]
    #[serde(default)]
    texture_session: bool,
    #[cfg(any(target_os = "windows", target_os = "macos"))]
    #[serde(default)]
    native_game_view: bool,
    #[serde(flatten)]
    size: Size,
}

fn enabled() -> bool {
    true
}

#[derive(Deserialize)]
#[serde(tag = "command", rename_all = "camelCase")]
enum Command {
    NavigationDecision {
        id: u64,
        cancel: bool,
    },
    Navigate {
        value: String,
        #[serde(default)]
        headers: std::collections::BTreeMap<String, String>,
    },
    LoadHtml {
        value: String,
    },
    Eval {
        value: String,
    },
    DeliverMessage {
        value: String,
    },
    Cookies {
        id: u64,
        url: String,
        value: String,
    },
    CapturePng {
        id: u64,
    },
    EvalJson {
        id: u64,
        value: String,
    },
    #[serde(skip)]
    ResourcePending,
    RespondResource {
        id: u64,
        status: u16,
        mime: String,
        #[serde(default)]
        headers: std::collections::BTreeMap<String, String>,
        body: String,
    },
    Reload,
    ClearBrowsingData,
    #[cfg(any(target_os = "windows", target_os = "macos"))]
    GameView {
        value: Option<platform::Placement>,
    },
    #[cfg(any(target_os = "windows", target_os = "macos"))]
    ClickThrough {
        value: bool,
    },
    Focus {
        value: bool,
    },
    #[cfg(target_os = "macos")]
    PopupAnchor {
        value: Option<platform::Anchor>,
    },
    #[cfg(target_os = "macos")]
    EndTextInput,
    #[cfg(target_os = "macos")]
    SetVisible {
        value: bool,
    },
    GoBack,
    GoForward,
    Zoom {
        value: f64,
    },
    Devtools {
        value: bool,
    },
    Capture {
        value: CaptureRequest,
    },
    #[cfg(target_os = "windows")]
    #[serde(skip)]
    ReadbackComplete(Result<bool, String>),
    Input {
        value: Input,
    },
    Close,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CaptureRequest {
    #[serde(flatten)]
    size: Size,
    #[serde(default)]
    raw_frame_consumed: u64,
    #[cfg(target_os = "macos")]
    viewport: Option<Size>,
    #[cfg(any(target_os = "windows", target_os = "macos"))]
    #[serde(default)]
    needs_frame: bool,
}

#[derive(Clone, Copy, Deserialize, PartialEq)]
struct Size {
    width: i32,
    height: i32,
}

impl Size {
    fn limited(self) -> Self {
        Self {
            width: self.width.clamp(1, MAX_FRAME_WIDTH),
            height: self.height.clamp(1, MAX_FRAME_HEIGHT),
        }
    }
}

#[derive(Deserialize)]
#[serde(tag = "method", content = "params")]
enum Input {
    #[serde(rename = "Input.dispatchMouseEvent")]
    Mouse(Mouse),
    #[serde(rename = "Input.dispatchKeyEvent")]
    Key(Key),
    #[serde(rename = "Input.insertText")]
    Text(Text),
}

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Mouse {
    #[serde(rename = "type")]
    kind: MouseKind,
    x: f64,
    y: f64,
    #[serde(default)]
    button: Button,
    #[serde(default)]
    buttons: u32,
    #[serde(default)]
    click_count: u32,
    #[serde(default)]
    delta_x: f64,
    #[serde(default)]
    delta_y: f64,
    #[serde(default)]
    modifiers: u32,
}

// The variant names spell the CDP `Input.dispatchMouseEvent` types.
#[allow(clippy::enum_variant_names)]
#[derive(Clone, Copy, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
enum MouseKind {
    MousePressed,
    MouseReleased,
    MouseMoved,
    MouseWheel,
}

#[derive(Clone, Copy, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
enum Button {
    #[default]
    None,
    Left,
    Right,
    Middle,
}

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Key {
    #[serde(rename = "type")]
    kind: KeyKind,
    key: String,
    windows_virtual_key_code: u32,
    #[serde(default)]
    modifiers: u32,
    #[cfg(target_os = "windows")]
    #[serde(default, skip_serializing_if = "Option::is_none")]
    is_keypad: Option<bool>,
}

#[derive(Clone, Copy, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
enum KeyKind {
    KeyDown,
    KeyUp,
}

#[derive(Serialize, Deserialize)]
struct Text {
    text: String,
}

#[derive(Serialize)]
#[serde(tag = "event", rename_all = "camelCase")]
enum PreviewEvent<'a> {
    CheckNavigation {
        id: u64,
        value: &'a str,
    },
    Focus {
        focused: bool,
    },
    Ready {
        version: u32,
        #[serde(rename = "supportedPermissions")]
        supported_permissions: u32,
    },
    Page {
        kind: u32,
        value: &'a str,
    },
    Frame {
        value: Option<String>,
    },
    RawFrame {
        sequence: u64,
        width: i32,
        height: i32,
    },
}

fn send_page(event: &SessionEvent) {
    send(PreviewEvent::Page {
        kind: event.kind(),
        value: event.payload(),
    });
}

fn send(event: PreviewEvent<'_>) {
    let mut stdout = io::stdout().lock();
    if serde_json::to_writer(&mut stdout, &event).is_ok() {
        let _ = stdout.write_all(b"\n").and_then(|()| stdout.flush());
    }
}

#[cfg(target_os = "macos")]
fn send_png(png: Option<&[u8]>) {
    use base64::{Engine, engine::general_purpose::STANDARD};
    send(PreviewEvent::Frame {
        value: png.map(|bytes| STANDARD.encode(bytes)),
    });
}

fn open_session(
    open: Open,
    proxy: EventLoopProxy<Command>,
    build: impl FnOnce(WebViewBuilder<'_>) -> Result<WebView, String>,
) -> Result<(WebViewSession, Box<wry::WebContext>), String> {
    let mut context = Box::new(wry::WebContext::new(open.data_directory));
    let mut builder = WebViewBuilder::new_with_web_context(&mut context)
        .with_transparent(open.transparent)
        .with_focused(false)
        .with_devtools(open.dev_tools)
        .with_autoplay(open.autoplay)
        .with_incognito(open.incognito);
    if let Some(agent) = open.user_agent.filter(|s| !s.is_empty()) {
        builder = builder.with_user_agent(agent);
    }
    if let Some(rgba) = open.background_rgba {
        builder = builder.with_background_color((
            (rgba >> 24) as u8,
            (rgba >> 16) as u8,
            (rgba >> 8) as u8,
            rgba as u8,
        ));
    }
    let session = WebViewSession::new(
        builder,
        SessionOptions {
            cancel_navigation: open.navigation_replies.map(|replies| {
                let sequence = std::cell::Cell::new(0u64);
                Box::new(move |url: &str| {
                    let id = sequence.get() + 1;
                    sequence.set(id);
                    send(PreviewEvent::CheckNavigation { id, value: url });
                    let deadline = std::time::Instant::now() + std::time::Duration::from_secs(2);
                    while let Ok((reply_id, cancel)) = replies
                        .recv_timeout(deadline.saturating_duration_since(std::time::Instant::now()))
                    {
                        if reply_id == id {
                            return cancel;
                        }
                    }
                    true
                }) as Box<dyn Fn(&str) -> bool>
            }),
            url: open.url,
            html: open.html,
            initialization_script: open.initialization_script,
            disable_bridge: open.disable_bridge,
            #[cfg(target_os = "windows")]
            browser_shortcuts: open.browser_shortcuts,
            context_menu: open.context_menu,
            bridge_origins: open.bridge_origins,
            permissions: open.permissions,
            download_directory: open.download_directory,
            resource_host: open.resource_host,
            headers: open.headers,
            navigation_origins: open.navigation_origins,
        },
        move |event| {
            if matches!(event, SessionEvent::ResourceRequest { .. }) {
                // WRY may call us while Tao is asleep with no deadline set.
                let _ = proxy.send_event(Command::ResourcePending);
            }
            send_page(&event);
        },
        build,
    )?;
    Ok((session, context))
}

fn main() -> Result<(), PreviewError> {
    let mut line = String::new();
    if io::stdin().read_line(&mut line)? == 0 {
        return Ok(());
    }
    let mut open = serde_json::from_str::<Startup>(&line)?.open;
    open.size = open.size.limited();
    let event_loop = EventLoopBuilder::<Command>::with_user_event().build();
    #[cfg(target_os = "macos")]
    let event_loop = {
        use tao::platform::macos::{ActivationPolicy, EventLoopExtMacOS};
        let mut event_loop = event_loop;
        event_loop.set_activation_policy(ActivationPolicy::Accessory);
        event_loop.set_dock_visibility(false);
        event_loop.set_activate_ignoring_other_apps(false);
        event_loop
    };
    let proxy = event_loop.create_proxy();
    let (decisions, replies) = std::sync::mpsc::channel();
    open.navigation_replies = open.check_navigation.then_some(replies);
    let reader_proxy = proxy.clone();
    std::thread::spawn(move || {
        for line in io::stdin().lines() {
            let Ok(line) = line else { break };
            match serde_json::from_str(&line) {
                Ok(Command::NavigationDecision { id, cancel }) => {
                    let _ = decisions.send((id, cancel));
                }
                Ok(command) => {
                    if reader_proxy.send_event(command).is_err() {
                        return;
                    }
                }
                Err(error) => eprintln!("Invalid preview command: {error}"),
            }
        }
        let _ = reader_proxy.send_event(Command::Close);
    });
    let mut preview = Some(platform::Preview::new(open, &event_loop, proxy)?);
    send(PreviewEvent::Ready {
        version: PROTOCOL_VERSION,
        supported_permissions: unity_wry::supported_permissions(),
    });
    let mut keyboard_focus = false;
    event_loop.run(move |event, _, control_flow| {
        let Some(host) = preview.as_mut() else { return };
        let command = match event {
            Event::MainEventsCleared => {
                *control_flow = ControlFlow::Wait;
                let focused = host.session.has_keyboard_focus();
                if focused != keyboard_focus {
                    keyboard_focus = focused;
                    send(PreviewEvent::Focus { focused });
                }
                #[cfg(target_os = "windows")]
                if let Some(next_frame) = host.update_wheel_scroll() {
                    *control_flow = ControlFlow::WaitUntil(next_frame);
                }
                #[cfg(target_os = "macos")]
                if let Some(next_order) = host.update_overlay() {
                    *control_flow = ControlFlow::WaitUntil(next_order);
                }
                if let Some(deadline) = host.session.expire_resources() {
                    *control_flow = match *control_flow {
                        ControlFlow::WaitUntil(other) => {
                            ControlFlow::WaitUntil(deadline.min(other))
                        }
                        _ => ControlFlow::WaitUntil(deadline),
                    };
                }
                return;
            }
            Event::UserEvent(command) => command,
            Event::WindowEvent {
                event: WindowEvent::CloseRequested,
                ..
            } => Command::Close,
            _ => return,
        };
        #[cfg(target_os = "windows")]
        if matches!(
            &command,
            Command::Navigate { .. } | Command::LoadHtml { .. }
        ) {
            host.cancel_wheel_scroll();
        }
        #[cfg(target_os = "macos")]
        if matches!(
            &command,
            Command::Navigate { .. }
                | Command::LoadHtml { .. }
                | Command::Reload
                | Command::GoBack
                | Command::GoForward
        ) {
            host.dismiss_native_input();
        }
        let result = match command {
            Command::Close => {
                preview.take();
                *control_flow = ControlFlow::Exit;
                return;
            }
            Command::Capture { value } => {
                #[cfg(target_os = "windows")]
                host.capture(
                    value.size.limited(),
                    value.raw_frame_consumed,
                    value.needs_frame,
                );
                #[cfg(target_os = "macos")]
                host.capture(
                    value.size.limited(),
                    value.viewport.unwrap_or(value.size),
                    value.needs_frame,
                    value.raw_frame_consumed,
                );
                return;
            }
            #[cfg(target_os = "windows")]
            Command::ReadbackComplete(result) => {
                host.finish_readback(result);
                return;
            }
            Command::Input { value } => {
                if let Err(error) = host.input(value) {
                    eprintln!("Preview input failed: {error}");
                }
                return;
            }
            Command::Navigate { value, headers } => host.session.navigate(&value, headers),
            Command::LoadHtml { value } => host.session.load_html(&value),
            Command::DeliverMessage { value } => host.session.deliver_message(&value),
            Command::Eval { value } => host.session.eval(&value),
            Command::ResourcePending | Command::NavigationDecision { .. } => return,
            Command::RespondResource {
                id,
                status,
                mime,
                headers,
                body,
            } => {
                use base64::{Engine, engine::general_purpose::STANDARD};
                let result = match STANDARD.decode(body) {
                    Ok(bytes) => host
                        .session
                        .respond_resource(id, status, &mime, headers, bytes),
                    Err(error) => {
                        host.session.fail_resource(id);
                        Err(error.to_string())
                    }
                };
                if let Err(error) = result {
                    eprintln!("Resource response rejected: {error}");
                }
                return;
            }
            Command::Cookies { id, url, value } => {
                host.session.cookies(id, &url, &value);
                return;
            }
            Command::CapturePng { id } => {
                host.session.capture_png(id);
                return;
            }
            Command::EvalJson { id, value } => {
                host.session.eval_json(id, &value);
                return;
            }
            Command::Reload => host.session.webview().reload(),
            Command::ClearBrowsingData => host.session.webview().clear_all_browsing_data(),
            #[cfg(target_os = "windows")]
            Command::GameView { value } => {
                if let Err(error) = host.place(value) {
                    eprintln!("Could not place native Game view: {error}");
                }
                return;
            }
            #[cfg(target_os = "macos")]
            Command::GameView { value } => {
                host.place_game_view(value);
                return;
            }
            #[cfg(any(target_os = "windows", target_os = "macos"))]
            Command::ClickThrough { value } => {
                host.set_click_through(value);
                return;
            }
            Command::Focus { value } => host.focus(value),
            #[cfg(target_os = "macos")]
            Command::PopupAnchor { value } => {
                host.place(value);
                return;
            }
            #[cfg(target_os = "macos")]
            Command::EndTextInput => {
                host.end_text_input();
                return;
            }
            #[cfg(target_os = "macos")]
            Command::SetVisible { value } => {
                host.set_visible(value);
                return;
            }
            Command::GoBack => host.session.go_back(),
            Command::GoForward => host.session.go_forward(),
            #[cfg(target_os = "windows")]
            Command::Zoom { value } => host.zoom(value.clamp(0.25, 5.0)),
            #[cfg(not(target_os = "windows"))]
            Command::Zoom { value } => host.session.webview().zoom(value.clamp(0.25, 5.0)),
            Command::Devtools { value } => {
                if value {
                    host.session.webview().open_devtools();
                } else {
                    host.session.webview().close_devtools();
                }
                Ok(())
            }
        };
        if let Err(error) = result {
            eprintln!("Preview command failed: {error}");
        }
    })
}
