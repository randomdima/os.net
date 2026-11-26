using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace OsNet.Kernel.FileSystems
{
    /// <summary>
    /// Writing: cluster allocation in every FAT copy, file data, directory entries with long names, and directory
    /// growth. Each change is written through at once; there is no cache to flush.
    /// </summary>
    /// <remarks>
    /// Failures throw <see cref="FatException"/> with the PAL errno the file ABI reports. Writes are not journalled: a
    /// crash in the middle of one can leave lost clusters, as with any FAT driver.
    /// </remarks>
    internal sealed partial class FatVolume
    {
        private const byte AttributeArchive = 0x20;
        private const uint FreeCluster = 0;
        private const int SlotBytes = 32;
        private const int MaxNameLength = 255;

        private uint _nextFreeHint = 2;
        private bool _fsInfoInvalidated;

        /// <summary>An operation the volume refuses, with the errno the file ABI reports.</summary>
        public sealed class FatException : IOException
        {
            public FatException(int errno, string message) : base(message) => Errno = errno;
            public int Errno { get; }
        }

        private uint EndOfChain => _fat32 ? 0x0FFF_FFFFu : 0xFFFFu;

        /// <summary>Creates an empty file or directory named <paramref name="name"/> in <paramref name="directory"/>.</summary>
        public Entry Create(Entry directory, string name, bool isDirectory)
        {
            lock (_lock)
            {
                ValidateName(name);
                if (FindChild(directory, name) != null)
                    throw new FatException(FileSystems.Errno.EEXIST, "FAT: '" + name + "' exists");

                byte[] shortName = ShortNameFor(directory, name, out byte caseFlags, out bool needsLongName);
                int longSlots = needsLongName ? (name.Length + 12) / 13 : 0;
                int slotOffset = FindFreeSlots(directory.FirstCluster, longSlots + 1);

                uint firstCluster = 0;
                if (isDirectory)
                {
                    firstCluster = AllocateCluster(0, zero: true);
                    var dots = new byte[2 * SlotBytes];
                    WriteShortEntry(dots, 0, Encoding.ASCII.GetBytes(".          "), AttributeDirectory, 0, firstCluster, 0);
                    uint parent = directory.IsRoot ? 0 : directory.FirstCluster;   // ".." of a root child is 0
                    WriteShortEntry(dots, SlotBytes, Encoding.ASCII.GetBytes("..         "), AttributeDirectory, 0, parent, 0);
                    _device.Write(ClusterSector(firstCluster), PadToCluster(dots));
                }

                var slots = new byte[(longSlots + 1) * SlotBytes];
                byte checksum = ShortNameChecksum(shortName);
                for (int i = 0; i < longSlots; i++)
                {
                    int sequence = longSlots - i;
                    WriteLongNameSlot(slots, i * SlotBytes, name, sequence, last: i == 0, checksum);
                }
                WriteShortEntry(slots, longSlots * SlotBytes, shortName, isDirectory ? AttributeDirectory : AttributeArchive,
                    caseFlags, firstCluster, 0);
                WriteDirectoryBytes(directory.FirstCluster, slotOffset, slots);
                return new Entry(name, isDirectory, isReadOnly: false, firstCluster, 0, UnixNow(), directory.FirstCluster,
                    slotOffset, longSlots + 1);
            }
        }

        /// <summary>Writes <paramref name="data"/> at <paramref name="position"/>, growing the file; returns the updated entry.</summary>
        public Entry Write(Entry file, long position, ReadOnlySpan<byte> data)
        {
            lock (_lock)
            {
                if (file.IsDirectory)
                    throw new FatException(FileSystems.Errno.EISDIR, "FAT: is a directory");
                long end = position + data.Length;
                if (end > uint.MaxValue)
                    throw new FatException(FileSystems.Errno.EFBIG, "FAT: files are limited to 4 GiB");
                if (data.Length == 0)
                    return file;
                if (position > file.Size)
                    file = WriteLocked(file, file.Size, new byte[position - file.Size]);     // the gap reads as zeros
                return WriteLocked(file, position, data);
            }
        }

        /// <summary>Truncates or zero-extends a file to <paramref name="length"/> bytes.</summary>
        public Entry SetLength(Entry file, long length)
        {
            lock (_lock)
            {
                if (file.IsDirectory)
                    throw new FatException(FileSystems.Errno.EISDIR, "FAT: is a directory");
                if (length > uint.MaxValue)
                    throw new FatException(FileSystems.Errno.EFBIG, "FAT: files are limited to 4 GiB");
                if (length > file.Size)
                    return WriteLocked(file, file.Size, new byte[length - file.Size]);
                if (length == file.Size)
                    return file;

                long keep = (length + ClusterBytes - 1) / ClusterBytes;
                uint first = file.FirstCluster;
                if (keep == 0)
                {
                    FreeChain(first);
                    first = 0;
                }
                else
                {
                    uint last = first;
                    for (long i = 1; i < keep; i++)
                        last = NextCluster(last);
                    uint rest = NextCluster(last);
                    SetFat(last, EndOfChain);
                    FreeChain(rest);
                }
                return UpdateEntry(file, first, (uint)length);
            }
        }

        /// <summary>
        /// Moves <paramref name="entry"/> into <paramref name="directory"/> as <paramref name="name"/> (POSIX rename): an
        /// existing file of that name is replaced, as is an empty directory when moving a directory. The data stays where
        /// it is; only directory slots change (and a moved directory's "..").
        /// </summary>
        public Entry Move(Entry entry, Entry directory, string name)
        {
            lock (_lock)
            {
                ValidateName(name);
                if (entry.IsRoot)
                    throw new FatException(FileSystems.Errno.EINVAL, "FAT: the root cannot be moved");
                if (entry.IsDirectory && IsSameOrInside(directory, entry))
                    throw new FatException(FileSystems.Errno.EINVAL, "FAT: a directory cannot move into itself");

                (ulong sector, int offset) = Locate(entry.DirectoryCluster, entry.ShortSlotOffset);
                var original = new byte[_bytesPerSector];
                _device.Read(sector, original);
                byte attributes = original[offset + 11];

                // An existing target is replaced, unless it is the entry itself (a change of case only).
                Entry? existing = FindChild(directory, name);
                if (existing.HasValue && !(existing.Value.DirectoryCluster == entry.DirectoryCluster && existing.Value.SlotOffset == entry.SlotOffset))
                {
                    Entry target = existing.Value;
                    if (target.IsDirectory != entry.IsDirectory)
                        throw new FatException(entry.IsDirectory ? FileSystems.Errno.ENOTDIR : FileSystems.Errno.EISDIR, "FAT: type mismatch");
                    if (target.IsDirectory && ListLocked(target).Count != 0)
                        throw new FatException(FileSystems.Errno.ENOTEMPTY, "FAT: directory not empty");
                    FreeChain(target.FirstCluster);
                    FreeSlots(target);
                }
                FreeSlots(entry);

                byte[] shortName = ShortNameFor(directory, name, out byte caseFlags, out bool needsLongName);
                int longSlots = needsLongName ? (name.Length + 12) / 13 : 0;
                int slotOffset = FindFreeSlots(directory.FirstCluster, longSlots + 1);
                var slots = new byte[(longSlots + 1) * SlotBytes];
                byte checksum = ShortNameChecksum(shortName);
                for (int i = 0; i < longSlots; i++)
                    WriteLongNameSlot(slots, i * SlotBytes, name, longSlots - i, last: i == 0, checksum);
                WriteShortEntry(slots, longSlots * SlotBytes, shortName, attributes, caseFlags, entry.FirstCluster, entry.IsDirectory ? 0 : entry.Size);
                WriteDirectoryBytes(directory.FirstCluster, slotOffset, slots);

                if (entry.IsDirectory && directory.FirstCluster != entry.DirectoryCluster)
                {
                    var dotDot = new byte[SlotBytes];
                    WriteShortEntry(dotDot, 0, Encoding.ASCII.GetBytes("..         "), AttributeDirectory, 0, directory.IsRoot ? 0 : directory.FirstCluster, 0);
                    WriteDirectoryBytes(entry.FirstCluster, SlotBytes, dotDot);
                }
                return new Entry(name, entry.IsDirectory, entry.IsReadOnly, entry.FirstCluster, entry.Size, UnixNow(), directory.FirstCluster,
                    slotOffset, longSlots + 1);
            }
        }

        /// <summary>Whether <paramref name="directory"/> is <paramref name="ancestor"/> or inside it (walking "..").</summary>
        private bool IsSameOrInside(Entry directory, Entry ancestor)
        {
            uint cluster = directory.IsRoot && !_fat32 ? 0 : directory.FirstCluster;
            for (int depth = 0; depth < 256; depth++)
            {
                if (cluster == ancestor.FirstCluster)
                    return true;
                if (cluster == 0 || cluster == _rootCluster)
                    return false;
                byte[] data = ReadDirectory(cluster);
                cluster = (uint)BitConverter.ToUInt16(data, SlotBytes + 26) | (uint)BitConverter.ToUInt16(data, SlotBytes + 20) << 16;
                if (cluster == 0)
                    cluster = _fat32 ? _rootCluster : 0;
            }
            return false;
        }

        private void FreeSlots(Entry entry)
        {
            var freed = new byte[1] { EntryFree };
            for (int slot = 0; slot < entry.SlotCount; slot++)
                WriteDirectoryBytes(entry.DirectoryCluster, entry.SlotOffset + slot * SlotBytes, freed);
        }

        /// <summary>Removes a file, or an empty directory, and frees its clusters.</summary>
        public void Delete(Entry entry)
        {
            lock (_lock)
            {
                if (entry.IsRoot)
                    throw new FatException(FileSystems.Errno.EACCES, "FAT: the root cannot be removed");
                if (entry.IsDirectory && ListLocked(entry).Count != 0)
                    throw new FatException(FileSystems.Errno.ENOTEMPTY, "FAT: directory not empty");
                FreeChain(entry.FirstCluster);
                FreeSlots(entry);
            }
        }

        private Entry WriteLocked(Entry file, long position, ReadOnlySpan<byte> data)
        {
            int clusterBytes = ClusterBytes;
            long end = position + data.Length;
            long needed = (end + clusterBytes - 1) / clusterBytes;
            var chain = new List<uint>();
            for (uint cluster = file.FirstCluster; !IsEndOfChain(cluster); cluster = NextCluster(cluster))
                chain.Add(cluster);
            uint first = file.FirstCluster;
            while (chain.Count < needed)
            {
                uint added = AllocateCluster(chain.Count == 0 ? 0 : chain[chain.Count - 1], zero: true);
                if (chain.Count == 0)
                    first = added;
                chain.Add(added);
            }

            byte[] buffer = new byte[clusterBytes];
            int done = 0;
            while (done < data.Length)
            {
                long at = position + done;
                uint cluster = chain[(int)(at / clusterBytes)];
                int offset = (int)(at % clusterBytes);
                int chunk = Math.Min(clusterBytes - offset, data.Length - done);
                if (chunk != clusterBytes)
                    _device.Read(ClusterSector(cluster), buffer);
                data.Slice(done, chunk).CopyTo(buffer.AsSpan(offset));
                _device.Write(ClusterSector(cluster), buffer);
                done += chunk;
            }
            return UpdateEntry(file, first, (uint)Math.Max(file.Size, end));
        }

        /// <summary>Rewrites the short entry's first cluster, size and modification time.</summary>
        private Entry UpdateEntry(Entry file, uint firstCluster, uint size)
        {
            (ulong sector, int offset) = Locate(file.DirectoryCluster, file.ShortSlotOffset);
            var bytes = new byte[_bytesPerSector];
            _device.Read(sector, bytes);
            (ushort date, ushort time) = FatNow();
            BitConverter.TryWriteBytes(bytes.AsSpan(offset + 20), (ushort)(firstCluster >> 16));
            BitConverter.TryWriteBytes(bytes.AsSpan(offset + 26), (ushort)firstCluster);
            BitConverter.TryWriteBytes(bytes.AsSpan(offset + 28), size);
            BitConverter.TryWriteBytes(bytes.AsSpan(offset + 22), time);
            BitConverter.TryWriteBytes(bytes.AsSpan(offset + 24), date);
            BitConverter.TryWriteBytes(bytes.AsSpan(offset + 18), date);          // last access date
            _device.Write(sector, bytes);
            return new Entry(file.Name, file.IsDirectory, file.IsReadOnly, firstCluster, size, UnixNow(), file.DirectoryCluster,
                file.SlotOffset, file.SlotCount);
        }

        // ---- clusters ----

        private void SetFat(uint cluster, uint value)
        {
            InvalidateFsInfo();
            ulong byteOffset = (ulong)cluster * (_fat32 ? 4UL : 2UL);
            int offset = (int)(byteOffset % (ulong)_bytesPerSector);
            var bytes = new byte[_bytesPerSector];
            for (int copy = 0; copy < _fats; copy++)
            {
                ulong sector = _fatStart + (ulong)copy * _fatSize + byteOffset / (ulong)_bytesPerSector;
                _device.Read(sector, bytes);
                if (_fat32)
                {
                    uint reserved = BitConverter.ToUInt32(bytes, offset) & 0xF000_0000;     // the top 4 bits are not ours
                    BitConverter.TryWriteBytes(bytes.AsSpan(offset), reserved | (value & 0x0FFF_FFFF));
                }
                else
                {
                    BitConverter.TryWriteBytes(bytes.AsSpan(offset), (ushort)value);
                }
                _device.Write(sector, bytes);
            }
            _fatSectorCached = ulong.MaxValue;
        }

        /// <summary>Takes a free cluster, ends the chain there, and links it after <paramref name="previous"/> (0: none).</summary>
        private uint AllocateCluster(uint previous, bool zero)
        {
            for (uint scanned = 0; scanned < _clusterCount; scanned++)
            {
                uint candidate = 2 + (_nextFreeHint - 2 + scanned) % _clusterCount;
                if (NextCluster(candidate) != FreeCluster)
                    continue;
                SetFat(candidate, EndOfChain);
                if (previous != 0)
                    SetFat(previous, candidate);
                _nextFreeHint = candidate + 1;
                if (zero)
                    _device.Write(ClusterSector(candidate), new byte[ClusterBytes]);
                return candidate;
            }
            throw new FatException(FileSystems.Errno.ENOSPC, "FAT: no free clusters");
        }

        private void FreeChain(uint first)
        {
            for (uint cluster = first; !IsEndOfChain(cluster);)
            {
                uint next = NextCluster(cluster);
                SetFat(cluster, FreeCluster);
                if (cluster < _nextFreeHint)
                    _nextFreeHint = cluster;
                cluster = next;
            }
        }

        /// <summary>FAT32's FSInfo free-cluster count and hint become "unknown" before the first change, so they are never stale.</summary>
        private void InvalidateFsInfo()
        {
            if (_fsInfoInvalidated || _fsInfoSector == 0)
                return;
            _fsInfoInvalidated = true;
            var bytes = new byte[_bytesPerSector];
            _device.Read(_fsInfoSector, bytes);
            if (BitConverter.ToUInt32(bytes, 0) != 0x4161_5252)          // "RRaA"
                return;
            BitConverter.TryWriteBytes(bytes.AsSpan(488), uint.MaxValue);
            BitConverter.TryWriteBytes(bytes.AsSpan(492), uint.MaxValue);
            _device.Write(_fsInfoSector, bytes);
        }

        // ---- directory slots ----

        /// <summary>Sector and offset of byte <paramref name="offset"/> of a directory's contents.</summary>
        private (ulong Sector, int Offset) Locate(uint directoryCluster, int offset)
        {
            if (!_fat32 && directoryCluster == 0)
                return (_rootStart + (ulong)(offset / _bytesPerSector), offset % _bytesPerSector);
            uint cluster = directoryCluster;
            for (int skip = offset / ClusterBytes; skip > 0; skip--)
                cluster = NextCluster(cluster);
            int inCluster = offset % ClusterBytes;
            return (ClusterSector(cluster) + (ulong)(inCluster / _bytesPerSector), inCluster % _bytesPerSector);
        }

        private void WriteDirectoryBytes(uint directoryCluster, int offset, ReadOnlySpan<byte> bytes)
        {
            var sectorBytes = new byte[_bytesPerSector];
            int done = 0;
            while (done < bytes.Length)
            {
                (ulong sector, int inSector) = Locate(directoryCluster, offset + done);
                int chunk = Math.Min(_bytesPerSector - inSector, bytes.Length - done);
                _device.Read(sector, sectorBytes);
                bytes.Slice(done, chunk).CopyTo(sectorBytes.AsSpan(inSector));
                _device.Write(sector, sectorBytes);
                done += chunk;
            }
        }

        /// <summary>The offset of <paramref name="count"/> consecutive free slots, growing the directory if needed.</summary>
        private int FindFreeSlots(uint directoryCluster, int count)
        {
            byte[] data = ReadDirectory(directoryCluster);
            int run = 0;
            for (int offset = 0; offset + SlotBytes <= data.Length; offset += SlotBytes)
            {
                byte first = data[offset];
                if (first == 0)
                {
                    // Every slot from here on is free.
                    if ((data.Length - offset) / SlotBytes >= count - run)
                        return offset - run * SlotBytes;
                    break;
                }
                run = first == EntryFree ? run + 1 : 0;
                if (run == count)
                    return offset - (count - 1) * SlotBytes;
            }
            if (!_fat32 && directoryCluster == 0)
                throw new FatException(FileSystems.Errno.ENOSPC, "FAT: the root directory is full");
            uint last = directoryCluster;
            for (uint next = NextCluster(last); !IsEndOfChain(next); next = NextCluster(next))
                last = next;
            int grown = data.Length;
            for (int added = 0; added * ClusterBytes < count * SlotBytes; added++)
                last = AllocateCluster(last, zero: true);
            // A free run that reached the old end continues into the new clusters.
            int trailingFree = 0;
            for (int offset = data.Length - SlotBytes; offset >= 0 && (data[offset] == EntryFree || data[offset] == 0); offset -= SlotBytes)
                trailingFree++;
            return grown - Math.Min(trailingFree, count - 1) * SlotBytes;
        }

        private static void WriteShortEntry(byte[] slots, int offset, byte[] name11, byte attributes, byte caseFlags, uint firstCluster, uint size)
        {
            name11.AsSpan(0, 11).CopyTo(slots.AsSpan(offset));
            slots[offset + 11] = attributes;
            slots[offset + 12] = caseFlags;
            (ushort date, ushort time) = FatNow();
            BitConverter.TryWriteBytes(slots.AsSpan(offset + 14), time);          // creation
            BitConverter.TryWriteBytes(slots.AsSpan(offset + 16), date);
            BitConverter.TryWriteBytes(slots.AsSpan(offset + 18), date);          // last access
            BitConverter.TryWriteBytes(slots.AsSpan(offset + 20), (ushort)(firstCluster >> 16));
            BitConverter.TryWriteBytes(slots.AsSpan(offset + 22), time);          // modification
            BitConverter.TryWriteBytes(slots.AsSpan(offset + 24), date);
            BitConverter.TryWriteBytes(slots.AsSpan(offset + 26), (ushort)firstCluster);
            BitConverter.TryWriteBytes(slots.AsSpan(offset + 28), size);
        }

        /// <summary>One long-name slot: 13 UTF-16 units of the name, then a NUL and 0xFFFF padding.</summary>
        private static void WriteLongNameSlot(byte[] slots, int offset, string name, int sequence, bool last, byte checksum)
        {
            ReadOnlySpan<byte> fields = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];
            slots[offset] = (byte)(sequence | (last ? 0x40 : 0));
            slots[offset + 11] = AttributeLongName;
            slots[offset + 13] = checksum;
            int start = (sequence - 1) * 13;
            for (int i = 0; i < 13; i++)
            {
                int index = start + i;
                ushort unit = index < name.Length ? name[index] : index == name.Length ? (ushort)0 : (ushort)0xFFFF;
                BitConverter.TryWriteBytes(slots.AsSpan(offset + fields[i]), unit);
            }
        }

        private static byte ShortNameChecksum(byte[] name11)
        {
            byte sum = 0;
            for (int i = 0; i < 11; i++)
                sum = (byte)(((sum & 1) << 7) + (sum >> 1) + name11[i]);
            return sum;
        }

        // ---- names ----

        private static void ValidateName(string name)
        {
            if (name.Length == 0 || name == "." || name == "..")
                throw new FatException(FileSystems.Errno.EINVAL, "FAT: invalid name");
            if (name.Length > MaxNameLength)
                throw new FatException(FileSystems.Errno.ENAMETOOLONG, "FAT: name too long");
            foreach (char c in name)
            {
                if (c < 0x20 || "\"*/:<>?\\|".IndexOf(c) >= 0)
                    throw new FatException(FileSystems.Errno.EINVAL, "FAT: invalid character in name");
            }
        }

        /// <summary>
        /// The 8.3 name for <paramref name="name"/>: the name itself when it is a valid 8.3 name with each part all upper
        /// or all lower case (case kept through the NT flags); otherwise a unique "BASIS~N" alias, with a long name.
        /// </summary>
        private byte[] ShortNameFor(Entry directory, string name, out byte caseFlags, out bool needsLongName)
        {
            caseFlags = 0;
            int dot = name.LastIndexOf('.');
            string stem = dot > 0 ? name.Substring(0, dot) : name;
            string extension = dot > 0 ? name.Substring(dot + 1) : "";
            if (Fits83(stem, 8, out bool stemLower) && Fits83(extension, 3, out bool extensionLower))
            {
                needsLongName = false;
                caseFlags = (byte)((stemLower ? 0x08 : 0) | (extensionLower ? 0x10 : 0));
                return Pad83(stem.ToUpperInvariantAscii(), extension.ToUpperInvariantAscii());
            }

            needsLongName = true;
            string basis = Basis(stem, 6);
            string basisExtension = Basis(extension, 3);
            HashSet<string> taken = ShortNamesIn(directory);
            for (int n = 1; n < 1_000_000; n++)
            {
                string tail = "~" + n.ToString();
                string candidateStem = basis.Substring(0, Math.Min(basis.Length, 8 - tail.Length)) + tail;
                byte[] candidate = Pad83(candidateStem, basisExtension);
                if (!taken.Contains(Encoding.ASCII.GetString(candidate)))
                    return candidate;
            }
            throw new FatException(FileSystems.Errno.EEXIST, "FAT: no free short name");
        }

        private static bool Fits83(string part, int max, out bool lower)
        {
            lower = false;
            if (part.Length > max)
                return false;
            bool hasUpper = false, hasLower = false;
            foreach (char c in part)
            {
                if (c >= 'a' && c <= 'z')
                    hasLower = true;
                else if (c >= 'A' && c <= 'Z')
                    hasUpper = true;
                else if (!(c >= '0' && c <= '9') && "!#$%&'()-@^_`{}~".IndexOf(c) < 0)
                    return false;
            }
            lower = hasLower;
            return !(hasUpper && hasLower);
        }

        /// <summary>Upper-case letters and digits of <paramref name="part"/>, at most <paramref name="max"/>; "_" for others.</summary>
        private static string Basis(string part, int max)
        {
            var basis = new StringBuilder();
            foreach (char c in part)
            {
                if (basis.Length == max)
                    break;
                if (c == ' ' || c == '.')
                    continue;
                char upper = c >= 'a' && c <= 'z' ? (char)(c - 32) : c;
                basis.Append(upper < 0x80 && (char.IsAsciiLetterOrDigit(upper) || "!#$%&'()-@^_`{}~".IndexOf(upper) >= 0) ? upper : '_');
            }
            return basis.Length == 0 ? "_" : basis.ToString();
        }

        private static byte[] Pad83(string stem, string extension)
        {
            var name = new byte[11];
            for (int i = 0; i < 11; i++)
                name[i] = (byte)' ';
            for (int i = 0; i < stem.Length && i < 8; i++)
                name[i] = (byte)stem[i];
            for (int i = 0; i < extension.Length && i < 3; i++)
                name[8 + i] = (byte)extension[i];
            return name;
        }

        private HashSet<string> ShortNamesIn(Entry directory)
        {
            var names = new HashSet<string>();
            byte[] data = ReadDirectory(directory.FirstCluster);
            for (int offset = 0; offset + SlotBytes <= data.Length && data[offset] != 0; offset += SlotBytes)
            {
                if (data[offset] != EntryFree && data[offset + 11] != AttributeLongName)
                    names.Add(Encoding.ASCII.GetString(data, offset, 11));
            }
            return names;
        }

        private byte[] PadToCluster(byte[] bytes)
        {
            var padded = new byte[ClusterBytes];
            bytes.CopyTo(padded, 0);
            return padded;
        }

        // ---- time ----

        private static long UnixNow() => (Time.RealTimeClock.UtcNowTicks - Time.RealTimeClock.UnixEpochTicks) / 10_000_000;

        /// <summary>The current UTC time in FAT's date and time fields (FAT has no time zone; os.net keeps UTC).</summary>
        private static (ushort Date, ushort Time) FatNow()
        {
            long seconds = UnixNow();
            long days = seconds / 86400;
            int secondOfDay = (int)(seconds % 86400);
            CivilFromDays(days, out int year, out int month, out int day);
            if (year < 1980)
                return (0x21, 0);       // 1980-01-01, FAT's earliest date
            ushort date = (ushort)(((year - 1980) << 9) | (month << 5) | day);
            ushort time = (ushort)(((secondOfDay / 3600) << 11) | ((secondOfDay / 60 % 60) << 5) | (secondOfDay % 60 / 2));
            return (date, time);
        }

        /// <summary>The proleptic Gregorian date of a day count since 1970-01-01 (H. Hinnant's civil_from_days).</summary>
        private static void CivilFromDays(long days, out int year, out int month, out int day)
        {
            days += 719468;
            long era = (days >= 0 ? days : days - 146096) / 146097;
            int dayOfEra = (int)(days - era * 146097);
            int yearOfEra = (dayOfEra - dayOfEra / 1460 + dayOfEra / 36524 - dayOfEra / 146096) / 365;
            int dayOfYear = dayOfEra - (365 * yearOfEra + yearOfEra / 4 - yearOfEra / 100);
            int monthIndex = (5 * dayOfYear + 2) / 153;
            day = dayOfYear - (153 * monthIndex + 2) / 5 + 1;
            month = monthIndex < 10 ? monthIndex + 3 : monthIndex - 9;
            year = (int)(yearOfEra + era * 400) + (month <= 2 ? 1 : 0);
        }
    }

    internal static class AsciiCase
    {
        /// <summary>ASCII upper case without CoreLib's globalization (see <see cref="FatVolume.NamesEqual"/>).</summary>
        public static string ToUpperInvariantAscii(this string text)
        {
            var upper = new char[text.Length];
            for (int i = 0; i < text.Length; i++)
                upper[i] = text[i] >= 'a' && text[i] <= 'z' ? (char)(text[i] - 32) : text[i];
            return new string(upper);
        }
    }
}
