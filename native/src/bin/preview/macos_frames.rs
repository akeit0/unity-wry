//! One shared frame. Unity acknowledges the sequence after it has copied the pixels.
use super::super::{MAX_FRAME_HEIGHT, MAX_FRAME_WIDTH, Size};
use objc2::{AnyThread, rc::Retained};
use objc2_app_kit::{
    NSBitmapImageRep, NSCompositingOperation, NSDeviceRGBColorSpace, NSGraphicsContext, NSImage,
};
use objc2_foundation::{NSPoint, NSRect, NSSize};
use std::{fs::OpenOptions, io, os::fd::AsRawFd, ptr::NonNull};

const CAPACITY: usize = MAX_FRAME_WIDTH as usize * MAX_FRAME_HEIGHT as usize * 4;

pub(super) struct FrameBuffer {
    mapping: NonNull<libc::c_void>,
    bitmap: Option<Retained<NSBitmapImageRep>>,
    pub(super) sequence: u64,
    pub(super) pending: bool,
    pub(super) disabled: bool,
}

impl FrameBuffer {
    pub(super) fn open(path: &str) -> io::Result<Self> {
        let file = OpenOptions::new().read(true).write(true).open(path)?;
        let metadata = file.metadata()?;
        if !metadata.is_file() || metadata.len() != CAPACITY as u64 {
            return Err(io::Error::other("Unexpected frame buffer size"));
        }
        let mapping = unsafe {
            libc::mmap(
                std::ptr::null_mut(),
                CAPACITY,
                libc::PROT_READ | libc::PROT_WRITE,
                libc::MAP_SHARED,
                file.as_raw_fd(),
                0,
            )
        };
        if mapping == libc::MAP_FAILED {
            return Err(io::Error::last_os_error());
        }
        Ok(Self {
            mapping: NonNull::new(mapping).expect("mmap returned zero"),
            bitmap: None,
            sequence: 0,
            pending: false,
            disabled: false,
        })
    }

    pub(super) fn draw(&mut self, image: &NSImage, size: Size) -> Option<bool> {
        if size != size.limited() {
            return None;
        }
        let (w, h) = (size.width as usize, size.height as usize);
        let stride = w * 4;
        if self
            .bitmap
            .as_ref()
            .is_none_or(|b| b.pixelsWide() != w as isize || b.pixelsHigh() != h as isize)
        {
            self.bitmap = unsafe {
                NSBitmapImageRep::initWithBitmapDataPlanes_pixelsWide_pixelsHigh_bitsPerSample_samplesPerPixel_hasAlpha_isPlanar_colorSpaceName_bytesPerRow_bitsPerPixel(
                    NSBitmapImageRep::alloc(), std::ptr::null_mut(), w as isize, h as isize, 8, 4, true, false, NSDeviceRGBColorSpace, stride as isize, 32)
            };
        }
        let Some(bitmap) = &self.bitmap else {
            return None;
        };
        let Some(context) = NSGraphicsContext::graphicsContextWithBitmapImageRep(bitmap) else {
            return None;
        };
        NSGraphicsContext::saveGraphicsState_class();
        NSGraphicsContext::setCurrentContext(Some(&context));
        image.drawInRect_fromRect_operation_fraction(
            NSRect::new(NSPoint::ZERO, NSSize::new(w as f64, h as f64)),
            NSRect::ZERO,
            NSCompositingOperation::Copy,
            1.0,
        );
        NSGraphicsContext::restoreGraphicsState_class();
        let Some(src_ptr) = NonNull::new(bitmap.bitmapData()) else {
            return None;
        };
        // AppKit supplies premultiplied RGBA, top row first. Unity consumes straight BGRA, bottom row first.
        // Sizes are clamped by the capture command before entry, and the host owns this slot until acknowledgement.
        let src = unsafe { std::slice::from_raw_parts(src_ptr.as_ptr(), stride * h) };
        let dst = unsafe {
            std::slice::from_raw_parts_mut(self.mapping.as_ptr().cast::<u8>(), stride * h)
        };
        let mut changed = false;
        for (source, dest) in src
            .chunks_exact(stride)
            .rev()
            .zip(dst.chunks_exact_mut(stride))
        {
            for (rgba, bgra) in source.chunks_exact(4).zip(dest.chunks_exact_mut(4)) {
                let a = rgba[3];
                let straight = |c: u8| match a {
                    0 => 0,
                    255 => c,
                    _ => ((c as u32 * 255 + a as u32 / 2) / a as u32).min(255) as u8,
                };
                let pixel = [straight(rgba[2]), straight(rgba[1]), straight(rgba[0]), a];
                changed |= bgra != pixel;
                bgra.copy_from_slice(&pixel);
            }
        }
        Some(changed)
    }
}

impl Drop for FrameBuffer {
    fn drop(&mut self) {
        unsafe {
            libc::munmap(self.mapping.as_ptr(), CAPACITY);
        }
    }
}
