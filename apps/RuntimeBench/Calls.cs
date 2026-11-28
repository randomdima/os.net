using System;
using System.Runtime.CompilerServices;

namespace OsNet.Apps.RuntimeBench
{
    public interface IArea
    {
        int Area(int x);
    }

    /// <summary>A small hierarchy for dispatch and casts: Shape, Polygon : Shape, and sealed leaves.</summary>
    public abstract class Shape : IArea
    {
        public abstract int Area(int x);
    }

    public abstract class Polygon : Shape
    {
    }

    public sealed class Square : Polygon
    {
        public override int Area(int x) => x * x + 1;
    }

    public sealed class Rect : Polygon
    {
        public override int Area(int x) => x * 2 + 3;
    }

    public sealed class Triangle : Polygon
    {
        public override int Area(int x) => (x >> 1) + 5;
    }

    public sealed class Circle : Shape
    {
        public override int Area(int x) => x * 3 + 7;
    }

    public sealed class Stepper
    {
        private readonly int _step;

        public Stepper(int step) => _step = step;

        public int Next(int x) => x + _step;
    }

    /// <summary>
    /// Calls with bodies small enough to inline: what devirtualization (sealed and exact types, guarded by profile) gains
    /// shows against <see cref="Static"/>, which is never inlined.
    /// </summary>
    public static class Calls
    {
        // Fields, not readonly: their values are not constants the JIT could fold.
        public static Square ExactSquare = new Square();
        public static Shape OneShape = new Square();
        public static Shape[] FourShapes = { new Square(), new Rect(), new Triangle(), new Circle() };
        public static IArea OneArea = new Rect();
        public static IArea[] FourAreas = { new Square(), new Rect(), new Triangle(), new Circle() };
        public static Func<int, int> StaticLambda = x => x * 3 + 1;
        public static Func<int, int> InstanceMethod = new Stepper(7).Next;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int NotInlined(int x) => x * 3 + 1;

        public static long Static(int n)
        {
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += NotInlined(i);
            return sum;
        }

        public static long VirtualSealed(int n)
        {
            Square shape = ExactSquare;
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += shape.Area(i);
            return sum;
        }

        public static long VirtualMonomorphic(int n)
        {
            Shape shape = OneShape;
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += shape.Area(i);
            return sum;
        }

        public static long VirtualPolymorphic(int n)
        {
            Shape[] shapes = FourShapes;
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += shapes[i & 3].Area(i);
            return sum;
        }

        public static long InterfaceMonomorphic(int n)
        {
            IArea area = OneArea;
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += area.Area(i);
            return sum;
        }

        public static long InterfacePolymorphic(int n)
        {
            IArea[] areas = FourAreas;
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += areas[i & 3].Area(i);
            return sum;
        }

        public static long DelegateStatic(int n)
        {
            Func<int, int> f = StaticLambda;
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += f(i);
            return sum;
        }

        public static long DelegateInstance(int n)
        {
            Func<int, int> f = InstanceMethod;
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += f(i);
            return sum;
        }
    }
}
