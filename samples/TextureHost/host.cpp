// SPDX-License-Identifier: Apache-2.0
#include <vulkan/vulkan.hpp>
#include <chrono>
#include <cstdio>
#include <optional>
#include "fill.h"
#include "sample.h"

using namespace vk;
using Usage = ImageUsageFlagBits;
using Stage = PipelineStageFlagBits;
using Access = AccessFlagBits;
using Layout = ImageLayout;
constexpr auto rgba = Format::eR8G8B8A8Unorm;
constexpr auto bgra = Format::eB8G8R8A8Unorm;
constexpr ImageSubresourceRange color(ImageAspectFlagBits::eColor, 0, 1, 0, 1);

struct Dispatch {
    int32_t op, target, width, height, args;
};

struct Host {
    bool loseNextSubmission = false;
    uint64_t waitNs = 0, constants = 0, samples = 0, readBytes = 0;
    uint64_t sourceBytes = 0;
    UniqueInstance instance;
    vk::detail::DispatchLoaderDynamic extensions;
    UniqueHandle<SurfaceKHR, vk::detail::DispatchLoaderDynamic> surface;
    PhysicalDevice gpu;
    UniqueDevice device;
    Queue queue;
    UniqueSwapchainKHR chain;
    Extent2D size;
    Format drawableFormat;
    std::optional<uint32_t> acquired;
    std::vector<Image> drawables;
    struct Slot {
        UniqueDeviceMemory memory;
        UniqueImage image;
    } slots[2];
    UniqueCommandPool pool;
    UniqueDescriptorSetLayout bindings;
    UniqueDescriptorPool descriptors;
    DescriptorSet set;
    UniqueSampler sampler;
    UniquePipelineLayout layout;
    UniquePipeline fill, sample;

    Host(uint32_t width, uint32_t height) : size(width, height) {
        ApplicationInfo app("TextureHost", 1, nullptr, 0, VK_API_VERSION_1_2);
        const char* required[] = {"VK_KHR_surface", "VK_EXT_headless_surface",
            "VK_KHR_get_surface_capabilities2", "VK_EXT_surface_maintenance1"};
        instance = createInstanceUnique(InstanceCreateInfo({}, &app).setPEnabledExtensionNames(required));
        extensions.init(*instance, vkGetInstanceProcAddr);
        surface = instance->createHeadlessSurfaceEXTUnique({}, nullptr, extensions);
        gpu = instance->enumeratePhysicalDevices().at(0);
        const auto props = gpu.getProperties();
        std::printf("Vulkan: %s (device type %s)\n", props.deviceName.data(), to_string(props.deviceType).c_str());
        const auto families = gpu.getQueueFamilyProperties();
        uint32_t family = 0;
        while (family < families.size() && (!(families[family].queueFlags & QueueFlagBits::eCompute)
                || !gpu.getSurfaceSupportKHR(family, *surface))) {
            ++family;
        }
        if (family == families.size()) {
            throw std::runtime_error("No common compute/present queue");
        }
        const float priority = 1;
        DeviceQueueCreateInfo queues({}, family, 1, &priority);
        const char* features[] = {"VK_KHR_swapchain", "VK_EXT_swapchain_maintenance1"};
        PhysicalDeviceFeatures writes;
        writes.shaderStorageImageWriteWithoutFormat = true;
        PhysicalDeviceSwapchainMaintenance1FeaturesEXT release(true);
        device = gpu.createDeviceUnique(DeviceCreateInfo().setQueueCreateInfos(queues)
            .setPEnabledExtensionNames(features).setPEnabledFeatures(&writes).setPNext(&release));
        extensions.init(*device);
        queue = device->getQueue(family, 0);
        const auto caps = gpu.getSurfaceCapabilitiesKHR(*surface);
        const auto usage = Usage::eStorage | Usage::eTransferSrc;
        const auto formats = gpu.getSurfaceFormatsKHR(*surface);
        auto format = std::find_if(formats.begin(), formats.end(), [](auto f) {
            return (f.format == rgba || f.format == bgra) && f.colorSpace == ColorSpaceKHR::eSrgbNonlinear;
        });
        if (format == formats.end() || (caps.supportedUsageFlags & usage) != usage ||
            width < caps.minImageExtent.width || height < caps.minImageExtent.height ||
            width > caps.maxImageExtent.width || height > caps.maxImageExtent.height ||
            !(caps.supportedCompositeAlpha & CompositeAlphaFlagBitsKHR::eOpaque)) {
            throw std::runtime_error("Incompatible headless drawable");
        }
        drawableFormat = format->format;
        createChain();
        for (auto& slot : slots) {
            slot.image = device->createImageUnique(ImageCreateInfo({}, ImageType::e2D, rgba, Extent3D(width, height, 1),
                1, 1, SampleCountFlagBits::e1, ImageTiling::eOptimal, usage | Usage::eSampled));
            slot.memory = allocate(device->getImageMemoryRequirements(*slot.image), MemoryPropertyFlagBits::eDeviceLocal);
            device->bindImageMemory(*slot.image, *slot.memory, 0);
        }
        pool = device->createCommandPoolUnique(CommandPoolCreateInfo({}, family));
        sampler = device->createSamplerUnique(SamplerCreateInfo());
        DescriptorSetLayoutBinding entries[] = {
            {0, DescriptorType::eStorageImage, 1, ShaderStageFlagBits::eCompute},
            {1, DescriptorType::eCombinedImageSampler, 1, ShaderStageFlagBits::eCompute},
            {2, DescriptorType::eStorageBuffer, 1, ShaderStageFlagBits::eCompute},
            {3, DescriptorType::eStorageBuffer, 1, ShaderStageFlagBits::eCompute}};
        bindings = device->createDescriptorSetLayoutUnique(DescriptorSetLayoutCreateInfo({}, entries));
        DescriptorPoolSize counts[] = {{entries[0].descriptorType, 1}, {entries[1].descriptorType, 1},
            {DescriptorType::eStorageBuffer, 2}};
        descriptors = device->createDescriptorPoolUnique(DescriptorPoolCreateInfo({}, 1, counts));
        set = device->allocateDescriptorSets(DescriptorSetAllocateInfo(*descriptors, *bindings)).at(0);
        PushConstantRange push(ShaderStageFlagBits::eCompute, 0, sizeof(Dispatch));
        layout = device->createPipelineLayoutUnique(PipelineLayoutCreateInfo({}, *bindings, push));
        fill = pipeline(fillShader);
        sample = pipeline(sampleShader);
    }

