use super::{Command, MAX_FRAME_HEIGHT, MAX_FRAME_WIDTH, PreviewError, Size};
use std::{ptr, slice, sync::LazyLock, sync::mpsc, thread};
use tao::event_loop::EventLoopProxy;
use windows::{
    Graphics::{
        Capture::{
            Direct3D11CaptureFrame, Direct3D11CaptureFramePool, GraphicsCaptureItem,
            GraphicsCaptureSession,
        },
        DirectX::{Direct3D11::IDirect3DDevice, DirectXPixelFormat},
        SizeInt32,
    },
    Win32::{
        Foundation::{COLORREF, CloseHandle, E_INVALIDARG, E_POINTER, HANDLE, HWND},
        Graphics::{
            Direct3D::D3D_DRIVER_TYPE_HARDWARE,
            Direct3D11::{
                D3D11_CPU_ACCESS_READ, D3D11_CREATE_DEVICE_BGRA_SUPPORT, D3D11_MAP_READ,
                D3D11_MAPPED_SUBRESOURCE, D3D11_SDK_VERSION, D3D11_TEXTURE2D_DESC,
                D3D11_USAGE_STAGING, D3D11CreateDevice, ID3D11Device, ID3D11DeviceContext,
                ID3D11Texture2D,
            },
            Dwm::DwmExtendFrameIntoClientArea,
            Dxgi::IDXGIDevice,
        },
        System::{
            Memory::{FILE_MAP_WRITE, MEMORY_MAPPED_VIEW_ADDRESS, MapViewOfFile, UnmapViewOfFile},
            WinRT::{
                Direct3D11::{CreateDirect3D11DeviceFromDXGIDevice, IDirect3DDxgiInterfaceAccess},
                Graphics::Capture::IGraphicsCaptureItemInterop,
                RO_INIT_MULTITHREADED, RO_INIT_SINGLETHREADED, RO_INIT_TYPE, RoInitialize,
                RoUninitialize,
            },
        },
        UI::{
            Controls::MARGINS,
            WindowsAndMessaging::{
                GWL_EXSTYLE, GWL_STYLE, GetClientRect, GetSystemMetrics, GetWindowLongPtrW,
                GetWindowRect, LWA_ALPHA, SM_CXVIRTUALSCREEN, SM_XVIRTUALSCREEN, SM_YVIRTUALSCREEN,
                SW_HIDE, SW_SHOWNOACTIVATE, SWP_FRAMECHANGED, SWP_NOACTIVATE, SWP_NOMOVE,
                SWP_NOZORDER, SetLayeredWindowAttributes, SetWindowLongPtrW, SetWindowPos,
                ShowWindow, WS_CLIPCHILDREN, WS_EX_LAYERED, WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW,
                WS_EX_TRANSPARENT, WS_POPUP,
            },
        },
    },
    core::{Error, Interface, factory},
};

const FRAME_BUFFER_BYTES: usize = MAX_FRAME_WIDTH as usize * MAX_FRAME_HEIGHT as usize * 4;
const PIXEL_FORMAT: DirectXPixelFormat = DirectXPixelFormat::B8G8R8A8UIntNormalized;
const BUFFER_COUNT: i32 = 2;

pub(super) struct GraphicsCapture {
    session: GraphicsCaptureSession,
    pool: Direct3D11CaptureFramePool,
    winrt_device: IDirect3DDevice,
    pool_size: Size,
    hwnd: HWND,
    readback: ReadbackWorker,
    sequence: u64,
    buffered_size: Option<Size>,
    _apartment: Apartment,
}

pub(super) enum CaptureStatus {
    Idle,
    Pending,
    Frame(u64),
}

