using System;
using OsNet.Vulkan.FrontEnd;

namespace OsNet.Vulkan.Abi
{
    public static unsafe partial class VulkanAbi
    {
        private const uint ResultFlags64 = (uint)VkQueryResultFlagBits.VK_QUERY_RESULT_64_BIT;
        private const uint ResultFlagsAvailability = (uint)VkQueryResultFlagBits.VK_QUERY_RESULT_WITH_AVAILABILITY_BIT;
        private const uint ResultFlagsTimestamp = ResultFlags64 | (uint)VkQueryResultFlagBits.VK_QUERY_RESULT_WAIT_BIT | ResultFlagsAvailability;

        /// <summary>Timestamp queries only (GPU-Perf-Plan.md F0): occlusion and pipeline-statistics pools are refused (Tech-Debt S38).</summary>
        public static VkResult vkCreateQueryPool(nint device, VkQueryPoolCreateInfo* pCreateInfo, VkAllocationCallbacks* pAllocator, ulong* pQueryPool)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                if (pCreateInfo == null || pQueryPool == null || pCreateInfo->sType != VkStructureType.VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO
                    || pCreateInfo->flags != 0 || pCreateInfo->queryType != VkQueryType.VK_QUERY_TYPE_TIMESTAMP || pCreateInfo->queryCount == 0)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                var pool = new QueryPool(target, pCreateInfo->queryCount);
                Driver.Add(pool);
                try
                {
                    VkQueryPoolCreateInfo info = *pCreateInfo;
                    info.pNext = null;
                    info.pipelineStatistics = 0;            // ignored by timestamp pools
                    pool.Backend = target.Backend.CreateQueryPool(&info, pool.Handle);
                }
                catch
                {
                    Driver.Remove(pool);
                    throw;
                }
                *pQueryPool = pool.Handle;
                return VkResult.VK_SUCCESS;
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        public static void vkDestroyQueryPool(nint device, ulong queryPool, VkAllocationCallbacks* pAllocator)
            => DestroyChild<QueryPool>(device, queryPool, nameof(vkDestroyQueryPool));

        /// <summary>
        /// The queries' results as the backend reads them, after the front end checked that every result it writes lies in
        /// <paramref name="pData"/>. With VK_QUERY_RESULT_WAIT_BIT the host waits: a query never written then waits until
        /// the driver calls the device lost, as the specification leaves it undefined.
        /// </summary>
        public static VkResult vkGetQueryPoolResults(nint device, ulong queryPool, uint firstQuery, uint queryCount, nuint dataSize, void* pData, ulong stride, uint flags)
        {
            try
            {
                Device target = DeviceOf(device);
                if (target == null)
                    return VkResult.VK_ERROR_DEVICE_LOST;
                QueryPool pool = ChildOf<QueryPool>(target, queryPool);
                if (pool == null || pData == null || (flags & ~ResultFlagsTimestamp) != 0 || !InPool(pool, firstQuery, queryCount))
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                if (queryCount == 0)
                    return VkResult.VK_SUCCESS;
                ulong width = (flags & ResultFlags64) != 0 ? 8u : 4u;
                ulong element = (flags & ResultFlagsAvailability) != 0 ? width * 2 : width;
                if (stride % width != 0 || (queryCount > 1 && stride < element) || (ulong)dataSize < (queryCount - 1) * stride + element)
                    return VkResult.VK_ERROR_VALIDATION_FAILED;
                return target.Backend.GetQueryPoolResults(pool.Backend, firstQuery, queryCount, dataSize, pData, stride, flags);
            }
            catch (Exception e)
            {
                return Failed(e);
            }
        }

        private static bool InPool(QueryPool pool, uint first, uint count) => first < pool.Count && count <= pool.Count - first;

        /// <summary>Outside rendering, as the specification requires; a range of no queries records nothing.</summary>
        public static void vkCmdResetQueryPool(nint commandBuffer, ulong queryPool, uint firstQuery, uint queryCount)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdResetQueryPool));
            if (buffer == null)
                return;
            QueryPool pool = ChildOf<QueryPool>(buffer.Device, queryPool);
            if (pool == null || buffer.Rendering || !InPool(pool, firstQuery, queryCount))
            {
                Refuse(buffer, nameof(vkCmdResetQueryPool));
                return;
            }
            if (queryCount == 0)
                return;
            try
            {
                buffer.Backend.ResetQueryPool(pool.Backend, firstQuery, queryCount);
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdResetQueryPool), e);
            }
        }

        /// <summary>One stage bit, on a queue family whose timestamps are valid.</summary>
        public static void vkCmdWriteTimestamp(nint commandBuffer, uint pipelineStage, ulong queryPool, uint query)
        {
            CommandBuffer buffer = Recording(commandBuffer, nameof(vkCmdWriteTimestamp));
            if (buffer == null)
                return;
            QueryPool pool = ChildOf<QueryPool>(buffer.Device, queryPool);
            VkQueueFamilyProperties[] families = buffer.Device.PhysicalDevice.QueueFamilies;
            uint family = buffer.Pool.Family;
            if (pool == null || query >= pool.Count || pipelineStage == 0 || (pipelineStage & (pipelineStage - 1)) != 0
                || family >= families.Length || families[family].timestampValidBits == 0)
            {
                Refuse(buffer, nameof(vkCmdWriteTimestamp));
                return;
            }
            try
            {
                buffer.Backend.WriteTimestamp(pipelineStage, pool.Backend, query);
            }
            catch (Exception e)
            {
                Record(buffer, nameof(vkCmdWriteTimestamp), e);
            }
        }
    }
}
