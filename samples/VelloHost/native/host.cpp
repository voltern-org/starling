// SPDX-License-Identifier: Apache-2.0
#define VK_USE_PLATFORM_XLIB_KHR
#include <vulkan/vulkan.hpp>
#include <X11/Xutil.h>
#include <cstdio>
#include <cstring>
#include <memory>
#include "cube_vert.h"
#include "sample_frag.h"

using namespace vk;
using Usage = ImageUsageFlagBits;
using Stage = PipelineStageFlagBits;
using Access = AccessFlagBits;
using Layout = ImageLayout;
constexpr auto rgba = Format::eR8G8B8A8Unorm;
constexpr ImageSubresourceRange color(ImageAspectFlagBits::eColor, 0, 1, 0, 1);

struct Scene {
    float scaleX, scaleY, angle;
    int32_t hud;
};

// Match the Linux extensions wgpu-hal 30 selects for empty instance and device flags.
std::vector<const char*> supported(const std::vector<ExtensionProperties>& available,
        std::initializer_list<const char*> desired) {
    std::vector<const char*> enabled;
    for (auto name : desired) {
        if (std::any_of(available.begin(), available.end(), [name](const auto& ext) {
                return std::strcmp(name, ext.extensionName) == 0;
            })) {
            enabled.push_back(name);
        }
    }
    return enabled;
}

struct X11Window {
    std::unique_ptr<Display, decltype(&XCloseDisplay)> display{XOpenDisplay(nullptr), XCloseDisplay};
    Atom protocols, closeMessage;
    UniqueSurfaceKHR surface;
    UniqueSwapchainKHR chain;
    std::vector<Image> images;
    UniqueSemaphore acquired;

    X11Window(Instance instance, PhysicalDevice gpu, Device device, uint32_t family, Extent2D size) {
        auto d = display.get();
        if (!d) {
            throw std::runtime_error("Cannot open X11 display. Check DISPLAY.");
        }
        auto window = XCreateSimpleWindow(d, DefaultRootWindow(d), 0, 0, size.width, size.height, 0, 0, 0);
        XSizeHints hints{};
        hints.flags = PMinSize | PMaxSize;
        hints.min_width = hints.max_width = size.width;
        hints.min_height = hints.max_height = size.height;
        XSetWMNormalHints(d, window, &hints);
        XStoreName(d, window, "Starling VelloHost");
        protocols = XInternAtom(d, "WM_PROTOCOLS", false);
        closeMessage = XInternAtom(d, "WM_DELETE_WINDOW", false);
        XSetWMProtocols(d, window, &closeMessage, 1);
        XSelectInput(d, window, KeyPressMask | ButtonPressMask | PointerMotionMask | StructureNotifyMask);
        XMapWindow(d, window);
        XSync(d, false);

        surface = instance.createXlibSurfaceKHRUnique(XlibSurfaceCreateInfoKHR({}, d, window));
        if (!gpu.getSurfaceSupportKHR(family, *surface)) {
            throw std::runtime_error("Shared Vulkan queue cannot present to this X11 display");
        }
        const auto caps = gpu.getSurfaceCapabilitiesKHR(*surface);
        auto formats = gpu.getSurfaceFormatsKHR(*surface);
        auto format = std::find_if(formats.begin(), formats.end(), [gpu](auto f) {
            return (f.format == rgba || f.format == Format::eB8G8R8A8Unorm) &&
                f.colorSpace == ColorSpaceKHR::eSrgbNonlinear &&
                (gpu.getFormatProperties(f.format).optimalTilingFeatures & FormatFeatureFlagBits::eBlitDst);
        });
        if (format == formats.end() || !(gpu.getFormatProperties(rgba).optimalTilingFeatures & FormatFeatureFlagBits::eBlitSrc) ||
                !(caps.supportedUsageFlags & Usage::eTransferDst) || caps.currentExtent != size ||
                !(caps.supportedCompositeAlpha & CompositeAlphaFlagBitsKHR::eOpaque)) {
            throw std::runtime_error("X11 surface cannot accept a fixed-size RGBA blit");
        }
        chain = device.createSwapchainKHRUnique(SwapchainCreateInfoKHR({}, *surface, caps.minImageCount,
            format->format, format->colorSpace, size, 1, Usage::eTransferDst)
            .setPreTransform(caps.currentTransform).setPresentMode(PresentModeKHR::eFifo));
        images = device.getSwapchainImagesKHR(*chain);
        acquired = device.createSemaphoreUnique({});
    }

