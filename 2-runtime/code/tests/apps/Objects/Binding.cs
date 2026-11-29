using System;
using System.Runtime.CompilerServices;

// Compiled into 2-runtime/code/tests/apps/Derived too, whose copy lives in an app's own load context.
#if DERIVED
namespace OsNet.Apps.Derived
#else
namespace OsNet.Apps.Objects
#endif
{
    /// <summary>
    /// Calls of every kind to loop-free methods, which start at tier 0 and are rebound once optimized (Tech-Debt E30):
    /// direct, virtual, interface (on a class and on a boxed struct), delegates made before and after the callees
    /// tiered up, and a function pointer taken before. The callees are never inlined, so every call stays a call.
    /// </summary>
    public static class Binding
    {
        private const MethodImplOptions Call = MethodImplOptions.NoInlining;

        public abstract class Shape
        {
            public abstract int Area();
        }

        public sealed class Square : Shape
        {
            [MethodImpl(Call)]
            public override int Area() => 9;
        }

        public sealed class Strip : Shape
        {
            [MethodImpl(Call)]
            public override int Area() => 10;
        }

        public interface IStep
        {
            int Step(int x);
        }

        public sealed class Doubler : IStep
        {
            [MethodImpl(Call)]
            public int Step(int x) => 2 * x;
        }

        public struct Offset : IStep
        {
            public int By;

            [MethodImpl(Call)]
            public int Step(int x) => x + By;
        }

        // Fields: the JIT knows only their declared types, so the calls stay virtual.
        public static Shape SomeSquare = new Square();
        public static Shape SomeStrip = new Strip();
        public static Doubler SomeDoubler = new Doubler();
        public static IStep DoublerStep = SomeDoubler;
        public static IStep BoxedOffset = new Offset { By = 7 };

        /// <summary>Made by the first <see cref="Calls"/>, while the callees are still at tier 0.</summary>
        public static Func<int, int> EarlyStatic, EarlyInstance;
        public static Func<int> EarlyVirtual;
        public static nint EarlyPointer;

        [MethodImpl(Call)]
        public static int Twice(int x) => 2 * x + 1;

        [MethodImpl(Call)]
        public static int Thrice(int x) => 3 * x;

        /// <summary>13 i + 39 for each i below <paramref name="rounds"/>: 13 n (n - 1) / 2 + 39 n.</summary>
        public static unsafe int Calls(int rounds)
        {
            EarlyStatic ??= new Func<int, int>(Thrice);
            EarlyInstance ??= new Func<int, int>(SomeDoubler.Step);
            EarlyVirtual ??= new Func<int>(SomeSquare.Area);
            if (EarlyPointer == 0)
                EarlyPointer = (nint)(delegate*<int, int>)&Thrice;
            int sum = 0;
            for (int i = 0; i < rounds; i++)
            {
                sum += Twice(i);                                        // 2i + 1
                sum += SomeSquare.Area() + SomeStrip.Area();            // 19
                sum += DoublerStep.Step(i) + BoxedOffset.Step(i);       // 3i + 7
                sum += EarlyStatic(i) + EarlyInstance(i);               // 5i
                sum += EarlyVirtual();                                  // 9
                sum += ((delegate*<int, int>)EarlyPointer)(i);          // 3i
                sum += new Func<int, int>(Thrice)(1);                   // 3
            }
            return sum;
        }

        /// <summary>
        /// Delegates and a function pointer made before the callees tiered up against ones made now: equal, removable from a
        /// combination, naming their methods. Each check that holds adds its bit (31 when all do).
        /// </summary>
        public static unsafe int Identity()
        {
            int bits = 0;
            var nowStatic = new Func<int, int>(Thrice);
            var nowInstance = new Func<int, int>(SomeDoubler.Step);
            if (EarlyStatic.Equals(nowStatic) && nowStatic.Equals(EarlyStatic))
                bits |= 1;
            if (EarlyInstance.Equals(nowInstance) && EarlyVirtual.Equals(new Func<int>(SomeSquare.Area)))
                bits |= 2;
            Func<int, int> combined = EarlyStatic + EarlyInstance;
            combined -= nowStatic;
            if (combined != null && combined.Equals(nowInstance) && combined(4) == 8)
                bits |= 4;
            if (EarlyStatic.Method.Name == nameof(Thrice) && EarlyInstance.Method.Name == nameof(Doubler.Step))
                bits |= 8;
            if (EarlyPointer == (nint)(delegate*<int, int>)&Thrice)
                bits |= 16;
            return bits;
        }
    }
}
