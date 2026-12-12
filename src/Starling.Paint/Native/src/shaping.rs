// SPDX-License-Identifier: Apache-2.0
use parley::fontique::{Blob, Collection, CollectionOptions, FontInfoOverride};
use parley::setting::Tag;
use parley::{BaseDirection, FontContext, FontFeature, FontVariation, LayoutContext, TextStyle};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::slice;

// Each managed thread owns its context. Only explicitly selected faces may participate
// in fallback, even when Fontique has access to the host's system fonts.
pub struct Shaper {
    fonts: FontContext,
    families: Vec<String>,
    context: LayoutContext<u32>,
    glyphs: Vec<Glyph>,
}

#[repr(C)]
pub struct Face {
    family: usize,
    size: f32,
    spacing: f32,
    axis_count: usize,
}

#[repr(C)]
pub struct Axis {
    tag: u32,
    value: f32,
}

#[repr(C)]
pub struct Span {
    start: u32,
    face: u32,
}

#[repr(C)]
pub struct Glyph {
    cluster: u32,
    face: u32,
    id: u32,
    advance: f32,
    x: f32,
    y: f32,
}

#[unsafe(no_mangle)]
pub extern "C" fn starling_shaper_new() -> *mut Shaper {
    Box::into_raw(Box::new(Shaper {
        fonts: FontContext {
            collection: Collection::new(CollectionOptions {
                system_fonts: false,
                shared: false,
            }),
            source_cache: Default::default(),
        },
        families: Vec::new(),
        context: LayoutContext::new(),
        glyphs: Vec::new(),
    }))
}

/// # Safety
/// `shaper` must be a live, exclusively owned result of `starling_shaper_new`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn starling_shaper_free(shaper: *mut Shaper) {
    drop(unsafe { Box::from_raw(shaper) });
}

/// # Safety
/// `data` must be readable for `len` bytes during the call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn starling_shaper_register(
    shaper: &mut Shaper,
    data: *const u8,
    len: usize,
) -> isize {
    if len == 0 {
        return -1;
    }
    catch_unwind(AssertUnwindSafe(|| {
        // A private family for each sfnt prevents style matching from changing the selected face.
        let index = shaper.families.len();
        let name = format!("starling{index}");
        let blob = Blob::from(unsafe { slice::from_raw_parts(data, len) }.to_vec());
        let registered = shaper.fonts.collection.register_fonts(
            blob,
            Some(FontInfoOverride {
                family_name: Some(&name),
                ..Default::default()
            }),
        );
        if registered.is_empty() {
            return -1;
        }
        shaper.families.push(name);
        index as isize
    }))
    .unwrap_or(-1)
}

/// # Safety
/// Inputs must be aligned and readable for their element counts. Only `axes` may
/// be null, for zero axes. The glyphs are borrowed until the next use of `shaper`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn starling_shape(
    shaper: &mut Shaper,
    text: *const u16,
    length: usize,
    faces: *const Face,
    face_count: usize,
    axes: *const Axis,
    axis_count: usize,
    spans: *const Span,
    span_count: usize,
    disable_kerning: u8,
    direction: i32,
    count: &mut usize,
) -> *const Glyph {
    catch_unwind(AssertUnwindSafe(|| {
        let text = String::from_utf16_lossy(unsafe { slice::from_raw_parts(text, length) });
        let faces = unsafe { slice::from_raw_parts(faces, face_count) };
        let axes = if axis_count == 0 {
            &[]
        } else {
            unsafe { slice::from_raw_parts(axes, axis_count) }
        };
        let spans = unsafe { slice::from_raw_parts(spans, span_count) };
        let mut builder = shaper
            .context
            .style_run_builder(&mut shaper.fonts, 1., false);
        builder.set_base_direction(match direction {
            1 => BaseDirection::Rtl,
            0 => BaseDirection::Ltr,
            _ => BaseDirection::Auto,
        });
        let features = [FontFeature::new(Tag::new(b"kern"), 0)];
        let features = &features[..usize::from(disable_kerning != 0)];
        let mut axes = axes.iter();
        let mut styles = Vec::with_capacity(face_count);
        for (index, face) in faces.iter().enumerate() {
            let variations: Vec<_> = axes
                .by_ref()
                .take(face.axis_count)
                .map(|axis| FontVariation::new(Tag::from_bytes(axis.tag.to_be_bytes()), axis.value))
                .collect();
            styles.push(builder.push_style(
                TextStyle {
                    font_family: shaper.families[face.family].as_str().into(),
                    font_size: face.size,
                    letter_spacing: face.spacing,
                    font_variations: variations.as_slice().into(),
                    font_features: features.into(),
                    brush: index as u32,
                    ..Default::default()
                },
                None,
            ));
        }

        // Parley ranges are UTF-8 byte offsets. Starling spans and clusters use UTF-16.
        let mut clusters = vec![0; text.len()];
        let mut utf16 = 0;
        let mut start = 0;
        let mut span = 0;
        for (byte, ch) in text.char_indices() {
            if spans.get(span + 1).is_some_and(|next| next.start == utf16) {
                builder.push_style_run(styles[spans[span].face as usize], start..byte);
                start = byte;
                span += 1;
            }
            clusters[byte] = utf16;
            utf16 += ch.len_utf16() as u32;
        }
        builder.push_style_run(styles[spans[span].face as usize], start..text.len());
        let mut layout = builder.build(&text);
        layout.break_all_lines(None);
        shaper.glyphs.clear();
        for line in layout.lines() {
            for run in line.runs() {
                for cluster in run.visual_clusters() {
                    for glyph in cluster.glyphs() {
                        shaper.glyphs.push(Glyph {
                            cluster: clusters[cluster.text_range().start],
                            face: cluster.style().brush,
                            id: glyph.id,
                            advance: glyph.advance,
                            x: glyph.x,
                            y: glyph.y,
                        });
                    }
                }
            }
        }
        *count = shaper.glyphs.len();
        shaper.glyphs.as_ptr()
    }))
    .unwrap_or(std::ptr::null())
}
