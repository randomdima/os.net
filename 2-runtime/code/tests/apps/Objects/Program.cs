using System.Runtime.Intrinsics;

namespace OsNet.Apps.Objects
{
    /// <summary>Exit code 0 when every check holds; otherwise the number of the first failing check.</summary>
    public static class Program
    {
        public static int Main()
        {
            if (Points() != 30)
                return 1;
            if (Shapes() != 7)
                return 2;
            if (Arrays() != 4950)
                return 3;
            if (Structs() != 7)
                return 4;
            if (Strings() != 11)
                return 5;
            if (Linked(100) != 5050)
                return 6;
            if (Statics() != 81)
                return 7;
            if (Interfaces() != 70)
                return 8;
            if (Runtime() < 1)
                return 9;
            if (Exceptions() != 255)
                return 10;
            if (Delegates() != 63)
                return 11;
            return 0;
        }

        /// <summary>Interface calls: on classes, through an inherited implementation, on a boxed struct, and on a generic interface.</summary>
        public static int Interfaces()
        {
            IArea rectangle = new Rectangle(3, 4);
            IArea circle = new Circle(2);
            IArea square = new SquareArea(5);
            IArea tile = new Tile(7);
            ICounter counter = new Rectangle(1, 1);
            counter.Increment();
            counter.Increment();
            IValue<int> value = new Holder(5);
            return Area(rectangle) + Area(circle) + Area(square) + Area(tile) + counter.Count + value.Get();
        }

        /// <remarks>Not inlined, so the call stays an interface call rather than being devirtualized.</remarks>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static int Area(IArea shape) => shape.Area();

        /// <summary>CoreLib code over the runtime: a collection, and the processor count the kernel reports.</summary>
        public static int Runtime()
        {
            System.GC.Collect();
            return System.Environment.ProcessorCount;
        }

        /// <summary>Each delegate kind adds its own bit when it returns the expected value.</summary>
        public static int Delegates()
        {
            int result = 0;
            System.Func<int, int> square = x => x * x;                  // lambda: closed over the cached closure-class instance
            if (square(7) == 49)
                result += 1;

            int offset = 10;
            System.Func<int, int> addOffset = x => x + offset;          // capturing lambda: closed over a display class
            if (addOffset(5) == 15)
                result += 2;

            System.Func<int, int, int> add = AddStatic;                 // static method group: open static, through a thunk
            if (add(20, 22) == 42)
                result += 4;

            Shape shape = new Square();
            System.Func<int> sides = shape.Sides;                       // virtual method group: ldvirtftn
            if (sides() == 4)
                result += 8;

            System.Func<string, int> length = s => s.Length;            // generic delegate over a reference type
            if (length("os.net") == 6)
                result += 16;

            int calls = 0;
            System.Action count = () => calls++;
            count += () => calls += 10;                                 // multicast: Delegate.Combine in CoreLib
            count();
            if (calls == 11)
                result += 32;
            return result;
        }

        private static int AddStatic(int left, int right) => left + right;