    int poll(int* x, int* y) {
        auto d = display.get();
        while (XPending(d)) {
            XEvent event;
            XNextEvent(d, &event);
            if (event.type == DestroyNotify || (event.type == KeyPress && XLookupKeysym(&event.xkey, 0) == XK_Escape) ||
                    (event.type == ClientMessage && event.xclient.message_type == protocols &&
                     static_cast<Atom>(event.xclient.data.l[0]) == closeMessage)) {
                return -1;
            }
            if (event.type == ButtonPress && event.xbutton.button == Button1) {
                *x = event.xbutton.x;
                *y = event.xbutton.y;
                return 1;
            }
            if (event.type == MotionNotify) {
                *x = event.xmotion.x;
                *y = event.xmotion.y;
                return 2;
            }
        }
        return 0;
    }

    void blit(CommandBuffer cmd, Image frame, Extent2D size, uint32_t index) {
        Image dst = images.at(index);
        cmd.pipelineBarrier(Stage::eTransfer, Stage::eTransfer, {}, {}, {},
            ImageMemoryBarrier({}, Access::eTransferWrite, Layout::eUndefined, Layout::eTransferDstOptimal,
                VK_QUEUE_FAMILY_IGNORED, VK_QUEUE_FAMILY_IGNORED, dst, color));
        ImageSubresourceLayers layer(ImageAspectFlagBits::eColor, 0, 0, 1);
        std::array<Offset3D, 2> bounds{Offset3D(), Offset3D(int(size.width), int(size.height), 1)};
        cmd.blitImage(frame, Layout::eTransferSrcOptimal, dst, Layout::eTransferDstOptimal,
            ImageBlit(layer, bounds, layer, bounds), Filter::eNearest);
        cmd.pipelineBarrier(Stage::eTransfer, Stage::eBottomOfPipe, {}, {}, {},
            ImageMemoryBarrier(Access::eTransferWrite, {}, Layout::eTransferDstOptimal, Layout::ePresentSrcKHR,
                VK_QUEUE_FAMILY_IGNORED, VK_QUEUE_FAMILY_IGNORED, dst, color));
    }
};

struct Host {
    Extent2D size;
    UniqueInstance instance;
    PhysicalDevice gpu;
    uint32_t family = 0;
    UniqueDevice device;
    Queue queue;
    UniqueCommandPool pool;
    struct Texture {
        UniqueDeviceMemory memory;
        UniqueImage image;
    } target, frame;
    UniqueImageView frameView;
    UniqueSampler sampler;
    UniqueDescriptorSetLayout bindings;
    UniqueDescriptorPool descriptors;
    std::vector<DescriptorSet> sets;
    UniquePipelineLayout layout;
    UniquePipeline pipeline;
    std::unique_ptr<X11Window> window;

    ~Host() {
        if (window) {
            vkQueueWaitIdle(queue);
        }
    }

