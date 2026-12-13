// SPDX-License-Identifier: Apache-2.0
use std::sync::Arc;
use vello_cpu::kurbo::{Affine, BezPath, Cap, Join, Rect, Stroke};
use vello_cpu::peniko::{Color, Extend, Fill, Gradient, ImageSampler, Mix};
use vello_cpu::{Image, ImageSource, Pixmap, RenderContext, Resources};

struct Scene<'a>(&'a [f64]);

impl Scene<'_> {
    fn take<const N: usize>(&mut self) -> Option<[f64; N]> {
        Some(*self.0.split_off(..N)?.first_chunk()?)
    }

    fn number(&mut self) -> Option<f64> {
        Some(self.take::<1>()?[0])
    }

    fn color(&mut self) -> Option<Color> {
        let [r, g, b, a] = self.take()?;
        Some(Color::from_rgba8(r as u8, g as u8, b as u8, a as u8))
    }

    fn path(&mut self) -> Option<BezPath> {
        let count = self.number()? as usize;
        let mut commands = self.0.split_off(..count)?;
        let mut path = BezPath::new();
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

    fn replay(&mut self, ctx: &mut RenderContext, images: &[u8]) -> Option<()> {
        if !self.0.iter().all(|n| n.is_finite()) {
            return None;
        }
        ctx.set_paint(Color::from_rgb8(255, 255, 255));
        ctx.fill_rect(&Rect::new(0., 0., ctx.width().into(), ctx.height().into()));
        // The opcodes and operands follow CpuScene. All borrowed buffers live for one call.
        while !self.0.is_empty() {
            match self.number()? {
                0. => ctx.set_transform(Affine::new(self.take()?)),
                1. => ctx.set_paint(self.color()?),
                op @ (2. | 3.) => {
                    ctx.set_fill_rule(if self.number()? == 0. {
                        Fill::NonZero
                    } else {
                        Fill::EvenOdd
                    });
                    let path = self.path()?;
                    if op == 2. {
                        ctx.fill_path(&path);
                    } else {
                        ctx.push_clip_path(&path);
                    }
                }
                4. => {
                    let [width, round] = self.take()?;
                    let mut stroke = Stroke::new(width);
                    if round != 0. {
                        stroke = stroke.with_caps(Cap::Round).with_join(Join::Round);
                    }
                    ctx.set_stroke(stroke);
                    ctx.stroke_path(&self.path()?);
                }
                5. => ctx.pop_clip(),
                6. => ctx.push_opacity_layer(self.number()? as f32),
                7. => ctx.pop_layer(),
                8. => {
                    let [w, h, offset, repeat_x, repeat_y] = self.take()?;
                    let (w, h) = (w as u16, h as u16);
                    let len = usize::from(w).checked_mul(h.into())?.checked_mul(4)?;
                    let bytes = images.get(offset as usize..)?.get(..len)?;
                    let mut pixmap = Pixmap::new(w, h);
                    for (pixel, src) in pixmap.data_mut().iter_mut().zip(bytes.as_chunks::<4>().0) {
                        *pixel = Color::from_rgba8(src[0], src[1], src[2], src[3])
                            .premultiply()
                            .to_rgba8();
                    }
                    let extend = |repeat| {
                        if repeat == 0. {
                            Extend::Pad
                        } else {
                            Extend::Repeat
                        }
                    };
                    ctx.set_paint(Image {
                        image: ImageSource::Pixmap(Arc::new(pixmap)),
                        sampler: ImageSampler {
                            x_extend: extend(repeat_x),
                            y_extend: extend(repeat_y),
                            ..Default::default()
                        },
                    });
                    ctx.set_paint_transform(Affine::new(self.take()?));
                    let [x0, y0, x1, y1] = self.take()?;
                    ctx.fill_rect(&Rect::new(x0, y0, x1, y1));
                    ctx.set_paint_transform(Affine::IDENTITY);
                }
                9. => {
                    let [x0, y0, x1, y1] = self.take()?;
                    let mut gradient = Gradient::new_linear((x0, y0), (x1, y1));
                    for _ in 0..self.number()? as usize {
                        gradient
                            .stops
                            .push((self.number()? as f32, self.color()?).into());
                    }
                    ctx.set_paint(gradient);
                }
                10. => {
                    use Mix::*;
                    let modes = [
                        Normal, Multiply, Screen, Overlay, Darken, Lighten, ColorDodge, ColorBurn,
                        HardLight, SoftLight, Difference, Exclusion, Hue, Saturation, Color,
                        Luminosity,
                    ];
                    ctx.push_blend_layer((*modes.get(self.number()? as usize)?).into());
                }
                11. => {
                    use vello_cpu::filter_effects::{Filter, FilterFunction};
                    ctx.push_filter_layer(Filter::from_function(FilterFunction::Blur {
                        radius: self.number()? as f32,
                    }));
                }
                _ => return None,
            }
        }
        Some(())
    }
}

/// # Safety
/// The caller pins `count` doubles, `bytes` image bytes, and `len` disjoint output bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn starling_vello_cpu_render(
    commands: *const f64,
    count: usize,
    images: *const u8,
    bytes: usize,
    width: u16,
    height: u16,
    output: *mut u8,
    len: usize,
) -> i32 {
    if commands.is_null() || (bytes != 0 && images.is_null()) || output.is_null() || len == 0 {
        return 0;
    }
    std::panic::catch_unwind(|| {
        let mut scene = Scene(unsafe { std::slice::from_raw_parts(commands, count) });
        let images = if bytes == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(images, bytes) }
        };
        let target = vello_cpu::PixmapMut::new(width, height, unsafe {
            std::slice::from_raw_parts_mut(output, len)
        })?;
        let mut ctx = RenderContext::new(width, height);
        scene.replay(&mut ctx, images)?;
        ctx.flush();
        // Every operation composites over opaque white, so premultiplied RGBA is straight RGBA.
        ctx.render(target, &mut Resources::new());
        Some(1)
    })
    .ok()
    .flatten()
    .unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn transformed_winding_and_rgba_across_tiles() {
        let rect = [0., 0., 0., 1., 1026., 0., 1., 1026., 1., 1., 0., 1., 4.];
        let red = [255, 0, 0, 255];
        for (count, rule, expected) in [(1, 0., red), (2, 0., red), (2, 1., [255; 4])] {
            let mut stream = vec![0., 1., 0., 0., 1., 0.5, 0.];
            stream.extend([1., 255., 0., 0., 255.]);
            stream.extend([2., rule, (count * rect.len()) as f64]);
            stream.extend(rect.repeat(count));
            let mut rgba = [0; 1028 * 4];
            let result = unsafe {
                starling_vello_cpu_render(
                    stream.as_ptr(),
                    stream.len(),
                    std::ptr::null(),
                    0,
                    1028,
                    1,
                    rgba.as_mut_ptr(),
                    rgba.len(),
                )
            };
            assert_eq!(result, 1);
            let pixels = rgba.as_chunks::<4>().0;
            assert!(pixels[1..1026].iter().all(|pixel| *pixel == expected));
            assert_eq!(pixels[1027], [255; 4]);
            assert_eq!(pixels[0], pixels[1026]);
            if count == 1 {
                assert!((127..=128).contains(&pixels[0][1]));
            }
        }
    }
}
