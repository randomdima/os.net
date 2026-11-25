using System.Diagnostics.CodeAnalysis;
using System.Runtime;
using System.Runtime.CompilerServices;

namespace Internal.Runtime.CompilerHelpers
{
    /// <summary>
    /// Targets of compiler-generated checks (bounds, null, overflow, divide). ILC looks these up by name.
    /// </summary>
    /// <remarks>
    /// No exception dispatch exists in the kernel world yet, so every check is a fail-fast into the kernel.
    /// </remarks>
    internal static class ThrowHelpers
    {
        [DoesNotReturn] internal static void ThrowOverflowException() => FailFast(FailFastReason.Overflow);
        [DoesNotReturn] internal static void ThrowIndexOutOfRangeException() => FailFast(FailFastReason.IndexOutOfRange);
        [DoesNotReturn] internal static void ThrowNullReferenceException() => FailFast(FailFastReason.NullReference);
        [DoesNotReturn] internal static void ThrowDivideByZeroException() => FailFast(FailFastReason.DivideByZero);
        [DoesNotReturn] internal static void ThrowArrayTypeMismatchException() => FailFast(FailFastReason.ArrayTypeMismatch);
        [DoesNotReturn] internal static void ThrowPlatformNotSupportedException() => FailFast(FailFastReason.PlatformNotSupported);
        [DoesNotReturn] internal static void ThrowTypeLoadException() => FailFast(FailFastReason.TypeLoad);
        [DoesNotReturn] internal static void ThrowArgumentException() => FailFast(FailFastReason.Argument);
        [DoesNotReturn] internal static void ThrowArgumentOutOfRangeException() => FailFast(FailFastReason.ArgumentOutOfRange);

        /// <summary>Implemented by the kernel (<c>Kernel.Panic</c>); never returns.</summary>
        [RuntimeImport("osnet_fail_fast")]
        [MethodImpl(MethodImplOptions.InternalCall)]
        [DoesNotReturn]
        private static extern void FailFast(FailFastReason reason);
    }

    public enum FailFastReason
    {
        Overflow = 1,
        IndexOutOfRange,
        NullReference,
        DivideByZero,
        ArrayTypeMismatch,
        PlatformNotSupported,
        TypeLoad,
        Argument,
        ArgumentOutOfRange,
        /// <summary>Raised from <c>RhpFallbackFailFast</c> in <c>boot/entry.S</c>, which hard-codes this value.</summary>
        StackBufferOverrun = 10,
    }
}
