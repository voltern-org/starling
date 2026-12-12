// SPDX-License-Identifier: Apache-2.0
use std::{panic::catch_unwind, ptr, slice};
use vello_cpu::kurbo::{self, BezPath, Cap, Join, PathEl, Shape, Stroke, StrokeOpts};

// All input slices are pinned for the duration of the call. Empty managed
// spans can have a null pointer, which from_raw_parts does not accept.
unsafe fn path(commands: *const f64, count: usize) -> Option<BezPath> {
    if commands.is_null() {
        return None;
    }
    crate::decode(unsafe { slice::from_raw_parts(commands, count) })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn starling_path_bounds(
    commands: *const f64,
    count: usize,
    bounds: *mut f64,
) {
    let rect = catch_unwind(|| unsafe { path(commands, count) }.map(|p| p.bounding_box()))
        .ok()
        .flatten()
        .unwrap_or_default();
    unsafe {
        bounds
            .cast::<[f64; 4]>()
            .write([rect.x0, rect.y0, rect.x1, rect.y1])
    };
}

fn encode(commands: &mut Vec<f64>, element: PathEl) {
    match element {
        PathEl::MoveTo(p) => commands.extend([0., p.x, p.y]),
        PathEl::LineTo(p) => commands.extend([1., p.x, p.y]),
        PathEl::QuadTo(c, p) => commands.extend([2., c.x, c.y, p.x, p.y]),
        PathEl::CurveTo(a, b, p) => commands.extend([3., a.x, a.y, b.x, b.y, p.x, p.y]),
        PathEl::ClosePath => commands.push(4.),
    }
}

// Do not subdivide very large curves below the resolution of PointF.
fn tolerance(path: &BezPath) -> f64 {
    let bounds = path.control_box();
    0.05_f64.max(bounds.width().max(bounds.height()) * 1e-8)
}

unsafe fn export(result: Option<Vec<f64>>, length: *mut usize) -> *mut f64 {
    let Some(commands) = result.filter(|v| !v.is_empty()) else {
        unsafe { length.write(0) };
        return ptr::null_mut();
    };
    unsafe { length.write(commands.len()) };
    Box::into_raw(commands.into_boxed_slice()).cast()
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn starling_path_free(data: *mut f64, length: usize) {
    // The caller returns the pointer and length from export exactly once.
    unsafe { drop(Box::from_raw(ptr::slice_from_raw_parts_mut(data, length))) };
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn starling_path_flatten(
    commands: *const f64,
    count: usize,
    length: *mut usize,
) -> *mut f64 {
    let result = catch_unwind(|| {
        let path = unsafe { path(commands, count) }?;
        let mut output = Vec::new();
        kurbo::flatten(path.iter(), tolerance(&path), |el| encode(&mut output, el));
        Some(output)
    });
    unsafe { export(result.ok().flatten(), length) }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn starling_path_stroke(
    commands: *const f64,
    count: usize,
    width: f64,
    cap: i32,
    join: i32,
    miter_limit: f64,
    pattern: *const f32,
    pattern_length: usize,
    offset: f64,
    length: *mut usize,
) -> *mut f64 {
    let result = catch_unwind(|| {
        let path = unsafe { path(commands, count) }?;
        if !(width.is_finite() && width > 0.) {
            return None;
        }
        let mut style = Stroke::new(width)
            .with_caps(match cap {
                1 => Cap::Round,
                2 => Cap::Square,
                _ => Cap::Butt,
            })
            .with_join(match join {
                1 => Join::Round,
                2 => Join::Bevel,
                _ => Join::Miter,
            })
            .with_miter_limit(miter_limit);
        let tolerance = tolerance(&path).max(width * 1e-8);
        if !pattern.is_null() && pattern_length > 0 {
            let dashes = unsafe { slice::from_raw_parts(pattern, pattern_length) };
            let period = dashes.iter().map(|d| f64::from(*d) * width).sum::<f64>();
            // Match CanvasGeometry's limit for SVG and pen callers too.
            if period > 0.
                && offset.is_finite()
                && dashes.iter().all(|d| d.is_finite() && *d >= 0.)
                && path.perimeter(tolerance) / period * pattern_length as f64 <= 65536.
            {
                style =
                    style.with_dashes(offset * width, dashes.iter().map(|d| f64::from(*d) * width));
            }
        }
        let outline = kurbo::stroke(path.iter(), &style, &StrokeOpts::default(), tolerance);
        let mut output = Vec::new();
        for element in outline {
            encode(&mut output, element);
        }
        Some(output)
    });
    unsafe { export(result.ok().flatten(), length) }
}
