// SPDX-License-Identifier: Apache-2.0
//! Coverage depends on the outline and its device-space transform modulo whole
//! pixels. Neither the paint order nor the position in the plan identifies ink.
use super::{Affine, Color, Scene, Shape, Style, floats, geometry, polygon_words, transform};
use crate::{CLEAR, PAINT, RESOLVE};
use std::collections::HashMap;

pub(crate) const SIDE: u32 = 2048;
const TILE: i32 = 16;
const WORD_LIMIT: usize = 4 * 1024 * 1024;

#[derive(Default)]
struct Shelves {
    x: u32,
    y: u32,
    row: u32,
    width: u32,
}

impl Shelves {
    fn place(&mut self, w: u32, h: u32) -> Option<[u32; 2]> {
        if self.x + w > SIDE {
            self.y += self.row;
            self.row = 0;
            self.x = 0;
        }
        if w > SIDE || self.y + h > SIDE {
            return None;
        }
        let origin = [self.x, self.y];
        self.x += w;
        self.width = self.width.max(self.x);
        self.row = self.row.max(h);
        Some(origin)
    }
}

#[derive(Clone, Copy)]
struct Mask {
    bounds: [i32; 4],
    source: [u32; 2],
}

#[derive(Default)]
pub(crate) struct Atlas {
    shapes: HashMap<Box<[i32]>, usize>,
    words: usize,
    masks: HashMap<(usize, [u64; 6]), Mask>,
    space: Shelves,
}

#[derive(Default)]
pub(crate) struct Update {
    pub scene: Scene,
    space: Shelves,
    copies: Vec<([u32; 2], [u32; 2], [u32; 2])>,
}

impl Update {
    pub fn extent(&self) -> Option<(u32, u32)> {
        (!self.copies.is_empty()).then_some((self.space.width, self.space.y + self.space.row))
    }

    pub fn copy(
        &self,
        encoder: &mut wgpu::CommandEncoder,
        from: &wgpu::Texture,
        to: &wgpu::Texture,
    ) {
        for &([x, y], [u, v], [width, height]) in &self.copies {
            let mut src = from.as_image_copy();
            src.origin = wgpu::Origin3d { x, y, z: 0 };
            let mut dst = to.as_image_copy();
            dst.origin = wgpu::Origin3d { x: u, y: v, z: 0 };
            encoder.copy_texture_to_texture(
                src,
                dst,
                wgpu::Extent3d {
                    width,
                    height,
                    depth_or_array_layers: 1,
                },
            );
        }
    }
}

struct Fill {
    offset: i32,
    local: Affine,
    origin: [i32; 2],
    color: i32,
}

impl Atlas {
    pub fn prepare(&mut self, commands: &[[i32; 5]], data: &[i32]) -> Option<(Vec<i32>, Update)> {
        let [
            [CLEAR, root, width, height, clear],
            paints @ ..,
            [RESOLVE, target, ..],
        ] = commands
        else {
            return None;
        };
        if root != target || data.len() > WORD_LIMIT {
            return None;
        }
        let [x, y, scale] = floats(data.get(*root as usize + 3..)?)?;
        let pixels = Affine::scale(scale) * Affine::translate((-x, -y));
        let mut fills = Vec::with_capacity(paints.len());
        let mut has_polygon = false;
        for &[op, surface, _, _, args] in paints {
            if op != PAINT || surface != *root {
                return None;
            }
            let &[matrix, 0, offset, brush, 0, 0, 0] = data.get(args as usize..)?.first_chunk()?
            else {
                return None;
            };
            let &[1, color] = data.get(brush as usize..)?.first_chunk()? else {
                return None;
            };
            match data.get(offset as usize..)? {
                [1, 0, ..] => (),
                [4, ..] => has_polygon = true,
                _ => return None,
            }
            let [a, b, c, d, tx, ty] = transform(data, pixels, matrix)?.as_coeffs();
            if tx.abs().max(ty.abs()) > 1e6 {
                return None;
            }
            fills.push(Fill {
                offset,
                color,
                origin: [tx.floor() as i32, ty.floor() as i32],
                local: Affine::new([a, b, c, d, tx - tx.floor(), ty - ty.floor()]),
            });
        }
        if !has_polygon {
            return None;
        }
        // A full atlas can discard previous frames: leases own composed pixels.
        // Never retain a location if its update could not be submitted.
        let occupied = !self.masks.is_empty();
        let build =
            |atlas: &mut Self| atlas.build(&fills, data, *width, *height, data[*clear as usize]);
        if let Some(batch) = build(self) {
            return Some(batch);
        }
        *self = Self::default();
        if occupied && let Some(batch) = build(self) {
            return Some(batch);
        }
        *self = Self::default();
        None
    }

