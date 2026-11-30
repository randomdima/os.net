/*
 * Reference Venus command streams from venus-protocol's own C encoder, the one Mesa's Venus driver is built from:
 * 3-system/graphics/tests/unit/VenusEncoderTests.cs encodes the same calls with os.net's generated C# encoder and compares the
 * bytes. 3-system/graphics/tools/venus-vectors/run.sh builds and runs this and writes 3-system/graphics/tests/unit/VenusReferenceStreams.g.cs.
 *
 * Handles are their object ids, as os.net's front end hands them out. Each case must match its C# twin exactly.
 */

#include <stdio.h>

#include "vn_protocol_driver.h"

#define H(type, id) ((type)(uintptr_t)(id))

static uint8_t buffer[64 * 1024];

static struct vn_cs_encoder begin(void)
{
    memset(buffer, 0xCD, sizeof(buffer));
    return (struct vn_cs_encoder){ buffer, buffer + sizeof(buffer) };
}

static void emit(const char *name, const struct vn_cs_encoder *enc)
{
    printf("            [\"%s\"] = \"", name);
    for (const uint8_t *p = buffer; p < enc->cur; p++)
        printf("%02x", *p);
    printf("\",\n");
}

static void create_instance(void)
{
    const VkApplicationInfo app = {
        .sType = VK_STRUCTURE_TYPE_APPLICATION_INFO,
        .pApplicationName = "vk sample",
        .applicationVersion = 3,
        .apiVersion = VK_API_VERSION_1_3,
    };
    const char *extensions[] = { "VK_KHR_a", "VK_EXT_bc" };
    const VkInstanceCreateInfo info = {
        .sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO,
        .pApplicationInfo = &app,
        .enabledExtensionCount = 2,
        .ppEnabledExtensionNames = extensions,
    };
    VkInstance instance = H(VkInstance, 0x1001);
    struct vn_cs_encoder enc = begin();
    vn_encode_vkCreateInstance(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, &info, NULL, &instance);
    emit("vkCreateInstance", &enc);
}

static void enumerate_physical_devices(void)
{
    uint32_t count = 2;
    VkPhysicalDevice devices[2] = { H(VkPhysicalDevice, 0x2001), H(VkPhysicalDevice, 0x2002) };
    struct vn_cs_encoder enc = begin();
    vn_encode_vkEnumeratePhysicalDevices(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkInstance, 0x1001), &count, devices);
    emit("vkEnumeratePhysicalDevices", &enc);

    enc = begin();
    vn_encode_vkEnumeratePhysicalDevices(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkInstance, 0x1001), &count, NULL);
    emit("vkEnumeratePhysicalDevices.count", &enc);
}

static void physical_device_properties2(void)
{
    VkPhysicalDeviceDriverProperties driver = { .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DRIVER_PROPERTIES };
    VkPhysicalDeviceVulkan12Properties v12 = { .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_PROPERTIES, .pNext = &driver };
    VkPhysicalDeviceProperties2 properties = { .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2, .pNext = &v12 };
    struct vn_cs_encoder enc = begin();
    vn_encode_vkGetPhysicalDeviceProperties2(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkPhysicalDevice, 0x2001), &properties);
    emit("vkGetPhysicalDeviceProperties2", &enc);
}

static void physical_device_memory_properties(void)
{
    VkPhysicalDeviceMemoryProperties properties;
    memset(&properties, 0x5A, sizeof(properties));
    struct vn_cs_encoder enc = begin();
    vn_encode_vkGetPhysicalDeviceMemoryProperties(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkPhysicalDevice, 0x2001), &properties);
    emit("vkGetPhysicalDeviceMemoryProperties", &enc);
}

static void create_device(void)
{
    const float priorities[2] = { 1.0f, 0.5f };
    const VkDeviceQueueCreateInfo queue = {
        .sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
        .queueFamilyIndex = 0,
        .queueCount = 2,
        .pQueuePriorities = priorities,
    };
    VkPhysicalDeviceVulkan12Features v12 = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES,
        .bufferDeviceAddress = VK_TRUE,
        .timelineSemaphore = VK_TRUE,
    };
    const char *extensions[] = { "VK_KHR_x" };
    const VkDeviceCreateInfo info = {
        .sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO,
        .pNext = &v12,
        .queueCreateInfoCount = 1,
        .pQueueCreateInfos = &queue,
        .enabledExtensionCount = 1,
        .ppEnabledExtensionNames = extensions,
    };
    VkDevice device = H(VkDevice, 0x3001);
    struct vn_cs_encoder enc = begin();
    vn_encode_vkCreateDevice(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkPhysicalDevice, 0x2001), &info, NULL, &device);
    emit("vkCreateDevice", &enc);
}