    Host(uint32_t width, uint32_t height) : size(width, height) {
        ApplicationInfo app("VelloHost", 1, nullptr, 0, VK_API_VERSION_1_3);
        auto required = supported(enumerateInstanceExtensionProperties(), {"VK_KHR_surface", "VK_KHR_xlib_surface",
            "VK_KHR_xcb_surface", "VK_KHR_wayland_surface", "VK_KHR_get_physical_device_properties2",
            "VK_EXT_swapchain_colorspace", "VK_EXT_acquire_drm_display", "VK_EXT_direct_mode_display",
            "VK_KHR_display", "VK_KHR_get_display_properties2"});
        instance = createInstanceUnique(InstanceCreateInfo({}, &app).setPEnabledExtensionNames(required));
        gpu = instance->enumeratePhysicalDevices().at(0);
        const auto props = gpu.getProperties();
        if (props.apiVersion < VK_API_VERSION_1_3 || std::max(width, height) > props.limits.maxImageDimension2D) {
            throw std::runtime_error("Vulkan 1.3 device with requested image size required");
        }
        const auto families = gpu.getQueueFamilyProperties();
        const auto flags = QueueFlagBits::eCompute | QueueFlagBits::eGraphics;
        while (family < families.size() && (families[family].queueFlags & flags) != flags) {
            ++family;
        }
        if (family == families.size()) {
            throw std::runtime_error("No graphics and compute queue");
        }

        auto extensions = supported(gpu.enumerateDeviceExtensionProperties(), {"VK_KHR_swapchain",
            "VK_KHR_swapchain_mutable_format", "VK_KHR_external_memory_fd", "VK_EXT_external_memory_dma_buf",
            "VK_EXT_image_drm_format_modifier", "VK_EXT_memory_budget", "VK_EXT_robustness2"});
        auto features = gpu.getFeatures2<PhysicalDeviceFeatures2, PhysicalDeviceVulkan11Features,
            PhysicalDeviceVulkan12Features, PhysicalDeviceVulkan13Features, PhysicalDeviceRobustness2FeaturesEXT>();
        if (std::none_of(extensions.begin(), extensions.end(), [](const char* name) {
                return std::strcmp(name, "VK_EXT_robustness2") == 0;
            })) {
            features.unlink<PhysicalDeviceRobustness2FeaturesEXT>();
        }
        if (!features.get<PhysicalDeviceVulkan13Features>().dynamicRendering) {
            throw std::runtime_error("Dynamic rendering required");
        }
        const float priority = 1;
        DeviceQueueCreateInfo queues({}, family, 1, &priority);
        device = gpu.createDeviceUnique(DeviceCreateInfo().setQueueCreateInfos(queues)
            .setPEnabledExtensionNames(extensions).setPNext(&features.get<PhysicalDeviceFeatures2>()));
        queue = device->getQueue(family, 0);
        pool = device->createCommandPoolUnique(CommandPoolCreateInfo({}, family));
        target = texture(Usage::eStorage | Usage::eSampled | Usage::eTransferSrc | Usage::eTransferDst);
        frame = texture(Usage::eColorAttachment | Usage::eTransferSrc);
        frameView = view(*frame.image);
        createPipeline();
        submit([&](CommandBuffer cmd) {
            cmd.pipelineBarrier(Stage::eTopOfPipe, Stage::eTransfer, {}, {}, {},
                ImageMemoryBarrier({}, Access::eTransferWrite, Layout::eUndefined, Layout::eTransferDstOptimal,
                    VK_QUEUE_FAMILY_IGNORED, VK_QUEUE_FAMILY_IGNORED, *target.image, color));
            cmd.clearColorImage(*target.image, Layout::eTransferDstOptimal, ClearColorValue(), color);
            cmd.pipelineBarrier(Stage::eTransfer, Stage::eComputeShader | Stage::eFragmentShader, {}, {}, {},
                ImageMemoryBarrier(Access::eTransferWrite, Access::eShaderWrite | Access::eShaderRead,
                    Layout::eTransferDstOptimal, Layout::eGeneral,
                    VK_QUEUE_FAMILY_IGNORED, VK_QUEUE_FAMILY_IGNORED, *target.image, color));
        });
    }

