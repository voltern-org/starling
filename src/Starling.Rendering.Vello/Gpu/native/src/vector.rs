// SPDX-License-Identifier: Apache-2.0
pub(crate) mod masks;

use std::{collections::HashMap, f64::consts::FRAC_PI_2, sync::Arc as Shared};
use vello::Scene;
use vello::kurbo::{Affine, Arc, BezPath, Cap, Ellipse, Join, Shape, Stroke};
use vello::peniko::{Color, Fill, Style};

struct Geometry {
    transform: Affine,
    path: BezPath,
    style: Style,
}

const FRAGMENT_MIN_WORDS: usize = 64;
const FRAGMENT_CAPACITY_WORDS: usize = 1 << 23;

#[derive(Default)]
pub(crate) struct Fragments {
    by_color: HashMap<i32, HashMap<Box<[i32]>, Shared<Scene>>>,
    words: usize,
}

enum Draw {
    Direct(Color, Geometry),
    Fragment(Affine, Shared<Scene>),
}

pub(crate) fn append(
    scene: &mut Scene,
    data: &[i32],
    target: usize,
    args: usize,
    fragments: &mut Fragments,
) -> bool {
    let Some((draw, clips)) = decode(data, target, args, fragments) else {
        return false;
    };
    for clip in &clips {
        scene.push_clip_layer(&clip.style, clip.transform, &clip.path);
    }
    match draw {
        Draw::Fragment(transform, fragment) => scene.append(&fragment, Some(transform)),
        Draw::Direct(color, draw) => match draw.style {
            Style::Fill(rule) => scene.fill(rule, draw.transform, color, None, &draw.path),
            Style::Stroke(stroke) => scene.stroke(&stroke, draw.transform, color, None, &draw.path),
        },
    }
    for _ in clips {
        scene.pop_layer();
    }
    true
}

// Resolve the entire paint before opening any layers: compute fallback reuses the scene.
fn decode(
    data: &[i32],
    target: usize,
    args: usize,
    fragments: &mut Fragments,
) -> Option<(Draw, Vec<Geometry>)> {
    let &[matrix, mut clip, shape, brush, 0, 0, 0] = data.get(args..)?.first_chunk()? else {
        return None;
    };
    let &[1, rgba] = data.get(brush as usize..)?.first_chunk()? else {
        return None;
    };
    let [r, g, b, a] = rgba.to_le_bytes();
    let [x, y, scale] = floats(data.get(target..)?.get(3..)?)?;
    if scale <= 0.0 {
        return None;
    }
    let pixels = Affine::scale(scale) * Affine::translate((-x, -y));
    let mut clips = Vec::new();
    while clip != 0 {
        // Encoder writes child branches first. A non-rejecting outside branch is a union.
        let &[m, s, inside, -1] = data.get(clip as usize..)?.first_chunk()? else {
            return None;
        };
        if inside < 0 || inside >= clip {
            return None;
        }
        clips.push(geometry(data, transform(data, pixels, m)?, s)?);
        clip = inside;
    }
    let transform = transform(data, pixels, matrix)?;
    let color = Color::from_rgba8(r, g, b, a);
    // Polygon paths contain only lines, so their encoding does not depend on transform tolerance.
    if let Some(words) = polygon_words(data.get(shape as usize..)?)
        && (FRAGMENT_MIN_WORDS..=FRAGMENT_CAPACITY_WORDS).contains(&words.len())
    {
        if let Some(fragment) = fragments
            .by_color
            .get(&rgba)
            .and_then(|entries| entries.get(words))
        {
            return Some((Draw::Fragment(transform, fragment.clone()), clips));
        }
        let draw = geometry(data, transform, shape)?;
        let Style::Fill(rule) = draw.style else {
            return None;
        };
        let mut fragment = Scene::new();
        fragment.fill(rule, Affine::IDENTITY, color, None, &draw.path);
        let fragment = Shared::new(fragment);
        if fragments.words + words.len() > FRAGMENT_CAPACITY_WORDS {
            fragments.by_color.clear();
            fragments.words = 0;
        }
        fragments.words += words.len();
        fragments
            .by_color
            .entry(rgba)
            .or_default()
            .insert(words.into(), fragment.clone());
        return Some((Draw::Fragment(transform, fragment), clips));
    }
    Some((
        Draw::Direct(color, geometry(data, transform, shape)?),
        clips,
    ))
}

fn polygon_words(shape: &[i32]) -> Option<&[i32]> {
    let (&[4, _, count], mut rest) = shape.split_first_chunk()? else {
        return None;
    };
    for _ in 0..count {
        let (&n, points) = rest.split_first()?;
        rest = points.get(usize::try_from(n).ok()?.checked_mul(2)?..)?;
    }
    Some(&shape[..shape.len() - rest.len()])
}

fn floats<const N: usize>(words: &[i32]) -> Option<[f64; N]> {
    let values = words
        .first_chunk::<N>()?
        .map(|v| f32::from_bits(v as u32) as f64);
    values.iter().all(|v| v.is_finite()).then_some(values)
}

