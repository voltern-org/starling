// SPDX-License-Identifier: Apache-2.0
use skrifa::{
    FontRef, GlyphId, MetadataProvider, Tag,
    bitmap::{BitmapData, Origin},
    color::{Brush, Color, ColorPainter, ColorStop, CompositeMode, Extend, Transform},
    instance::{Location, Size},
    outline::{DrawSettings, OutlineGlyphCollection, OutlinePen},
    raw::types::BoundingBox,
};
use std::{panic::catch_unwind, ptr, slice};

// Ordinary outlines use VectorPath verbs directly. Color glyphs use length-prefixed
// records so the caller can collect bounds without decoding paints.
#[repr(u8)]
enum Op {
    Transform = 5,
    Restore,
    ClipGlyph,
    ClipBox,
    PopClip,
    PushLayer,
    PopLayer,
    Solid,
    Linear,
    Radial,
    Sweep,
    Png,
}

#[derive(Default)]
struct Commands(Vec<f64>);

impl OutlinePen for Commands {
    fn move_to(&mut self, x: f32, y: f32) {
        self.0.extend([0., x.into(), y.into()]);
    }

    fn line_to(&mut self, x: f32, y: f32) {
        self.0.extend([1., x.into(), y.into()]);
    }

    fn quad_to(&mut self, a: f32, b: f32, x: f32, y: f32) {
        self.0.extend([2., a.into(), b.into(), x.into(), y.into()]);
    }

    fn curve_to(&mut self, a: f32, b: f32, c: f32, d: f32, x: f32, y: f32) {
        self.0.extend([
            3.,
            a.into(),
            b.into(),
            c.into(),
            d.into(),
            x.into(),
            y.into(),
        ]);
    }

    fn close(&mut self) {
        self.0.push(4.);
    }
}

struct Painter<'a> {
    outlines: OutlineGlyphCollection<'a>,
    location: Location,
    palette: &'a [Color],
    commands: Commands,
}

impl Painter<'_> {
    fn outline(&mut self, id: GlyphId) {
        let Some(glyph) = self.outlines.get(id) else {
            return;
        };
        let settings = DrawSettings::unhinted(Size::unscaled(), &self.location);
        let start = self.commands.0.len();
        if glyph.draw(settings, &mut self.commands).is_err() {
            self.commands.0.truncate(start);
        }
    }

    fn record(&mut self, op: Op, values: &[f32]) {
        self.commands
            .0
            .extend([op as u8 as f64, values.len() as f64]);
        self.commands
            .0
            .extend(values.iter().copied().map(f64::from));
    }

    fn color(&mut self, index: u16, alpha: f32) {
        let rgba = match self.palette.get(index as usize) {
            Some(c) => [
                c.red() as f64,
                c.green() as f64,
                c.blue() as f64,
                c.alpha() as f64 * alpha as f64,
            ],
            None => [-1., 0., 0., alpha as f64], // CPAL 0xffff selects the foreground.
        };
        self.commands.0.extend(rgba);
    }

    fn gradient(&mut self, op: Op, geometry: &[f32], extend: Extend, stops: &[ColorStop]) {
        let start = self.commands.0.len();
        self.record(op, geometry);
        self.commands.0.push(extend as u8 as f64);
        for stop in stops {
            self.commands.0.push(stop.offset as f64);
            self.color(stop.palette_index, stop.alpha);
        }
        self.commands.0[start + 1] = (self.commands.0.len() - start - 2) as f64;
    }
}