    UniqueDeviceMemory allocate(MemoryRequirements requirements, MemoryPropertyFlags flags) {
        auto properties = gpu.getMemoryProperties();
        for (uint32_t i = 0; i < properties.memoryTypeCount; ++i) {
            if ((requirements.memoryTypeBits & (1u << i)) && (properties.memoryTypes[i].propertyFlags & flags) == flags) {
                return device->allocateMemoryUnique(MemoryAllocateInfo(requirements.size, i));
            }
        }
        throw std::runtime_error("Incompatible memory type");
    }

    Texture texture(ImageUsageFlags usage) {
        Texture t;
        t.image = device->createImageUnique(ImageCreateInfo({}, ImageType::e2D, rgba, Extent3D(size, 1),
            1, 1, SampleCountFlagBits::e1, ImageTiling::eOptimal, usage));
        t.memory = allocate(device->getImageMemoryRequirements(*t.image), MemoryPropertyFlagBits::eDeviceLocal);
        device->bindImageMemory(*t.image, *t.memory, 0);
        return t;
    }

    UniqueImageView view(Image image) {
        return device->createImageViewUnique(ImageViewCreateInfo({}, image, ImageViewType::e2D, rgba, {}, color));
    }

    void createPipeline() {
        constexpr auto clamp = SamplerAddressMode::eClampToEdge;
        sampler = device->createSamplerUnique(SamplerCreateInfo({}, Filter::eLinear, Filter::eLinear,
            SamplerMipmapMode::eNearest, clamp, clamp, clamp));
        DescriptorSetLayoutBinding binding(0, DescriptorType::eCombinedImageSampler, 1, ShaderStageFlagBits::eFragment);
        bindings = device->createDescriptorSetLayoutUnique(DescriptorSetLayoutCreateInfo({}, binding));
        DescriptorPoolSize count(binding.descriptorType, 2);
        descriptors = device->createDescriptorPoolUnique(DescriptorPoolCreateInfo({}, 2, count));
        DescriptorSetLayout layouts[] = {*bindings, *bindings};
        sets = device->allocateDescriptorSets(DescriptorSetAllocateInfo(*descriptors, layouts));
        PushConstantRange push(ShaderStageFlagBits::eVertex, 0, sizeof(Scene));
        layout = device->createPipelineLayoutUnique(PipelineLayoutCreateInfo({}, *bindings, push));

        auto vertex = device->createShaderModuleUnique(ShaderModuleCreateInfo({}, sizeof(vertexShader), vertexShader));
        auto fragment = device->createShaderModuleUnique(ShaderModuleCreateInfo({}, sizeof(fragmentShader), fragmentShader));
        PipelineShaderStageCreateInfo stages[] = {
            {{}, ShaderStageFlagBits::eVertex, *vertex, "main"},
            {{}, ShaderStageFlagBits::eFragment, *fragment, "main"}};
        PipelineVertexInputStateCreateInfo input;
        PipelineInputAssemblyStateCreateInfo assembly({}, PrimitiveTopology::eTriangleList);
        Viewport viewport(0, 0, size.width, size.height, 0, 1);
        Rect2D scissor({}, size);
        PipelineViewportStateCreateInfo area({}, viewport, scissor);
        PipelineRasterizationStateCreateInfo raster;
        raster.setCullMode(CullModeFlagBits::eBack).setFrontFace(FrontFace::eClockwise).setLineWidth(1);
        PipelineMultisampleStateCreateInfo samples;
        // Vello writes straight RGBA. Alpha itself uses ONE, not SRC_ALPHA.
        PipelineColorBlendAttachmentState over(true, BlendFactor::eSrcAlpha, BlendFactor::eOneMinusSrcAlpha,
            BlendOp::eAdd, BlendFactor::eOne, BlendFactor::eOneMinusSrcAlpha, BlendOp::eAdd,
            ColorComponentFlagBits::eR | ColorComponentFlagBits::eG | ColorComponentFlagBits::eB | ColorComponentFlagBits::eA);
        PipelineColorBlendStateCreateInfo blend;
        blend.setAttachments(over);
        PipelineRenderingCreateInfo rendering;
        rendering.setColorAttachmentFormats(rgba);
        GraphicsPipelineCreateInfo info;
        info.setPNext(&rendering).setLayout(*layout).setStages(stages).setPVertexInputState(&input)
            .setPInputAssemblyState(&assembly).setPViewportState(&area).setPRasterizationState(&raster)
            .setPMultisampleState(&samples).setPColorBlendState(&blend);
        pipeline = device->createGraphicsPipelineUnique({}, info).value;
    }

