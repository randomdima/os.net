namespace OsNet.Kernel.Boot
{
    /// <summary>The ramdisk: files Limine loaded from <c>module_path</c> entries.</summary>
    internal static unsafe class BootModules
    {
        private static ModuleResponse* s_response;

        public static void Initialize(BootRequests* boot) => s_response = (ModuleResponse*)boot->Modules.Response;

        public static int Count => s_response == null ? 0 : (int)s_response->ModuleCount;

        public static LimineFile* Get(int index) => s_response->Modules[index];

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
