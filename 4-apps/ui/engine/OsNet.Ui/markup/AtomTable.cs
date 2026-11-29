using System;
using System.Runtime.CompilerServices;

namespace OsNet.Ui
{
    /// <summary>
    /// Names interned once into dense ints (UI-Engine-Plan.md §4.1): tags, attributes, ids, classes, properties and
    /// keywords. Open addressing over spans with the hash computed inline, the names' characters in one buffer: no
    /// interface calls, which is what <c>Dictionary&lt;string, int&gt;</c> cost the spike in the guest (finding 5).
    /// </summary>
    /// <remarks>
    /// Atoms are case-sensitive: the parser folds HTML's tag and attribute names to lower case before interning, and
    /// ids and classes stay as written. Every table starts with <see cref="KnownAtoms"/> and <see cref="Css.CssKeywords"/>, so their ids are constants.
    /// One UI thread uses a table (§3.2); it is not synchronised.
    /// </remarks>
    public sealed class AtomTable
    {
        /// <summary>No atom: an element without an id, an attribute not set.</summary>
        public const int None = -1;

        private int[] _slots;                   // atom + 1 per slot; 0 is empty
        private int[] _hashes;                  // by atom
        private int[] _starts;                  // by atom, into _chars
        private int[] _lengths;
        private string[] _strings;              // by atom, made on first ask
        private char[] _chars;
        private int _charCount;

        public AtomTable(int capacity = 1024)
        {
            int slots = 16;
            while (slots < capacity * 2)
                slots <<= 1;
            _slots = new int[slots];
            _hashes = new int[capacity];
            _starts = new int[capacity];
            _lengths = new int[capacity];
            _strings = new string[capacity];
            _chars = new char[capacity * 8];
            foreach (string name in KnownAtoms.Names)
                Intern(name);
            foreach (string name in Css.CssKeywords.Names)
                Intern(name);
        }

        public int Count { get; private set; }

        /// <summary>The atom of <paramref name="name"/>, made if new.</summary>
        public int Intern(ReadOnlySpan<char> name)
        {
            int hash = Hash(name);
            int mask = _slots.Length - 1;
            for (int slot = hash & mask; ; slot = (slot + 1) & mask)
            {
                int entry = _slots[slot];
                if (entry == 0)
                {
                    int atom = Add(name, hash);
                    _slots[slot] = atom + 1;
                    if (Count * 2 > _slots.Length)
                        Rehash();
                    return atom;
                }
                int found = entry - 1;
                if (_hashes[found] == hash && name.SequenceEqual(new ReadOnlySpan<char>(_chars, _starts[found], _lengths[found])))
                    return found;
            }
        }

        /// <summary>The atom of <paramref name="name"/> if it was interned, else <see cref="None"/>: a name never interned matches nothing.</summary>
        public int Find(ReadOnlySpan<char> name)
        {
            int hash = Hash(name);
            int mask = _slots.Length - 1;
            for (int slot = hash & mask; ; slot = (slot + 1) & mask)
            {
                int entry = _slots[slot];
                if (entry == 0)
                    return None;
                int found = entry - 1;
                if (_hashes[found] == hash && name.SequenceEqual(new ReadOnlySpan<char>(_chars, _starts[found], _lengths[found])))
                    return found;
            }
        }

        public ReadOnlySpan<char> Span(int atom) => new ReadOnlySpan<char>(_chars, _starts[atom], _lengths[atom]);

        public string Name(int atom) => _strings[atom] ??= new string(Span(atom));

        /// <summary>FNV-1a over the UTF-16 units: cheap, inline, and good enough with a table at most half full.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Hash(ReadOnlySpan<char> name)
        {
            uint hash = 2166136261;
            foreach (char c in name)
                hash = (hash ^ c) * 16777619;
            return (int)(hash & 0x7FFFFFFF);
        }

        private int Add(ReadOnlySpan<char> name, int hash)
        {
            int atom = Count;
            if (atom == _hashes.Length)
            {
                int capacity = atom * 2;
                Array.Resize(ref _hashes, capacity);
                Array.Resize(ref _starts, capacity);
                Array.Resize(ref _lengths, capacity);
                Array.Resize(ref _strings, capacity);
            }
            if (_charCount + name.Length > _chars.Length)
                Array.Resize(ref _chars, Math.Max(_chars.Length * 2, _charCount + name.Length));
            name.CopyTo(_chars.AsSpan(_charCount));
            _hashes[atom] = hash;
            _starts[atom] = _charCount;
            _lengths[atom] = name.Length;
            _charCount += name.Length;
            Count = atom + 1;
            return atom;
        }

        private void Rehash()
        {
            var slots = new int[_slots.Length * 2];
            int mask = slots.Length - 1;
            for (int atom = 0; atom < Count; atom++)
            {
                int slot = _hashes[atom] & mask;
                while (slots[slot] != 0)
                    slot = (slot + 1) & mask;
                slots[slot] = atom + 1;
            }
            _slots = slots;
        }
    }
}