    template<typename Record> void submit(Record record) {
        auto commands = device->allocateCommandBuffersUnique(CommandBufferAllocateInfo(*pool, CommandBufferLevel::ePrimary, 1));
        auto cmd = *commands.front();
        cmd.begin(CommandBufferBeginInfo(CommandBufferUsageFlagBits::eOneTimeSubmit));
        record(cmd);
        cmd.end();
        auto done = device->createFenceUnique({});
        SubmitInfo info;
        info.setCommandBuffers(cmd);
        PipelineStageFlags transfer = Stage::eTransfer;
        if (window) {
            info.setWaitSemaphores(*window->acquired).setWaitDstStageMask(transfer);
        }
        queue.submit(info, *done);
        if (device->waitForFences(*done, true, UINT64_MAX) != Result::eSuccess) {
            throw std::runtime_error("Incomplete fence");
        }
    }

    void draw(Image cube, Image hud, float angle, uint8_t* pixels) {
        const DeviceSize bytes = DeviceSize(size.width) * size.height * 4;
        UniqueDeviceMemory memory;
        UniqueBuffer capture;
        if (pixels) {
            capture = device->createBufferUnique(BufferCreateInfo({}, bytes, BufferUsageFlagBits::eTransferDst));
            memory = allocate(device->getBufferMemoryRequirements(*capture),
                MemoryPropertyFlagBits::eHostVisible | MemoryPropertyFlagBits::eHostCoherent);
            device->bindBufferMemory(*capture, *memory, 0);
        }
        Image images[] = {cube, hud};
        UniqueImageView views[2];
        uint32_t index = 0;
        if (window) {
            index = device->acquireNextImageKHR(*window->chain, UINT64_MAX, *window->acquired, {}).value;
        }
        submit([&](CommandBuffer cmd) {
            // Sample in GENERAL so neither producer has to track host layout changes.
            cmd.pipelineBarrier(Stage::eAllCommands, Stage::eFragmentShader | Stage::eColorAttachmentOutput, {},
                MemoryBarrier(Access::eMemoryWrite, Access::eShaderRead), {},
                ImageMemoryBarrier({}, Access::eColorAttachmentWrite, Layout::eUndefined, Layout::eColorAttachmentOptimal,
                    VK_QUEUE_FAMILY_IGNORED, VK_QUEUE_FAMILY_IGNORED, *frame.image, color));
            RenderingAttachmentInfo attachment(*frameView, Layout::eColorAttachmentOptimal);
            attachment.setLoadOp(AttachmentLoadOp::eClear).setStoreOp(AttachmentStoreOp::eStore)
                .setClearValue(ClearColorValue(std::array<float, 4>{0.04f, 0.06f, 0.10f, 1}));
            cmd.beginRendering(RenderingInfo({}, Rect2D({}, size), 1, 0, attachment));
            cmd.bindPipeline(PipelineBindPoint::eGraphics, *pipeline);
            const float focal = 2.6f * std::min(size.width, size.height);
            for (int i = 0; i < 2; ++i) {
                if (!images[i]) {
                    continue;
                }
                views[i] = view(images[i]);
                DescriptorImageInfo image(*sampler, *views[i], Layout::eGeneral);
                device->updateDescriptorSets(WriteDescriptorSet(sets[i], 0, 0, DescriptorType::eCombinedImageSampler, image), {});
                cmd.bindDescriptorSets(PipelineBindPoint::eGraphics, *layout, 0, sets[i], {});
                Scene scene{focal / size.width, focal / size.height, angle, i};
                cmd.pushConstants(*layout, ShaderStageFlagBits::eVertex, 0, sizeof(scene), &scene);
                cmd.draw(scene.hud ? 6 : 36, 1, 0, 0);
            }
            cmd.endRendering();
            if (pixels || window) {
                cmd.pipelineBarrier(Stage::eColorAttachmentOutput, Stage::eTransfer, {}, {}, {},
                    ImageMemoryBarrier(Access::eColorAttachmentWrite, Access::eTransferRead,
                        Layout::eColorAttachmentOptimal, Layout::eTransferSrcOptimal,
                        VK_QUEUE_FAMILY_IGNORED, VK_QUEUE_FAMILY_IGNORED, *frame.image, color));
            }
            if (window) {
                window->blit(cmd, *frame.image, size, index);
            }
            if (pixels) {
                BufferImageCopy copy(0, 0, 0, {ImageAspectFlagBits::eColor, 0, 0, 1}, {}, Extent3D(size, 1));
                cmd.copyImageToBuffer(*frame.image, Layout::eTransferSrcOptimal, *capture, copy);
                cmd.pipelineBarrier(Stage::eTransfer, Stage::eHost, {},
                    MemoryBarrier(Access::eTransferWrite, Access::eHostRead), {}, {});
            }
        });
        if (window) {
            // submit already waited for the blit fence. No present semaphore is needed.
            (void)queue.presentKHR(PresentInfoKHR({}, *window->chain, index));
        }
        if (pixels) {
            std::memcpy(pixels, device->mapMemory(*memory, 0, bytes), bytes);
            device->unmapMemory(*memory);
        }
    }
};

