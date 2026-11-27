/*
 * Reference Venus command streams from venus-protocol's own C encoder, the one Mesa's Venus driver is built from:
 * tests/HostTests/VenusEncoderTests.cs encodes the same calls with os.net's generated C# encoder and compares the
 * bytes. tools/venus-vectors/run.sh builds and runs this and writes tests/HostTests/VenusReferenceStreams.g.cs.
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

int main(void)
{
    printf("// <auto-generated>\n");
    printf("// Generated by tools/venus-vectors/run.sh: command streams from venus-protocol's C encoder (vectors.c).\n");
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
    printf("        };\n    }\n}\n");
    return 0;
}