static void get_device_queue2(void)
{
    const VkDeviceQueueTimelineInfoMESA timeline = { .sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_TIMELINE_INFO_MESA, .ringIdx = 1 };
    const VkDeviceQueueInfo2 info = {
        .sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_INFO_2,
        .pNext = &timeline,
        .queueFamilyIndex = 0,
        .queueIndex = 1,
    };
    VkQueue queue = H(VkQueue, 0x3002);
    struct vn_cs_encoder enc = begin();
    vn_encode_vkGetDeviceQueue2(&enc, 0, H(VkDevice, 0x3001), &info, &queue);
    emit("vkGetDeviceQueue2", &enc);
}

static void create_buffer(void)
{
    const uint32_t families[2] = { 0, 2 };
    VkBufferCreateInfo info = {
        .sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO,
        .size = 65536,
        .usage = VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT,
        .sharingMode = VK_SHARING_MODE_EXCLUSIVE,
        .queueFamilyIndexCount = 2,
        .pQueueFamilyIndices = families,
    };
    VkBuffer buffer_handle = H(VkBuffer, 0x4001);
    struct vn_cs_encoder enc = begin();
    vn_encode_vkCreateBuffer(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), &info, NULL, &buffer_handle);
    emit("vkCreateBuffer.exclusive", &enc);

    info.sharingMode = VK_SHARING_MODE_CONCURRENT;
    enc = begin();
    vn_encode_vkCreateBuffer(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), &info, NULL, &buffer_handle);
    emit("vkCreateBuffer.concurrent", &enc);
}

static void create_shader_module(void)
{
    const uint32_t code[3] = { 0x07230203, 0x00010000, 0x0008000b };
    const VkShaderModuleCreateInfo info = {
        .sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
        .codeSize = sizeof(code),
        .pCode = code,
    };
    VkShaderModule module = H(VkShaderModule, 0x6001);
    struct vn_cs_encoder enc = begin();
    vn_encode_vkCreateShaderModule(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), &info, NULL, &module);
    emit("vkCreateShaderModule", &enc);
}

static void update_descriptor_sets(void)
{
    const VkDescriptorBufferInfo infos[2] = {
        { H(VkBuffer, 0x4001), 0, 256 },
        { H(VkBuffer, 0x4002), 64, VK_WHOLE_SIZE },
    };
    const VkWriteDescriptorSet write = {
        .sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
        .dstSet = H(VkDescriptorSet, 0x5001),
        .dstBinding = 1,
        .descriptorCount = 2,
        .descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
        .pBufferInfo = infos,
    };
    struct vn_cs_encoder enc = begin();
    vn_encode_vkUpdateDescriptorSets(&enc, 0, H(VkDevice, 0x3001), 1, &write, 0, NULL);
    emit("vkUpdateDescriptorSets", &enc);
}

static void create_compute_pipelines(void)
{
    const VkSpecializationMapEntry entry = { .constantID = 0, .offset = 0, .size = 4 };
    const uint8_t data[4] = { 0x11, 0x22, 0x33, 0x44 };
    const VkSpecializationInfo specialization = { 1, &entry, sizeof(data), data };
    const VkComputePipelineCreateInfo info = {
        .sType = VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO,
        .stage = {
            .sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
            .stage = VK_SHADER_STAGE_COMPUTE_BIT,
            .module = H(VkShaderModule, 0x6001),
            .pName = "main",
            .pSpecializationInfo = &specialization,
        },
        .layout = H(VkPipelineLayout, 0x6002),
        .basePipelineIndex = -1,
    };
    VkPipeline pipeline = H(VkPipeline, 0x6003);
    struct vn_cs_encoder enc = begin();
    vn_encode_vkCreateComputePipelines(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), VK_NULL_HANDLE, 1, &info, NULL, &pipeline);
    emit("vkCreateComputePipelines", &enc);
}