impl GraphicsCapture {
    pub(super) fn start(
        hwnd: HWND,
        frame_buffer: &str,
        size: Size,
        transparent: bool,
        proxy: EventLoopProxy<Command>,
    ) -> Result<Self, PreviewError> {
        let apartment = Apartment::new(RO_INIT_SINGLETHREADED)?;
        if !GraphicsCaptureSession::IsSupported()? {
            return Err("Windows Graphics Capture is unavailable".into());
        }
        let buffer = FrameBuffer::open(frame_buffer)?;
        let mut device = None;
        let mut context = None;
        unsafe {
            D3D11CreateDevice(
                None,
                D3D_DRIVER_TYPE_HARDWARE,
                Default::default(),
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                None,
                D3D11_SDK_VERSION,
                Some(&mut device),
                None,
                Some(&mut context),
            )?;
        }
        let device = device.ok_or("D3D11 did not return a capture device")?;
        let context = context.ok_or("D3D11 did not return a device context")?;
        let dxgi: IDXGIDevice = device.cast()?;
        let winrt_device =
            unsafe { CreateDirect3D11DeviceFromDXGIDevice(&dxgi)? }.cast::<IDirect3DDevice>()?;
        // Like GREE's capture host, keep the window composited offscreen and non-activating.
        Self::park_window(hwnd, size, transparent)?;
        let interop = factory::<GraphicsCaptureItem, IGraphicsCaptureItemInterop>()?;
        let item: GraphicsCaptureItem = unsafe { interop.CreateForWindow(hwnd)? };
        let size = item.Size()?;
        let pool = Direct3D11CaptureFramePool::CreateFreeThreaded(
            &winrt_device,
            PIXEL_FORMAT,
            BUFFER_COUNT,
            size,
        )?;
        let session = pool.CreateCaptureSession(&item)?;
        let _ = session.SetIsCursorCaptureEnabled(false);
        let _ = session.SetIsBorderRequired(false);
        let readback = ReadbackWorker::start(
            Readback {
                device,
                context,
                staging: None,
                buffer,
                transparent,
            },
            proxy,
        )?;
        let capture = Self {
            session,
            pool,
            winrt_device,
            pool_size: Size {
                width: size.Width,
                height: size.Height,
            },
            hwnd,
            readback,
            sequence: 0,
            buffered_size: None,
            _apartment: apartment,
        };
        capture.session.StartCapture()?;
        Ok(capture)
    }

    fn park_window(hwnd: HWND, size: Size, transparent: bool) -> Result<(), PreviewError> {
        unsafe {
            let style = GetWindowLongPtrW(hwnd, GWL_EXSTYLE)
                | (WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT).0
                    as isize;
            SetWindowLongPtrW(hwnd, GWL_EXSTYLE, style);
            SetWindowLongPtrW(hwnd, GWL_STYLE, (WS_POPUP | WS_CLIPCHILDREN).0 as isize);
            if transparent {
                // Glass keeps the WebView's per-pixel alpha in the captured client area.
                DwmExtendFrameIntoClientArea(
                    hwnd,
                    &MARGINS {
                        cxLeftWidth: -1,
                        cxRightWidth: -1,
                        cyTopHeight: -1,
                        cyBottomHeight: -1,
                    },
                )?;
            }
            SetLayeredWindowAttributes(hwnd, COLORREF(0), 1, LWA_ALPHA)?;
            let desktop_right =
                GetSystemMetrics(SM_XVIRTUALSCREEN) + GetSystemMetrics(SM_CXVIRTUALSCREEN);
            SetWindowPos(
                hwnd,
                None,
                desktop_right + 32,
                GetSystemMetrics(SM_YVIRTUALSCREEN),
                size.width,
                size.height,
                SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED,
            )?;
            let mut window = Default::default();
            GetWindowRect(hwnd, &mut window)?;
            if window.left < desktop_right {
                return Err("The capture host could not be positioned offscreen".into());
            }
        }
        Self::check_client_size(hwnd, size)?;
        unsafe {
            let _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        }
        Ok(())
    }

    fn check_client_size(hwnd: HWND, size: Size) -> Result<(), PreviewError> {
        let mut client = Default::default();
        unsafe { GetClientRect(hwnd, &mut client)? };
        if client.right != size.width || client.bottom != size.height {
            return Err("The capture bounds do not match the WebView client area".into());
        }
        Ok(())
    }

    pub(super) fn resize(&mut self, size: Size) -> Result<(), PreviewError> {
        if self.pool_size == size {
            return Ok(());
        }
        unsafe {
            SetWindowPos(
                self.hwnd,
                None,
                0,
                0,
                size.width,
                size.height,
                SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE,
            )?;
        }
        Self::check_client_size(self.hwnd, size)?;
        self.pool.Recreate(
            &self.winrt_device,
            PIXEL_FORMAT,
            BUFFER_COUNT,
            SizeInt32 {
                Width: size.width,
                Height: size.height,
            },
        )?;
        self.pool_size = size;
        self.buffered_size = None;
        Ok(())
    }

