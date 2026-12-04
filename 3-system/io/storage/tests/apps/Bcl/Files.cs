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
            Check("writing, appending and deleting files", WriteFiles);
            Check("directories: create, enumerate, delete", MakeDirectories);
            Check("File.Move and Directory.Move", MoveFiles);
            Check("the ramdisk is read-only", RamdiskReadOnly);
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
            return files.SequenceEqual(new[] { "A long file name.bin", "nested.txt" }) && roots.SequenceEqual(new[] { "apps", "disk", "etc", "system" })
                && new FileInfo("/disk/docs/nested.txt").Length == 52;
        }

        public static bool RamdiskFiles()
        {
            byte[] hello = File.ReadAllBytes("/apps/hello.dll");
            return hello.Length > 1024 && hello[0] == (byte)'M' && hello[1] == (byte)'Z' && Directory.GetFiles("/system", "*.dll").Length > 100;
        }

        public static bool WriteFiles()
        {
            const string path = "/disk/notes.txt";
            File.WriteAllText(path, "first line\n");
            File.AppendAllText(path, "second line\n");
            string[] lines = File.ReadAllLines(path);
            var big = new byte[100_000];
            new Random(5).NextBytes(big);
            File.WriteAllBytes("/disk/big.bin", big);
            bool bigMatches = File.ReadAllBytes("/disk/big.bin").AsSpan().SequenceEqual(big);
            File.WriteAllText(path, "short");                       // truncates
            bool truncated = File.ReadAllText(path) == "short" && new FileInfo(path).Length == 5;
            File.Delete(path);
            File.Delete("/disk/big.bin");
            return lines.Length == 2 && lines[1] == "second line" && bigMatches && truncated && !File.Exists(path);
        }

        public static bool MakeDirectories()
        {
            Directory.CreateDirectory("/disk/projects/os.net");
            File.WriteAllText("/disk/projects/os.net/readme.md", "# os.net");
            bool listed = Directory.GetFiles("/disk/projects/os.net").Length == 1 && Directory.Exists("/disk/projects");
            Directory.Delete("/disk/projects", recursive: true);
            return listed && !Directory.Exists("/disk/projects");
        }

        public static bool MoveFiles()
        {
            File.WriteAllText("/disk/before.txt", "moved");
            File.WriteAllText("/disk/other.txt", "other");
            bool refused = false;
            try
            {
                File.Move("/disk/before.txt", "/disk/other.txt");        // exists: no overwrite
            }
            catch (IOException)
            {
                refused = true;
            }
            Directory.CreateDirectory("/disk/inbox");
            File.Move("/disk/before.txt", "/disk/inbox/After a move.txt");
            File.Move("/disk/inbox/After a move.txt", "/disk/inbox/after a move.TXT");    // case only
            File.Move("/disk/other.txt", "/disk/inbox/after a move.TXT", overwrite: true);
            Directory.Move("/disk/inbox", "/disk/archive");
            bool moved = File.ReadAllText("/disk/archive/after a move.TXT") == "other" && !File.Exists("/disk/before.txt")
                && !Directory.Exists("/disk/inbox") && Directory.GetFiles("/disk/archive").Length == 1;
            Directory.Delete("/disk/archive", recursive: true);
            return refused && moved;
        }

        public static bool RamdiskReadOnly()
        {
            try
            {
                File.WriteAllText("/apps/new.txt", "x");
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