static void pipeline_barrier(void)
{
    const VkMemoryBarrier memory = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
        .srcAccessMask = VK_ACCESS_SHADER_WRITE_BIT,
        .dstAccessMask = VK_ACCESS_HOST_READ_BIT,
    };
    const VkBufferMemoryBarrier buffer_barrier = {
        .sType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
        .srcAccessMask = VK_ACCESS_SHADER_WRITE_BIT,
        .dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT,
        .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
        .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
        .buffer = H(VkBuffer, 0x4001),
        .offset = 0,
        .size = VK_WHOLE_SIZE,
    };
    struct vn_cs_encoder enc = begin();
    vn_encode_vkCmdPipelineBarrier(&enc, 0, H(VkCommandBuffer, 0x7001), VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                                   VK_PIPELINE_STAGE_HOST_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 1, &memory, 1,
                                   &buffer_barrier, 0, NULL);
    emit("vkCmdPipelineBarrier", &enc);
}

static void queue_submit(void)
{
    const VkCommandBuffer buffers[2] = { H(VkCommandBuffer, 0x7001), H(VkCommandBuffer, 0x7002) };
    const VkSubmitInfo submit = {
        .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
        .commandBufferCount = 2,
        .pCommandBuffers = buffers,
    };
    struct vn_cs_encoder enc = begin();
    vn_encode_vkQueueSubmit(&enc, 0, H(VkQueue, 0x3002), 1, &submit, H(VkFence, 0x7003));
    emit("vkQueueSubmit", &enc);
}

static void push_constants(void)
{
    const uint8_t values[6] = { 1, 2, 3, 4, 5, 6 };
    struct vn_cs_encoder enc = begin();
    vn_encode_vkCmdPushConstants(&enc, 0, H(VkCommandBuffer, 0x7001), H(VkPipelineLayout, 0x6002),
                                 VK_SHADER_STAGE_COMPUTE_BIT, 4, sizeof(values), values);
    emit("vkCmdPushConstants", &enc);
}

static void allocate_command_buffers(void)
{
    const VkCommandBufferAllocateInfo info = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
        .commandPool = H(VkCommandPool, 0x8001),
        .level = VK_COMMAND_BUFFER_LEVEL_PRIMARY,
        .commandBufferCount = 2,
    };
    VkCommandBuffer buffers[2] = { H(VkCommandBuffer, 0x8002), H(VkCommandBuffer, 0x8003) };
    struct vn_cs_encoder enc = begin();
    vn_encode_vkAllocateCommandBuffers(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), &info, buffers);
    emit("vkAllocateCommandBuffers", &enc);
}

static void execute_command_streams(void)
{
    const VkCommandStreamDescriptionMESA stream = { .resourceId = 7, .offset = 4096, .size = 16 };
    struct vn_cs_encoder enc = begin();
    vn_encode_vkExecuteCommandStreamsMESA(&enc, 0, 1, &stream, NULL, 0, NULL, 0);
    emit("vkExecuteCommandStreamsMESA", &enc);
}

static void small_commands(void)
{
    struct vn_cs_encoder enc = begin();
    vn_encode_vkCmdDispatch(&enc, 0, H(VkCommandBuffer, 0x7001), 8, 4, 1);
    emit("vkCmdDispatch", &enc);

    const uint8_t data[6] = { 9, 8, 7, 6, 5, 4 };
    enc = begin();
    vn_encode_vkCmdUpdateBuffer(&enc, 0, H(VkCommandBuffer, 0x7001), H(VkBuffer, 0x4001), 16, sizeof(data), data);
    emit("vkCmdUpdateBuffer", &enc);

    const VkFence fences[2] = { H(VkFence, 0x7003), H(VkFence, 0x7004) };
    enc = begin();
    vn_encode_vkResetFences(&enc, 0, H(VkDevice, 0x3001), 2, fences);
    emit("vkResetFences", &enc);

    const VkCommandBufferBeginInfo begin_info = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO,
        .flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT,
    };
    enc = begin();
    vn_encode_vkBeginCommandBuffer(&enc, 0, H(VkCommandBuffer, 0x7001), &begin_info);
    emit("vkBeginCommandBuffer", &enc);

    const VkMemoryAllocateInfo allocate = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
        .allocationSize = 1 << 20,
        .memoryTypeIndex = 2,
    };
    VkDeviceMemory memory = H(VkDeviceMemory, 0x9001);
    enc = begin();
    vn_encode_vkAllocateMemory(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), &allocate, NULL, &memory);
    emit("vkAllocateMemory", &enc);
}

