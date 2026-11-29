using System;

namespace OsNet.Apps.RuntimeBench
{
    /// <summary>Type checks over a mix of types, so no check is decided at compile time or always succeeds.</summary>
    public static class Casts
    {
        private static object[] s_mixed = Array.Empty<object>();
        private static Polygon[] s_polygons = Array.Empty<Polygon>();
        private static object[] s_polygonObjects = Array.Empty<object>();
        private static object[] s_boxed = Array.Empty<object>();
        /// <summary>A Polygon[] seen as Shape[]: every store is checked against the array's element type.</summary>
        private static Shape[] s_covariant = Array.Empty<Shape>();

        public static void Prepare()
        {
            s_mixed = new object[] { new Square(), new Rect(), "text", new Circle(), new Triangle(), 12, new Square(), new object() };
            s_polygons = new Polygon[] { new Square(), new Rect(), new Triangle(), new Square() };
            s_polygonObjects = new object[] { new Square(), new Rect(), new Triangle(), new Square() };
            s_boxed = new object[16];
            for (int i = 0; i < s_boxed.Length; i++)
                s_boxed[i] = i * 7;
            s_covariant = new Polygon[64];
        }

        public static long IsSealed(int n)
        {
            object[] items = s_mixed;
            long hits = 0;
            for (int i = 0; i < n; i++)
            {
                if (items[i & 7] is Square)
                    hits += i;
            }
            return hits;
        }

        public static long IsClass(int n)
        {
            object[] items = s_mixed;
            long hits = 0;
            for (int i = 0; i < n; i++)
            {
                if (items[i & 7] is Polygon)
                    hits += i;
            }
            return hits;
        }

        public static long IsInterface(int n)
        {
            object[] items = s_mixed;
            long hits = 0;
            for (int i = 0; i < n; i++)
            {
                if (items[i & 7] is IArea)
                    hits += i;
            }
            return hits;
        }

        public static long CastClass(int n)
        {
            object[] items = s_polygonObjects;
            long sum = 0;
            for (int i = 0; i < n; i++)
            {
                var polygon = (Polygon)items[i & 3];
                sum += polygon is null ? 0 : i;
            }
            return sum;
        }

        public static long CovariantArrayStore(int n)
        {
            Shape[] target = s_covariant;
            Polygon[] source = s_polygons;
            for (int i = 0; i < n; i++)
                target[i & 63] = source[i & 3];
            long sum = 0;
            foreach (Shape shape in target)
                sum += shape.Area(1);
            return sum;
        }

        public static long Unbox(int n)
        {
            object[] boxed = s_boxed;
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += (int)boxed[i & 15];
            return sum;
        }
    }
}
