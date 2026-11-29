using System.Runtime.CompilerServices;

namespace OsNet.Kernel.Testing
{
    /// <summary>Casting, type tests, and virtual and interface dispatch through the managed runtime layer.</summary>
    internal static unsafe class TypeSystemTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("types.virtual_dispatch", &VirtualDispatch);
            run.Run("types.class_casts", &ClassCastsAndTypeTests);
            run.Run("types.interface_dispatch", &InterfaceDispatch);
            run.Run("types.interface_casts", &InterfaceCastsAndTypeTests);
            run.Run("types.array_covariance", &ArrayCovarianceAndCasts);
            run.Run("types.generic_interface_dispatch", &GenericInterfaceDispatch);
        }

        private interface IShape { int Corners(); }
        private interface INamed { int NameLength(); }
        private interface IValue<T> { T Get(); }

        private abstract class Shape : IShape
        {
            public abstract int Corners();
            public virtual int Weight() => 1;
        }

        private sealed class Square : Shape, INamed
        {
            public override int Corners() => 4;
            public override int Weight() => 10;
            public int NameLength() => 6;
        }

        private sealed class Triangle : Shape
        {
            public override int Corners() => 3;
        }

        private sealed class Box : IValue<int>, IValue<long>
        {
            int IValue<int>.Get() => 32;
            long IValue<long>.Get() => 64;
        }

        private sealed class OtherBox : IValue<int>
        {
            public int Get() => 1000;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object Opaque(object o) => o;

        private static void VirtualDispatch()
        {
            Shape square = (Shape)Opaque(new Square());
            Shape triangle = (Shape)Opaque(new Triangle());
            Assert.Equal(4, (ulong)square.Corners(), "abstract override");
            Assert.Equal(10, (ulong)square.Weight(), "virtual override");
            Assert.Equal(1, (ulong)triangle.Weight(), "inherited virtual");
        }

        private static void ClassCastsAndTypeTests()
        {
            object square = Opaque(new Square());
            object triangle = Opaque(new Triangle());
            Assert.True(square is Shape, "is base class");
            Assert.True(square is Square, "is exact class");
            Assert.False(square is Triangle, "is sibling class");
            Assert.True(triangle as Square == null, "as sibling yields null");
            Assert.True((square as Shape) != null, "as base class");
            Assert.False(Opaque(null) is Shape, "null is not an instance");
        }

        private static void InterfaceDispatch()
        {
            IShape shape = (IShape)Opaque(new Triangle());
            Assert.Equal(3, (ulong)shape.Corners(), "interface call via base-class implementation");
            INamed named = (INamed)Opaque(new Square());
            Assert.Equal(6, (ulong)named.NameLength(), "interface call on sealed class");

            int total = 0;
            for (int i = 0; i < 100; i++)
            {
                IShape s = (IShape)Opaque(i % 2 == 0 ? new Square() : new Triangle());
                total += s.Corners();   // polymorphic call site: exercises the dispatch cache
            }
            Assert.Equal(350, (ulong)total, "polymorphic interface call site");
        }

        private static void InterfaceCastsAndTypeTests()
        {
            object square = Opaque(new Square());
            object triangle = Opaque(new Triangle());
            Assert.True(square is INamed, "implements interface");
            Assert.False(triangle is INamed, "does not implement interface");
            Assert.True(triangle is IShape, "inherits interface from base");
            Assert.True((triangle as INamed) == null, "as interface yields null");
        }

        private static void ArrayCovarianceAndCasts()
        {
            Shape[] shapes = new Square[2];
            object array = Opaque(shapes);
            Assert.True(array is Square[], "array of exact element type");
            Assert.True(array is Shape[], "covariant array cast");
            Assert.True(array is object[], "array of references is object[]");
            Assert.False(array is Triangle[], "unrelated element type");
            shapes[0] = new Square();   // covariant store, type-checked by StelemRef
            Assert.Equal(4, (ulong)shapes[0].Corners(), "covariant store round-trip");
        }

        private static void GenericInterfaceDispatch()
        {
            object box = Opaque(new Box());
            Assert.Equal(32, (ulong)((IValue<int>)box).Get(), "IValue<int>");
            Assert.Equal(64, (ulong)((IValue<long>)box).Get(), "IValue<long>");
            Assert.True(box is IValue<int>, "generic interface type test");

            // One call site, two receiver types: the dispatch cell caches the first and resolves the other each time.
            object other = Opaque(new OtherBox());
            int total = 0;
            for (int i = 0; i < 10; i++)
                total += ((IValue<int>)(i % 2 == 0 ? box : other)).Get();
            Assert.Equal(5 * 32 + 5 * 1000, (ulong)total, "polymorphic generic interface call site");
        }
    }
}
