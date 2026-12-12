// SPDX-License-Identifier: Apache-2.0
use skrifa::{FontRef, MetadataProvider, instance::Size, raw::TableProvider};
use std::{panic::catch_unwind, slice, sync::OnceLock};

#[cfg(not(any(target_arch = "wasm32", target_abi = "macabi")))]
fn system_files() -> Vec<u8> {
    use fontique::{Collection, SourceKind};
    let mut collection = Collection::default();
    let ids: Vec<_> = collection.family_ids().collect();
    let mut paths = std::collections::BTreeSet::new();
    for id in ids {
        if let Some(family) = collection.family(id) {
            for face in family.fonts() {
                if let SourceKind::Path(path) = face.source().kind() {
                    paths.insert(path.clone());
                }
            }
        }
    }
    let mut bytes = Vec::new();
    for path in paths {
        if let Some(path) = path.to_str() {
            bytes.extend(path.as_bytes());
            bytes.push(0);
        }
    }
    bytes
}

#[cfg(any(target_arch = "wasm32", target_abi = "macabi"))]
fn system_files() -> Vec<u8> {
    Vec::new()
}

/// The NUL-separated UTF-8 paths remain valid for the lifetime of the library.
///
/// # Safety
/// `len` must be writable for one `usize`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn starling_font_files(len: *mut usize) -> *const u8 {
    static FILES: OnceLock<Vec<u8>> = OnceLock::new();
    let bytes = FILES.get_or_init(|| catch_unwind(system_files).unwrap_or_default());
    unsafe { len.write(bytes.len()) };
    bytes.as_ptr()
}

/// # Safety
/// Pin `len` sfnt bytes and `count` axis values until return. `output` must
/// point to eight writable floats distinct from the inputs.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn starling_font_metrics(
    data: *const u8,
    len: usize,
    values: *const f32,
    count: usize,
    output: *mut f32,
) -> u8 {
    catch_unwind(|| {
        if data.is_null() {
            return None;
        }
        let font = FontRef::new(unsafe { slice::from_raw_parts(data, len) }).ok()?;
        font.head().ok()?;
        font.hmtx().ok()?;
        if font.outline_glyphs().format().is_none() && font.bitmap_strikes().is_empty() {
            return None;
        }
        if !font.charmap().has_map() || font.maxp().ok()?.num_glyphs() == 0 {
            return None;
        }
        let axes = font.axes();
        let values = if count == 0 {
            &[]
        } else {
            unsafe { slice::from_raw_parts(values, count) }
        };
        let location = axes.location(
            axes.iter()
                .zip(values)
                .map(|(axis, value)| (axis.tag(), *value)),
        );
        let metrics = font.metrics(Size::unscaled(), &location);
        if metrics.units_per_em == 0 {
            return None;
        }
        let result = [
            metrics.units_per_em as f32,
            metrics.ascent,
            metrics.descent,
            metrics.leading,
            metrics.x_height.unwrap_or_default(),
            metrics.underline.map_or(0., |d| d.offset),
            metrics.underline.map_or(0., |d| d.thickness),
            metrics.strikeout.map_or(0., |d| d.offset),
        ];
        unsafe { output.cast::<[f32; 8]>().write(result) };
        Some(())
    })
    .ok()
    .flatten()
    .is_some() as u8
}

/// # Safety
/// `data` must reference `len` pinned sfnt bytes until return.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn starling_font_glyph(data: *const u8, len: usize, codepoint: u32) -> u32 {
    catch_unwind(|| {
        let font = FontRef::new(unsafe { slice::from_raw_parts(data, len) }).ok()?;
        let glyph = font.charmap().map(codepoint)?.to_u32();
        (glyph < font.maxp().ok()?.num_glyphs() as u32).then_some(glyph)
    })
    .ok()
    .flatten()
    .unwrap_or_default()
}
