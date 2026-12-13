// SPDX-License-Identifier: Apache-2.0
#import <Foundation/Foundation.h>
#import <Metal/Metal.h>

@interface MetalHost : NSObject
@property(strong) id<MTLCommandQueue> queue;
@property(strong) id<MTLComputePipelineState> pipeline;
@property(strong) id<MTLTexture> overlay;
@property(strong) id<MTLTexture> wrongSize;
@property(strong) id<MTLTexture> view;
@property(strong) id<MTLTexture> result;
@end

@implementation MetalHost
@end

static NSString *const shader =
    @"#include <metal_stdlib>\n"
     "using namespace metal;\n"
     "kernel void compose(texture2d<float> page [[texture(0)]],\n"
     "                    texture2d<float> overlay [[texture(1)]],\n"
     "                    texture2d<float, access::write> result [[texture(2)]],\n"
     "                    uint2 p [[thread_position_in_grid]]) {\n"
     "    constexpr sampler nearest(coord::pixel, filter::nearest);\n"
     "    float2 uv = float2(p) + 0.5f;\n"
     "    float4 top = overlay.sample(nearest, uv);\n"
     "    float3 color = mix(page.sample(nearest, uv).rgb, top.rgb, top.a);\n"
     "    result.write(float4(color, 1.0f), p);\n"
     "}\n";

const char *openHost(int width, int height, void **handle, void **device, void **queue,
                     void **overlay, void **wrongSize) {
    @autoreleasepool {
        MetalHost *host = [MetalHost new];
        id<MTLDevice> gpu = MTLCreateSystemDefaultDevice();
        host.queue = [gpu newCommandQueue];
        if (!host.queue) {
            return "Cannot create a Metal queue";
        }

        NSError *error = nil;
        id<MTLLibrary> library = [gpu newLibraryWithSource:shader options:nil error:&error];
        id<MTLFunction> function = [library newFunctionWithName:@"compose"];
        if (function) {
            host.pipeline = [gpu newComputePipelineStateWithFunction:function error:&error];
        }
        if (!host.pipeline) {
            NSLog(@"%@", error);
            return "Cannot compile the Metal compositor";
        }

        MTLTextureDescriptor *desc = [MTLTextureDescriptor
            texture2DDescriptorWithPixelFormat:MTLPixelFormatRGBA8Unorm width:width height:height mipmapped:NO];
        desc.usage = MTLTextureUsageShaderRead | MTLTextureUsageShaderWrite;
        desc.storageMode = MTLStorageModeShared;
        host.result = [gpu newTextureWithDescriptor:desc];
        desc.storageMode = MTLStorageModePrivate;
        desc.hazardTrackingMode = MTLHazardTrackingModeTracked;
        desc.usage |= MTLTextureUsageRenderTarget;
        host.overlay = [gpu newTextureWithDescriptor:desc];
        desc.width += 1;
        host.wrongSize = [gpu newTextureWithDescriptor:desc];
        if (!host.overlay || !host.wrongSize || !host.result) {
            return "Cannot allocate Metal textures";
        }

        // Imported textures must have initialized contents before Starling borrows them.
        id<MTLCommandBuffer> commands = [host.queue commandBuffer];
        for (id<MTLTexture> texture in @[host.overlay, host.wrongSize]) {
            MTLRenderPassDescriptor *pass = [MTLRenderPassDescriptor renderPassDescriptor];
            pass.colorAttachments[0].texture = texture;
            pass.colorAttachments[0].loadAction = MTLLoadActionClear;
            pass.colorAttachments[0].storeAction = MTLStoreActionStore;
            id<MTLRenderCommandEncoder> encoder = [commands renderCommandEncoderWithDescriptor:pass];
            if (!encoder) {
                return "Cannot encode texture initialization";
            }
            [encoder endEncoding];
        }
        [commands commit];
        [commands waitUntilCompleted];
        if (commands.status != MTLCommandBufferStatusCompleted) {
            return "Metal texture initialization failed";
        }

        *device = (__bridge void *)gpu;
        *queue = (__bridge void *)host.queue;
        *overlay = (__bridge void *)host.overlay;
        *wrongSize = (__bridge void *)host.wrongSize;
        *handle = (__bridge_retained void *)host;
        return NULL;
    }
}

void *makeView(void *handle, void *texture) {
    @autoreleasepool {
        MetalHost *host = (__bridge MetalHost *)handle;
        host.view = [(__bridge id<MTLTexture>)texture newTextureViewWithPixelFormat:MTLPixelFormatRGBA8Unorm];
        return (__bridge void *)host.view;
    }
}

void releaseTestTextures(void *handle) {
    MetalHost *host = (__bridge MetalHost *)handle;
    host.view = nil;
    host.overlay = nil;
}

const char *composeHost(void *handle, void *page, void *overlay, uint8_t *capture) {
    @autoreleasepool {
        MetalHost *host = (__bridge MetalHost *)handle;
        id<MTLCommandBuffer> commands = [host.queue commandBuffer];
        id<MTLComputeCommandEncoder> encoder = [commands computeCommandEncoder];
        if (!encoder) {
            return "Cannot encode Metal composition";
        }

        [encoder setComputePipelineState:host.pipeline];
        [encoder setTexture:(__bridge id<MTLTexture>)page atIndex:0];
        [encoder setTexture:(__bridge id<MTLTexture>)overlay atIndex:1];
        [encoder setTexture:host.result atIndex:2];
        NSUInteger width = host.result.width;
        NSUInteger height = host.result.height;
        [encoder dispatchThreads:MTLSizeMake(width, height, 1) threadsPerThreadgroup:MTLSizeMake(8, 8, 1)];
        [encoder endEncoding];
        [commands commit];
        [commands waitUntilCompleted];
        if (commands.status != MTLCommandBufferStatusCompleted) {
            NSLog(@"%@", commands.error);
            return "Metal composition failed";
        }

        if (capture) {
            [host.result getBytes:capture bytesPerRow:width * 4
                       fromRegion:MTLRegionMake2D(0, 0, width, height) mipmapLevel:0];
        }
        return NULL;
    }
}

void closeHost(void *handle) {
    @autoreleasepool {
        (void)(__bridge_transfer MetalHost *)handle;
    }
}