    void createChain() {
        auto caps = gpu.getSurfaceCapabilitiesKHR(*surface);
        chain = device->createSwapchainKHRUnique(SwapchainCreateInfoKHR({}, *surface, caps.minImageCount,
            drawableFormat, ColorSpaceKHR::eSrgbNonlinear, size, 1, Usage::eStorage | Usage::eTransferSrc)
            .setPreTransform(caps.currentTransform).setPresentMode(PresentModeKHR::eFifo));
        drawables = device->getSwapchainImagesKHR(*chain);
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

    template<size_t N> UniquePipeline pipeline(const uint32_t (&words)[N]) {
        auto shader = device->createShaderModuleUnique(ShaderModuleCreateInfo({}, sizeof(words), words));
        PipelineShaderStageCreateInfo stage({}, ShaderStageFlagBits::eCompute, *shader, "main");
        return device->createComputePipelineUnique({}, ComputePipelineCreateInfo({}, stage, *layout)).value;
    }

    void wait(Fence fence) {
        const auto start = std::chrono::steady_clock::now();
        if (device->waitForFences(fence, true, UINT64_MAX) != Result::eSuccess) {
            throw std::runtime_error("Incomplete fence");
        }
        waitNs += std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now() - start).count();
    }

    template<typename Record> void submit(Record record) {
        auto commands = device->allocateCommandBuffersUnique(CommandBufferAllocateInfo(*pool, CommandBufferLevel::ePrimary, 1));
        auto cmd = *commands.front();
        cmd.begin(CommandBufferBeginInfo(CommandBufferUsageFlagBits::eOneTimeSubmit));
        record(cmd);
        cmd.end();
        auto done = device->createFenceUnique({});
        if (loseNextSubmission) {
            throw DeviceLostError("Controlled queue failure");
        }
        queue.submit(SubmitInfo().setCommandBuffers(cmd), *done);
        wait(*done);
    }

    Image acquire() {
        if (acquired) {
            throw std::logic_error("Drawable already acquired");
        }
        if (!chain) {
            createChain();
        }
        auto ready = device->createFenceUnique({});
        acquired = device->acquireNextImageKHR(*chain, UINT64_MAX, {}, *ready).value;
        wait(*ready);
        return drawables.at(*acquired);
    }

