using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// The app domain's manifest resources, served as ILC's two blobs (<see cref="ResourceIndex"/>) for every loaded
    /// assembly, whenever it was loaded: from the ramdisk, from the disk, swapped in or compiled on the machine.
    /// </summary>
    /// <remarks>
    /// <para>The resources are read in place, never copied. The data blob is the near-kernel region
    /// (<see cref="KernelAddressSpace.NearKernelBase"/>, 1 GiB), so every index offset is a resource's address minus its
    /// base: images handed to a load context live in the native heap there; a ramdisk file's resources, in the HHDM, get a
    /// read-only alias there (<see cref="KernelAddressSpace.AliasNearKernel"/>) once, the first time an index needs them.</para>
    /// <para>The index is rebuilt when one is asked for after an assembly with resources came or went. NativeAOT's reader
    /// asks for it on every lookup and keeps no copy, so the next lookup sees the change. Each index is a pinned array no
    /// static holds once superseded: a reader still parsing it holds a pointer into it on its stack, which the conservative
    /// stack scan keeps alive.</para>
    /// </remarks>
    internal static unsafe class AppResources
    {
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();

        /// <summary>Loaded assemblies with resources, in load order: a later one wins a name both have.</summary>
        private static readonly List<Loaded> s_loaded = new List<Loaded>();

        /// <summary>Near-kernel aliases of ramdisk resource directories, by HHDM address; never unmapped.</summary>
        private static readonly Dictionary<nint, nint> s_aliases = new Dictionary<nint, nint>();

        private static byte[] s_index;
        private static bool s_stale;

        private sealed class Loaded(EcmaModule module, string assemblyFullName, List<ResourceIndex.Resource> resources)
        {
            public EcmaModule Module { get; } = module;
            public string AssemblyFullName { get; } = assemblyFullName;
            public List<ResourceIndex.Resource> Resources { get; } = resources;
            /// <summary>Each resource's offset from the data blob's start, once placed (<see cref="Place"/>).</summary>
            public uint[] Offsets { get; set; }
        }

        /// <summary>Notes a newly loaded module's resources; a module without any is not kept.</summary>
        public static void Register(EcmaModule module)
        {
            if (module.MetadataReader.ManifestResources.Count == 0)
                return;
            List<ResourceIndex.Resource> resources = ResourceIndex.Resources(module.PEReader, () => HasStringsAccessor(module));
            if (resources.Count == 0)
                return;
            var loaded = new Loaded(module, ResourceIndex.AssemblyFullName(module.MetadataReader), resources);
            lock (s_lock)
            {
                s_loaded.Add(loaded);
                s_stale = true;
            }
        }

        /// <summary>ILC's test for an assembly's strings resource (InlineableStringsResourceNode.IsInlineableStringsResource).</summary>
        private static bool HasStringsAccessor(EcmaModule module)
            => module.GetType("System"u8, "SR"u8, throwIfNotFound: false) is MetadataType sr && sr.GetMethod("GetResourceString"u8, null) != null;

        /// <summary>Drops an unloaded context's modules, before their images are freed.</summary>
        public static void Forget(List<EcmaModule> modules)
        {
            lock (s_lock)
            {
                if (s_loaded.RemoveAll(loaded => modules.Contains(loaded.Module)) != 0)
                    s_stale = true;
            }
        }

        /// <summary>The <c>BlobIdResourceIndex</c> blob; null when no loaded assembly has resources.</summary>
        public static byte* Index(out uint length)
        {
            byte[] index;
            lock (s_lock)
            {
                if (s_stale)
                {
                    s_index = Build();
                    s_stale = false;
                }
                index = s_index;
            }
            length = index == null ? 0 : (uint)index.Length;
            return index == null ? null : (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(index));
        }

        /// <summary>The <c>BlobIdResourceData</c> blob: the near-kernel region, which holds every resource or its alias.</summary>
        public static byte* Data(out uint length)
        {
            length = (uint)KernelAddressSpace.NearKernelSize;
            return (byte*)KernelAddressSpace.NearKernelBase;
        }

        private static byte[] Build()
        {
            var entries = new Dictionary<(string, string), ResourceIndex.Entry>();
            foreach (Loaded loaded in s_loaded)
            {
                loaded.Offsets ??= Place(loaded.Resources);
                for (int i = 0; i < loaded.Resources.Count; i++)
                {
                    ResourceIndex.Resource resource = loaded.Resources[i];
                    entries[(loaded.AssemblyFullName, resource.Name)] =
                        new ResourceIndex.Entry(loaded.AssemblyFullName, resource.Name, loaded.Offsets[i], (uint)resource.Length);
                }
            }
            if (entries.Count == 0)
                return null;
            byte[] built = ResourceIndex.Build(entries.Values);
            byte[] index = GC.AllocateUninitializedArray<byte>(built.Length, pinned: true);
            built.CopyTo(index, 0);
            return index;
        }

        /// <summary>Each resource's offset from <see cref="KernelAddressSpace.NearKernelBase"/>, aliasing what lies outside that region.</summary>
        private static uint[] Place(List<ResourceIndex.Resource> resources)
        {
            ulong directoryStart = ulong.MaxValue, directoryEnd = 0;
            foreach (ResourceIndex.Resource resource in resources)
            {
                directoryStart = Math.Min(directoryStart, (ulong)resource.Start);
                directoryEnd = Math.Max(directoryEnd, (ulong)resource.Start + (ulong)resource.Length);
            }
            ulong alias = directoryStart;
            if (!IsNearKernel(directoryStart, directoryEnd))
            {
                if (!s_aliases.TryGetValue((nint)directoryStart, out nint existing))
                {
                    existing = (nint)KernelAddressSpace.AliasNearKernel(directoryStart, directoryEnd - directoryStart);
                    s_aliases.Add((nint)directoryStart, existing);
                    Log.WriteLine("reflection: " + ((directoryEnd - directoryStart + 1023) / 1024).ToString() + " KiB of ramdisk resources aliased near the kernel");
                }
                alias = (ulong)existing;
            }
            var offsets = new uint[resources.Count];
            for (int i = 0; i < resources.Count; i++)
                offsets[i] = (uint)(alias + ((ulong)resources[i].Start - directoryStart) - KernelAddressSpace.NearKernelBase);
            return offsets;
        }

        private static bool IsNearKernel(ulong start, ulong end)
            => start >= KernelAddressSpace.NearKernelBase && end <= KernelAddressSpace.NearKernelBase + KernelAddressSpace.NearKernelSize;
    }
}