static void descriptor_layouts(void)
{
    const VkDescriptorSetLayoutBinding bindings[2] = {
        { .binding = 0, .descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, .descriptorCount = 1, .stageFlags = VK_SHADER_STAGE_COMPUTE_BIT },
        { .binding = 1, .descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, .descriptorCount = 2, .stageFlags = VK_SHADER_STAGE_COMPUTE_BIT },
    };
    const VkDescriptorSetLayoutCreateInfo layout_info = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO,
        .bindingCount = 2,
        .pBindings = bindings,
    };
    VkDescriptorSetLayout layout = H(VkDescriptorSetLayout, 0x5002);
    struct vn_cs_encoder enc = begin();
    vn_encode_vkCreateDescriptorSetLayout(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), &layout_info, NULL, &layout);
    emit("vkCreateDescriptorSetLayout", &enc);

    const VkPushConstantRange range = { VK_SHADER_STAGE_COMPUTE_BIT, 0, 16 };
    const VkPipelineLayoutCreateInfo pipeline_layout_info = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO,
        .setLayoutCount = 1,
        .pSetLayouts = &layout,
        .pushConstantRangeCount = 1,
        .pPushConstantRanges = &range,
    };
    VkPipelineLayout pipeline_layout = H(VkPipelineLayout, 0x6002);
    enc = begin();
    vn_encode_vkCreatePipelineLayout(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), &pipeline_layout_info, NULL, &pipeline_layout);
    emit("vkCreatePipelineLayout", &enc);

    const VkDescriptorPoolSize sizes[2] = { { VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, 8 }, { VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, 2 } };
    const VkDescriptorPoolCreateInfo pool_info = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO,
        .flags = VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT,
        .maxSets = 4,
        .poolSizeCount = 2,
        .pPoolSizes = sizes,
    };
    VkDescriptorPool pool = H(VkDescriptorPool, 0x5003);
    enc = begin();
    vn_encode_vkCreateDescriptorPool(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), &pool_info, NULL, &pool);
    emit("vkCreateDescriptorPool", &enc);
}

static void images(void)
{
    const VkImageCreateInfo image_info = {
        .sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
        .imageType = VK_IMAGE_TYPE_2D,
        .format = VK_FORMAT_B8G8R8A8_UNORM,
        .extent = { 1280, 800, 1 },
        .mipLevels = 1,
        .arrayLayers = 1,
        .samples = VK_SAMPLE_COUNT_1_BIT,
        .tiling = VK_IMAGE_TILING_LINEAR,
        .usage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT,
        .sharingMode = VK_SHARING_MODE_EXCLUSIVE,
        .initialLayout = VK_IMAGE_LAYOUT_UNDEFINED,
    };
    VkImage image = H(VkImage, 0xa001);
    struct vn_cs_encoder enc = begin();
    vn_encode_vkCreateImage(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), &image_info, NULL, &image);
    emit("vkCreateImage", &enc);

    const VkImageViewCreateInfo view_info = {
        .sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
        .image = H(VkImage, 0xa001),
        .viewType = VK_IMAGE_VIEW_TYPE_2D,
        .format = VK_FORMAT_B8G8R8A8_UNORM,
        .components = { VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_ONE },
        .subresourceRange = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 },
    };
    VkImageView view = H(VkImageView, 0xa002);
    enc = begin();
    vn_encode_vkCreateImageView(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), &view_info, NULL, &view);
    emit("vkCreateImageView", &enc);

    VkMemoryRequirements requirements;
    memset(&requirements, 0x5A, sizeof(requirements));
    enc = begin();
    vn_encode_vkGetImageMemoryRequirements(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), H(VkImage, 0xa001), &requirements);
    emit("vkGetImageMemoryRequirements", &enc);

    enc = begin();
    vn_encode_vkBindImageMemory(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), H(VkImage, 0xa001), H(VkDeviceMemory, 0x9001), 4096);
    emit("vkBindImageMemory", &enc);

    const VkImageSubresource subresource = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 0 };
    VkSubresourceLayout layout;
    memset(&layout, 0x5A, sizeof(layout));
    enc = begin();
    vn_encode_vkGetImageSubresourceLayout(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), H(VkImage, 0xa001), &subresource, &layout);
    emit("vkGetImageSubresourceLayout", &enc);

    const VkSemaphoreCreateInfo semaphore_info = { .sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO };
    VkSemaphore semaphore = H(VkSemaphore, 0xb001);
    enc = begin();
    vn_encode_vkCreateSemaphore(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), &semaphore_info, NULL, &semaphore);
    emit("vkCreateSemaphore", &enc);
}

