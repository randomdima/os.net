using System;
using System.IO;
using System.Linq;

namespace OsNet.Apps.Bcl
{
    /// <summary>System.IO over os.net's VFS: the ramdisk (/system, /apps) and the FAT data disk (/disk).</summary>
    public static partial class Program
    {
        private static void FileChecks()
        {
            Check("File.ReadAllText and File.Exists", ReadText);
            Check("FileStream seek and read", StreamReads);
            Check("Directory enumeration", Directories);
            Check("ramdisk files", RamdiskFiles);
            Check("writes are refused", WritesRefused);
        }

        public static bool ReadText()
            => File.Exists("/disk/readme.txt") && !File.Exists("/disk/missing.txt") && Directory.Exists("/disk/docs")
               && File.ReadAllText("/disk/readme.txt") == "os.net data disk\nRead through virtio-blk and FAT32.\n"
               && File.ReadAllLines("/disk/docs/nested.txt").Length == 2;

        public static bool StreamReads()
        {
            using var stream = new FileStream("/disk/docs/A long file name.bin", FileMode.Open, FileAccess.Read);
            var buffer = new byte[16];
            stream.Seek(4096 + 3, SeekOrigin.Begin);
            int read = stream.Read(buffer, 0, buffer.Length);
            return stream.Length == 20480 && read == 16 && buffer[0] == (byte)'3' && buffer[15] == (byte)'2' && stream.Position == 4096 + 19;
        }

        public static bool Directories()
        {
            string[] files = Directory.GetFiles("/disk/docs").Select(Path.GetFileName).OrderBy(n => n).ToArray();
            string[] roots = Directory.GetDirectories("/").Select(Path.GetFileName).OrderBy(n => n).ToArray();
            return files.SequenceEqual(new[] { "A long file name.bin", "nested.txt" }) && roots.SequenceEqual(new[] { "apps", "disk", "system" })
                && new FileInfo("/disk/docs/nested.txt").Length == 52;
        }

        public static bool RamdiskFiles()
        {
            byte[] hello = File.ReadAllBytes("/apps/hello.dll");
            return hello.Length > 1024 && hello[0] == (byte)'M' && hello[1] == (byte)'Z' && Directory.GetFiles("/system", "*.dll").Length > 100;
        }

        public static bool WritesRefused()
        {
            try
            {
                File.WriteAllText("/disk/new.txt", "x");
                return false;
            }
            catch (IOException)
            {
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }
        }
    }
}
