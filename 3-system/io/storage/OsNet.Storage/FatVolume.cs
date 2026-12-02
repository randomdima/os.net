using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using OsNet.Devices;

namespace OsNet.Storage
{
    /// <summary>
    /// A FAT16 or FAT32 volume on a block device (Microsoft's FAT specification, "FAT: General Overview of On-Disk
    /// Format"): BPB, cluster chains, and directories with long file names. Reading here; writing in
    /// FatVolume.Write.cs. One lock serialises all operations on the volume.
    /// </summary>
    /// <remarks>
    /// The FAT and the directories' bytes are cached for the volume's life and written through, so the volume must be its
    /// device's only writer while mounted: a second volume over the same device sees the disk as of each operation's end,
    /// but neither sees what the other writes.
    /// </remarks>
    public sealed partial class FatVolume
    {
        private const byte AttributeReadOnly = 0x01;
        private const byte AttributeVolumeId = 0x08;
        private const byte AttributeDirectory = 0x10;
        private const byte AttributeLongName = 0x0F;
        private const byte EntryFree = 0xE5;

        private readonly IBlockDevice _device;
        private readonly TimeProvider _clock;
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
        /// <summary>
        /// The first FAT's sectors by index, each read once on first use and kept for the volume's life (at most the FAT's
        /// size: 4 bytes a cluster on FAT32). Walking a chain or searching for a free cluster then costs no device request;
        /// with one cached sector, a directory's scattered chain and a file's growing tail took turns evicting each other.
        /// </summary>
        private readonly byte[][] _fatSectors;
        /// <summary>Indexes into <see cref="_fatSectors"/> changed since the last <see cref="FlushFat"/>, and the same as flags.</summary>
        private readonly List<uint> _dirtyFatSectors = new List<uint>();
        private readonly bool[] _fatSectorDirty;
        private readonly byte[] _clusterBuffer;
        /// <summary>Parsed directories by first cluster; dropped whenever the directory's bytes change.</summary>
        private readonly Dictionary<uint, List<Entry>> _directories = new Dictionary<uint, List<Entry>>();
        /// <summary>
        /// Directories' bytes by first cluster, as on the disk: changes are written through (<see cref="WriteDirectoryBytes"/>),
        /// so creating or renaming a file reads its directory once rather than at every lookup, name check and slot search.
        /// </summary>
        private readonly Dictionary<uint, byte[]> _directoryBytes = new Dictionary<uint, byte[]>();
        private readonly Lock _lock = new Lock();