static void image_commands(void)
{
    const VkImageMemoryBarrier image_barrier = {
        .sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
        .srcAccessMask = 0,
        .dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
        .oldLayout = VK_IMAGE_LAYOUT_UNDEFINED,
        .newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
        .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
        .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
        .image = H(VkImage, 0xa001),
        .subresourceRange = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 },
    };
    struct vn_cs_encoder enc = begin();
    vn_encode_vkCmdPipelineBarrier(&enc, 0, H(VkCommandBuffer, 0x7001), VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,
                                   VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0, 0, NULL, 0, NULL, 1, &image_barrier);
    emit("vkCmdPipelineBarrier.image", &enc);

    const VkImageMemoryBarrier2 barrier2 = {
        .sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2,
        .srcStageMask = VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,
        .srcAccessMask = VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT,
        .dstStageMask = VK_PIPELINE_STAGE_2_BOTTOM_OF_PIPE_BIT,
        .dstAccessMask = 0,
        .oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
        .newLayout = VK_IMAGE_LAYOUT_GENERAL,
        .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
        .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
        .image = H(VkImage, 0xa001),
        .subresourceRange = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 },
    };
    const VkMemoryBarrier2 memory2 = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_BARRIER_2,
        .srcStageMask = VK_PIPELINE_STAGE_2_TRANSFER_BIT,
        .srcAccessMask = VK_ACCESS_2_TRANSFER_WRITE_BIT,
        .dstStageMask = VK_PIPELINE_STAGE_2_HOST_BIT,
        .dstAccessMask = VK_ACCESS_2_HOST_READ_BIT,
    };
    const VkDependencyInfo dependency = {
        .sType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO,
        .memoryBarrierCount = 1,
        .pMemoryBarriers = &memory2,
        .imageMemoryBarrierCount = 1,
        .pImageMemoryBarriers = &barrier2,
    };
    enc = begin();
    vn_encode_vkCmdPipelineBarrier2(&enc, 0, H(VkCommandBuffer, 0x7001), &dependency);
    emit("vkCmdPipelineBarrier2", &enc);

    const VkClearColorValue colour = { .float32 = { 0.25f, 0.5f, 0.75f, 1.0f } };
    const VkImageSubresourceRange range = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1 };
    enc = begin();
    vn_encode_vkCmdClearColorImage(&enc, 0, H(VkCommandBuffer, 0x7001), H(VkImage, 0xa001), VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &colour, 1, &range);
    emit("vkCmdClearColorImage", &enc);

    const VkBufferImageCopy copy = {
        .bufferOffset = 256,
        .bufferRowLength = 0,
        .bufferImageHeight = 0,
        .imageSubresource = { VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1 },
        .imageOffset = { 8, 16, 0 },
        .imageExtent = { 64, 32, 1 },
    };
    enc = begin();
    vn_encode_vkCmdCopyImageToBuffer(&enc, 0, H(VkCommandBuffer, 0x7001), H(VkImage, 0xa001), VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, H(VkBuffer, 0x4001), 1, &copy);
    emit("vkCmdCopyImageToBuffer", &enc);
    enc = begin();
    vn_encode_vkCmdCopyBufferToImage(&enc, 0, H(VkCommandBuffer, 0x7001), H(VkBuffer, 0x4001), H(VkImage, 0xa001), VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &copy);
    emit("vkCmdCopyBufferToImage", &enc);
}

