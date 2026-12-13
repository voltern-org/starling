// SPDX-License-Identifier: Apache-2.0
mod ffi;
#[cfg(target_os = "macos")]
mod metal;
mod surface;
mod vector;
#[cfg(any(target_os = "linux", target_os = "windows"))]
mod vulkan;

use std::sync::{
    Arc,
    atomic::{AtomicBool, Ordering},
};
use surface::Presenter;
use vello::{AaConfig, RenderParams, Renderer, RendererOptions, Scene, peniko::Color};
use wgpu::*;

const CLEAR: i32 = 1;
const PAINT: i32 = 2;
const RESOLVE: i32 = 6;
const COMPOSITE_VECTORS: i32 = 11;
const COMPOSITE_MASKS: i32 = 12;

struct Host {
    instance: Instance,
    adapter: Adapter,
    device: Device,
    queue: Queue,
    borrowed: bool,
    lost: Arc<AtomicBool>,
    renderer: Renderer,
    pipeline: ComputePipeline,
    frames: Vec<Texture>,
    presenter: Option<Presenter>,
    vectors: Option<Texture>,
    // Each surface is initialized before its first read in a plan.
    layers: Option<Buffer>,
    inputs: Option<Buffer>,
    params: Option<Buffer>,
    fragments: vector::Fragments,
    atlas: vector::masks::Atlas,
    coverage: Option<Texture>,
}

fn reserve<'a>(
    device: &Device,
    slot: &'a mut Option<Buffer>,
    label: &str,
    usage: BufferUsages,
    size: u64,
) -> &'a Buffer {
    let size = size.max(4);
    if slot.as_ref().is_some_and(|buffer| buffer.size() < size) {
        *slot = None;
    }
    slot.get_or_insert_with(|| {
        device.create_buffer(&BufferDescriptor {
            label: Some(label),
            size,
            usage,
            mapped_at_creation: false,
        })
    })
}

fn texture(device: &Device, width: u32, height: u32, label: &str) -> Texture {
    device.create_texture(&TextureDescriptor {
        label: Some(label),
        size: Extent3d {
            width,
            height,
            depth_or_array_layers: 1,
        },
        mip_level_count: 1,
        sample_count: 1,
        dimension: TextureDimension::D2,
        format: TextureFormat::Rgba8Unorm,
        usage: TextureUsages::STORAGE_BINDING
            | TextureUsages::COPY_DST
            | TextureUsages::TEXTURE_BINDING
            | TextureUsages::COPY_SRC,
        view_formats: &[],
    })
}

fn raster(
    renderer: &mut Renderer,
    device: &Device,
    queue: &Queue,
    scene: &Scene,
    target: &Texture,
    base_color: Color,
) -> Result<(), String> {
    renderer
        .render_to_texture(
            device,
            queue,
            scene,
            &target.create_view(&Default::default()),
            &RenderParams {
                base_color,
                width: target.width(),
                height: target.height(),
                antialiasing_method: AaConfig::Area,
            },
        )
        .map_err(|e| e.to_string())
}

impl Host {
    fn new(width: u32, height: u32) -> Result<Self, String> {
        let instance = Instance::new(InstanceDescriptor::new_without_display_handle());
        let adapter = pollster::block_on(instance.request_adapter(&Default::default()))
            .map_err(|e| e.to_string())?;
        let trace = match std::env::var_os("STARLING_VELLO_TRACE") {
            Some(path) => Trace::Directory(path.into()),
            None => Trace::Off,
        };
        let (device, queue) = pollster::block_on(adapter.request_device(&DeviceDescriptor {
            trace,
            ..Default::default()
        }))
        .map_err(|e| e.to_string())?;
        Self::from_device(width, height, instance, adapter, device, queue, false)
    }

    fn from_device(
        width: u32,
        height: u32,
        instance: Instance,
        adapter: Adapter,
        device: Device,
        queue: Queue,
        borrowed: bool,
    ) -> Result<Self, String> {
        if width.max(height) > device.limits().max_texture_dimension_2d
            || u64::from(width) * u64::from(height) * 4
                > device.limits().max_storage_buffer_binding_size
        {
            return Err("Frame exceeds wgpu limits".into());
        }
        let lost = Arc::new(AtomicBool::new(false));
        let flag = lost.clone();
        device.set_device_lost_callback(move |_, _| flag.store(true, Ordering::Release));
        let renderer = Renderer::new(
            &device,
            RendererOptions {
                use_cpu: false,
                ..Default::default()
            },
        )
        .map_err(|e| e.to_string())?;
        let module = device.create_shader_module(ShaderModuleDescriptor {
            label: Some("Starling layers"),
            source: util::make_spirv(include_bytes!(concat!(env!("OUT_DIR"), "/draw.spv"))),
        });
        let pipeline = device.create_compute_pipeline(&ComputePipelineDescriptor {
            label: Some("Starling layers"),
            layout: None,
            module: &module,
            entry_point: Some("main"),
            compilation_options: Default::default(),
            cache: None,
        });
        let frames = (0..2)
            .map(|_| texture(&device, width, height, "leased frame"))
            .collect();
        Ok(Self {
            instance,
            adapter,
            device,
            queue,
            borrowed,
            lost,
            renderer,
            pipeline,
            frames,
            presenter: None,
            vectors: None,
            layers: None,
            inputs: None,
            params: None,
            fragments: Default::default(),
            atlas: Default::default(),
            coverage: None,
        })
    }