        private FatVolume(IBlockDevice device, byte[] boot, TimeProvider clock)
        {
            _device = device;
            _clock = clock;
            _bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(11));
            _sectorsPerCluster = boot[13];
            int reserved = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(14));
            int fats = boot[16];
            int rootEntries = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(17));
            uint totalSectors = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(19));
            if (totalSectors == 0)
                totalSectors = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(32));
            uint fatSize = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(22));
            if (fatSize == 0)
                fatSize = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(36));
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
            _rootCluster = _fat32 ? BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(44)) : 0;
            _fats = fats;
            _fatSize = fatSize;
            ushort fsInfo = _fat32 ? BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(48)) : (ushort)0;
            _fsInfoSector = fsInfo is 0 or 0xFFFF ? 0UL : fsInfo;
            _fatSectors = new byte[fatSize][];
            _fatSectorDirty = new bool[fatSize];
            _nextFreeCluster = FsInfoNextFree();
            _clusterBuffer = new byte[ClusterBytes];
        }

        /// <summary>The FAT volume on <paramref name="device"/> (an unpartitioned disk), or null if it has none.</summary>
        /// <param name="clock">Timestamps for changes; the system clock by default.</param>
        public static FatVolume Mount(IBlockDevice device, TimeProvider clock = null)
        {
            var boot = new byte[device.SectorSize];
            device.Read(0, boot);
            if (boot[510] != 0x55 || boot[511] != 0xAA || (boot[0] != 0xEB && boot[0] != 0xE9))
                return null;
            return new FatVolume(device, boot, clock ?? TimeProvider.System);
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

        /// <summary>
        /// Where a reader or writer last was in a file's cluster chain, so the next sequential access continues from there
        /// instead of walking the chain from its start. Valid for one chain: reset it when the chain is cut short.
        /// </summary>
        public sealed class ChainCursor
        {
            internal uint FirstCluster;
            internal long Index = -1;
            internal uint Cluster;

            public void Reset() => Index = -1;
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
                    Entry? next = FindChildLocked(current, part);
                    if (next == null)
                        return null;
                    current = next.Value;
                }
                return current;
            }
        }

        /// <summary>The entry named <paramref name="name"/> (case-insensitive) in <paramref name="directory"/>, or null.</summary>
        public Entry? FindChild(Entry directory, string name)
        {
            lock (_lock)
                return FindChildLocked(directory, name);
        }

        private Entry? FindChildLocked(Entry directory, string name)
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
                return new List<Entry>(ListLocked(directory));
        }

        /// <remarks>The list is shared with the cache: callers must not change it.</remarks>
        private List<Entry> ListLocked(Entry directory)
        {
            if (_directories.TryGetValue(directory.FirstCluster, out List<Entry> cached))
                return cached;
            var entries = new List<Entry>();
            var longName = new char[260];
            int longNameLength = 0;
            int slotStart = -1;
            byte[] data = ReadDirectory(directory.FirstCluster);
            ReadOnlySpan<byte> fields = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];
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
                    for (int i = 0; i < 13 && position + i < longName.Length; i++)
                    {
                        char c = (char)BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + fields[i]));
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
                uint cluster = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 26))
                    | (uint)BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 20)) << 16;
                entries.Add(new Entry(name, (attributes & AttributeDirectory) != 0, (attributes & AttributeReadOnly) != 0,
                    cluster, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 28)), Timestamp(data, offset + 24, offset + 22),
                    directory.FirstCluster, firstSlot, (offset - firstSlot) / 32 + 1));
            }
            _directories[directory.FirstCluster] = entries;
            return entries;
        }

        /// <summary>Reads up to <c>destination.Length</c> bytes of a file from <paramref name="position"/>; returns the count read.</summary>
        /// <param name="cursor">The reader's place in the chain, kept across calls; null to walk from the start.</param>
        public int Read(Entry file, long position, Span<byte> destination, ChainCursor cursor = null)
        {
            lock (_lock)
                return ReadLocked(file, position, destination, cursor ?? new ChainCursor());
        }

        /// <remarks>Whole clusters go straight into <paramref name="destination"/>, one device request per run of adjacent clusters.</remarks>
        private int ReadLocked(Entry file, long position, Span<byte> destination, ChainCursor cursor)
        {
            if (position >= file.Size)
                return 0;
            int total = (int)Math.Min(destination.Length, file.Size - position);
            int clusterBytes = ClusterBytes;
            long index = position / clusterBytes;
            uint cluster = Seek(file.FirstCluster, index, cursor);
            int offsetInCluster = (int)(position % clusterBytes);
            int done = 0;
            while (done < total && !IsEndOfChain(cluster))
            {
                if (offsetInCluster == 0 && total - done >= clusterBytes)
                {
                    int run = 1;
                    uint next = NextCluster(cluster);
                    while (next == cluster + (uint)run && (run + 1) * (long)clusterBytes <= total - done)
                    {
                        run++;
                        next = NextCluster(next);
                    }
                    _device.Read(ClusterSector(cluster), destination.Slice(done, run * clusterBytes));
                    done += run * clusterBytes;
                    index += run;
                    cluster = next;
                }
                else
                {
                    _device.Read(ClusterSector(cluster), _clusterBuffer);
                    int chunk = Math.Min(clusterBytes - offsetInCluster, total - done);
                    _clusterBuffer.AsSpan(offsetInCluster, chunk).CopyTo(destination.Slice(done));
                    done += chunk;
                    offsetInCluster = 0;
                    index++;
                    cluster = NextCluster(cluster);
                }
                Remember(cursor, file.FirstCluster, index, cluster);
            }
            return done;
        }

        /// <summary>The cluster at <paramref name="index"/> in the chain from <paramref name="firstCluster"/>, starting from the cursor when it is not past it.</summary>
        private uint Seek(uint firstCluster, long index, ChainCursor cursor)
        {
            long at = 0;
            uint cluster = firstCluster;
            if (cursor.Index >= 0 && cursor.FirstCluster == firstCluster && cursor.Index <= index)
            {
                at = cursor.Index;
                cluster = cursor.Cluster;
            }
            for (; at < index && !IsEndOfChain(cluster); at++)
                cluster = NextCluster(cluster);
            Remember(cursor, firstCluster, at, cluster);
            return cluster;
        }

        private void Remember(ChainCursor cursor, uint firstCluster, long index, uint cluster)
        {
            if (IsEndOfChain(cluster))
                return;
            cursor.FirstCluster = firstCluster;
            cursor.Index = index;
            cursor.Cluster = cluster;
        }

        /// <summary>A directory's contents: FAT16's fixed root when <paramref name="firstCluster"/> is 0, else its cluster chain.</summary>
        /// <remarks>The array is the cache's: callers must not change it.</remarks>
        private byte[] ReadDirectory(uint firstCluster)
        {
            if (_directoryBytes.TryGetValue(firstCluster, out byte[] cached))
                return cached;
            byte[] data;
            if (!_fat32 && firstCluster == 0)
            {
                data = new byte[_rootSectors * _bytesPerSector];
                _device.Read(_rootStart, data);
            }
            else
            {
                int clusters = 0;
                for (uint cluster = firstCluster; !IsEndOfChain(cluster); cluster = NextCluster(cluster))
                    clusters++;
                data = new byte[clusters * ClusterBytes];
                int offset = 0;
                for (uint cluster = firstCluster; !IsEndOfChain(cluster); cluster = NextCluster(cluster), offset += ClusterBytes)
                    _device.Read(ClusterSector(cluster), data.AsSpan(offset, ClusterBytes));
            }
            _directoryBytes[firstCluster] = data;
            return data;
        }

        private ulong ClusterSector(uint cluster) => _dataStart + (ulong)(cluster - 2) * (ulong)_sectorsPerCluster;

        private bool IsEndOfChain(uint cluster) => cluster < 2 || cluster >= (_fat32 ? 0x0FFF_FFF8u : 0xFFF8u) || cluster - 2 >= _clusterCount;

        private uint NextCluster(uint cluster)
        {
            Span<byte> entry = FatEntry(cluster);
            return _fat32 ? BinaryPrimitives.ReadUInt32LittleEndian(entry) & 0x0FFF_FFFF : BinaryPrimitives.ReadUInt16LittleEndian(entry);
        }

        /// <summary>The cached bytes of <paramref name="cluster"/>'s entry in the first FAT.</summary>
        private Span<byte> FatEntry(uint cluster)
        {
            int entryBytes = _fat32 ? 4 : 2;
            int offset = (int)((ulong)cluster * (ulong)entryBytes % (ulong)_bytesPerSector);
            return FatSector(FatSectorIndex(cluster)).AsSpan(offset, entryBytes);
        }

        private uint FatSectorIndex(uint cluster) => (uint)((ulong)cluster * (_fat32 ? 4UL : 2UL) / (ulong)_bytesPerSector);

        /// <summary>Sector <paramref name="index"/> of the first FAT, read on first use.</summary>
        private byte[] FatSector(uint index)
        {
            byte[] sector = _fatSectors[index];
            if (sector == null)
            {
                sector = new byte[_bytesPerSector];
                _device.Read(_fatStart + index, sector);
                _fatSectors[index] = sector;
            }
            return sector;
        }

        /// <summary>Case-insensitive for ASCII letters, exact otherwise, as names compare on the disk.</summary>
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
            ushort date = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(dateOffset));
            ushort time = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(timeOffset));
            int year = 1980 + (date >> 9), month = (date >> 5) & 0xF, day = date & 0x1F;
            if (month < 1 || month > 12 || day < 1 || day > 31)
                return 0;
            return new DateTimeOffset(year, month, Math.Min(day, DateTime.DaysInMonth(year, month)), 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds()
                + (time >> 11) * 3600L + ((time >> 5) & 0x3F) * 60L + (time & 0x1F) * 2L;
        }
    }
}