static void graphics(void)
{
    const VkPipelineShaderStageCreateInfo stages[2] = {
        { .sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, .stage = VK_SHADER_STAGE_VERTEX_BIT, .module = H(VkShaderModule, 0x6001), .pName = "main" },
        { .sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, .stage = VK_SHADER_STAGE_FRAGMENT_BIT, .module = H(VkShaderModule, 0x6004), .pName = "main" },
    };
    const VkVertexInputBindingDescription binding = { 0, 24, VK_VERTEX_INPUT_RATE_VERTEX };
    const VkVertexInputAttributeDescription attributes[2] = {
        { 0, 0, VK_FORMAT_R32G32_SFLOAT, 0 },
        { 1, 0, VK_FORMAT_R32G32B32A32_SFLOAT, 8 },
    };
    const VkPipelineVertexInputStateCreateInfo vertex_input = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO,
        .vertexBindingDescriptionCount = 1,
        .pVertexBindingDescriptions = &binding,
        .vertexAttributeDescriptionCount = 2,
        .pVertexAttributeDescriptions = attributes,
    };
    const VkPipelineInputAssemblyStateCreateInfo input_assembly = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
        .topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST,
    };
    const VkPipelineViewportStateCreateInfo viewport = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO,
        .viewportCount = 1,
        .scissorCount = 1,
    };
    const VkPipelineRasterizationStateCreateInfo rasterization = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO,
        .polygonMode = VK_POLYGON_MODE_FILL,
        .cullMode = VK_CULL_MODE_NONE,
        .frontFace = VK_FRONT_FACE_COUNTER_CLOCKWISE,
        .lineWidth = 1.0f,
    };
    const VkPipelineMultisampleStateCreateInfo multisample = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
        .rasterizationSamples = VK_SAMPLE_COUNT_1_BIT,
    };
    const VkPipelineColorBlendAttachmentState blend_attachment = { .colorWriteMask = 0xF };
    const VkPipelineColorBlendStateCreateInfo blend = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO,
        .attachmentCount = 1,
        .pAttachments = &blend_attachment,
    };
    const VkDynamicState dynamic_states[2] = { VK_DYNAMIC_STATE_VIEWPORT, VK_DYNAMIC_STATE_SCISSOR };
    const VkPipelineDynamicStateCreateInfo dynamic = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO,
        .dynamicStateCount = 2,
        .pDynamicStates = dynamic_states,
    };
    const VkFormat colour_format = VK_FORMAT_B8G8R8A8_UNORM;
    const VkPipelineRenderingCreateInfo rendering = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_RENDERING_CREATE_INFO,
        .colorAttachmentCount = 1,
        .pColorAttachmentFormats = &colour_format,
    };
    const VkGraphicsPipelineCreateInfo info = {
        .sType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO,
        .pNext = &rendering,
        .stageCount = 2,
        .pStages = stages,
        .pVertexInputState = &vertex_input,
        .pInputAssemblyState = &input_assembly,
        .pViewportState = &viewport,
        .pRasterizationState = &rasterization,
        .pMultisampleState = &multisample,
        .pColorBlendState = &blend,
        .pDynamicState = &dynamic,
        .layout = H(VkPipelineLayout, 0x6002),
        .basePipelineIndex = -1,
    };
    VkPipeline pipeline = H(VkPipeline, 0x6005);
    struct vn_cs_encoder enc = begin();
    vn_encode_vkCreateGraphicsPipelines(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), VK_NULL_HANDLE, 1, &info, NULL, &pipeline);
    emit("vkCreateGraphicsPipelines", &enc);

    const VkRenderingAttachmentInfo colour = {
        .sType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO,
        .imageView = H(VkImageView, 0xa002),
        .imageLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
        .loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR,
        .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
        .clearValue = { .color = { .float32 = { 0.1f, 0.2f, 0.3f, 1.0f } } },
    };
    const VkRenderingInfo rendering_info = {
        .sType = VK_STRUCTURE_TYPE_RENDERING_INFO,
        .renderArea = { { 0, 0 }, { 1280, 800 } },
        .layerCount = 1,
        .colorAttachmentCount = 1,
        .pColorAttachments = &colour,
    };
    enc = begin();
    vn_encode_vkCmdBeginRendering(&enc, 0, H(VkCommandBuffer, 0x7001), &rendering_info);
    emit("vkCmdBeginRendering", &enc);

    const VkViewport viewport_value = { 0, 0, 1280, 800, 0, 1 };
    enc = begin();
    vn_encode_vkCmdSetViewport(&enc, 0, H(VkCommandBuffer, 0x7001), 0, 1, &viewport_value);
    emit("vkCmdSetViewport", &enc);

    const VkRect2D scissor = { { 0, 0 }, { 1280, 800 } };
    enc = begin();
    vn_encode_vkCmdSetScissor(&enc, 0, H(VkCommandBuffer, 0x7001), 0, 1, &scissor);
    emit("vkCmdSetScissor", &enc);

    const VkBuffer buffers[2] = { H(VkBuffer, 0x4001), H(VkBuffer, 0x4002) };
    const VkDeviceSize offsets[2] = { 0, 96 };
    enc = begin();
    vn_encode_vkCmdBindVertexBuffers(&enc, 0, H(VkCommandBuffer, 0x7001), 0, 2, buffers, offsets);
    emit("vkCmdBindVertexBuffers", &enc);

    enc = begin();
    vn_encode_vkCmdBindIndexBuffer(&enc, 0, H(VkCommandBuffer, 0x7001), H(VkBuffer, 0x4003), 16, VK_INDEX_TYPE_UINT16);
    emit("vkCmdBindIndexBuffer", &enc);

    enc = begin();
    vn_encode_vkCmdDraw(&enc, 0, H(VkCommandBuffer, 0x7001), 3, 1, 0, 0);
    emit("vkCmdDraw", &enc);

    enc = begin();
    vn_encode_vkCmdDrawIndexed(&enc, 0, H(VkCommandBuffer, 0x7001), 6, 2, 3, -1, 1);
    emit("vkCmdDrawIndexed", &enc);

    enc = begin();
    vn_encode_vkCmdEndRendering(&enc, 0, H(VkCommandBuffer, 0x7001));
    emit("vkCmdEndRendering", &enc);

    const VkSemaphore waits[1] = { H(VkSemaphore, 0xb001) };
    const VkPipelineStageFlags stages_mask[1] = { VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT };
    const VkSemaphore signals[1] = { H(VkSemaphore, 0xb002) };
    const VkCommandBuffer command_buffers[1] = { H(VkCommandBuffer, 0x7001) };
    const VkSubmitInfo submit = {
        .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
        .waitSemaphoreCount = 1,
        .pWaitSemaphores = waits,
        .pWaitDstStageMask = stages_mask,
        .commandBufferCount = 1,
        .pCommandBuffers = command_buffers,
        .signalSemaphoreCount = 1,
        .pSignalSemaphores = signals,
    };
    enc = begin();
    vn_encode_vkQueueSubmit(&enc, 0, H(VkQueue, 0x3002), 1, &submit, VK_NULL_HANDLE);
    emit("vkQueueSubmit.semaphores", &enc);
}

