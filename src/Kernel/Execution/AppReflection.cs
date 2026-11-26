using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata.Ecma335;
using Internal.NativeFormat;
using Internal.Runtime;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Runtime;
using Ecma = System.Reflection.Metadata;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// The app domain's reflection data, in the format ILC emits for a NativeAOT module, served through the blobs of
    /// one run-time type manager that every app MethodTable points to. The app world's own reflection stack
    /// (System.Private.TypeLoader, System.Private.Reflection.Execution) reads it unchanged.
    /// </summary>
    /// <remarks>
    /// <para>EmbeddedMetadata: built with the image (<c>tools/MetadataGen</c>, upstream ILC's MetadataTransform over
    /// every assembly in the ramdisk) and read in place from <see cref="MetadataFile"/>, which also maps each
    /// assembly's type definitions to their metadata handles. Without the file, reflection finds no metadata.</para>
    /// <para>TypeMap and CommonFixupsTable (ILC's TypeMetadataMapNode and ExternalReferencesTableNode): from type
    /// definition MethodTable to metadata handle. MethodTables are built on demand, so these are rebuilt when new ones
    /// exist. Superseded tables are not freed: a reader may still be walking them.</para>
    /// </remarks>
    internal static unsafe class AppReflection
    {
        public const string MetadataFile = "osnet.metadata";

        private static Modules.TypeManager* s_typeManager;
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();

        private static bool s_loaded;
        private static Blob s_metadata;
        private static readonly Dictionary<string, Blob> s_typeHandlesByAssembly = new Dictionary<string, Blob>();
        private static readonly Dictionary<EcmaModule, Blob> s_typeHandles = new Dictionary<EcmaModule, Blob>();

        private static int s_mappedTypeCount = -1;
        private static Blob s_typeMap;
        private static Blob s_fixups;

        private struct Blob
        {
            public byte* Start;
            public uint Length;
        }

        public static Modules.TypeManager* TypeManager
        {
            get
            {
                if (s_typeManager == null)
                {
                    s_typeManager = Modules.CreateDynamic();
                    Modules.DynamicBlobs = &FindBlob;
                }
                return s_typeManager;
            }
        }

        private static byte* FindBlob(Modules.TypeManager* typeManager, uint blobId, uint* length)
        {
            Blob blob;
            lock (s_lock)
            {
                EnsureLoaded();
                switch ((ReflectionMapBlob)blobId)
                {
                    case ReflectionMapBlob.EmbeddedMetadata:
                        blob = s_metadata;
                        break;
                    case ReflectionMapBlob.TypeMap:
                        EnsureMappings();
                        blob = s_typeMap;
                        break;
                    case ReflectionMapBlob.CommonFixupsTable:
                        EnsureMappings();
                        blob = s_fixups;
                        break;
                    default:
                        blob = default;
                        break;
                }
            }
            *length = blob.Length;
            return blob.Start;
        }

        /// <summary>Parses <see cref="MetadataFile"/> (format: tools/MetadataGen/Program.cs).</summary>
        private static void EnsureLoaded()
        {
            if (s_loaded)
                return;
            s_loaded = true;
            Boot.LimineFile* file = Boot.BootModules.Find(MetadataFile);
            if (file == null)
            {
                Log.WriteLine("reflection: no " + MetadataFile + " in the ramdisk; no reflection metadata");
                return;
            }
            byte* cursor = file->Address;
            byte* end = cursor + file->Size;
            if (file->Size < 16 || *(ulong*)cursor != 0x314D_5254_454E_534F)     // "OSNETRM1"
                throw new BadImageFormatException(MetadataFile + ": bad signature");
            cursor += 8;
            int moduleCount = *(int*)cursor;
            cursor += sizeof(int);
            for (int m = 0; m < moduleCount; m++)
            {
                int nameLength = *(ushort*)cursor;
                cursor += sizeof(ushort);
                string name = System.Text.Encoding.UTF8.GetString(cursor, nameLength);
                cursor += nameLength;
                uint rows = *(uint*)cursor;
                cursor += sizeof(uint);
                s_typeHandlesByAssembly[name] = new Blob { Start = cursor, Length = rows };
                cursor += rows * sizeof(uint);
            }
            cursor = file->Address + (((cursor - file->Address) + 15) & ~15);
            uint metadataLength = *(uint*)cursor;
            cursor += sizeof(uint);
            if (cursor + metadataLength > end)
                throw new BadImageFormatException(MetadataFile + ": truncated");
            s_metadata = new Blob { Start = cursor, Length = metadataLength };
        }

        /// <summary>Metadata handle of a type definition, or 0.</summary>
        private static uint HandleOf(MetadataType type)
        {
            if (type is not EcmaType ecmaType)
                return 0;
            var module = (EcmaModule)ecmaType.Module;
            if (!s_typeHandles.TryGetValue(module, out Blob handles))
            {
                Ecma.MetadataReader reader = module.MetadataReader;
                s_typeHandlesByAssembly.TryGetValue(reader.GetString(reader.GetAssemblyDefinition().Name), out handles);
                s_typeHandles.Add(module, handles);
            }
            int row = MetadataTokens.GetRowNumber(ecmaType.Handle);
            return row >= 1 && row <= handles.Length ? ((uint*)handles.Start)[row - 1] : 0;
        }

        private static void EnsureMappings()
        {
            int typeCount = RuntimeTypes.Count;
            if (typeCount == s_mappedTypeCount || s_metadata.Start == null)
                return;
            s_mappedTypeCount = typeCount;

            var writer = new NativeWriter();
            var hashtable = new VertexHashtable();
            Section section = writer.NewSection();
            section.Place(hashtable);
            var methodTables = new List<nint>();
            foreach ((MetadataType type, nint methodTable) in RuntimeTypes.TypeDefinitions())
            {
                uint handle = HandleOf(type);
                if (handle == 0)
                    continue;
                Vertex entry = writer.GetTuple(writer.GetUnsignedConstant((uint)methodTables.Count), writer.GetUnsignedConstant(handle));
                hashtable.Append((uint)type.GetHashCode(), section.Place(entry));
                methodTables.Add(methodTable);
            }
            var stream = new MemoryStream();
            writer.Save(stream);
            s_typeMap = Copy(stream.GetBuffer(), (int)stream.Length);

            // 32-bit pointers relative to each entry (ExternalReferencesTable.GetAddressFromIndex): the table lives in
            // the native heap with the MethodTables.
            var fixups = (int*)NativeHeap.AllocateZeroed((ulong)(Math.Max(methodTables.Count, 1) * sizeof(int)));
            if (fixups == null)
                throw new OutOfMemoryException();
            for (int i = 0; i < methodTables.Count; i++)
            {
                long delta = methodTables[i] - (nint)(fixups + i);
                if (delta != (int)delta)
                    throw new InvalidOperationException("MethodTable out of relative-pointer range of the fixups table");
                fixups[i] = (int)delta;
            }
            s_fixups = new Blob { Start = (byte*)fixups, Length = (uint)(methodTables.Count * sizeof(int)) };
        }

        private static Blob Copy(byte[] bytes, int length)
        {
            var start = (byte*)NativeHeap.Allocate((ulong)Math.Max(length, 1));
            if (start == null)
                throw new OutOfMemoryException();
            for (int i = 0; i < length; i++)
                start[i] = bytes[i];
            return new Blob { Start = start, Length = (uint)length };
        }
    }
}