    fn wait(&self) -> Result<(), String> {
        self.device
            .poll(PollType::wait_indefinitely())
            .map_err(|e| e.to_string())?;
        Ok(())
    }

    fn draw(
        &mut self,
        slot: usize,
        commands: &[[i32; 5]],
        data: &[i32],
        pixels: u32,
    ) -> Result<(), String> {
        let d = &self.device;
        let limits = d.limits();
        let stride = (limits.min_uniform_buffer_offset_alignment as usize).max(32) / 4;
        if u64::from(pixels) * 4 > limits.max_storage_buffer_binding_size
            || std::mem::size_of_val(data) as u64 > limits.max_storage_buffer_binding_size
            || (commands.len() * stride * 4) as u64 > limits.max_buffer_size
            || commands
                .iter()
                .any(|c| c[2].max(c[3]) as u32 > limits.max_texture_dimension_2d)
        {
            return Err("Plan exceeds wgpu limits".into());
        }
        let tiles;
        let mut encoder = d.create_command_encoder(&Default::default());
        let (passes, data, pixels) =
            if let Some((nodes, update)) = self.atlas.prepare(commands, data) {
                if let Some((width, height)) = update.extent() {
                    use vector::masks::SIDE;
                    let staging = texture(d, width, height, "new coverage");
                    if let Err(error) = raster(
                        &mut self.renderer,
                        d,
                        &self.queue,
                        &update.scene,
                        &staging,
                        Color::TRANSPARENT,
                    ) {
                        self.atlas = Default::default();
                        return Err(error);
                    }
                    let atlas = self
                        .coverage
                        .get_or_insert_with(|| texture(d, SIDE, SIDE, "coverage"));
                    update.copy(&mut encoder, &staging, atlas);
                }
                tiles = nodes;
                let cmd = [COMPOSITE_MASKS, 0, commands[0][2], commands[0][3], 0];
                (vec![(cmd, None)], tiles.as_slice(), 0)
            } else {
                let mut passes = Vec::new();
                let mut i = 0;
                while i < commands.len() {
                    let mut cmd = commands[i];
                    let mut scene = None;
                    if cmd[0] == PAINT {
                        let mut run = Scene::new();
                        let start = i;
                        while i < commands.len()
                            && commands[i][..2] == cmd[..2]
                            && vector::append(
                                &mut run,
                                data,
                                cmd[1] as usize,
                                commands[i][4] as usize,
                                &mut self.fragments,
                            )
                        {
                            i += 1;
                        }
                        if i > start {
                            cmd[0] = COMPOSITE_VECTORS;
                            scene = Some(run);
                        }
                    }
                    if scene.is_none() {
                        i += 1;
                    }
                    passes.push((cmd, scene));
                }
                (passes, data, pixels)
            };
        // Vello writes straight RGBA8. A single vector run on the root needs
        // neither an intermediate layer nor a second submission to resolve it.
        if let [
            ([CLEAR, root, _, _, clear], _),
            (run, Some(scene)),
            ([RESOLVE, target, ..], _),
        ] = passes.as_slice()
            && root == target
            && run[1] == *root
        {
            let [r, g, b, a] = data[*clear as usize].to_le_bytes();
            raster(
                &mut self.renderer,
                d,
                &self.queue,
                scene,
                &self.frames[slot],
                Color::from_rgba8(r, g, b, a),
            )?;
            return Ok(());
        }
        let output = self.frames[slot].create_view(&Default::default());
        let mut uniforms = vec![0i32; passes.len() * stride];
        for (block, (cmd, _)) in uniforms.chunks_exact_mut(stride).zip(&passes) {
            block[..5].copy_from_slice(cmd);
        }
        let inputs = reserve(
            d,
            &mut self.inputs,
            "plan",
            BufferUsages::STORAGE | BufferUsages::COPY_DST,
            std::mem::size_of_val(data) as u64,
        );
        let params = reserve(
            d,
            &mut self.params,
            "dispatch",
            BufferUsages::UNIFORM | BufferUsages::COPY_DST,
            std::mem::size_of_val(uniforms.as_slice()) as u64,
        );
        let layers = reserve(
            d,
            &mut self.layers,
            "layers",
            BufferUsages::STORAGE,
            u64::from(pixels) * 4,
        );
        if !data.is_empty() {
            self.queue
                .write_buffer(inputs, 0, bytemuck::cast_slice(data));
        }
        if !uniforms.is_empty() {
            self.queue
                .write_buffer(params, 0, bytemuck::cast_slice(&uniforms));
        }
        let layout = self.pipeline.get_bind_group_layout(0);
        let vectors = self
            .vectors
            .get_or_insert_with(|| texture(d, 1, 1, "vector run"));
        let mut composited = false;
        for (index, (cmd, scene)) in passes.into_iter().enumerate() {
            let (width, height) = (cmd[2] as u32, cmd[3] as u32);
            if let Some(scene) = scene {
                // Only a pending composite needs to read the previous vector run before reuse.
                if composited {
                    self.queue.submit([encoder.finish()]);
                    encoder = d.create_command_encoder(&Default::default());
                }
                composited = true;
                if (vectors.width(), vectors.height()) != (width, height) {
                    *vectors = texture(d, width, height, "vector run");
                }
                raster(
                    &mut self.renderer,
                    d,
                    &self.queue,
                    &scene,
                    vectors,
                    Color::TRANSPARENT,
                )?;
            }
            let source = if cmd[0] == COMPOSITE_MASKS {
                self.coverage.as_ref().unwrap()
            } else {
                &*vectors
            };
            let view = source.create_view(&Default::default());
            let group = d.create_bind_group(&BindGroupDescriptor {
                label: None,
                layout: &layout,
                entries: &[
                    BindGroupEntry {
                        binding: 0,
                        resource: BindingResource::TextureView(&output),
                    },
                    BindGroupEntry {
                        binding: 1,
                        resource: BindingResource::Buffer(BufferBinding {
                            buffer: params,
                            offset: (index * stride * 4) as u64,
                            size: BufferSize::new(32),
                        }),
                    },
                    BindGroupEntry {
                        binding: 2,
                        resource: inputs.as_entire_binding(),
                    },
                    BindGroupEntry {
                        binding: 3,
                        resource: layers.as_entire_binding(),
                    },
                    BindGroupEntry {
                        binding: 4,
                        resource: BindingResource::TextureView(&view),
                    },
                ],
            });
            let mut pass = encoder.begin_compute_pass(&Default::default());
            pass.set_pipeline(&self.pipeline);
            pass.set_bind_group(0, &group, &[]);
            pass.dispatch_workgroups(width.div_ceil(8), height.div_ceil(8), 1);
        }
        self.queue.submit([encoder.finish()]);
        Ok(())
    }