fn transform(data: &[i32], pixels: Affine, matrix: i32) -> Option<Affine> {
    let inverse = Affine::new(floats(data.get(matrix as usize..)?)?);
    let transform = pixels * inverse.inverse();
    if !transform
        .as_coeffs()
        .iter()
        .all(|v| (*v as f32).is_finite())
    {
        return None;
    }
    Some(transform)
}

fn geometry(data: &[i32], transform: Affine, shape: i32) -> Option<Geometry> {
    let tolerance = 0.1 / transform.spectral_norm();
    let (&kind, words) = data.get(shape as usize..)?.split_first()?;
    let mut path = BezPath::new();
    let style = match kind {
        1 => {
            let bounds @ [half, x0, y0, x1, y1, ..] = floats::<13>(words)?;
            if half < 0.0 || x1 <= x0 || y1 <= y0 {
                return None;
            }
            // The shader offsets each ellipse radius, not the normal to the curve.
            box_contour(&mut path, bounds, half, tolerance)?;
            if half > 0.0 && x1 - x0 > 2.0 * half && y1 - y0 > 2.0 * half {
                box_contour(&mut path, bounds, -half, tolerance)?;
            }
            Style::Fill(Fill::EvenOdd)
        }
        2 => {
            let [half, ax, ay, bx, by, cx, cy] = floats(words)?;
            if half <= 0.0 || (ax, ay) == (bx, by) || (bx, by) == (cx, cy) {
                return None;
            }
            path.move_to((ax, ay));
            path.line_to((bx, by));
            path.line_to((cx, cy));
            Style::Stroke(
                Stroke::new(2.0 * half)
                    .with_caps(Cap::Round)
                    .with_join(Join::Round),
            )
        }
        3 => {
            let [x, y, rx, ry] = floats(words)?;
            if rx <= 0.0 || ry <= 0.0 {
                return None;
            }
            path = Ellipse::new((x, y), (rx, ry), 0.0).to_path(tolerance);
            Style::Fill(Fill::NonZero)
        }
        4 => {
            let (&[even_odd, count], mut rest) = words.split_first_chunk()?;
            for _ in 0..count {
                let (&n, points) = rest.split_first()?;
                let (coords, tail) =
                    points.split_at_checked(usize::try_from(n).ok()?.checked_mul(2)?)?;
                rest = tail;
                if n < 3 {
                    continue;
                }
                for (i, pair) in coords.as_chunks::<2>().0.iter().enumerate() {
                    let [x, y] = floats(pair)?;
                    if i == 0 {
                        path.move_to((x, y));
                    } else {
                        path.line_to((x, y));
                    }
                }
                path.close_path();
            }
            Style::Fill(if even_odd == 0 {
                Fill::NonZero
            } else {
                Fill::EvenOdd
            })
        }
        _ => return None,
    };
    Some(Geometry {
        transform,
        path,
        style,
    })
}

fn box_contour(path: &mut BezPath, bounds: [f64; 13], spread: f64, tolerance: f64) -> Option<()> {
    let [_, left, top, right, bottom, a, b, c, d, e, f, g, h] = bounds;
    let (l, t, r, btm) = (left - spread, top - spread, right + spread, bottom + spread);
    let corners = [(a, b), (c, d), (e, f), (g, h)].map(|(x, y)| {
        if x <= 0.0 || y <= 0.0 {
            // A square corner has a bevel only on the outer contour.
            (spread.max(0.0), spread.max(0.0), false)
        } else if x + spread <= 0.0 || y + spread <= 0.0 {
            (0.0, 0.0, false)
        } else {
            (x + spread, y + spread, true)
        }
    });
    let [tl, tr, br, bl] = corners;
    if tl.0 + tr.0 > r - l || bl.0 + br.0 > r - l || tl.1 + bl.1 > btm - t || tr.1 + br.1 > btm - t
    {
        return None;
    }
    for (i, ((rx, ry, round), (x, y, sx, sy))) in corners
        .into_iter()
        .zip([
            (l, t, 1.0, 1.0),
            (r, t, -1.0, 1.0),
            (r, btm, -1.0, -1.0),
            (l, btm, 1.0, -1.0),
        ])
        .enumerate()
    {
        let vertical = (x, y + sy * ry);
        let horizontal = (x + sx * rx, y);
        let (start, end) = if i % 2 == 0 {
            (vertical, horizontal)
        } else {
            (horizontal, vertical)
        };
        if i == 0 {
            path.move_to(start);
        } else {
            path.line_to(start);
        }
        if round {
            let arc = Arc::new(
                (horizontal.0, vertical.1),
                (rx, ry),
                (i as f64 - 2.0) * FRAC_PI_2,
                FRAC_PI_2,
                0.0,
            );
            path.extend(arc.append_iter(tolerance));
        } else if start != end {
            path.line_to(end);
        }
    }
    path.close_path();
    Some(())
}
