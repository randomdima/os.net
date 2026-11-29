using System;
using System.Runtime.CompilerServices;

namespace OsNet.Apps.RuntimeBench
{
    /// <summary>No class constructor: nothing to check before an access.</summary>
    public static class PlainStatics
    {
        public static int Counter;
    }

    /// <summary>A field initializer: a beforefieldinit class constructor.</summary>
    public static class BeforeFieldInitStatics
    {
        public static int Counter = Environment.ProcessorCount > 0 ? 1 : 2;
    }

    /// <summary>An explicit class constructor: precise initialization.</summary>
    public static class PreciseStatics
    {
        public static int Counter;

        static PreciseStatics() => Counter = Environment.ProcessorCount > 0 ? 1 : 2;
    }

    /// <summary>Values known only once the class constructor ran, which a JIT may fold after it did.</summary>
    public static class ReadonlyStatics
    {
        public static readonly int Factor = Environment.ProcessorCount > 0 ? 3 : 5;
        public static readonly Shape Shape = new Square();
    }

    /// <summary>
    /// Static field access with and without a class constructor: os.net reports every class with one as uninitialized
    /// (OS-Plan.md D40), so its code keeps the inline check; a JIT told the constructor ran drops it.
    /// </summary>
    public static class StaticAccess
    {
        [ThreadStatic] private static int t_counter;

        /// <summary>Runs every class constructor here before the benchmarks are first compiled.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Prepare()
        {
            PlainStatics.Counter = 0;
            BeforeFieldInitStatics.Counter = 0;
            PreciseStatics.Counter = 0;
            t_counter = ReadonlyStatics.Factor + ReadonlyStatics.Shape.Area(0);
        }

        public static long Plain(int n)
        {
            PlainStatics.Counter = 0;
            for (int i = 0; i < n; i++)
                PlainStatics.Counter += i;
            return PlainStatics.Counter;
        }

        public static long BeforeFieldInit(int n)
        {
            BeforeFieldInitStatics.Counter = 0;
            for (int i = 0; i < n; i++)
                BeforeFieldInitStatics.Counter += i;
            return BeforeFieldInitStatics.Counter;
        }

        public static long Precise(int n)
        {
            PreciseStatics.Counter = 0;
            for (int i = 0; i < n; i++)
                PreciseStatics.Counter += i;
            return PreciseStatics.Counter;
        }

        public static long ReadonlyInt(int n)
        {
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += ReadonlyStatics.Factor * i;
            return sum;
        }

        public static long ReadonlyObjectCall(int n)
        {
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += ReadonlyStatics.Shape.Area(i);
            return sum;
        }

        public static long ThreadStatic(int n)
        {
            t_counter = 0;
            for (int i = 0; i < n; i++)
                t_counter += i;
            return t_counter;
        }
    }
}