    fn build(
        &mut self,
        fills: &[Fill],
        data: &[i32],
        width: i32,
        height: i32,
        clear: i32,
    ) -> Option<(Vec<i32>, Update)> {
        let mut update = Update::default();
        let mut offsets = HashMap::new();
        let columns = (width + TILE - 1) / TILE;
        let rows = (height + TILE - 1) / TILE;
        let mut tiles = vec![0; 1 + (columns * rows) as usize];
        tiles[0] = clear;
        // Reverse insertion makes each tile list run in document order.
        for fill in fills.iter().rev() {
            let (id, shape) = if let Some(&pair) = offsets.get(&fill.offset) {
                pair
            } else {
                let words = &data[fill.offset as usize..];
                let shape = if words[0] == 4 {
                    polygon_words(words)?
                } else {
                    words.get(..14)?
                };
                let id = if let Some(&id) = self.shapes.get(shape) {
                    id
                } else {
                    self.words += shape.len();
                    if self.words > WORD_LIMIT {
                        return None;
                    }
                    let id = self.shapes.len();
                    self.shapes.insert(shape.into(), id);
                    id
                };
                offsets.insert(fill.offset, (id, shape));
                (id, shape)
            };
            let key = (id, fill.local.as_coeffs().map(f64::to_bits));
            let mask = match self.masks.entry(key) {
                std::collections::hash_map::Entry::Occupied(entry) => *entry.get(),
                std::collections::hash_map::Entry::Vacant(entry) => {
                    *entry.insert(update.add(shape, fill.local, &mut self.space)?)
                }
            };
            let [x, y] = fill.origin;
            let [l, t, r, b] = mask.bounds;
            let (left, top, right, bottom) = (l + x, t + y, r + x, b + y);
            let [u, v] = mask.source;
            for j in top.max(0) / TILE..(bottom.min(height) + TILE - 1) / TILE {
                for i in left.max(0) / TILE..(right.min(width) + TILE - 1) / TILE {
                    if tiles.len() + 8 > WORD_LIMIT {
                        return None;
                    }
                    let next = tiles.len() as i32;
                    let head = std::mem::replace(&mut tiles[1 + (j * columns + i) as usize], next);
                    tiles.extend([
                        head,
                        left,
                        top,
                        right,
                        bottom,
                        u as i32 - left,
                        v as i32 - top,
                        fill.color,
                    ]);
                }
            }
        }
        Some((tiles, update))
    }
}

impl Update {
    fn add(&mut self, shape: &[i32], local: Affine, atlas: &mut Shelves) -> Option<Mask> {
        let draw = geometry(shape, local, 0)?;
        let Style::Fill(rule) = draw.style else {
            return None;
        };
        let rect = local.transform_rect_bbox(draw.path.bounding_box()).expand();
        if [rect.x0, rect.y0, rect.x1, rect.y1]
            .iter()
            .any(|n| n.abs() > 1e6)
        {
            return None;
        }
        let (w, h) = (rect.width() as u32 + 2, rect.height() as u32 + 2);
        let [x, y] = self.space.place(w, h)?;
        let [u, v] = atlas.place(w, h)?;
        let shift = Affine::translate((f64::from(x + 1) - rect.x0, f64::from(y + 1) - rect.y0));
        self.scene
            .fill(rule, shift * local, Color::WHITE, None, &draw.path);
        self.copies.push(([x, y], [u, v], [w, h]));
        Some(Mask {
            bounds: [
                rect.x0 as i32,
                rect.y0 as i32,
                rect.x1 as i32,
                rect.y1 as i32,
            ],
            source: [u + 1, v + 1],
        })
    }
}
