namespace OsNet.Apps.RuntimeBench
{
    /// <summary>
    /// Every benchmark, by group. A name says what one operation is; where an operation is more than one call (a sort, a
    /// search over 4 KiB), the name gives its size.
    /// </summary>
    public static class Benchmarks
    {
        public static readonly Benchmark[] All =
        {
            new("call.static", Calls.Static, 20_000_000),
            new("call.virtual.sealed", Calls.VirtualSealed, 20_000_000),
            new("call.virtual.monomorphic", Calls.VirtualMonomorphic, 20_000_000),
            new("call.virtual.polymorphic", Calls.VirtualPolymorphic, 20_000_000),
            new("call.interface.monomorphic", Calls.InterfaceMonomorphic, 20_000_000),
            new("call.interface.polymorphic", Calls.InterfacePolymorphic, 20_000_000),
            new("call.delegate.static", Calls.DelegateStatic, 20_000_000),
            new("call.delegate.instance", Calls.DelegateInstance, 20_000_000),

            new("static.plain", StaticAccess.Plain, 40_000_000, StaticAccess.Prepare),
            new("static.cctor.beforefieldinit", StaticAccess.BeforeFieldInit, 40_000_000, StaticAccess.Prepare),
            new("static.cctor.precise", StaticAccess.Precise, 40_000_000, StaticAccess.Prepare),
            new("static.readonly.int", StaticAccess.ReadonlyInt, 40_000_000, StaticAccess.Prepare),
            new("static.readonly.object_call", StaticAccess.ReadonlyObjectCall, 20_000_000, StaticAccess.Prepare),
            new("static.threadstatic", StaticAccess.ThreadStatic, 20_000_000, StaticAccess.Prepare),

            new("dict.int.lookup", Collections.DictionaryIntLookup, 5_000_000, Collections.Prepare),
            new("dict.string.lookup", Collections.DictionaryStringLookup, 2_000_000, Collections.Prepare),
            new("dict.int.insert", Collections.DictionaryIntInsert, 4_000_000, Collections.Prepare),
            new("hashset.int.contains", Collections.HashSetIntContains, 5_000_000, Collections.Prepare),
            new("list.int64.contains", Collections.ListIntContains, 4_000_000, Collections.Prepare),
            new("list.string16.contains", Collections.ListStringContains, 1_000_000, Collections.Prepare),
            new("list.struct32.contains", Collections.ListStructContains, 1_000_000, Collections.Prepare),

            new("sort.int1000", Sorting.Ints, 1_500, Sorting.Prepare),
            new("sort.string256.ordinal", Sorting.Strings, 1_500, Sorting.Prepare),
            new("sort.class256.comparison", Sorting.WithComparison, 2_500, Sorting.Prepare),
            new("sort.class256.icomparable", Sorting.WithIComparable, 2_500, Sorting.Prepare),

            new("cast.isinst.sealed", Casts.IsSealed, 20_000_000, Casts.Prepare),
            new("cast.isinst.class", Casts.IsClass, 20_000_000, Casts.Prepare),
            new("cast.isinst.interface", Casts.IsInterface, 20_000_000, Casts.Prepare),
            new("cast.castclass.class", Casts.CastClass, 20_000_000, Casts.Prepare),
            new("cast.array_store", Casts.CovariantArrayStore, 20_000_000, Casts.Prepare),
            new("cast.unbox", Casts.Unbox, 20_000_000, Casts.Prepare),

            new("generic.static.shared", Generics.SharedStatic, 10_000_000),
            new("generic.comparer.shared", Generics.SharedComparer, 10_000_000),
            new("generic.virtual", Generics.Virtual, 10_000_000),

            new("alloc.object24", Allocation.SmallObject, 4_000_000),
            new("alloc.bytes64", Allocation.ByteArray, 2_000_000),
            new("alloc.list16", Allocation.FilledList, 500_000),

            new("span.indexof.byte4k", Text.IndexOfByte, 200_000, Text.Prepare),
            new("span.indexofany.char4k", Text.IndexOfAnyChar, 100_000, Text.Prepare),
            new("span.sequenceequal4k", Text.SequenceEqual, 300_000, Text.Prepare),
            new("string.indexof.ordinal4k", Text.IndexOfOrdinal, 100_000, Text.Prepare),
            new("string.gethashcode64", Text.HashCode, 2_000_000, Text.Prepare),
            new("utf8.encode.ascii4k", Text.EncodeAscii, 200_000, Text.Prepare),
            new("utf8.encode.mixed4k", Text.EncodeMixed, 20_000, Text.Prepare),
            new("utf8.decode.ascii4k", Text.DecodeAscii, 200_000, Text.Prepare),

            new("linq.where_sum256", Misc.WhereSum, 50_000, Misc.Prepare),
            new("lock.uncontended", Misc.Lock, 4_000_000, Misc.Prepare),
            new("interlocked.add", Misc.InterlockedAdd, 10_000_000, Misc.Prepare),
            new("eh.throw_catch", Misc.ThrowCatch, 5_000, Misc.Prepare),
        };
    }
}
