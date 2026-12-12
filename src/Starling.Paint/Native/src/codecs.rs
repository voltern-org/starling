// SPDX-License-Identifier: Apache-2.0
//! Raster image decoding and encoding for Starling.Paint.
//!
//! Decoded and encoded pixels are straight-alpha RGBA8888, top-down and
//! tightly packed. The caller sniffs the format and enforces size limits from
//! `starling_image_info` before it allocates the buffer for
//! `starling_image_decode`.

use std::io::Cursor;
use std::panic::{AssertUnwindSafe, catch_unwind};

use image::codecs::jpeg::JpegEncoder;
use image::codecs::png::PngEncoder;
use image::error::ImageError;
use image::{
    DynamicImage, ExtendedColorType, ImageDecoder, ImageEncoder, ImageFormat, ImageReader,
};
use moxcms::{ColorProfile, DataColorSpace, Layout, TransformOptions};

// Keep these values in step with CodecStatus and CodecFormat in
// Starling.Paint/Vello/VelloNative.Codecs.cs.
const STATUS_OK: i32 = 0;
const STATUS_INVALID_ARGUMENT: i32 = 1;
const STATUS_INVALID_IMAGE: i32 = 2;
const STATUS_LIMIT_EXCEEDED: i32 = 3;
const STATUS_UNSUPPORTED: i32 = 4;
const STATUS_ENCODE_FAILED: i32 = 5;
const STATUS_PANIC: i32 = 6;

const FORMAT_PNG: u32 = 1;
const FORMAT_JPEG: u32 = 2;
const FORMAT_GIF: u32 = 3;
const FORMAT_WEBP: u32 = 4;
const FORMAT_BMP: u32 = 5;

/// Reads the dimensions of the first frame. For GIF this is the logical
/// screen, which the first frame is composited onto.
///
/// # Safety
/// `data` points to `length` readable bytes. `width` and `height` are writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn starling_image_info(
    data: *const u8,
    length: usize,
    format: u32,
    width: *mut u32,
    height: *mut u32,
) -> i32 {
    unsafe {
        if data.is_null() || width.is_null() || height.is_null() {
            return STATUS_INVALID_ARGUMENT;
        }

        let bytes = std::slice::from_raw_parts(data, length);
        guard(|| {
            let (w, h) = reader(bytes, format)?
                .into_dimensions()
                .map_err(status_of)?;
            *width = w;
            *height = h;
            Ok(())
        })
    }
}

/// Decodes the first frame into `output`, which holds exactly
/// `width * height * 4` bytes for the dimensions `starling_image_info` reports.
/// An embedded RGB or gray ICC profile is converted to sRGB.
///
/// # Safety
/// `data` points to `length` readable bytes. `output` points to
/// `output_length` writable bytes that do not overlap `data`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn starling_image_decode(
    data: *const u8,
    length: usize,
    format: u32,
    output: *mut u8,
    output_length: usize,
) -> i32 {
    unsafe {
        if data.is_null() || output.is_null() {
            return STATUS_INVALID_ARGUMENT;
        }

        let bytes = std::slice::from_raw_parts(data, length);
        let output = std::slice::from_raw_parts_mut(output, output_length);
        guard(|| decode(bytes, format, output))
    }
}

/// Encodes straight-alpha RGBA pixels. `quality` is 0 to 100 for JPEG and
/// WebP, and PNG ignores it. JPEG composites the pixels onto opaque black.
/// On success `*encoded` owns `*encoded_length` bytes; release them with
/// `starling_image_free`.
///
/// # Safety
/// `rgba` points to `width * height * 4` readable bytes. `encoded` and
/// `encoded_length` are writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn starling_image_encode(
    rgba: *const u8,
    rgba_length: usize,
    width: u32,
    height: u32,
    format: u32,
    quality: u8,
    encoded: *mut *mut u8,
    encoded_length: *mut usize,
) -> i32 {
    unsafe {
        if rgba.is_null() || encoded.is_null() || encoded_length.is_null() {
            return STATUS_INVALID_ARGUMENT;
        }

        let expected = (width as usize)
            .checked_mul(height as usize)
            .and_then(|n| n.checked_mul(4));
        if width == 0 || height == 0 || expected != Some(rgba_length) {
            return STATUS_INVALID_ARGUMENT;
        }

        let pixels = std::slice::from_raw_parts(rgba, rgba_length);
        guard(|| {
            let bytes = encode(pixels, width, height, format, quality)?.into_boxed_slice();
            *encoded_length = bytes.len();
            *encoded = Box::into_raw(bytes).cast::<u8>();
            Ok(())
        })
    }
}

/// Releases bytes that `starling_image_encode` returned.
///
/// # Safety
/// `data` and `length` come from one successful `starling_image_encode` call
/// and are released once.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn starling_image_free(data: *mut u8, length: usize) {
    unsafe {
        if !data.is_null() {
            drop(Box::from_raw(std::ptr::slice_from_raw_parts_mut(
                data, length,
            )));
        }
    }
}

fn guard(body: impl FnOnce() -> Result<(), i32>) -> i32 {
    match catch_unwind(AssertUnwindSafe(body)) {
        Ok(Ok(())) => STATUS_OK,
        Ok(Err(status)) => status,
        Err(_) => STATUS_PANIC,
    }
}

