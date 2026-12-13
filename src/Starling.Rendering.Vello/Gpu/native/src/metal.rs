// SPDX-License-Identifier: Apache-2.0
//! Both APIs submit to the host queue. Serialize submissions, including teardown.
//! With tracked textures, commit host reads after wgpu submits the frame and
//! before wgpu reuses it. Other queues require explicit synchronization in both
//! directions. Do not leave uncommitted buffers blocking the queue during waits.

use objc2::{
    rc::Retained,
    runtime::{NSObjectProtocol, ProtocolObject},
    sel,
};
use objc2_metal::{
    MTLCommandQueue, MTLDevice, MTLHazardTrackingMode, MTLPixelFormat, MTLResource, MTLStorageMode,
    MTLTexture, MTLTextureType, MTLTextureUsage,
};
use wgpu::hal::{self, metal};

/// # Safety
/// Supply live MTLDevice and MTLCommandQueue pointers for this call. The HAL
/// retains both objects independently of the host's references.
pub(crate) unsafe fn borrow(
    device: usize,
    queue: usize,
) -> Result<(wgpu::Instance, wgpu::Adapter, wgpu::Device, wgpu::Queue), String> {
    if device == 0 || queue == 0 {
        return Err("Null Metal host handle".into());
    }
    let queue = unsafe { Retained::retain(queue as *mut ProtocolObject<dyn MTLCommandQueue>) }
        .ok_or("Cannot retain Metal queue")?;
    let raw = queue.device();
    if Retained::as_ptr(&raw) as usize != device {
        return Err("Queue does not belong to the supplied Metal device".into());
    }
    let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
        backends: wgpu::Backends::METAL,
        ..wgpu::InstanceDescriptor::new_without_display_handle()
    });
    let adapter = pollster::block_on(instance.enumerate_adapters(wgpu::Backends::METAL))
        .into_iter()
        .find(|adapter| {
            unsafe { adapter.as_hal::<metal::Api>() }
                .is_some_and(|a| std::ptr::eq(a.raw_device(), &*raw))
        })
        .ok_or("No wgpu adapter for the supplied Metal device")?;
    let desc = wgpu::DeviceDescriptor::default();
    if !desc.required_limits.check_limits(&adapter.limits()) {
        return Err("Metal device does not meet default wgpu limits".into());
    }
    // Match wgpu-hal's Metal Adapter::open without creating a second queue.
    let timestamp_period = if raw.name().to_string().starts_with("Intel") {
        83.333
    } else {
        1.0
    };
    let open = hal::OpenDevice::<metal::Api> {
        device: unsafe {
            metal::Device::device_from_raw(raw, desc.required_features, &desc.required_limits)
        },
        queue: unsafe { metal::Queue::queue_from_raw(queue, timestamp_period) },
    };
    let (device, queue) =
        unsafe { adapter.create_device_from_hal(open, &desc) }.map_err(|e| e.to_string())?;
    Ok((instance, adapter, device, queue))
}

/// The frame retains the texture. This pointer transfers no ownership. Keep the
/// frame leased through sampling. Retaining the object alone cannot prevent reuse.
pub(crate) fn image(texture: &wgpu::Texture) -> Result<usize, String> {
    let raw = unsafe { texture.as_hal::<metal::Api>() }.ok_or("Expected live Metal texture")?;
    let image = raw.raw_handle();
    if !image.usage().contains(MTLTextureUsage::ShaderRead) || image.isFramebufferOnly() {
        return Err("Metal frame does not support sampling".into());
    }
    Ok(std::ptr::from_ref(image) as usize)
}

/// # Safety
/// Supply a live, initialized MTLTexture. Keep its backing storage valid and
/// free of concurrent aliases until the retained texture and GPU work retire.
pub(crate) unsafe fn import(
    device: &wgpu::Device,
    image: usize,
    width: u32,
    height: u32,
) -> Result<wgpu::Texture, String> {
    if image == 0
        || width == 0
        || height == 0
        || width.max(height) > device.limits().max_texture_dimension_2d
    {
        return Err("Invalid Metal texture handle or extent".into());
    }
    let texture = unsafe { Retained::retain(image as *mut ProtocolObject<dyn MTLTexture>) }
        .ok_or("Cannot retain Metal texture")?;
    {
        let raw = unsafe { device.as_hal::<metal::Api>() }.ok_or("Expected Metal device")?;
        if Retained::as_ptr(raw.raw_device()) != Retained::as_ptr(&texture.device()) {
            return Err("Texture does not belong to the Metal device".into());
        }
    }
    if texture.textureType() != MTLTextureType::Type2D
        || texture.pixelFormat() != MTLPixelFormat::RGBA8Unorm
        || texture.width() != width as usize
        || texture.height() != height as usize
        || texture.depth() != 1
        || texture.arrayLength() != 1
        || texture.mipmapLevelCount() != 1
        || texture.sampleCount() != 1
    {
        return Err(
            "Expected a single-level, single-sample RGBA8Unorm 2D frame of matching size".into(),
        );
    }
    // A view has its own object pointer but can share a leased frame's storage.
    if texture.parentTexture().is_some() || texture.isAliasable() {
        return Err("Cannot import a Metal texture view or aliasable resource".into());
    }
    if texture.isFramebufferOnly()
        || texture.storageMode() == MTLStorageMode::Memoryless
        || (texture.respondsToSelector(sel!(isSparse)) && texture.isSparse())
        || texture.hazardTrackingMode() != MTLHazardTrackingMode::Tracked
        || !texture
            .usage()
            .contains(MTLTextureUsage::ShaderRead | MTLTextureUsage::ShaderWrite)
    {
        return Err(
            "Expected a non-sparse, hazard-tracked Metal texture with ShaderRead and ShaderWrite"
                .into(),
        );
    }
    let desc = wgpu::TextureDescriptor {
        label: None,
        size: wgpu::Extent3d {
            width,
            height,
            depth_or_array_layers: 1,
        },
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D2,
        format: wgpu::TextureFormat::Rgba8Unorm,
        usage: wgpu::TextureUsages::STORAGE_BINDING
            | wgpu::TextureUsages::TEXTURE_BINDING
            | wgpu::TextureUsages::COPY_SRC,
        view_formats: &[],
    };
    let texture = unsafe {
        metal::Device::texture_from_raw(
            texture,
            desc.format,
            MTLTextureType::Type2D,
            1,
            desc.mip_level_count,
            desc.size.into(),
            None,
        )
    };
    Ok(unsafe {
        device.create_texture_from_hal::<metal::Api>(
            texture,
            &desc,
            wgpu::TextureUses::STORAGE_WRITE_ONLY,
        )
    })
}