    Format import(Image image) const {
        if (acquired && drawables.at(*acquired) == image) {
            return drawableFormat;
        }
        for (const auto& slot : slots) {
            if (*slot.image == image) {
                return rgba;
            }
        }
        throw std::invalid_argument("Not a texture owned by this device");
    }

    struct Storage {
        UniqueDeviceMemory memory;
        UniqueBuffer buffer;
    };

    void bind(Storage& storage, uint32_t binding, DeviceSize bytes, MemoryPropertyFlags flags) {
        if (!bytes || bytes > gpu.getProperties().limits.maxStorageBufferRange) {
            throw std::length_error("Plan exceeds Vulkan storage buffer range");
        }
        storage.buffer = device->createBufferUnique(BufferCreateInfo({}, bytes, BufferUsageFlagBits::eStorageBuffer));
        storage.memory = allocate(device->getBufferMemoryRequirements(*storage.buffer), flags);
        device->bindBufferMemory(*storage.buffer, *storage.memory, 0);
        DescriptorBufferInfo info(*storage.buffer, 0, bytes);
        device->updateDescriptorSets(WriteDescriptorSet(set, binding, 0, DescriptorType::eStorageBuffer, {}, info), {});
    }

    void draw(Image target, Image source, const Dispatch* commands, int count,
              const uint32_t* data, uint32_t words, uint32_t pixels, uint32_t uploaded) {
        Storage inputs, layers;
        auto output = device->createImageViewUnique(ImageViewCreateInfo({}, target, ImageViewType::e2D, import(target), {}, color));
        UniqueImageView input;
        DescriptorImageInfo storage({}, *output, Layout::eGeneral);
        device->updateDescriptorSets(WriteDescriptorSet(set, 0, 0, DescriptorType::eStorageImage, storage), {});
        if (source) {
            if (!acquired || target != drawables.at(*acquired) || source == target) {
                throw std::invalid_argument("Sampling requires separate host texture and drawable");
            }
            input = device->createImageViewUnique(ImageViewCreateInfo({}, source, ImageViewType::e2D, import(source), {}, color));
            DescriptorImageInfo sampled(*sampler, *input, Layout::eGeneral);
            device->updateDescriptorSets(WriteDescriptorSet(set, 1, 0, DescriptorType::eCombinedImageSampler, sampled), {});
        } else {
            const auto bytes = words * sizeof(uint32_t);
            bind(inputs, 2, bytes, MemoryPropertyFlagBits::eHostVisible | MemoryPropertyFlagBits::eHostCoherent);
            bind(layers, 3, pixels * sizeof(uint32_t), MemoryPropertyFlagBits::eDeviceLocal);
            std::memcpy(device->mapMemory(*inputs.memory, 0, bytes), data, bytes);
            device->unmapMemory(*inputs.memory);
            sourceBytes += uploaded;
            constants += bytes - uploaded;
        }
        submit([&](CommandBuffer cmd) {
            ImageMemoryBarrier discard({}, Access::eShaderWrite, Layout::eUndefined, Layout::eGeneral,
                VK_QUEUE_FAMILY_IGNORED, VK_QUEUE_FAMILY_IGNORED, target, color);
            cmd.pipelineBarrier(Stage::eTopOfPipe, Stage::eComputeShader, {}, {}, {}, discard);
            cmd.bindDescriptorSets(PipelineBindPoint::eCompute, *layout, 0, set, {});
            cmd.bindPipeline(PipelineBindPoint::eCompute, source ? *sample : *fill);
            if (source) {
                cmd.dispatch((size.width + 7) / 8, (size.height + 7) / 8, 1);
                ++samples;
            }
            for (int i = 0; i < count; ++i) {
                const auto& pass = commands[i];
                cmd.pushConstants(*layout, ShaderStageFlagBits::eCompute, 0, sizeof(pass), &pass);
                constants += sizeof(pass);
                cmd.dispatch((pass.width + 7) / 8, (pass.height + 7) / 8, 1);
                cmd.pipelineBarrier(Stage::eComputeShader, Stage::eComputeShader, {},
                    MemoryBarrier(Access::eShaderWrite, Access::eShaderRead | Access::eShaderWrite), {}, {});
            }
            cmd.pipelineBarrier(Stage::eComputeShader, Stage::eAllCommands, {},
                MemoryBarrier(Access::eShaderWrite, Access::eMemoryRead), {}, {});
        });
    }