fn reader(bytes: &[u8], format: u32) -> Result<ImageReader<Cursor<&[u8]>>, i32> {
    let format = match format {
        FORMAT_PNG => ImageFormat::Png,
        FORMAT_JPEG => ImageFormat::Jpeg,
        FORMAT_GIF => ImageFormat::Gif,
        FORMAT_WEBP => ImageFormat::WebP,
        FORMAT_BMP => ImageFormat::Bmp,
        _ => return Err(STATUS_UNSUPPORTED),
    };
    Ok(ImageReader::with_format(Cursor::new(bytes), format))
}

fn status_of(error: ImageError) -> i32 {
    match error {
        ImageError::Limits(_) => STATUS_LIMIT_EXCEEDED,
        ImageError::Unsupported(_) => STATUS_UNSUPPORTED,
        _ => STATUS_INVALID_IMAGE,
    }
}

fn decode(bytes: &[u8], format: u32, output: &mut [u8]) -> Result<(), i32> {
    let mut decoder = reader(bytes, format)?.into_decoder().map_err(status_of)?;
    let (width, height) = decoder.dimensions();
    let expected = (width as usize)
        .checked_mul(height as usize)
        .and_then(|n| n.checked_mul(4));
    if expected != Some(output.len()) {
        return Err(STATUS_INVALID_ARGUMENT);
    }

    // A profile that does not parse leaves the pixels as decoded, as browsers do.
    let profile = decoder
        .icc_profile()
        .ok()
        .flatten()
        .and_then(|icc| ColorProfile::new_from_slice(&icc).ok());
    // The caller already owns a full-size RGBA buffer. Decode into it when
    // no color conversion is needed, even for images near the decode cap.
    if profile.is_none() && decoder.color_type() == image::ColorType::Rgba8 {
        return decoder.read_image(output).map_err(status_of);
    }

    let image = DynamicImage::from_decoder(decoder).map_err(status_of)?;
    let Some(profile) = profile else {
        return copy_rgba(image, output);
    };
    let srgb = ColorProfile::new_srgb();
    let options = TransformOptions::default();
    match profile.color_space {
        DataColorSpace::Gray => {
            let gray = image.into_luma_alpha8();
            if let Ok(transform) =
                profile.create_transform_8bit(Layout::GrayAlpha, &srgb, Layout::Rgba, options)
                && transform.transform(gray.as_raw(), output).is_ok()
            {
                return Ok(());
            }

            copy_rgba(DynamicImage::ImageLumaA8(gray), output)
        }
        DataColorSpace::Rgb => {
            let rgba = image.into_rgba8();
            if let Ok(transform) =
                profile.create_transform_8bit(Layout::Rgba, &srgb, Layout::Rgba, options)
                && transform.transform(rgba.as_raw(), output).is_ok()
            {
                return Ok(());
            }

            output.copy_from_slice(rgba.as_raw());
            Ok(())
        }
        // Decoders already convert CMYK and other spaces to RGB without a profile.
        _ => copy_rgba(image, output),
    }
}

fn copy_rgba(image: DynamicImage, output: &mut [u8]) -> Result<(), i32> {
    if let DynamicImage::ImageRgb8(rgb) = image {
        let pixels = rgb.as_raw().as_chunks::<3>().0;
        for (&[r, g, b], dest) in pixels.iter().zip(output.as_chunks_mut::<4>().0) {
            *dest = [r, g, b, 255];
        }
    } else {
        output.copy_from_slice(image.into_rgba8().as_raw());
    }
    Ok(())
}

fn encode(rgba: &[u8], width: u32, height: u32, format: u32, quality: u8) -> Result<Vec<u8>, i32> {
    let mut encoded = Vec::new();
    match format {
        FORMAT_PNG => PngEncoder::new(&mut encoded)
            .write_image(rgba, width, height, ExtendedColorType::Rgba8)
            .map_err(|_| STATUS_ENCODE_FAILED)?,
        FORMAT_JPEG => {
            let rgb: Vec<u8> = rgba
                .as_chunks::<4>()
                .0
                .iter()
                .flat_map(|px| {
                    let alpha = u32::from(px[3]);
                    let over_black = |c: u8| ((u32::from(c) * alpha + 127) / 255) as u8;
                    [over_black(px[0]), over_black(px[1]), over_black(px[2])]
                })
                .collect();
            JpegEncoder::new_with_quality(&mut encoded, quality.clamp(1, 100))
                .write_image(&rgb, width, height, ExtendedColorType::Rgb8)
                .map_err(|_| STATUS_ENCODE_FAILED)?;
        }
        #[cfg(not(target_os = "emscripten"))]
        FORMAT_WEBP => {
            let webp = webp::Encoder::from_rgba(rgba, width, height)
                .encode_simple(false, f32::from(quality.min(100)))
                .map_err(|_| STATUS_ENCODE_FAILED)?;
            encoded.extend_from_slice(&webp);
        }
        _ => return Err(STATUS_UNSUPPORTED),
    }

    Ok(encoded)
}
