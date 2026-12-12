// SPDX-License-Identifier: Apache-2.0
mod codecs;
mod faces;
mod geometry;
mod glyphs;
mod shaping;

use vello_cpu::kurbo::{Affine, BezPath};
use vello_cpu::peniko::Fill;
use vello_cpu::{Pixmap, RenderContext, ResetOptions, Resources};

pub(crate) fn decode(mut commands: &[f64]) -> Option<BezPath> {
    let mut path = BezPath::new();
    if commands.first() != Some(&0.) || !commands.iter().all(|x| x.is_finite()) {
        return None;
    }
    while !commands.is_empty() {
        commands = match commands {
            [0., x, y, rest @ ..] => {
                path.move_to((*x, *y));
                rest
            }
            [1., x, y, rest @ ..] => {
                path.line_to((*x, *y));
                rest
            }
            [2., a, b, x, y, rest @ ..] => {
                path.quad_to((*a, *b), (*x, *y));
                rest
            }
            [3., a, b, c, d, x, y, rest @ ..] => {
                path.curve_to((*a, *b), (*c, *d), (*x, *y));
                rest
            }
            [4., rest @ ..] => {
                path.close_path();
                rest
            }
            _ => return None,
        };
    }
    Some(path)
}

// Limit transient RGBA storage and avoid truncating large surfaces to Vello's u16 axes.
const TILE: usize = 1024;

thread_local! {
    static SMALL_CONTEXT: std::cell::Cell<Option<RenderContext>> = const { std::cell::Cell::new(None) };
}

fn coverage(
    path: &BezPath,
    transform: Affine,
    rule: Fill,
    width: usize,
    height: usize,
    out: &mut [u8],
) {
    let mut resources = Resources::new();
    for y in (0..height).step_by(TILE) {
        let h = (height - y).min(TILE) as u16;
        for x in (0..width).step_by(TILE) {
            let w = (width - x).min(TILE) as u16;
            // Reuse scratch space for common glyphs and boxes without retaining
            // the buffers of large surfaces or complex paths on worker threads.
            let small = w <= 256 && h <= 256 && path.elements().len() <= 64;
            let mut ctx = match small.then(|| SMALL_CONTEXT.take()).flatten() {
                Some(mut ctx) => {
                    ctx.reset_with(ResetOptions {
                        size: Some((w, h)),
                        shrink: false,
                    });
                    ctx
                }
                None => RenderContext::new(w, h),
            };
            ctx.set_transform(Affine::translate((-(x as f64), -(y as f64))) * transform);
            ctx.set_fill_rule(rule);
            ctx.fill_path(path);
            ctx.flush();
            let mut tile = Pixmap::new(w, h);
            ctx.render(&mut tile, &mut resources);
            if small {
                SMALL_CONTEXT.set(Some(ctx));
            }
            for (row, pixels) in tile.data().chunks_exact(w as usize).enumerate() {
                let start = (y + row) * width + x;
                for (alpha, pixel) in out[start..].iter_mut().zip(pixels) {
                    *alpha = pixel.a;
                }
            }
        }
    }
}

/// # Safety
/// The caller pins `count` doubles, six matrix coefficients and `len` disjoint output bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn starling_fill(
    commands: *const f64,
    count: usize,
    matrix: *const [f64; 6],
    even_odd: u8,
    width: usize,
    height: usize,
    output: *mut u8,
    len: usize,
) -> i32 {
    if commands.is_null()
        || matrix.is_null()
        || output.is_null()
        || len == 0
        || width.checked_mul(height) != Some(len)
    {
        return 0;
    }
    std::panic::catch_unwind(|| {
        let Some(path) = decode(unsafe { std::slice::from_raw_parts(commands, count) }) else {
            return 0;
        };
        let transform = Affine::new(unsafe { *matrix });
        if !transform.is_finite() {
            return 0;
        }
        let rule = if even_odd == 0 {
            Fill::NonZero
        } else {
            Fill::EvenOdd
        };
        coverage(&path, transform, rule, width, height, unsafe {
            std::slice::from_raw_parts_mut(output, len)
        });
        1
    })
    .unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn coverage_across_tiles_and_winding_rules() {
        let rect = [0., 0., 0., 1., 65538., 0., 1., 65538., 1., 1., 0., 1., 4.];
        let mut mask = vec![0; 65540];
        let transform = Affine::translate((0.5, 0.));
        coverage(
            &decode(&rect).unwrap(),
            transform,
            Fill::NonZero,
            mask.len(),
            1,
            &mut mask,
        );
        assert!((127..=128).contains(&mask[0]));
        assert!(mask[1..65538].iter().all(|v| *v == 255));
        assert!((127..=128).contains(&mask[65538]));
        assert_eq!(mask[65539], 0);
        let twice = decode(&rect.repeat(2)).unwrap();
        coverage(
            &twice,
            Affine::IDENTITY,
            Fill::EvenOdd,
            1,
            1,
            &mut mask[..1],
        );
        assert_eq!(mask[0], 0);
        coverage(
            &twice,
            Affine::IDENTITY,
            Fill::NonZero,
            1,
            1,
            &mut mask[..1],
        );
        assert_eq!(mask[0], 255);
    }
}