    void finish(bool present) {
        auto index = acquired.value();
        acquired.reset();
        if (!present) {
            // Headless Mesa lacks a working release-images callback. Only one image
            // can be outstanding and all uses are fenced, so retire the whole chain.
            drawables.clear();
            chain.reset();
            return;
        }
        submit([&](CommandBuffer cmd) {
            ImageMemoryBarrier transition(Access::eShaderWrite, {}, Layout::eGeneral, Layout::ePresentSrcKHR,
                VK_QUEUE_FAMILY_IGNORED, VK_QUEUE_FAMILY_IGNORED, drawables.at(index), color);
            cmd.pipelineBarrier(Stage::eComputeShader, Stage::eBottomOfPipe, {}, {}, {}, transition);
        });
        auto done = device->createFenceUnique({});
        SwapchainPresentFenceInfoEXT completion(*done);
        auto result = queue.presentKHR(PresentInfoKHR({}, *chain, index).setPNext(&completion));
        if (result != Result::eSuccess && result != Result::eSuboptimalKHR) {
            throw std::runtime_error("Present failed");
        }
        wait(*done);
    }

    void capture(Image image, uint8_t* pixels) {
        const auto format = import(image);
        const size_t bytes = size_t(size.width) * size.height * 4;
        UniqueDeviceMemory memory;
        auto buffer = device->createBufferUnique(BufferCreateInfo({}, bytes, BufferUsageFlagBits::eTransferDst));
        memory = allocate(device->getBufferMemoryRequirements(*buffer),
            MemoryPropertyFlagBits::eHostVisible | MemoryPropertyFlagBits::eHostCoherent);
        device->bindBufferMemory(*buffer, *memory, 0);
        submit([&](CommandBuffer cmd) {
            BufferImageCopy copy(0, 0, 0, {ImageAspectFlagBits::eColor, 0, 0, 1}, {}, Extent3D(size.width, size.height, 1));
            cmd.copyImageToBuffer(image, Layout::eGeneral, *buffer, copy);
            readBytes += bytes;
            cmd.pipelineBarrier(Stage::eTransfer, Stage::eHost, {},
                MemoryBarrier(Access::eTransferWrite, Access::eHostRead), {}, {});
        });
        std::memcpy(pixels, device->mapMemory(*memory, 0, bytes), bytes);
        device->unmapMemory(*memory);
        if (format == bgra) {
            for (size_t i = 0; i < bytes; i += 4) {
                std::swap(pixels[i], pixels[i + 2]);
            }
        }
    }
};

template<typename F> const char* checked(F operation) noexcept {
    try {
        operation();
        return nullptr;
    } catch (const DeviceLostError&) {
        return "VK_ERROR_DEVICE_LOST";
    } catch (const std::exception& error) {
        static thread_local char message[512];
        std::snprintf(message, sizeof(message), "%s", error.what());
        return message;
    }
}

extern "C" {
const char* create(uint32_t width, uint32_t height, Host** host, VkImage* first, VkImage* second) {
    return checked([&] {
        *host = new Host(width, height);
        *first = *(*host)->slots[0].image;
        *second = *(*host)->slots[1].image;
    });
}
void destroy(Host* host) { delete host; }
void loseNextSubmission(Host* host) { host->loseNextSubmission = true; }
void counters(Host* host, uint64_t* waits, uint64_t* constants, uint64_t* samples, uint64_t* reads, uint64_t* uploads) {
    *waits = host->waitNs;
    *constants = host->constants;
    *samples = host->samples;
    *reads = host->readBytes;
    *uploads = host->sourceBytes;
}
const char* acquire(Host* host, VkImage* target) {
    return checked([&] { *target = host->acquire(); });
}
const char* finish(Host* host, int present) {
    return checked([&] { host->finish(present != 0); });
}
const char* draw(Host* host, VkImage target, VkImage source, const Dispatch* commands, int count,
                 const uint32_t* data, uint32_t words, uint32_t pixels, uint32_t uploaded) {
    return checked([&] { host->draw(target, source, commands, count, data, words, pixels, uploaded); });
}
const char* capture(Host* host, VkImage source, uint8_t* pixels) {
    return checked([&] { host->capture(source, pixels); });
}
}
