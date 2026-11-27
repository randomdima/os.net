using System;
using Internal.TypeSystem;

namespace OsNet.Kernel.Execution.Caching
{
    /// <summary>What a relocation in cached code refers to; resolved anew in every boot (<see cref="CodeCache.Resolve"/>).</summary>
    internal enum SymbolKind : byte
    {
        /// <summary>A type's MethodTable.</summary>
        MethodTable = 1,
        /// <summary>A method's stable entry point: its precode, or the native code it is bound to.</summary>
        MethodEntry = 2,
        /// <summary>The cell calls to an IL method go through.</summary>
        MethodCell = 3,
        /// <summary>The native code a method without IL is bound to.</summary>
        NativeTarget = 4,
        /// <summary>A new interface dispatch cell, one per call site.</summary>
        InterfaceCell = 5,
        /// <summary>A new generic virtual method cell, one per call site.</summary>
        GenericVirtualCell = 6,
        /// <summary>A runtime helper (<c>CorInfoHelpFunc</c> in <see cref="CacheSymbol.Number"/>).</summary>
        Helper = 7,
        /// <summary>The handle slot holding an interned string literal.</summary>
        StringLiteral = 8,
        /// <summary>A static field's storage (RVA data included).</summary>
        StaticField = 9,
        /// <summary>A type's statics base used once its class constructor ran (<see cref="CacheSymbol.Number"/> 1: GC statics).</summary>
        StaticBase = 10,
        /// <summary>A method's JIT-EE handle, which run-time helpers read back.</summary>
        MethodHandle = 11,
        FieldHandle = 12,
        /// <summary>An address in the kernel image; the engine identity pins the image.</summary>
        KernelAddress = 13,
    }

    /// <summary>
    /// A symbolic relocation target: a kind and the type-system entity, string or number it names. Equal symbols share one
    /// entry in a cache unit; a per-call-site cell's <see cref="Number"/> tells its sites apart.
    /// </summary>
    internal sealed class CacheSymbol : IEquatable<CacheSymbol>
    {
        public readonly SymbolKind Kind;
        /// <summary>A TypeDesc, MethodDesc, FieldDesc or string; null for numbers.</summary>
        public readonly object Payload;
        public readonly long Number;

        public CacheSymbol(SymbolKind kind, object payload, long number = 0)
        {
            Kind = kind;
            Payload = payload;
            Number = number;
        }

        /// <summary>Whether each use gets its own target (a call-site cell).</summary>
        public bool IsPerSite => Kind is SymbolKind.InterfaceCell or SymbolKind.GenericVirtualCell;

        /// <remarks>Type-system entities are unique per universe, so they compare by reference.</remarks>
        public bool Equals(CacheSymbol other)
            => other is not null && other.Kind == Kind && other.Number == Number
               && (Payload is string text ? text == other.Payload as string : ReferenceEquals(Payload, other.Payload));

        public override bool Equals(object obj) => obj is CacheSymbol other && Equals(other);

        public override int GetHashCode() => ((int)Kind * 31 + Number.GetHashCode()) * 31 + (Payload?.GetHashCode() ?? 0);

        public override string ToString() => Kind.ToString() + " " + (Payload?.ToString() ?? "0x" + Number.ToString("x"));
    }
}