    pub(super) fn frame(
        &mut self,
        size: Size,
        consumed: u64,
        needs_frame: bool,
    ) -> Result<CaptureStatus, PreviewError> {
        if consumed < self.sequence {
            return Ok(CaptureStatus::Idle);
        }
        let mut latest = None;
        for _ in 0..BUFFER_COUNT {
            match self.pool.TryGetNextFrame() {
                Ok(frame) => {
                    if let Some(old) = latest.replace(frame) {
                        let _ = old.Close();
                    }
                }
                Err(error) if error.code().is_ok() || error.code() == E_POINTER => break,
                Err(error) => return Err(error.into()),
            }
        }
        if let Some(frame) = latest {
            let content = frame.ContentSize();
            if content
                .as_ref()
                .is_ok_and(|content| content.Width == size.width && content.Height == size.height)
            {
                self.readback.submit(frame, size)?;
                return Ok(CaptureStatus::Pending);
            }
            let _ = frame.Close();
            content?;
        }
        // A newly bound element may need the current image even if the page is idle.
        if needs_frame && self.buffered_size == Some(size) {
            return Ok(CaptureStatus::Frame(self.publish(size)));
        }
        Ok(CaptureStatus::Idle)
    }

    pub(super) fn publish(&mut self, size: Size) -> u64 {
        self.buffered_size = Some(size);
        self.sequence += 1;
        self.sequence
    }
}

struct Readback {
    device: ID3D11Device,
    context: ID3D11DeviceContext,
    staging: Option<(Size, ID3D11Texture2D)>,
    buffer: FrameBuffer,
    transparent: bool,
}

struct ReadbackWorker {
    requests: Option<mpsc::SyncSender<(Direct3D11CaptureFrame, Size)>>,
    thread: Option<thread::JoinHandle<()>>,
}

impl ReadbackWorker {
    fn start(mut readback: Readback, proxy: EventLoopProxy<Command>) -> std::io::Result<Self> {
        // The worker alone uses the immediate context, so Map can wait without blocking WebView2.
        let (requests, receiver) = mpsc::sync_channel::<(Direct3D11CaptureFrame, Size)>(1);
        let thread = thread::Builder::new()
            .name("wry-readback".into())
            .spawn(move || {
                let apartment = Apartment::new(RO_INIT_MULTITHREADED);
                for (frame, size) in receiver {
                    let result = match &apartment {
                        Ok(_) => readback
                            .copy_frame(&frame, size)
                            .map_err(|error| error.to_string()),
                        Err(error) => Err(error.to_string()),
                    };
                    let _ = frame.Close();
                    if proxy.send_event(Command::ReadbackComplete(result)).is_err() {
                        break;
                    }
                }
                drop(readback);
            })?;
        Ok(Self {
            requests: Some(requests),
            thread: Some(thread),
        })
    }

    fn submit(&self, frame: Direct3D11CaptureFrame, size: Size) -> Result<(), PreviewError> {
        self.requests
            .as_ref()
            .ok_or("Capture readback worker has stopped")?
            .try_send((frame, size))
            .map_err(|_| "Capture readback worker could not accept the frame".into())
    }

    fn stop(&mut self) {
        self.requests = None;
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
    }
}

impl Readback {
    fn copy_frame(
        &mut self,
        frame: &Direct3D11CaptureFrame,
        size: Size,
    ) -> Result<bool, PreviewError> {
        let surface = frame.Surface()?.cast::<IDirect3DDxgiInterfaceAccess>()?;
        let source: ID3D11Texture2D = unsafe { surface.GetInterface()? };
        let mut desc = D3D11_TEXTURE2D_DESC::default();
        unsafe { source.GetDesc(&mut desc) };
        if desc.Width != size.width as u32 || desc.Height != size.height as u32 {
            return Ok(false);
        }

        if !self
            .staging
            .as_ref()
            .is_some_and(|(previous, _)| *previous == size)
        {
            desc.Usage = D3D11_USAGE_STAGING;
            desc.BindFlags = 0;
            desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ.0 as u32;
            desc.MiscFlags = 0;
            let mut texture = None;
            unsafe {
                self.device
                    .CreateTexture2D(&desc, None, Some(&mut texture))?
            };
            self.staging = Some((
                size,
                texture.ok_or("D3D11 did not return a staging texture")?,
            ));
        }
        let (_, staging) = self.staging.as_ref().unwrap();
        let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
        let row_bytes = size.width as usize * 4;
        unsafe {
            self.context.CopyResource(staging, &source);
            self.context
                .Map(staging, 0, D3D11_MAP_READ, 0, Some(&mut mapped))?;
            let pixels = self.buffer.pixels();
            for y in 0..size.height as usize {
                let row = (mapped.pData as *const u8).add(y * mapped.RowPitch as usize);
                // WGC is top-down. Unity raw textures store the bottom row first.
                let offset = (size.height as usize - 1 - y) * row_bytes;
                ptr::copy_nonoverlapping(row, pixels.as_mut_ptr().add(offset), row_bytes);
            }
            self.context.Unmap(staging, 0);
            if self.transparent {
                // The compositor produces premultiplied BGRA. UI Toolkit blends straight alpha.
                unpremultiply(&mut pixels[..row_bytes * size.height as usize]);
            }
        }
        Ok(true)
    }
}