template<typename F> const char* checked(F operation) noexcept {
    try {
        operation();
        return nullptr;
    } catch (const std::exception& error) {
        static thread_local char message[512];
        std::snprintf(message, sizeof(message), "%s", error.what());
        return message;
    }
}

extern "C" const char* openHost(int width, int height, void** host, void** instance, void** physical,
        void** device, void** queue, uint32_t* family, uint64_t* target) {
    if (width <= 0 || height <= 0 || !host || !instance || !physical || !device || !queue || !family || !target) {
        return "Invalid openHost argument";
    }
    *host = nullptr;
    return checked([&] {
        auto h = new Host(width, height);
        *host = h;
        *instance = static_cast<VkInstance>(*h->instance);
        *physical = static_cast<VkPhysicalDevice>(h->gpu);
        *device = static_cast<VkDevice>(*h->device);
        *queue = static_cast<VkQueue>(h->queue);
        *family = h->family;
        *target = reinterpret_cast<uint64_t>(static_cast<VkImage>(*h->target.image));
    });
}

extern "C" const char* drawHost(void* host, uint64_t cubeImage, uint64_t hudImage, float angleRadians, uint8_t* outputRgba) {
    if (!host) {
        return "Missing host";
    }
    return checked([&] {
        static_cast<Host*>(host)->draw(reinterpret_cast<VkImage>(cubeImage), reinterpret_cast<VkImage>(hudImage),
            angleRadians, outputRgba);
    });
}

extern "C" const char* showHost(void* host) {
    auto h = static_cast<Host*>(host);
    if (!h || h->window) {
        return "Expected a headless host";
    }
    if (!h->instance->getProcAddr("vkCreateXlibSurfaceKHR") || !h->device->getProcAddr("vkCreateSwapchainKHR")) {
        return "Vulkan Xlib surface and swapchain extensions required";
    }
    return checked([&] {
        h->window = std::make_unique<X11Window>(*h->instance, h->gpu, *h->device, h->family, h->size);
    });
}

extern "C" int pollHost(void* host, int* x, int* y) {
    auto h = static_cast<Host*>(host);
    return h && h->window && x && y ? h->window->poll(x, y) : 0;
}

extern "C" void closeHost(void* host) {
    delete static_cast<Host*>(host);
}
