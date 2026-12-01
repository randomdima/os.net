namespace OsNet.Kernel.Boot
{
    /// <summary>The ramdisk: files Limine loaded from <c>module_path</c> entries, and files the nucleus adds (<see cref="AddFile"/>).</summary>
    internal static unsafe class BootModules
    {
        private const int MaxAdded = 4;
        /// <summary>Limine's file structure as revision 3 has it, which the reload's handover copies (<c>HandoverResponses.FileBytes</c>).</summary>
        private const ulong FileBytes = 112;

        private static ModuleResponse* s_response;
        private static LimineFile** s_added;
        private static int s_addedCount;

        public static void Initialize(BootRequests* boot) => s_response = (ModuleResponse*)boot->Modules.Response;

        private static int LimineCount => s_response == null ? 0 : (int)s_response->ModuleCount;

        public static int Count => LimineCount + s_addedCount;

        public static LimineFile* Get(int index) => index < LimineCount ? s_response->Modules[index] : s_added[index - LimineCount];

        /// <summary>
        /// A file of the nucleus's own among the modules, such as the previous boot's log recovered from memory
        /// (<c>Diagnostics.BootRecord</c>); allocation-free, before the GC. <paramref name="data"/> stays the caller's.
        /// </summary>
        public static void AddFile(string path, byte* data, ulong size)
        {
            if (s_addedCount == MaxAdded)
                return;
            if (s_added == null)
                s_added = (LimineFile**)Memory.NativeHeap.AllocateZeroed((ulong)(MaxAdded * sizeof(LimineFile*)));
            var file = (LimineFile*)Memory.NativeHeap.AllocateZeroed(FileBytes);
            var text = (byte*)Memory.NativeHeap.AllocateZeroed((ulong)path.Length + 1);
            for (int i = 0; i < path.Length; i++)
                text[i] = (byte)path[i];
            file->Address = data;
            file->Size = size;
            file->Path = text;
            file->String = text + path.Length;
            s_added[s_addedCount++] = file;
        }

        /// <summary>The module whose path ends in <c>/</c><paramref name="fileName"/>, or null.</summary>
        public static LimineFile* Find(string fileName)
        {
            for (int i = 0; i < Count; i++)
            {
                LimineFile* file = Get(i);
                if (PathEndsWith(file->Path, fileName))
                    return file;
            }
            return null;
        }

        /// <summary>Whether the module is a disk image (under <c>/disks/</c>), which the host gets as a RAM disk, not as a ramdisk file.</summary>
        public static bool IsDisk(LimineFile* file) => IsUnder(file, "/disks/");

        /// <summary>The <paramref name="index"/>th disk image, in module order, or null.</summary>
        public static LimineFile* Disk(int index)
        {
            for (int i = 0; i < Count; i++)
            {
                LimineFile* file = Get(i);
                if (IsDisk(file) && index-- == 0)
                    return file;
            }
            return null;
        }

        /// <summary>Whether the module's path contains <paramref name="directory"/> (e.g. <c>/system/</c>) right before its file name.</summary>
        public static bool IsUnder(LimineFile* file, string directory)
        {
            byte* path = file->Path;
            int length = 0, start = 0;
            for (; path[length] != 0; length++)
            {
                if (path[length] == '/')
                    start = length + 1;
            }
            int at = start - directory.Length;
            if (at < 0)
                return false;
            for (int i = 0; i < directory.Length; i++)
            {
                if (path[at + i] != directory[i])
                    return false;
            }
            return true;
        }

        /// <summary>The file name part of a Limine path, as a string.</summary>
        public static string FileName(LimineFile* file)
        {
            byte* path = file->Path;
            int length = 0, start = 0;
            for (; path[length] != 0; length++)
            {
                if (path[length] == '/')
                    start = length + 1;
            }
            return new string((sbyte*)path, start, length - start);
        }

        private static bool PathEndsWith(byte* path, string fileName)
        {
            int length = 0;
            while (path[length] != 0)
                length++;
            int start = length - fileName.Length;
            if (start < 1 || path[start - 1] != '/')
                return false;
            for (int i = 0; i < fileName.Length; i++)
            {
                if (path[start + i] != fileName[i])
                    return false;
            }
            return true;
        }
    }
}