fn unpremultiply(pixels: &mut [u8]) {
    // Each row maps premultiplied channel bytes to straight color for one alpha.
    static CHANNELS: LazyLock<[[u8; 256]; 256]> = LazyLock::new(|| {
        std::array::from_fn(|alpha| {
            std::array::from_fn(|channel| match alpha {
                0 | 255 => channel as u8,
                _ => ((channel * 255 + alpha / 2) / alpha).min(255) as u8,
            })
        })
    });
    let channels = &*CHANNELS;
    for pixel in pixels.as_chunks_mut::<4>().0 {
        let alpha = pixel[3];
        if alpha != 0 && alpha != 255 {
            let row = &channels[usize::from(alpha)];
            for color in &mut pixel[..3] {
                *color = row[usize::from(*color)];
            }
        }
    }
}

impl Drop for GraphicsCapture {
    fn drop(&mut self) {
        self.readback.stop();
        let _ = self.session.Close();
        let _ = self.pool.Close();
        unsafe {
            let _ = ShowWindow(self.hwnd, SW_HIDE);
        }
    }
}

struct Apartment;
impl Apartment {
    fn new(kind: RO_INIT_TYPE) -> windows::core::Result<Self> {
        unsafe { RoInitialize(kind)? };
        Ok(Self)
    }
}
impl Drop for Apartment {
    fn drop(&mut self) {
        unsafe { RoUninitialize() };
    }
}

struct FrameBuffer(MEMORY_MAPPED_VIEW_ADDRESS);
// The worker owns the mapping and writes only after Unity acknowledges the previous frame.
unsafe impl Send for FrameBuffer {}
impl FrameBuffer {
    /// `handle` is the decimal value of an unnamed file mapping that Unity
    /// duplicated into this process, so no other process can open it by name.
    fn open(handle: &str) -> windows::core::Result<Self> {
        let value: isize = handle.parse().map_err(|_| Error::from(E_INVALIDARG))?;
        unsafe {
            let handle = HANDLE(value as *mut _);
            let view = MapViewOfFile(handle, FILE_MAP_WRITE, 0, 0, FRAME_BUFFER_BYTES);
            let result = if view.Value.is_null() {
                Err(Error::from_thread())
            } else {
                Ok(Self(view))
            };
            let _ = CloseHandle(handle);
            result
        }
    }
    unsafe fn pixels(&mut self) -> &mut [u8] {
        unsafe { slice::from_raw_parts_mut(self.0.Value.cast(), FRAME_BUFFER_BYTES) }
    }
}
impl Drop for FrameBuffer {
    fn drop(&mut self) {
        unsafe {
            let _ = UnmapViewOfFile(self.0);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::unpremultiply;

    #[test]
    fn straight_bgra_matches_rounded_division_for_every_channel_and_alpha() {
        for alpha in 0..=255u8 {
            for value in 0..=255u8 {
                let original = [value, value.wrapping_add(1), 255 - value, alpha];
                let mut expected = original;
                if (1..255).contains(&alpha) {
                    let a = u32::from(alpha);
                    for color in &mut expected[..3] {
                        *color = ((u32::from(*color) * 255 + a / 2) / a).min(255) as u8;
                    }
                }
                let mut actual = original;
                unpremultiply(&mut actual);
                assert_eq!(actual, expected);
            }
        }
    }
}
