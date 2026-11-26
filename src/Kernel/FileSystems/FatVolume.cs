using System;
using System.Collections.Generic;
using System.Text;
using OsNet.Kernel.Drivers.Storage;

namespace OsNet.Kernel.FileSystems
{
    /// <summary>
    /// A FAT16 or FAT32 volume on a block device (Microsoft's FAT specification, "FAT: General Overview of On-Disk
    /// Format"): BPB, cluster chains, and directories with long file names. Reading here; writing in
    /// FatVolume.Write.cs. One lock serialises all operations on the volume.
    /// </summary>
    internal sealed partial class FatVolume
    {
        private const byte AttributeReadOnly = 0x01;
        private const byte AttributeVolumeId = 0x08;
        private const byte AttributeDirectory = 0x10;
        private const byte AttributeLongName = 0x0F;
        private const byte EntryFree = 0xE5;

        private readonly IBlockDevice _device;
        private readonly bool _fat32;
        private readonly int _bytesPerSector;
        private readonly int _sectorsPerCluster;
        private readonly ulong _fatStart;
        private readonly ulong _dataStart;
        private readonly ulong _rootStart;          // FAT16: the fixed root directory's first sector
        private readonly int _rootSectors;
        private readonly uint _rootCluster;         // FAT32: the root directory's first cluster
        private readonly uint _clusterCount;
        private readonly int _fats;
        private readonly uint _fatSize;
        private readonly ulong _fsInfoSector;       // FAT32: the FSInfo sector, 0 if none
        private readonly byte[] _fatSector;
        private ulong _fatSectorCached = ulong.MaxValue;
        private readonly System.Threading.Lock _lock = new System.Threading.Lock();

        private FatVolume(IBlockDevice device, byte[] boot)
        {
            _device = device;
            _bytesPerSector = BitConverter.ToUInt16(boot, 11);
            _sectorsPerCluster = boot[13];
            int reserved = BitConverter.ToUInt16(boot, 14);
            int fats = boot[16];
            int rootEntries = BitConverter.ToUInt16(boot, 17);
            uint totalSectors = BitConverter.ToUInt16(boot, 19);
            if (totalSectors == 0)
                totalSectors = BitConverter.ToUInt32(boot, 32);
            uint fatSize = BitConverter.ToUInt16(boot, 22);
            if (fatSize == 0)
                fatSize = BitConverter.ToUInt32(boot, 36);
            if (_bytesPerSector != device.SectorSize || _sectorsPerCluster == 0 || fats == 0)
                throw new System.IO.InvalidDataException("FAT: unsupported BPB");

            _rootSectors = (rootEntries * 32 + _bytesPerSector - 1) / _bytesPerSector;
            _fatStart = (ulong)reserved;
            _rootStart = _fatStart + (ulong)fats * fatSize;
            _dataStart = _rootStart + (ulong)_rootSectors;
            _clusterCount = (uint)((totalSectors - _dataStart) / (ulong)_sectorsPerCluster);
            if (_clusterCount < 4085)
                throw new System.IO.InvalidDataException("FAT: FAT12 volumes are not supported");
            _fat32 = _clusterCount >= 65525;
            _rootCluster = _fat32 ? BitConverter.ToUInt32(boot, 44) : 0;
            _fats = fats;
            _fatSize = fatSize;
            ushort fsInfo = _fat32 ? BitConverter.ToUInt16(boot, 48) : (ushort)0;
            _fsInfoSector = fsInfo is 0 or 0xFFFF ? 0UL : fsInfo;
            _fatSector = new byte[_bytesPerSector];
        }

        /// <summary>The FAT volume on <paramref name="device"/> (an unpartitioned disk), or null if it has none.</summary>
        public static FatVolume Mount(IBlockDevice device)
        {
            var boot = new byte[device.SectorSize];
            device.Read(0, boot);
            if (boot[510] != 0x55 || boot[511] != 0xAA || (boot[0] != 0xEB && boot[0] != 0xE9))
                return null;
            return new FatVolume(device, boot);
        }

        public bool IsFat32 => _fat32;
        public int ClusterBytes => _sectorsPerCluster * _bytesPerSector;

        /// <summary>A file or directory: its directory entry's data, and where its entries are.</summary>
        public readonly struct Entry
        {
            public Entry(string name, bool isDirectory, bool isReadOnly, uint firstCluster, uint size, long modifiedUnixSeconds,
                uint directoryCluster, int slotOffset, int slotCount)
            {
                Name = name;
                IsDirectory = isDirectory;
                IsReadOnly = isReadOnly;
                FirstCluster = firstCluster;
                Size = size;
                ModifiedUnixSeconds = modifiedUnixSeconds;
                DirectoryCluster = directoryCluster;
                SlotOffset = slotOffset;
                SlotCount = slotCount;
            }

            public string Name { get; }
            public bool IsDirectory { get; }
            public bool IsReadOnly { get; }
            public uint FirstCluster { get; }
            public uint Size { get; }
            /// <remarks>Unix time, not DateTime: a DateTime in kernel data roots CoreLib's time-zone code (tz files).</remarks>
            public long ModifiedUnixSeconds { get; }
            /// <summary>First cluster of the containing directory (0: FAT16's fixed root).</summary>
            public uint DirectoryCluster { get; }
            /// <summary>Byte offset of the entry's first slot (long-name or short) in its directory.</summary>
            public int SlotOffset { get; }
            /// <summary>Long-name slots plus the short entry; 0 for the root, which has no entry.</summary>
            public int SlotCount { get; }

            public bool IsRoot => SlotCount == 0;
            public int ShortSlotOffset => SlotOffset + (SlotCount - 1) * 32;
        }