static void samplers(void)
{
    const VkSamplerCreateInfo sampler_info = {
        .sType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO,
        .magFilter = VK_FILTER_LINEAR,
        .minFilter = VK_FILTER_NEAREST,
        .mipmapMode = VK_SAMPLER_MIPMAP_MODE_LINEAR,
        .addressModeU = VK_SAMPLER_ADDRESS_MODE_REPEAT,
        .addressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
        .addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_BORDER,
        .mipLodBias = 0.5f,
        .anisotropyEnable = VK_TRUE,
        .maxAnisotropy = 4.0f,
        .compareOp = VK_COMPARE_OP_LESS,
        .maxLod = VK_LOD_CLAMP_NONE,
        .borderColor = VK_BORDER_COLOR_FLOAT_OPAQUE_WHITE,
    };
    VkSampler sampler = H(VkSampler, 0xb001);
    struct vn_cs_encoder enc = begin();
    vn_encode_vkCreateSampler(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), &sampler_info, NULL, &sampler);
    emit("vkCreateSampler", &enc);

    enc = begin();
    vn_encode_vkDestroySampler(&enc, 0, H(VkDevice, 0x3001), H(VkSampler, 0xb001), NULL);
    emit("vkDestroySampler", &enc);

    const VkSampler immutable[2] = { H(VkSampler, 0xb001), H(VkSampler, 0xb002) };
    const VkDescriptorSetLayoutBinding bindings[3] = {
        { .binding = 0, .descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, .descriptorCount = 2, .stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT, .pImmutableSamplers = immutable },
        { .binding = 1, .descriptorType = VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, .descriptorCount = 1, .stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT },
        { .binding = 2, .descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, .descriptorCount = 1, .stageFlags = VK_SHADER_STAGE_COMPUTE_BIT },
    };
    const VkDescriptorSetLayoutCreateInfo layout_info = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO,
        .bindingCount = 3,
        .pBindings = bindings,
    };
    VkDescriptorSetLayout layout = H(VkDescriptorSetLayout, 0x5004);
    enc = begin();
    vn_encode_vkCreateDescriptorSetLayout(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), &layout_info, NULL, &layout);
    emit("vkCreateDescriptorSetLayout.images", &enc);

    const VkDescriptorImageInfo images[2] = {
        { .sampler = VK_NULL_HANDLE, .imageView = H(VkImageView, 0xa002), .imageLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL },
        { .sampler = H(VkSampler, 0xb001), .imageView = H(VkImageView, 0xa003), .imageLayout = VK_IMAGE_LAYOUT_GENERAL },
    };
    const VkWriteDescriptorSet write = {
        .sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
        .dstSet = H(VkDescriptorSet, 0x5005),
        .dstBinding = 0,
        .dstArrayElement = 0,
        .descriptorCount = 2,
        .descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER,
        .pImageInfo = images,
    };
    enc = begin();
    vn_encode_vkUpdateDescriptorSets(&enc, 0, H(VkDevice, 0x3001), 1, &write, 0, NULL);
    emit("vkUpdateDescriptorSets.images", &enc);
}