        /// <summary>Each handled case adds its own bit: typed catches, finally, and faults raised by the hardware.</summary>
        public static int Exceptions()
        {
            int result = 0;
            try
            {
                Throw(1);
            }
            catch (System.InvalidOperationException e)
            {
                result += e.Message == "boom" ? 1 : 100;
            }

            try
            {
                Throw(2);
            }
            catch (System.ArgumentException)
            {
                result += 2;
            }
            finally
            {
                result += 4;
            }

            try
            {
                result += Divide(1, 0);
            }
            catch (System.DivideByZeroException)
            {
                result += 8;
            }

            try
            {
                result += HashOf(null);
            }
            catch (System.NullReferenceException)
            {
                result += 16;
            }

            try
            {
                try
                {
                    Throw(1);
                }
                finally
                {
                    result += 32;
                }
            }
            catch (System.Exception)
            {
                result += 64;
            }

            try
            {
                result += Area(null);                           // the dispatch stub faults on the null receiver
            }
            catch (System.NullReferenceException)
            {
                result += 128;
            }
            return result;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void Throw(int kind)
        {
            if (kind == 1)
                throw new System.InvalidOperationException("boom");
            throw new System.ArgumentException("bad");
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static int Divide(int dividend, int divisor) => dividend / divisor;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static int HashOf(object value) => value.GetHashCode();

        /// <summary>UTF-8 encoding of ASCII text of several lengths, which takes CoreLib's vectorized narrowing paths.</summary>
        public static int Encoding()
        {
            int total = 0;
            string text = "DOTNET_Monitor_SpinCount_and_some_more_ascii_text";
            for (int length = 0; length <= text.Length; length++)
                total += System.Text.Encoding.UTF8.GetBytes(text.Substring(0, length)).Length;
            return total;      // 0 + 1 + ... + 49
        }

        /// <summary>Vector128 operations CoreLib's text routines use; each correct result adds its bit.</summary>
        public static unsafe int Simd()
        {
            int result = 0;
            var a = Vector128.Create((ushort)65);
            var b = Vector128.Create((ushort)66);
            if (Vector128.ExtractMostSignificantBits(a.AsByte()) == 0)
                result |= 1;
            var narrowed = Vector128.Narrow(a, b);
            if (narrowed.GetElement(0) == 65 && narrowed.GetElement(8) == 66)
                result |= 2;
            char[] text = "ABCDEFGHIJKLMNOPQRSTUVWX".ToCharArray();
            fixed (char* p = text)
            {
                var loaded = Vector128.Load((ushort*)p);
                if (loaded.GetElement(0) == 'A' && loaded.GetElement(7) == 'H')
                    result |= 4;
                var high = (loaded | b) & Vector128.Create((ushort)0xFF80);
                if (high == Vector128<ushort>.Zero)
                    result |= 8;
            }
            if (System.Runtime.Intrinsics.X86.Sse41.IsSupported
                && System.Runtime.Intrinsics.X86.Sse41.TestZ(a, Vector128.Create((ushort)0xFF80)))
                result |= 16;
            byte* bytes = stackalloc byte[16];
            narrowed.Store(bytes);
            if (bytes[0] == 65 && bytes[7] == 65 && bytes[8] == 66)
                result |= 32;
            if (Vector128.IsHardwareAccelerated && Vector128<byte>.Count == 16)
                result |= 64;
            return result;
        }

        private static int s_counter;
        private static readonly int[] s_primes = { 2, 3, 5, 7, 11 };
        private static readonly string s_name = "os.net";

        /// <summary>Static fields, an array initialized from RVA data, and lazy and precise class constructors.</summary>
        public static int Statics()
        {
            int before = s_counter;
            s_counter += 2;
            int sum = 0;
            foreach (int prime in s_primes)
                sum += prime;
            return s_counter - before + sum + Registry.Count + s_name.Length + Precise.Get();
        }

        public static int Points() => new Point(10, 20).Sum();

        /// <summary>
        /// A throwing class constructor: every use, the first included, sees a TypeInitializationException; the first
        /// one wraps the constructor's own exception. Returns 3 when both hold.
        /// </summary>
        public static int FailedTypeInitializer()
        {
            int result = 0;
            try
            {
                Broken.Get();
            }
            catch (System.TypeInitializationException e) when (e.InnerException is System.InvalidOperationException)
            {
                result |= 1;
            }
            try
            {
                Broken.Get();
            }
            catch (System.TypeInitializationException)
            {
                result |= 2;
            }
            return result;
        }

        /// <summary>
        /// A class constructor that faults (a null dereference in its own code): the fault becomes a catchable
        /// TypeInitializationException wrapping NullReferenceException. Returns 1 when it does.
        /// </summary>
        public static int FaultingTypeInitializer()
        {
            try
            {
                return Faulting.Get();
            }
            catch (System.TypeInitializationException e) when (e.InnerException is System.NullReferenceException)
            {
                return 1;
            }
        }

        /// <summary><c>ldtoken</c> of a method and of a field, through expression trees. Returns 3 when both are named right.</summary>
        public static int MemberTokens()
        {
            System.Linq.Expressions.Expression<System.Func<string, string>> upper = s => s.ToUpperInvariant();
            System.Linq.Expressions.Expression<System.Func<int>> count = () => Registry.Count;
            return (((System.Linq.Expressions.MethodCallExpression)upper.Body).Method.Name == "ToUpperInvariant" ? 1 : 0)
                | (((System.Linq.Expressions.MemberExpression)count.Body).Member.Name == "Count" ? 2 : 0);
        }

        private static readonly double[] s_doubles = { 1e9, 3e9, -1.0, 1e18, 1.5e19, 7.5, 2.0 };

        /// <summary>
        /// Checked floating-point conversions (JIT helpers) in range and out of range, and floating-point remainders.
        /// Returns 127 when all seven checks hold.
        /// </summary>
        public static int CheckedConversions()
        {
            double[] d = s_doubles;
            int result = 0;
            if (checked((int)d[0]) == 1_000_000_000)
                result |= 1;
            try
            {
                _ = checked((int)d[1]);
            }
            catch (System.OverflowException)
            {
                result |= 2;
            }
            try
            {
                _ = checked((uint)d[2]);
            }
            catch (System.OverflowException)
            {
                result |= 4;
            }
            if (checked((long)d[3]) == 1_000_000_000_000_000_000L && checked((ulong)d[4]) == 15_000_000_000_000_000_000UL)
                result |= 8;
            try
            {
                _ = checked((ulong)d[2]);
            }
            catch (System.OverflowException)
            {
                result |= 16;
            }
            if (d[5] % d[6] == 1.5)
                result |= 32;
            if ((float)d[5] % (float)d[6] == 1.5f)
                result |= 64;
            return result;
        }

        public static int Shapes()
        {
            Shape triangle = new Triangle();
            Shape square = new Square();
            return triangle.Sides() + square.Sides();
        }

        public static int Arrays()
        {
            int[] values = new int[100];
            for (int i = 0; i < values.Length; i++)
                values[i] = i;
            int total = 0;
            foreach (int value in values)
                total += value;
            return total;
        }

        public static int Structs()
        {
            Pair pair;
            pair.First = 3;
            pair.Second = 4;
            return Add(pair);
        }

        public static int Strings() => "hello".Length + "os.net".Length;

        /// <summary>Builds a linked list of 1..<paramref name="count"/> on the heap and sums it.</summary>
        public static int Linked(int count)
        {
            Node head = null;
            for (int i = 1; i <= count; i++)
                head = new Node(i, head);
            int total = 0;
            for (Node node = head; node != null; node = node.Next)
                total += node.Value;
            return total;
        }

        private static int Add(Pair pair) => pair.First + pair.Second;
    }

    public static class Registry
    {
        public static readonly int Count = Seed();

        private static int Seed() => 40;
    }

    public static class Broken
    {
        private static readonly int s_value = Fail();

        static Broken()
        {
        }

        private static int Fail() => throw new System.InvalidOperationException("class constructor failure");

        public static int Get() => s_value;
    }

    public static class Faulting
    {
        private static readonly string s_missing = Missing();
        private static readonly int s_value = s_missing.Length;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static string Missing() => null;

        public static int Get() => s_value;
    }

    public static class Precise
    {
        private static readonly int s_value;

        static Precise()
        {
            s_value = 5;
        }

        public static int Get() => s_value;
    }

    public interface IArea
    {
        int Area();
    }

    public interface ICounter
    {
        int Count { get; }

        void Increment();
    }

    public interface IValue<T>
    {
        T Get();
    }

    public class Rectangle : IArea, ICounter
    {
        private readonly int _width;
        private readonly int _height;

        public Rectangle(int width, int height)
        {
            _width = width;
            _height = height;
        }

        public int Count { get; private set; }

        public int Area() => _width * _height;

        public void Increment() => Count++;
    }

    public sealed class SquareArea : Rectangle
    {
        public SquareArea(int side)
            : base(side, side)
        {
        }
    }

    public sealed class Circle : IArea
    {
        private readonly int _radius;

        public Circle(int radius) => _radius = radius;

        /// <remarks>Integer arithmetic, pi taken as 3.</remarks>
        public int Area() => 3 * _radius * _radius;
    }

    public struct Tile : IArea
    {
        private readonly int _size;

        public Tile(int size) => _size = size;

        public int Area() => _size * 2;
    }

    public sealed class Holder : IValue<int>
    {
        private readonly int _value;

        public Holder(int value) => _value = value;

        public int Get() => _value;
    }

    public sealed class Point
    {
        public readonly int X;
        public readonly int Y;

        public Point(int x, int y)
        {
            X = x;
            Y = y;
        }

        public int Sum() => X + Y;
    }

    public abstract class Shape
    {
        public abstract int Sides();
    }

    public sealed class Triangle : Shape
    {
        public override int Sides() => 3;
    }

    public class Square : Shape
    {
        public override int Sides() => 4;
    }

    public struct Pair
    {
        public int First;
        public int Second;
    }

    public sealed class Node
    {
        public readonly int Value;
        public readonly Node Next;

        public Node(int value, Node next)
        {
            Value = value;
            Next = next;
        }
    }
}