        /// <summary>The root directory, as an entry.</summary>
        public Entry Root => new Entry("", isDirectory: true, isReadOnly: false, _rootCluster, 0, 0, 0, 0, 0);

        /// <summary>The entry at a '/'-separated path relative to the root (case-insensitive), or null.</summary>
        public Entry? Find(string path)
        {
            lock (_lock)
            {
                Entry current = Root;
                foreach (string part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!current.IsDirectory)
                        return null;
                    Entry? next = FindChild(current, part);
                    if (next == null)
                        return null;
                    current = next.Value;
                }
                return current;
            }
        }

        private Entry? FindChild(Entry directory, string name)
        {
            foreach (Entry child in ListLocked(directory))
            {
                if (NamesEqual(child.Name, name))
                    return child;
            }
            return null;
        }

        /// <summary>The entries of a directory, without "." and "..", volume labels or deleted entries.</summary>
        public List<Entry> List(Entry directory)
        {
            lock (_lock)
                return ListLocked(directory);
        }

        private List<Entry> ListLocked(Entry directory)
        {
            var entries = new List<Entry>();
            var longName = new char[260];
            int longNameLength = 0;
            int slotStart = -1;
            byte[] data = ReadDirectory(directory.FirstCluster);
            for (int offset = 0; offset + 32 <= data.Length; offset += 32)
            {
                byte first = data[offset];
                if (first == 0)
                    break;
                byte attributes = data[offset + 11];
                if (first == EntryFree)
                {
                    longNameLength = 0;
                    slotStart = -1;
                    continue;
                }
                if (attributes == AttributeLongName)
                {
                    // Long-name entries precede their short entry, last part first; each holds 13 UTF-16 units.
                    int sequence = first & 0x1F;
                    if ((first & 0x40) != 0)
                    {
                        longNameLength = sequence * 13;
                        slotStart = offset;
                    }
                    int position = (sequence - 1) * 13;
                    ReadOnlySpan<byte> fields = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];
                    for (int i = 0; i < 13 && position + i < longName.Length; i++)
                    {
                        char c = (char)BitConverter.ToUInt16(data, offset + fields[i]);
                        if (c == 0 && position + i < longNameLength)
                            longNameLength = position + i;
                        longName[position + i] = c;
                    }
                    continue;
                }
                if ((attributes & AttributeVolumeId) != 0)
                {
                    longNameLength = 0;
                    slotStart = -1;
                    continue;
                }
                bool hasLongName = longNameLength != 0 && slotStart >= 0;
                string name = hasLongName ? new string(longName, 0, longNameLength) : ShortName(data, offset);
                int firstSlot = hasLongName ? slotStart : offset;
                longNameLength = 0;
                slotStart = -1;
                if (name == "." || name == "..")
                    continue;
                uint cluster = (uint)BitConverter.ToUInt16(data, offset + 26) | (uint)BitConverter.ToUInt16(data, offset + 20) << 16;
                entries.Add(new Entry(name, (attributes & AttributeDirectory) != 0, (attributes & AttributeReadOnly) != 0,
                    cluster, BitConverter.ToUInt32(data, offset + 28), Timestamp(data, offset + 24, offset + 22),
                    directory.FirstCluster, firstSlot, (offset - firstSlot) / 32 + 1));
            }
            return entries;
        }

        /// <summary>Reads up to <c>destination.Length</c> bytes of a file from <paramref name="position"/>; returns the count read.</summary>
        public int Read(Entry file, long position, Span<byte> destination)
        {
            lock (_lock)
                return ReadLocked(file, position, destination);
        }

        private int ReadLocked(Entry file, long position, Span<byte> destination)
        {
            if (position >= file.Size)
                return 0;
            int total = (int)Math.Min(destination.Length, file.Size - position);
            int clusterBytes = ClusterBytes;
            uint cluster = file.FirstCluster;
            for (long skip = position / clusterBytes; skip > 0 && !IsEndOfChain(cluster); skip--)
                cluster = NextCluster(cluster);
            int offsetInCluster = (int)(position % clusterBytes);
            byte[] buffer = new byte[clusterBytes];
            int done = 0;
            while (done < total && !IsEndOfChain(cluster))
            {
                _device.Read(ClusterSector(cluster), buffer);
                int chunk = Math.Min(clusterBytes - offsetInCluster, total - done);
                buffer.AsSpan(offsetInCluster, chunk).CopyTo(destination.Slice(done));
                done += chunk;
                offsetInCluster = 0;
                cluster = NextCluster(cluster);
            }
            return done;
        }

        /// <summary>A directory's contents: FAT16's fixed root when <paramref name="firstCluster"/> is 0, else its cluster chain.</summary>
        private byte[] ReadDirectory(uint firstCluster)
        {
            if (!_fat32 && firstCluster == 0)
            {
                var root = new byte[_rootSectors * _bytesPerSector];
                _device.Read(_rootStart, root);
                return root;
            }
            var chain = new List<byte>();
            byte[] buffer = new byte[ClusterBytes];
            for (uint cluster = firstCluster; !IsEndOfChain(cluster); cluster = NextCluster(cluster))
            {
                _device.Read(ClusterSector(cluster), buffer);
                chain.AddRange(buffer);
            }
            return chain.ToArray();
        }

        private ulong ClusterSector(uint cluster) => _dataStart + (ulong)(cluster - 2) * (ulong)_sectorsPerCluster;

        private bool IsEndOfChain(uint cluster) => cluster < 2 || cluster >= (_fat32 ? 0x0FFF_FFF8u : 0xFFF8u) || cluster - 2 >= _clusterCount;

        private uint NextCluster(uint cluster)
        {
            ulong byteOffset = (ulong)cluster * (_fat32 ? 4UL : 2UL);
            ulong sector = _fatStart + byteOffset / (ulong)_bytesPerSector;
            int offset = (int)(byteOffset % (ulong)_bytesPerSector);
            if (sector != _fatSectorCached)
            {
                _device.Read(sector, _fatSector);
                _fatSectorCached = sector;
            }
            return _fat32 ? BitConverter.ToUInt32(_fatSector, offset) & 0x0FFF_FFFF : BitConverter.ToUInt16(_fatSector, offset);
        }

        /// <summary>
        /// Case-insensitive for ASCII letters, exact otherwise. (CoreLib's OrdinalIgnoreCase would initialise
        /// globalization, which the kernel world does not carry.)
        /// </summary>
        public static bool NamesEqual(string a, string b)
        {
            if (a.Length != b.Length)
                return false;
            for (int i = 0; i < a.Length; i++)
            {
                char x = a[i], y = b[i];
                if (x == y)
                    continue;
                if ((uint)((x | 0x20) - 'a') > 'z' - 'a' || (x | 0x20) != (y | 0x20))
                    return false;
            }
            return true;
        }

        /// <summary>An 8.3 name; byte 12 bits 3 and 4 (Windows NT) mean the base name or extension is lower case.</summary>
        private static string ShortName(byte[] data, int offset)
        {
            bool lowerBase = (data[offset + 12] & 0x08) != 0;
            bool lowerExtension = (data[offset + 12] & 0x10) != 0;
            var name = new StringBuilder();
            for (int i = 0; i < 8 && data[offset + i] != ' '; i++)
                name.Append(Fold((char)data[offset + i], lowerBase));
            if (data[offset + 8] != ' ')
            {
                name.Append('.');
                for (int i = 8; i < 11 && data[offset + i] != ' '; i++)
                    name.Append(Fold((char)data[offset + i], lowerExtension));
            }
            return name.ToString();

            static char Fold(char c, bool lower) => lower && c >= 'A' && c <= 'Z' ? (char)(c + 32) : c;
        }

        /// <summary>FAT date and time (local time, 2-second resolution), taken as UTC, in Unix seconds; 0 if invalid.</summary>
        private static long Timestamp(byte[] data, int dateOffset, int timeOffset)
        {
            ushort date = BitConverter.ToUInt16(data, dateOffset);
            ushort time = BitConverter.ToUInt16(data, timeOffset);
            int year = 1980 + (date >> 9), month = (date >> 5) & 0xF, day = date & 0x1F;
            if (month < 1 || month > 12 || day < 1 || day > 31)
                return 0;
            return DaysFromCivil(year, month, day) * 86400L + (time >> 11) * 3600L + ((time >> 5) & 0x3F) * 60L + (time & 0x1F) * 2L;
        }

        /// <summary>Days since 1970-01-01 of a proleptic Gregorian date (H. Hinnant's days_from_civil).</summary>
        private static long DaysFromCivil(int year, int month, int day)
        {
            year -= month <= 2 ? 1 : 0;
            int era = (year >= 0 ? year : year - 399) / 400;
            int yearOfEra = year - era * 400;
            int dayOfYear = (153 * (month + (month > 2 ? -3 : 9)) + 2) / 5 + day - 1;
            int dayOfEra = yearOfEra * 365 + yearOfEra / 4 - yearOfEra / 100 + dayOfYear;
            return era * 146097L + dayOfEra - 719468;
        }
    }
}