    fn export(&self, slot: usize, out: &mut [u8]) -> Result<(), String> {
        let t = &self.frames[slot];
        let row = t.width() * 4;
        let pitch = row.next_multiple_of(COPY_BYTES_PER_ROW_ALIGNMENT);
        if out.len() != row as usize * t.height() as usize {
            return Err("Wrong export extent".into());
        }
        let buffer = self.device.create_buffer(&BufferDescriptor {
            label: Some("explicit export"),
            size: u64::from(pitch) * u64::from(t.height()),
            usage: BufferUsages::COPY_DST | BufferUsages::MAP_READ,
            mapped_at_creation: false,
        });
        let mut encoder = self.device.create_command_encoder(&Default::default());
        encoder.copy_texture_to_buffer(
            t.as_image_copy(),
            TexelCopyBufferInfo {
                buffer: &buffer,
                layout: TexelCopyBufferLayout {
                    offset: 0,
                    bytes_per_row: Some(pitch),
                    rows_per_image: None,
                },
            },
            t.size(),
        );
        // Only external Vulkan readers require GENERAL. wgpu tracks its own uses
        // and cannot record explicit transitions in a device trace.
        if self.borrowed && self.adapter.get_info().backend == Backend::Vulkan {
            encoder.transition_resources(
                std::iter::empty(),
                std::iter::once(TextureTransition {
                    texture: t,
                    selector: None,
                    state: TextureUses::STORAGE_WRITE_ONLY,
                }),
            );
        }
        self.queue.submit([encoder.finish()]);
        buffer.slice(..).map_async(MapMode::Read, |_| {});
        self.wait()?;
        let bytes = buffer
            .slice(..)
            .get_mapped_range()
            .map_err(|e| e.to_string())?;
        for (dst, src) in out
            .chunks_exact_mut(row as usize)
            .zip(bytes.chunks_exact(pitch as usize))
        {
            dst.copy_from_slice(&src[..row as usize]);
        }
        Ok(())
    }
}