static void queries(void)
{
    const VkQueryPoolCreateInfo pool_info = {
        .sType = VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO,
        .queryType = VK_QUERY_TYPE_TIMESTAMP,
        .queryCount = 12,
    };
    VkQueryPool pool = H(VkQueryPool, 0xc001);
    struct vn_cs_encoder enc = begin();
    vn_encode_vkCreateQueryPool(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), &pool_info, NULL, &pool);
    emit("vkCreateQueryPool", &enc);

    enc = begin();
    vn_encode_vkDestroyQueryPool(&enc, 0, H(VkDevice, 0x3001), H(VkQueryPool, 0xc001), NULL);
    emit("vkDestroyQueryPool", &enc);

    uint64_t results[6];
    enc = begin();
    vn_encode_vkGetQueryPoolResults(&enc, VK_COMMAND_GENERATE_REPLY_BIT_EXT, H(VkDevice, 0x3001), H(VkQueryPool, 0xc001), 3, 3, sizeof(results), results,
                                    16, VK_QUERY_RESULT_64_BIT | VK_QUERY_RESULT_WITH_AVAILABILITY_BIT);
    emit("vkGetQueryPoolResults", &enc);

    enc = begin();
    vn_encode_vkCmdResetQueryPool(&enc, 0, H(VkCommandBuffer, 0x7001), H(VkQueryPool, 0xc001), 3, 3);
    emit("vkCmdResetQueryPool", &enc);

    enc = begin();
    vn_encode_vkCmdWriteTimestamp(&enc, 0, H(VkCommandBuffer, 0x7001), VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, H(VkQueryPool, 0xc001), 4);
    emit("vkCmdWriteTimestamp", &enc);
}

int main(void)
{
    printf("// <auto-generated>\n");
    printf("// Generated by 3-system/graphics/tools/venus-vectors/run.sh: command streams from venus-protocol's C encoder (vectors.c).\n");
    printf("// </auto-generated>\n");
    printf("using System.Collections.Generic;\n\n");
    printf("namespace OsNet.Kernel.HostTests\n{\n");
    printf("    internal static class VenusReferenceStreams\n    {\n");
    printf("        public static readonly Dictionary<string, string> Hex = new Dictionary<string, string>\n        {\n");
    create_instance();
    enumerate_physical_devices();
    physical_device_properties2();
    physical_device_memory_properties();
    create_device();
    get_device_queue2();
    create_buffer();
    create_shader_module();
    update_descriptor_sets();
    create_compute_pipelines();
    pipeline_barrier();
    queue_submit();
    push_constants();
    allocate_command_buffers();
    execute_command_streams();
    small_commands();
    descriptor_layouts();
    images();
    image_commands();
    graphics();
    samplers();
    queries();
    printf("        };\n    }\n}\n");
    return 0;
}
