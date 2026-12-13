// SPDX-License-Identifier: Apache-2.0
// VelloDevice holds its lock across each call. Buffers are borrowed only for the call.
use super::{Host, Ordering, Presenter};
use std::{
    cell::RefCell,
    ffi::{CString, c_char},
    panic::{AssertUnwindSafe, catch_unwind},
    slice,
};

thread_local! {static ERROR:RefCell<CString>=RefCell::default();}

fn invoke(f: impl FnOnce() -> Result<(), String>) -> *const c_char {
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(Ok(())) => std::ptr::null(),
        result => ERROR.with_borrow_mut(|message| {
            let text = match result {
                Ok(Err(e)) => e,
                _ => "Vello native failure".into(),
            };
            *message = CString::new(text.replace('\0', " ")).unwrap();
            message.as_ptr()
        }),
    }
}

#[unsafe(no_mangle)]
extern "C" fn create(width: u32, height: u32, out: &mut *mut Host) -> *const c_char {
    invoke(|| {
        *out = Box::into_raw(Box::new(Host::new(width, height)?));
        Ok(())
    })
}

#[cfg(target_os = "macos")]
#[unsafe(no_mangle)]
unsafe extern "C" fn borrow_metal(
    width: u32,
    height: u32,
    device: usize,
    queue: usize,
    out: &mut *mut Host,
) -> *const c_char {
    invoke(|| {
        let (i, a, d, q) = unsafe { super::metal::borrow(device, queue)? };
        *out = Box::into_raw(Box::new(Host::from_device(
            width, height, i, a, d, q, true,
        )?));
        Ok(())
    })
}

#[cfg(any(target_os = "linux", target_os = "windows"))]
#[unsafe(no_mangle)]
unsafe extern "C" fn borrow_vulkan(
    width: u32,
    height: u32,
    instance: usize,
    physical: usize,
    device: usize,
    queue: usize,
    family: u32,
    out: &mut *mut Host,
) -> *const c_char {
    invoke(|| {
        let (i, a, d, q) =
            unsafe { super::vulkan::borrow(instance, physical, device, queue, family)? };
        *out = Box::into_raw(Box::new(Host::from_device(
            width, height, i, a, d, q, true,
        )?));
        Ok(())
    })
}

#[cfg(target_os = "macos")]
use super::metal as external;
#[cfg(any(target_os = "linux", target_os = "windows"))]
use super::vulkan as external;

#[unsafe(no_mangle)]
extern "C" fn frame_handle(host: &Host, slot: u32, out: &mut u64) -> *const c_char {
    invoke(|| {
        #[cfg(target_os = "macos")]
        let image = external::image(&host.frames[slot as usize])? as u64;
        #[cfg(not(target_os = "macos"))]
        let image = external::image(&host.frames[slot as usize])?;
        *out = image;
        Ok(())
    })
}

#[unsafe(no_mangle)]
unsafe extern "C" fn import_texture(host: &mut Host, image: u64) -> *const c_char {
    invoke(|| {
        #[cfg(target_os = "macos")]
        let image = image as usize;
        if image == 0 {
            host.frames.truncate(2);
            return host.wait();
        }
        for frame in &host.frames {
            if external::image(frame)? == image {
                return Err("Cannot import an owned frame".into());
            }
        }
        let first = &host.frames[0];
        let imported =
            unsafe { external::import(&host.device, image, first.width(), first.height())? };
        host.frames.push(imported);
        Ok(())
    })
}
#[unsafe(no_mangle)]
unsafe extern "C" fn destroy(host: *mut Host) -> *const c_char {
    invoke(|| {
        drop(unsafe { Box::from_raw(host) });
        Ok(())
    })
}
#[unsafe(no_mangle)]
extern "C" fn lost(host: &Host) -> i32 {
    host.lost.load(Ordering::Acquire) as i32
}

#[unsafe(no_mangle)]
unsafe extern "C" fn draw(
    host: &mut Host,
    slot: u32,
    commands: *const [i32; 5],
    count: u32,
    data: *const i32,
    words: u32,
    pixels: u32,
) -> *const c_char {
    invoke(|| {
        host.draw(
            slot as usize,
            unsafe { slice::from_raw_parts(commands, count as usize) },
            unsafe { slice::from_raw_parts(data, words as usize) },
            pixels,
        )?;
        host.wait()
    })
}

#[unsafe(no_mangle)]
unsafe extern "C" fn draw_queued(
    host: &mut Host,
    slot: u32,
    commands: *const [i32; 5],
    count: u32,
    data: *const i32,
    words: u32,
    pixels: u32,
) -> *const c_char {
    invoke(|| {
        if host.borrowed {
            return Err("Queued rendering requires an owned device".into());
        }
        host.draw(
            slot as usize,
            unsafe { slice::from_raw_parts(commands, count as usize) },
            unsafe { slice::from_raw_parts(data, words as usize) },
            pixels,
        )
    })
}

#[unsafe(no_mangle)]
extern "C" fn wait_for_completion(host: &Host) -> *const c_char {
    invoke(|| host.wait())
}

#[unsafe(no_mangle)]
unsafe extern "C" fn capture(host: &Host, slot: u32, out: *mut u8, length: u32) -> *const c_char {
    invoke(|| {
        host.export(slot as usize, unsafe {
            slice::from_raw_parts_mut(out, length as usize)
        })
    })
}
#[unsafe(no_mangle)]
unsafe extern "C" fn attach(host: &mut Host, display: usize, window: usize) -> *const c_char {
    invoke(|| {
        // Disposal also detaches offscreen devices. Release the surface even if polling fails.
        let previous = host.presenter.take();
        if !host.borrowed && (previous.is_some() || window == 0) {
            host.wait()?;
        }
        drop(previous);
        if window != 0 {
            let frame = &host.frames[0];
            host.presenter = Some(unsafe {
                Presenter::new(
                    &host.instance,
                    &host.adapter,
                    &host.device,
                    display,
                    window,
                    frame.width(),
                    frame.height(),
                )?
            });
        }
        Ok(())
    })
}
#[unsafe(no_mangle)]
extern "C" fn present(host: &mut Host, slot: u32, shown: &mut i32) -> *const c_char {
    invoke(|| {
        *shown = host
            .presenter
            .as_mut()
            .ok_or("No surface attached")?
            .present(&host.device, &host.queue, &host.frames[slot as usize])?
            as i32;
        Ok(())
    })
}
