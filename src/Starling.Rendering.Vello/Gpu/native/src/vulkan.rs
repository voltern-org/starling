// SPDX-License-Identifier: Apache-2.0
//! The host serializes access to the shared queue, including submissions during
//! teardown. Use the same queue for both APIs. After the final wgpu compute
//! storage write, the image is in GENERAL. Before sampling, issue a barrier from
//! COMPUTE_SHADER/SHADER_WRITE to the sampling stage/SHADER_READ. Sample in
//! GENERAL or restore GENERAL before reuse. Order those reads before the next
//! compute write. A copy or sampled binding as the final wgpu use changes the
//! layout: transition back to STORAGE_WRITE_ONLY in wgpu before handoff.

use ash::{vk, vk::Handle};
use wgpu::hal::{self, vulkan as vul};

/// # Safety
/// Use live handles from the same system loader and parent chain. Create the
/// instance for Vulkan 1.3 with every `vul::Instance::desired_extensions` entry
/// for empty flags. Enable `required_device_extensions(Features::empty())` and
/// the complete `physical_device_features` chain for that list on the device.
/// Vulkan cannot report the enabled set after creation. The device must have
/// an unprotected queue at index zero in `family`, even to check its identity.
/// Keep all handles alive until GPU completion and release of all wgpu objects.
pub(crate) unsafe fn borrow(
    instance: usize,
    physical: usize,
    device: usize,
    queue: usize,
    family: u32,
) -> Result<(wgpu::Instance, wgpu::Adapter, wgpu::Device, wgpu::Queue), String> {
    if [instance, physical, device, queue].contains(&0) {
        return Err("Null Vulkan host handle".into());
    }
    let entry = unsafe { ash::Entry::load() }.map_err(|e| e.to_string())?;
    let version = unsafe { entry.try_enumerate_instance_version() }
        .map_err(|e| e.to_string())?
        .unwrap_or(vk::API_VERSION_1_0);
    if version < vk::API_VERSION_1_3 {
        return Err("Vulkan 1.3 loader required".into());
    }
    let instance = vk::Instance::from_raw(instance as u64);
    let raw = unsafe { ash::Instance::load(entry.static_fn(), instance) };
    let physical = vk::PhysicalDevice::from_raw(physical as u64);
    if !unsafe { raw.enumerate_physical_devices() }
        .map_err(|e| e.to_string())?
        .contains(&physical)
    {
        return Err("Physical device does not belong to the Vulkan instance".into());
    }
    let families = unsafe { raw.get_physical_device_queue_family_properties(physical) };
    if !families.get(family as usize).is_some_and(|props| {
        props.queue_count > 0
            && props
                .queue_flags
                .contains(vk::QueueFlags::GRAPHICS | vk::QueueFlags::COMPUTE)
    }) {
        return Err("Vulkan queue family must support graphics and compute".into());
    }
    let device = vk::Device::from_raw(device as u64);
    let raw_device = unsafe { ash::Device::load(raw.fp_v1_0(), device) };
    if unsafe { raw_device.get_device_queue(family, 0) }.as_raw() != queue as u64 {
        return Err("Expected Vulkan queue index zero in the supplied family".into());
    }

    let flags = wgpu::InstanceFlags::empty();
    let extensions =
        vul::Instance::desired_extensions(&entry, version, flags).map_err(|e| e.to_string())?;
    for (extension, command) in [
        (
            ash::khr::get_physical_device_properties2::NAME,
            c"vkGetPhysicalDeviceFeatures2KHR",
        ),
        (ash::khr::surface::NAME, c"vkDestroySurfaceKHR"),
        (ash::khr::win32_surface::NAME, c"vkCreateWin32SurfaceKHR"),
        (ash::khr::xlib_surface::NAME, c"vkCreateXlibSurfaceKHR"),
        (ash::khr::xcb_surface::NAME, c"vkCreateXcbSurfaceKHR"),
        (
            ash::khr::wayland_surface::NAME,
            c"vkCreateWaylandSurfaceKHR",
        ),
    ] {
        if extensions.contains(&extension)
            && unsafe { entry.get_instance_proc_addr(instance, command.as_ptr()) }.is_none()
        {
            return Err(format!("Missing Vulkan instance extension {extension:?}"));
        }
    }
    // Some(callback) keeps destruction with the host, including on errors.
    let hal_instance = unsafe {
        vul::Instance::from_raw(
            entry,
            raw,
            version,
            0,
            None,
            extensions,
            flags,
            Default::default(),
            false,
            Some(Box::new(|| {})),
        )
    }
    .map_err(|e| e.to_string())?;
    let exposed = hal_instance
        .expose_adapter(physical)
        .ok_or("Vulkan physical device is incompatible with wgpu")?;
    let desc = wgpu::DeviceDescriptor::default();
    if !desc
        .required_limits
        .check_limits(&exposed.capabilities.limits)
    {
        return Err("Vulkan device does not meet default wgpu limits".into());
    }
    let extensions = exposed
        .adapter
        .required_device_extensions(desc.required_features);
    let raw = hal_instance.shared_instance().raw_instance();
    for (extension, command) in [
        (ash::khr::swapchain::NAME, c"vkCreateSwapchainKHR"),
        (ash::khr::external_memory_fd::NAME, c"vkGetMemoryFdKHR"),
        (
            ash::khr::external_memory_win32::NAME,
            c"vkGetMemoryWin32HandleKHR",
        ),
        (ash::khr::timeline_semaphore::NAME, c"vkWaitSemaphoresKHR"),
        (
            ash::khr::maintenance4::NAME,
            c"vkGetDeviceBufferMemoryRequirementsKHR",
        ),
    ] {
        if extensions.contains(&extension)
            && unsafe { raw.get_device_proc_addr(device, command.as_ptr()) }.is_none()
        {
            return Err(format!("Missing Vulkan device extension {extension:?}"));
        }
    }
    let open = unsafe {
        exposed.adapter.device_from_raw(
            raw_device,
            Some(Box::new(|| {})),
            &extensions,
            desc.required_features,
            &desc.required_limits,
            &desc.memory_hints,
            family,
            0,
        )
    }
    .map_err(|e| e.to_string())?;
    let instance = unsafe { wgpu::Instance::from_hal::<vul::Api>(hal_instance) };
    let adapter = unsafe { instance.create_adapter_from_hal(exposed) };
    let (device, queue) =
        unsafe { adapter.create_device_from_hal(open, &desc) }.map_err(|e| e.to_string())?;
    Ok((instance, adapter, device, queue))
}

