// SPDX-License-Identifier: Apache-2.0

use wgpu::{CurrentSurfaceTexture, SurfaceTargetUnsafe, TextureFormat, util::TextureBlitter};

pub(crate) struct Presenter {
    surface: wgpu::Surface<'static>,
    config: wgpu::SurfaceConfiguration,
    blitter: TextureBlitter,
    reconfigure: bool,
}

impl Presenter {
    /// # Safety
    /// The host must keep the Xlib Display and Window or CAMetalLayer valid
    /// until this presenter is dropped, and synchronize access to them.
    pub(crate) unsafe fn new(
        instance: &wgpu::Instance,
        adapter: &wgpu::Adapter,
        device: &wgpu::Device,
        display: usize,
        window: usize,
        width: u32,
        height: u32,
    ) -> Result<Self, String> {
        if window == 0 || width == 0 || height == 0 {
            return Err("Presentation requires a window and nonzero dimensions".into());
        }
        let target = surface_target(display, window)?;
        // SAFETY: The caller owns the handles for the lifetime of the surface.
        let surface =
            unsafe { instance.create_surface_unsafe(target) }.map_err(|error| error.to_string())?;
        let mut config = surface
            .get_default_config(adapter, width, height)
            .ok_or("The GPU adapter cannot present to this surface")?;
        // Vello's RGBA values are already encoded. An sRGB target encodes them twice.
        config.format = surface
            .get_capabilities(adapter)
            .formats
            .into_iter()
            .find(|format| {
                matches!(
                    format,
                    TextureFormat::Bgra8Unorm | TextureFormat::Rgba8Unorm
                )
            })
            .ok_or("The surface has no BGRA8 or RGBA8 unorm format")?;
        surface.configure(device, &config);
        Ok(Self {
            surface,
            blitter: TextureBlitter::new(device, config.format),
            config,
            reconfigure: false,
        })
    }

    pub(crate) fn present(
        &mut self,
        device: &wgpu::Device,
        queue: &wgpu::Queue,
        source: &wgpu::Texture,
    ) -> Result<bool, String> {
        if self.reconfigure
            || self.config.width != source.width()
            || self.config.height != source.height()
        {
            self.config.width = source.width();
            self.config.height = source.height();
            self.surface.configure(device, &self.config);
            self.reconfigure = false;
        }

        let frame = match self.surface.get_current_texture() {
            CurrentSurfaceTexture::Success(frame) => frame,
            CurrentSurfaceTexture::Suboptimal(frame) => {
                self.reconfigure = true;
                frame
            }
            CurrentSurfaceTexture::Outdated => {
                self.reconfigure = true;
                return Ok(false);
            }
            CurrentSurfaceTexture::Timeout | CurrentSurfaceTexture::Occluded => return Ok(false),
            CurrentSurfaceTexture::Lost => return Err("Presentation surface lost".into()),
            CurrentSurfaceTexture::Validation => {
                return Err("Surface acquisition failed validation".into());
            }
        };
        let mut encoder = device.create_command_encoder(&Default::default());
        self.blitter.copy(
            device,
            &mut encoder,
            &source.create_view(&Default::default()),
            &frame.texture.create_view(&Default::default()),
        );
        queue.submit([encoder.finish()]);
        queue.present(frame);
        Ok(true)
    }
}

#[cfg(target_os = "linux")]
fn surface_target(display: usize, window: usize) -> Result<SurfaceTargetUnsafe, String> {
    use raw_window_handle::{XlibDisplayHandle, XlibWindowHandle};
    use std::ptr::NonNull;

    let display = NonNull::new(display as *mut _).ok_or("Missing Xlib display")?;
    Ok(SurfaceTargetUnsafe::RawHandle {
        raw_display_handle: Some(XlibDisplayHandle::new(Some(display), 0).into()),
        raw_window_handle: XlibWindowHandle::new(window as _).into(),
    })
}

#[cfg(target_os = "macos")]
fn surface_target(display: usize, window: usize) -> Result<SurfaceTargetUnsafe, String> {
    if display != 0 {
        return Err("CAMetalLayer requires a zero display handle".into());
    }
    Ok(SurfaceTargetUnsafe::CoreAnimationLayer(window as *mut _))
}

#[cfg(not(any(target_os = "linux", target_os = "macos")))]
fn surface_target(_: usize, _: usize) -> Result<SurfaceTargetUnsafe, String> {
    Err("Presentation requires Linux X11 or macOS Metal".into())
}
