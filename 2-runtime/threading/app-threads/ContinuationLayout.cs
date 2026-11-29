using ILCompiler;
using Internal.TypeSystem;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Layout of runtime-async continuation types (<see cref="AsyncContinuationType"/>): the
    /// <c>Continuation</c> base followed by an untyped data area the JIT describes only by a GC pointer map.
    /// ILC emits these as data-only MethodTables (<c>AsyncContinuationEETypeNode</c>); here they get a full
    /// MethodTable with the base's vtable, sized by this algorithm and GC-described by <see cref="PointerMap"/>.
    /// </summary>
    internal sealed class ContinuationLayout : FieldLayoutAlgorithm
    {
        /// <summary>The instance GC map, MethodTable slot included: the base's fields, then the data area.</summary>
        public static GCPointerMap PointerMap(AsyncContinuationType type)
        {
            GCPointerMap baseMap = GCPointerMap.FromInstanceLayout(type.BaseType);
            GCPointerMap dataMap = type.PointerMap;
            int pointerSize = type.Context.Target.PointerSize;
            var builder = new GCPointerMapBuilder((baseMap.Size + dataMap.Size) * pointerSize, pointerSize);
            for (int i = 0; i < baseMap.Size + dataMap.Size; i++)
            {
                if (i < baseMap.Size ? baseMap[i] : dataMap[i - baseMap.Size])
                    builder.MarkGCPointer(i * pointerSize);
            }
            return builder.ToGCMap();
        }

        public override ComputedInstanceFieldLayout ComputeInstanceLayout(DefType defType, InstanceLayoutKind layoutKind)
        {
            var type = (AsyncContinuationType)defType;
            DefType baseType = type.BaseType;
            var pointerSize = new LayoutInt(type.Context.Target.PointerSize);
            LayoutInt dataBytes = new LayoutInt(type.PointerMap.Size * pointerSize.AsInt);
            return new ComputedInstanceFieldLayout
            {
                ByteCountUnaligned = baseType.InstanceByteCountUnaligned + dataBytes,
                ByteCountAlignment = pointerSize,
                FieldAlignment = pointerSize,
                FieldSize = pointerSize,
                Offsets = [],
                LayoutAbiStable = true,
            };
        }

        public override ComputedStaticFieldLayout ComputeStaticFieldLayout(DefType type, StaticLayoutKind layoutKind)
            => new ComputedStaticFieldLayout
            {
                NonGcStatics = new StaticsBlock { Size = LayoutInt.Zero, LargestAlignment = LayoutInt.Zero },
                GcStatics = new StaticsBlock { Size = LayoutInt.Zero, LargestAlignment = LayoutInt.Zero },
                ThreadNonGcStatics = new StaticsBlock { Size = LayoutInt.Zero, LargestAlignment = LayoutInt.Zero },
                ThreadGcStatics = new StaticsBlock { Size = LayoutInt.Zero, LargestAlignment = LayoutInt.Zero },
                Offsets = [],
            };

        public override bool ComputeContainsGCPointers(DefType type) => true;     // Continuation.Next

        public override bool ComputeContainsByRefs(DefType type) => false;

        public override bool ComputeIsUnsafeValueType(DefType type) => false;

        public override ValueTypeShapeCharacteristics ComputeValueTypeShapeCharacteristics(DefType type) => ValueTypeShapeCharacteristics.None;
    }
}
