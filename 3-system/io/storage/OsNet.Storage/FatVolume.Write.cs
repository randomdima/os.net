using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace OsNet.Storage
{
    /// <summary>
    /// Writing: cluster allocation in every FAT copy, file data, directory entries with long names, and directory
    /// growth. Each change is written through at once; there is no cache to flush.
    /// </summary>
    /// <remarks>
    /// Failures throw <see cref="FatException"/> with the PAL errno the file ABI reports. Writes are not journalled: a
    /// crash in the middle of one can leave lost clusters, as with any FAT driver. File clusters are not zeroed when
    /// allocated: bytes past a file's size are never read, and growing a file writes its gap as zeros.
    /// </remarks>
    public sealed partial class FatVolume
    {
        private const byte AttributeArchive = 0x20;
        private const uint FreeCluster = 0;
        private const int SlotBytes = 32;
        private const int MaxNameLength = 255;

        /// <summary>
        /// Where the search for a free cluster starts: past the last one allocated, never moved back when clusters are freed
        /// (as FAT32's FSInfo hint and Linux's vfat keep it), so a search passes each used cluster once per lap of the volume
        /// rather than once per allocation after a file is replaced (Tech-Debt S97).
        /// </summary>
        private uint _nextFreeCluster;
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
                if (FindChildLocked(directory, name) != null)
                    throw new FatException(Errno.EEXIST, "FAT: '" + name + "' exists");

                byte[] shortName = ShortNameFor(directory, name, out byte caseFlags, out bool needsLongName);
                int longSlots = needsLongName ? (name.Length + 12) / 13 : 0;
                int slotOffset = FindFreeSlots(directory.FirstCluster, longSlots + 1);

                uint firstCluster = 0;
                if (isDirectory)
                {
                    firstCluster = AllocateCluster(0, zero: false);
                    var contents = new byte[ClusterBytes];
                    WriteShortEntry(contents, 0, Encoding.ASCII.GetBytes(".          "), AttributeDirectory, 0, firstCluster, 0);
                    uint parent = directory.IsRoot ? 0 : directory.FirstCluster;   // ".." of a root child is 0
                    WriteShortEntry(contents, SlotBytes, Encoding.ASCII.GetBytes("..         "), AttributeDirectory, 0, parent, 0);
                    _device.Write(ClusterSector(firstCluster), contents);
                }

                var slots = new byte[(longSlots + 1) * SlotBytes];
                byte checksum = ShortNameChecksum(shortName);
                for (int i = 0; i < longSlots; i++)
                    WriteLongNameSlot(slots, i * SlotBytes, name, longSlots - i, last: i == 0, checksum);
                WriteShortEntry(slots, longSlots * SlotBytes, shortName, isDirectory ? AttributeDirectory : AttributeArchive,
                    caseFlags, firstCluster, 0);
                WriteDirectoryBytes(directory.FirstCluster, slotOffset, slots);
                return new Entry(name, isDirectory, isReadOnly: false, firstCluster, 0, UnixNow(), directory.FirstCluster,
                    slotOffset, longSlots + 1);
            }
        }

        /// <summary>Writes <paramref name="data"/> at <paramref name="position"/>, growing the file; returns the updated entry.</summary>
        /// <param name="cursor">The writer's place in the chain, kept across calls; null to walk from the start.</param>
        public Entry Write(Entry file, long position, ReadOnlySpan<byte> data, ChainCursor cursor = null)
        {
            lock (_lock)
            {
                if (file.IsDirectory)
                    throw new FatException(Errno.EISDIR, "FAT: is a directory");
                long end = position + data.Length;
                if (end > uint.MaxValue)
                    throw new FatException(Errno.EFBIG, "FAT: files are limited to 4 GiB");
                if (data.Length == 0)
                    return file;
                cursor ??= new ChainCursor();
                if (position > file.Size)
                    file = ZeroFill(file, position, cursor);        // the gap reads as zeros
                return WriteLocked(file, position, data, cursor);
            }
        }

        /// <summary>Truncates or zero-extends a file to <paramref name="length"/> bytes.</summary>
        /// <param name="cursor">The caller's cursor for this file; it is reset when the chain is cut.</param>
        public Entry SetLength(Entry file, long length, ChainCursor cursor = null)
        {
            lock (_lock)
            {
                if (file.IsDirectory)
                    throw new FatException(Errno.EISDIR, "FAT: is a directory");
                if (length > uint.MaxValue)
                    throw new FatException(Errno.EFBIG, "FAT: files are limited to 4 GiB");
                if (length > file.Size)
                    return ZeroFill(file, length, cursor ?? new ChainCursor());
                if (length == file.Size)
                    return file;

                cursor?.Reset();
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

        /// <summary>Extends <paramref name="file"/> to <paramref name="length"/> with zeros, a cluster at a time.</summary>
        private Entry ZeroFill(Entry file, long length, ChainCursor cursor)
        {
            var zeros = new byte[Math.Min(ClusterBytes * 16, length - file.Size)];
            while (file.Size < length)
                file = WriteLocked(file, file.Size, zeros.AsSpan(0, (int)Math.Min(zeros.Length, length - file.Size)), cursor);
            return file;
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
                    throw new FatException(Errno.EINVAL, "FAT: the root cannot be moved");
                if (entry.IsDirectory && IsSameOrInside(directory, entry))
                    throw new FatException(Errno.EINVAL, "FAT: a directory cannot move into itself");

                (ulong sector, int offset) = Locate(entry.DirectoryCluster, entry.ShortSlotOffset);
                var original = new byte[_bytesPerSector];
                _device.Read(sector, original);
                byte attributes = original[offset + 11];

                // An existing target is replaced, unless it is the entry itself (a change of case only).
                Entry? existing = FindChildLocked(directory, name);
                if (existing.HasValue && !(existing.Value.DirectoryCluster == entry.DirectoryCluster && existing.Value.SlotOffset == entry.SlotOffset))
                {
                    Entry target = existing.Value;
                    if (target.IsDirectory != entry.IsDirectory)
                        throw new FatException(entry.IsDirectory ? Errno.ENOTDIR : Errno.EISDIR, "FAT: type mismatch");
                    if (target.IsDirectory && ListLocked(target).Count != 0)
                        throw new FatException(Errno.ENOTEMPTY, "FAT: directory not empty");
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
                var dotDot = new byte[_bytesPerSector];
                _device.Read(ClusterSector(cluster), dotDot);
                cluster = BinaryPrimitives.ReadUInt16LittleEndian(dotDot.AsSpan(SlotBytes + 26))
                    | (uint)BinaryPrimitives.ReadUInt16LittleEndian(dotDot.AsSpan(SlotBytes + 20)) << 16;
                if (cluster == 0)
                    cluster = _fat32 ? _rootCluster : 0;
            }
            return false;
        }

        private void FreeSlots(Entry entry)
        {
            byte[] slots = ReadDirectory(entry.DirectoryCluster).AsSpan(entry.SlotOffset, entry.SlotCount * SlotBytes).ToArray();
            for (int slot = 0; slot < entry.SlotCount; slot++)
                slots[slot * SlotBytes] = EntryFree;
            WriteDirectoryBytes(entry.DirectoryCluster, entry.SlotOffset, slots);
        }

        /// <summary>Removes a file, or an empty directory, and frees its clusters.</summary>
        public void Delete(Entry entry)
        {
            lock (_lock)
            {
                if (entry.IsRoot)
                    throw new FatException(Errno.EACCES, "FAT: the root cannot be removed");
                if (entry.IsDirectory && ListLocked(entry).Count != 0)
                    throw new FatException(Errno.ENOTEMPTY, "FAT: directory not empty");
                FreeChain(entry.FirstCluster);
                FreeSlots(entry);
            }
        }

        /// <remarks>Whole clusters are written straight from <paramref name="data"/>, one device request per run of adjacent clusters.</remarks>
        private Entry WriteLocked(Entry file, long position, ReadOnlySpan<byte> data, ChainCursor cursor)
        {
            int clusterBytes = ClusterBytes;
            long end = position + data.Length;
            long needed = (end + clusterBytes - 1) / clusterBytes;
            uint first = file.FirstCluster;
            if (first == 0)
            {
                first = AllocateCluster(0, zero: false);
                cursor.Reset();
            }
            // The chain's end, from the cursor when it is ahead of the start: sequential writes walk only what they add.
            long index = Math.Max(cursor.FirstCluster == first ? cursor.Index : 0, 0);
            uint last = Seek(first, index, cursor);
            if (IsEndOfChain(last))
            {
                index = 0;
                last = first;
                cursor.Reset();
            }
            for (uint next = NextCluster(last); !IsEndOfChain(next); next = NextCluster(next))
            {
                last = next;
                index++;
            }
            for (; index + 1 < needed; index++)
                last = AllocateCluster(last, zero: false);

            long clusterIndex = position / clusterBytes;
            uint cluster = Seek(first, clusterIndex, cursor);
            int offset = (int)(position % clusterBytes);
            int done = 0;
            while (done < data.Length)
            {
                if (offset == 0 && data.Length - done >= clusterBytes)
                {
                    int run = 1;
                    uint next = NextCluster(cluster);
                    while (next == cluster + (uint)run && (run + 1) * (long)clusterBytes <= data.Length - done)
                    {
                        run++;
                        next = NextCluster(next);
                    }
                    _device.Write(ClusterSector(cluster), data.Slice(done, run * clusterBytes));
                    done += run * clusterBytes;
                    clusterIndex += run;
                    cluster = next;
                }
                else
                {
                    int chunk = Math.Min(clusterBytes - offset, data.Length - done);
                    // Bytes of the cluster before the file's end are kept; those after it are never read.
                    if (clusterIndex * clusterBytes < file.Size)
                        _device.Read(ClusterSector(cluster), _clusterBuffer);
                    data.Slice(done, chunk).CopyTo(_clusterBuffer.AsSpan(offset));
                    _device.Write(ClusterSector(cluster), _clusterBuffer);
                    done += chunk;
                    offset = 0;
                    clusterIndex++;
                    cluster = NextCluster(cluster);
                }
                Remember(cursor, first, clusterIndex, cluster);
            }
            return UpdateEntry(file, first, (uint)Math.Max(file.Size, end));
        }

        /// <summary>Rewrites the short entry's first cluster, size and modification time.</summary>
        private Entry UpdateEntry(Entry file, uint firstCluster, uint size)
        {
            var slot = new byte[SlotBytes];
            ReadDirectory(file.DirectoryCluster).AsSpan(file.ShortSlotOffset, SlotBytes).CopyTo(slot);
            (ushort date, ushort time) = FatNow();
            BinaryPrimitives.WriteUInt16LittleEndian(slot.AsSpan(20), (ushort)(firstCluster >> 16));
            BinaryPrimitives.WriteUInt16LittleEndian(slot.AsSpan(26), (ushort)firstCluster);
            BinaryPrimitives.WriteUInt32LittleEndian(slot.AsSpan(28), size);
            BinaryPrimitives.WriteUInt16LittleEndian(slot.AsSpan(22), time);
            BinaryPrimitives.WriteUInt16LittleEndian(slot.AsSpan(24), date);
            BinaryPrimitives.WriteUInt16LittleEndian(slot.AsSpan(18), date);          // last access date
            WriteDirectoryBytes(file.DirectoryCluster, file.ShortSlotOffset, slot);
            return new Entry(file.Name, file.IsDirectory, file.IsReadOnly, firstCluster, size, UnixNow(), file.DirectoryCluster,
                file.SlotOffset, file.SlotCount);
        }

        // ---- clusters ----

        /// <summary>
        /// Sets a FAT entry in the cache. The changed sectors are written to every copy before a directory entry is
        /// (<see cref="FlushFat"/>): an operation's FAT changes reach the disk before the entry that uses them, a sector at a
        /// time rather than an entry at a time (Tech-Debt S5).
        /// </summary>
        private void SetFat(uint cluster, uint value)
        {
            InvalidateFsInfo();
            Span<byte> entry = FatEntry(cluster);
            if (_fat32)
            {
                uint reserved = BinaryPrimitives.ReadUInt32LittleEndian(entry) & 0xF000_0000;     // the top 4 bits are not ours
                BinaryPrimitives.WriteUInt32LittleEndian(entry, reserved | (value & 0x0FFF_FFFF));
            }
            else
            {
                BinaryPrimitives.WriteUInt16LittleEndian(entry, (ushort)value);
            }
            uint sector = FatSectorIndex(cluster);
            if (!_fatSectorDirty[sector])
            {
                _fatSectorDirty[sector] = true;
                _dirtyFatSectors.Add(sector);
            }
        }

        /// <summary>Writes the changed FAT sectors to every copy.</summary>
        private void FlushFat()
        {
            if (_dirtyFatSectors.Count == 0)
                return;
            _dirtyFatSectors.Sort();
            foreach (uint sector in _dirtyFatSectors)
            {
                for (int copy = 0; copy < _fats; copy++)
                    _device.Write(_fatStart + (ulong)copy * _fatSize + sector, _fatSectors[sector]);
                _fatSectorDirty[sector] = false;
            }
            _dirtyFatSectors.Clear();
        }

        /// <summary>FAT32's FSInfo hint for where free clusters start, when the sector is valid; else the first cluster.</summary>
        private uint FsInfoNextFree()
        {
            if (_fsInfoSector == 0)
                return 2;
            var bytes = new byte[_bytesPerSector];
            _device.Read(_fsInfoSector, bytes);
            uint hint = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(492));
            bool valid = BinaryPrimitives.ReadUInt32LittleEndian(bytes) == 0x4161_5252                 // "RRaA"
                && BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(484)) == 0x6141_7272;           // "rrAa"
            return valid && hint >= 2 && hint - 2 < _clusterCount ? hint : 2;
        }

        /// <summary>Takes a free cluster, ends the chain there, and links it after <paramref name="previous"/> (0: none).</summary>
        private uint AllocateCluster(uint previous, bool zero)
        {
            for (uint scanned = 0; scanned < _clusterCount; scanned++)
            {
                uint candidate = 2 + (_nextFreeCluster - 2 + scanned) % _clusterCount;
                if (NextCluster(candidate) != FreeCluster)
                    continue;
                SetFat(candidate, EndOfChain);
                if (previous != 0)
                    SetFat(previous, candidate);
                _nextFreeCluster = candidate + 1;
                ForgetDirectory(candidate);             // a directory that once started here is gone
                if (zero)
                    _device.Write(ClusterSector(candidate), new byte[ClusterBytes]);
                return candidate;
            }
            throw new FatException(Errno.ENOSPC, "FAT: no free clusters");
        }

        private void FreeChain(uint first)
        {
            for (uint cluster = first; !IsEndOfChain(cluster);)
            {
                uint next = NextCluster(cluster);
                SetFat(cluster, FreeCluster);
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
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes) != 0x4161_5252)          // "RRaA"
                return;
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(488), uint.MaxValue);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(492), uint.MaxValue);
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

        private void ForgetDirectory(uint firstCluster)
        {
            _directories.Remove(firstCluster);
            _directoryBytes.Remove(firstCluster);
        }

        /// <summary>Changes a directory's cached bytes and writes the sectors they fall in, after the FAT changes they may use.</summary>
        private void WriteDirectoryBytes(uint directoryCluster, int offset, ReadOnlySpan<byte> bytes)
        {
            FlushFat();
            _directories.Remove(directoryCluster);
            byte[] contents = ReadDirectory(directoryCluster);
            bytes.CopyTo(contents.AsSpan(offset));
            // Clusters are whole sectors, so a sector's bytes in the contents are the sector on the disk.
            for (int start = offset - offset % _bytesPerSector; start < offset + bytes.Length; start += _bytesPerSector)
                _device.Write(Locate(directoryCluster, start).Sector, contents.AsSpan(start, _bytesPerSector));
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
                throw new FatException(Errno.ENOSPC, "FAT: the root directory is full");
            uint last = directoryCluster;
            for (uint next = NextCluster(last); !IsEndOfChain(next); next = NextCluster(next))
                last = next;
            int grown = data.Length;
            for (int added = 0; added * ClusterBytes < count * SlotBytes; added++)
                last = AllocateCluster(last, zero: true);
            ForgetDirectory(directoryCluster);
            // A free run that reached the old end continues into the new clusters.
            int trailingFree = 0;
            for (int offset = data.Length - SlotBytes; offset >= 0 && (data[offset] == EntryFree || data[offset] == 0); offset -= SlotBytes)
                trailingFree++;
            return grown - Math.Min(trailingFree, count - 1) * SlotBytes;
        }

        private void WriteShortEntry(byte[] slots, int offset, byte[] name11, byte attributes, byte caseFlags, uint firstCluster, uint size)
        {
            name11.AsSpan(0, 11).CopyTo(slots.AsSpan(offset));
            slots[offset + 11] = attributes;
            slots[offset + 12] = caseFlags;
            (ushort date, ushort time) = FatNow();
            Span<byte> slot = slots.AsSpan(offset);
            BinaryPrimitives.WriteUInt16LittleEndian(slot.Slice(14), time);          // creation
            BinaryPrimitives.WriteUInt16LittleEndian(slot.Slice(16), date);
            BinaryPrimitives.WriteUInt16LittleEndian(slot.Slice(18), date);          // last access
            BinaryPrimitives.WriteUInt16LittleEndian(slot.Slice(20), (ushort)(firstCluster >> 16));
            BinaryPrimitives.WriteUInt16LittleEndian(slot.Slice(22), time);          // modification
            BinaryPrimitives.WriteUInt16LittleEndian(slot.Slice(24), date);
            BinaryPrimitives.WriteUInt16LittleEndian(slot.Slice(26), (ushort)firstCluster);
            BinaryPrimitives.WriteUInt32LittleEndian(slot.Slice(28), size);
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
                BinaryPrimitives.WriteUInt16LittleEndian(slots.AsSpan(offset + fields[i]), unit);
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
                throw new FatException(Errno.EINVAL, "FAT: invalid name");
            if (name.Length > MaxNameLength)
                throw new FatException(Errno.ENAMETOOLONG, "FAT: name too long");
            foreach (char c in name)
            {
                if (c < 0x20 || "\"*/:<>?\\|".IndexOf(c) >= 0)
                    throw new FatException(Errno.EINVAL, "FAT: invalid character in name");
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
                return Pad83(UpperAscii(stem), UpperAscii(extension));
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
            throw new FatException(Errno.EEXIST, "FAT: no free short name");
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

        private static string UpperAscii(string text)
        {
            var upper = new char[text.Length];
            for (int i = 0; i < text.Length; i++)
                upper[i] = text[i] >= 'a' && text[i] <= 'z' ? (char)(text[i] - 32) : text[i];
            return new string(upper);
        }

        private static byte[] Pad83(string stem, string extension)
        {
            var name = new byte[11];
            name.AsSpan().Fill((byte)' ');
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

        // ---- time ----

        private long UnixNow() => _clock.GetUtcNow().ToUnixTimeSeconds();

        /// <summary>The current UTC time in FAT's date and time fields (FAT has no time zone; os.net keeps UTC).</summary>
        private (ushort Date, ushort Time) FatNow()
        {
            DateTimeOffset now = _clock.GetUtcNow();
            if (now.Year < 1980)
                return (0x21, 0);       // 1980-01-01, FAT's earliest date
            ushort date = (ushort)(((now.Year - 1980) << 9) | (now.Month << 5) | now.Day);
            ushort time = (ushort)((now.Hour << 11) | (now.Minute << 5) | (now.Second / 2));
            return (date, time);
        }
    }
}