/// # Safety
/// Supply a fully initialized, memory-bound, optimal R8G8B8A8_UNORM 2D image
/// on this device, with the exact extent, one mip, layer and sample, STORAGE and
/// TRANSFER_SRC usage (also SAMPLED for host sampling), and no concurrent aliases. Complete
/// initialization and transition to GENERAL on the shared queue before import.
/// Keep the image and memory alive until all references and GPU work retire.
pub(crate) unsafe fn import(
    device: &wgpu::Device,
    image: u64,
    width: u32,
    height: u32,
) -> Result<wgpu::Texture, String> {
    if image == 0
        || width == 0
        || height == 0
        || width.max(height) > device.limits().max_texture_dimension_2d
    {
        return Err("Invalid Vulkan image handle or extent".into());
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
        usage: wgpu::TextureUsages::STORAGE_BINDING | wgpu::TextureUsages::COPY_SRC,
        view_formats: &[],
    };
    let state = wgpu::TextureUses::STORAGE_WRITE_ONLY;
    let texture = {
        let raw = unsafe { device.as_hal::<vul::Api>() }.ok_or("Expected Vulkan device")?;
        let hal_desc = hal::TextureDescriptor {
            label: desc.label,
            size: desc.size,
            mip_level_count: desc.mip_level_count,
            sample_count: desc.sample_count,
            dimension: desc.dimension,
            format: desc.format,
            usage: state | wgpu::TextureUses::COPY_SRC,
            memory_flags: hal::MemoryFlags::empty(),
            view_formats: Vec::new(),
        };
        unsafe {
            raw.texture_from_raw(
                vk::Image::from_raw(image),
                &hal_desc,
                Some(Box::new(|| {})),
                vul::TextureMemory::External,
            )
        }
    };
    Ok(unsafe { device.create_texture_from_hal::<vul::Api>(texture, &desc, state) })
}

/// The handle conveys no ownership or synchronization. Keep the texture live
/// and undestroyed through host GPU completion. Sampling requires SAMPLED usage.
pub(crate) fn image(texture: &wgpu::Texture) -> Result<u64, String> {
    let raw = unsafe { texture.as_hal::<vul::Api>() }.ok_or("Expected live Vulkan texture")?;
    Ok(unsafe { raw.raw_handle() }.as_raw())
}