impl ColorPainter for Painter<'_> {
    fn push_transform(&mut self, m: Transform) {
        self.record(Op::Transform, &[m.xx, m.yx, m.xy, m.yy, m.dx, m.dy]);
    }

    fn pop_transform(&mut self) {
        self.record(Op::Restore, &[]);
    }

    fn push_clip_glyph(&mut self, id: GlyphId) {
        let start = self.commands.0.len();
        self.record(Op::ClipGlyph, &[]);
        self.outline(id);
        self.commands.0[start + 1] = (self.commands.0.len() - start - 2) as f64;
    }

    fn push_clip_box(&mut self, b: BoundingBox<f32>) {
        self.record(Op::ClipBox, &[b.x_min, b.y_min, b.x_max, b.y_max]);
    }

    fn pop_clip(&mut self) {
        self.record(Op::PopClip, &[]);
    }

    fn push_layer(&mut self, mode: CompositeMode) {
        self.record(Op::PushLayer, &[mode as u8 as f32]);
    }

    fn pop_layer(&mut self) {
        self.record(Op::PopLayer, &[]);
    }

    fn fill(&mut self, brush: Brush<'_>) {
        match brush {
            Brush::Solid {
                palette_index,
                alpha,
            } => {
                self.commands.0.extend([Op::Solid as u8 as f64, 4.]);
                self.color(palette_index, alpha);
            }
            Brush::LinearGradient {
                p0,
                p1,
                color_stops,
                extend,
            } => self.gradient(Op::Linear, &[p0.x, p0.y, p1.x, p1.y], extend, color_stops),
            Brush::RadialGradient {
                c0,
                r0,
                c1,
                r1,
                color_stops,
                extend,
            } => self.gradient(
                Op::Radial,
                &[c0.x, c0.y, c1.x, c1.y, r0, r1],
                extend,
                color_stops,
            ),
            Brush::SweepGradient {
                c0,
                start_angle,
                end_angle,
                color_stops,
                extend,
            } => self.gradient(
                Op::Sweep,
                &[c0.x, c0.y, start_angle, end_angle],
                extend,
                color_stops,
            ),
        }
    }
}

fn glyph(data: &[u8], settings: &[[u32; 2]], id: GlyphId, size: f32) -> Option<Vec<f64>> {
    let font = FontRef::new(data).ok()?;
    let location = font.axes().location(
        settings
            .iter()
            .map(|&[tag, value]| (Tag::from_u32(tag), f32::from_bits(value))),
    );
    let mut painter = Painter {
        outlines: font.outline_glyphs(),
        location,
        palette: &[],
        commands: Commands::default(),
    };
    let palettes = font.color_palettes();
    let palette = palettes.get(0);
    if let Some(color) = font.color_glyphs().get(id) {
        painter.palette = palette.as_ref().map_or(&[], |p| p.colors());
        if color.paint(&painter.location.clone(), &mut painter).is_ok()
            && !painter.commands.0.is_empty()
        {
            return Some(painter.commands.0);
        }
        painter.commands.0.clear();
    }
    if let Some(bitmap) = font.bitmap_strikes().glyph_for_size(Size::new(size), id)
        && let BitmapData::Png(bytes) = bitmap.data
        && bitmap.ppem_x > 0.
        && bitmap.ppem_y > 0.
    {
        // Return a range into the original sfnt, not a pointer into unpinned memory.
        let offset = (bytes.as_ptr() as usize).checked_sub(data.as_ptr() as usize)?;
        data.get(offset..offset.checked_add(bytes.len())?)?;
        let top = bitmap.inner_bearing_y
            + if bitmap.placement_origin == Origin::BottomLeft {
                bitmap.height as f32
            } else {
                0.
            };
        return Some(vec![
            Op::Png as u8 as f64,
            8.,
            offset as f64,
            bytes.len() as f64,
            bitmap.bearing_x.into(),
            bitmap.bearing_y.into(),
            bitmap.inner_bearing_x.into(),
            top.into(),
            bitmap.ppem_x.into(),
            bitmap.ppem_y.into(),
        ]);
    }
    painter.outline(id);
    Some(painter.commands.0)
}

/// # Safety
/// The caller pins the font bytes and tag/value pairs, supplies writable length
/// storage and returns the boxed slice exactly once via starling_path_free.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn starling_glyph(
    data: *const u8,
    len: usize,
    settings: *const [u32; 2],
    count: usize,
    id: u16,
    size: f32,
    length: *mut usize,
) -> *mut f64 {
    let result = catch_unwind(|| {
        if data.is_null() {
            return None;
        }
        let settings = if settings.is_null() {
            &[]
        } else {
            unsafe { slice::from_raw_parts(settings, count) }
        };
        glyph(
            unsafe { slice::from_raw_parts(data, len) },
            settings,
            GlyphId::new(id.into()),
            size,
        )
    });
    let Some(commands) = result.ok().flatten().filter(|v| !v.is_empty()) else {
        unsafe { length.write(0) };
        return ptr::null_mut();
    };
    unsafe { length.write(commands.len()) };
    Box::into_raw(commands.into_boxed_slice()).cast()
}
