using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace OsNet.Apps.Objects
{
    /// <summary>
    /// Virtual and interface calls the JIT may devirtualize, one shape per method (Runtime-Perf-Plan.md S1, §5). Each
    /// returns a sum only the right targets produce; each is compiled optimized at once, as tier-1 code would be.
    /// </summary>
    public static class Devirtualization
    {
        private const MethodImplOptions Optimized = MethodImplOptions.AggressiveOptimization;

        // Fields, not locals or readonly statics: the JIT knows only their declared types.
        public static SealedDog SomeSealedDog = new SealedDog();
        public static Dog PuppyAsDog = new Puppy();
        public static LengthVisitor SomeLengthVisitor = new LengthVisitor();
        public static Visitor CountingAsVisitor = new CountingVisitor();
        public static Plain SomePlain = new Plain();
        public static Custom SomeCustom = new Custom();
        public static StringMaker SomeStringMaker = new StringMaker();
        public static BothMakers SomeBothMakers = new BothMakers();
        public static Explicit SomeExplicit = new Explicit();
        public static Concrete SomeConcrete = new Concrete();
        public static Money SomeMoney = new Money(12);

        /// <summary>A sealed class: its own override (3), a sealed override inherited (40), an override inherited (200).</summary>
        [MethodImpl(Optimized)]
        public static int SealedClass()
        {
            SealedDog dog = SomeSealedDog;
            return dog.Speak() + dog.Legs() + dog.Name();
        }

        /// <summary>Exact types from <c>new</c>, held as the base type: Dog's (2, 200) and Puppy's (50, 300) overrides.</summary>
        [MethodImpl(Optimized)]
        public static int ExactType()
        {
            Animal dog = new Dog();
            Animal puppy = new Puppy();
            return dog.Speak() + puppy.Speak() * 10 + dog.Name() + puppy.Name();
        }

        /// <summary>A sealed override on an inexact receiver (a Puppy as Dog): direct (40); the rest dispatches (5).</summary>
        [MethodImpl(Optimized)]
        public static int FinalMethod()
        {
            Dog dog = PuppyAsDog;
            return dog.Legs() + dog.Speak();
        }

        /// <summary>
        /// A covariant return override is a new slot overriding the base's by MethodImpl: through the base's slot the call
        /// must reach the most derived override (Leaf, 3) on an exact and on an inexact receiver.
        /// </summary>
        [MethodImpl(Optimized)]
        public static int CovariantReturn()
        {
            Maker exact = new LeafMaker();
            MidMaker mid = new LeafMaker();
            Maker fromField = LeafAsMaker;
            return exact.Make().Id + mid.Make().Id * 10 + fromField.Make().Id * 100;
        }

        public static Maker LeafAsMaker = new LeafMaker();

        /// <summary>Generic virtual methods: on a sealed class (3, 1) and an exact one (2 x 10, 7 x 100).</summary>
        [MethodImpl(Optimized)]
        public static int GenericVirtual()
        {
            LengthVisitor length = SomeLengthVisitor;
            Visitor counting = new CountingVisitor();
            return length.Visit("abc") + length.Visit(new object())
                + counting.Visit("xy") * 10 + counting.Visit(7) * 100 + CountingAsVisitor.Visit(1) * 1000;
        }

        /// <summary>Overrides on generic classes over reference and value types, which upstream would share: (1 + 20) + (300 + 4000).</summary>
        [MethodImpl(Optimized)]
        public static int GenericClasses()
        {
            Cell<string> text = new TextCell();
            Cell<object> plain = new Cell<object>();
            Cell<int> number = new NumberCell();
            SealedCell<string> sealedText = new SealedCell<string>();
            return plain.Kind() + text.Kind() + number.Kind() + sealedText.Kind();
        }

        /// <summary>Default interface methods: the default (1, 10) and a class's own implementation (200).</summary>
        [MethodImpl(Optimized)]
        public static int DefaultInterface()
        {
            Plain plain = SomePlain;
            Custom custom = SomeCustom;
            IGreeter exact = new Plain();
            return ((IGreeter)plain).Greet() + exact.Greet() * 10 + ((IGreeter)custom).Greet();
        }

        /// <summary>
        /// Variance: IMaker&lt;object&gt; on a type that implements only IMaker&lt;string&gt; ("s", 1), and on one that
        /// implements both (its IMaker&lt;object&gt;: "o", 20).
        /// </summary>
        [MethodImpl(Optimized)]
        public static int Variance()
        {
            IMaker<object> strings = SomeStringMaker;
            IMaker<object> both = SomeBothMakers;
            return (strings.Make() is "s" ? 1 : 0) + (both.Make() is "o" ? 20 : 0) + (((IMaker<string>)SomeBothMakers).Make() is "b" ? 300 : 0);
        }

        /// <summary>An explicit implementation (5) beside a public method of the same name (60).</summary>
        [MethodImpl(Optimized)]
        public static int ExplicitInterface()
        {
            Explicit value = SomeExplicit;
            return ((IArea)value).Area() + value.Area() * 10;
        }

        /// <summary>A default implementation re-abstracted by a derived interface, implemented by the class (3), and a diamond resolved by it (40).</summary>
        [MethodImpl(Optimized)]
        public static int Reabstraction()
        {
            Concrete concrete = SomeConcrete;
            return ((IBase)concrete).Value() + ((ILeft)concrete).Other() * 10;
        }

        /// <summary>Boxed value types: their own overrides (12, 120 through an interface, 100) and an enum's inherited ones (1000).</summary>
        [MethodImpl(Optimized)]
        public static int ValueTypes()
        {
            object boxed = SomeMoney;
            IArea area = SomeMoney;
            object other = new Money(3);
            object size = Size.Large;
            return (boxed.ToString() == "12" ? 12 : 0) + area.Area() * 10 + (other.GetHashCode() == 3 ? 100 : 0)
                + (size.GetHashCode() == 1 && size.Equals(Size.Large) && !size.Equals(Size.Small) ? 1000 : 0);
        }

        /// <summary>Compiles <see cref="Dispatch"/> optimized against this assembly's types, before any app adds others.</summary>
        public static int WarmDispatch()
        {
            int sum = 0;
            for (int i = 0; i < 100; i++)
                sum += Dispatch.Speak(new Dog()) + Dispatch.Legs(new Puppy()) + Dispatch.Name(new SealedDog()) + Dispatch.Area(new Circle(1));
            return sum;
        }
    }

    /// <summary>Calls compiled before another app's subclasses exist (Runtime-Perf-Plan.md §6): 2-runtime/code/tests/apps/Derived calls them with its own.</summary>
    public static class Dispatch
    {
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        public static int Speak(Animal animal) => animal.Speak();

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        public static int Legs(Dog dog) => dog.Legs();

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        public static int Name(Dog dog) => dog.Name();

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        public static int Area(IArea area) => area.Area();
    }

    public class Animal
    {
        public virtual int Speak() => 1;

        public virtual int Legs() => 4;

        public virtual int Name() => 100;
    }

    public class Dog : Animal
    {
        public override int Speak() => 2;

        public sealed override int Legs() => 40;

        public override int Name() => 200;
    }

    public sealed class SealedDog : Dog
    {
        public override int Speak() => 3;
    }

    public class Puppy : Dog
    {
        public override int Speak() => 5;

        public override int Name() => 300;
    }

    public class Made
    {
        public virtual int Id => 1;
    }

    public class MidMade : Made
    {
        public override int Id => 2;
    }

    public sealed class LeafMade : MidMade
    {
        public override int Id => 3;
    }

    public class Maker
    {
        public virtual Made Make() => new Made();
    }

    public class MidMaker : Maker
    {
        public override MidMade Make() => new MidMade();
    }

    public sealed class LeafMaker : MidMaker
    {
        public override LeafMade Make() => new LeafMade();
    }

    public abstract class Visitor
    {
        public abstract int Visit<T>(T value);
    }

    public sealed class LengthVisitor : Visitor
    {
        public override int Visit<T>(T value) => value is string text ? text.Length : 1;
    }

    public class CountingVisitor : Visitor
    {
        public override int Visit<T>(T value) => typeof(T) == typeof(int) ? 7 : 2;
    }

    public class Cell<T>
    {
        public virtual int Kind() => 1;
    }

    public class TextCell : Cell<string>
    {
        public override int Kind() => 20;
    }

    public sealed class NumberCell : Cell<int>
    {
        public override int Kind() => 300;
    }

    public sealed class SealedCell<T> : Cell<T>
    {
        public override int Kind() => typeof(T) == typeof(string) ? 4000 : 9;
    }

    public interface IGreeter
    {
        int Greet() => 1;
    }

    public sealed class Plain : IGreeter
    {
    }

    public sealed class Custom : IGreeter
    {
        public int Greet() => 200;
    }

    public interface IMaker<out T>
    {
        T Make();
    }

    public sealed class StringMaker : IMaker<string>
    {
        public string Make() => "s";
    }

    public sealed class BothMakers : IMaker<string>, IMaker<object>
    {
        string IMaker<string>.Make() => "b";

        object IMaker<object>.Make() => "o";
    }

    public sealed class Explicit : IArea
    {
        int IArea.Area() => 5;

        public int Area() => 6;
    }

    public interface IBase
    {
        int Value() => 1;

        int Other() => 2;
    }

    public interface IReabstract : IBase
    {
        abstract int IBase.Value();
    }

    public interface ILeft : IBase
    {
        int IBase.Other() => 30;
    }

    public interface IRight : IBase
    {
        int IBase.Other() => 50;
    }

    public sealed class Concrete : IReabstract, ILeft, IRight
    {
        int IBase.Value() => 3;

        int IBase.Other() => 4;
    }

    public struct Money : IArea
    {
        private readonly int _amount;

        public Money(int amount) => _amount = amount;

        public int Area() => _amount;

        public override string ToString() => _amount.ToString();

        public override int GetHashCode() => _amount;
    }

    public enum Size
    {
        Small,
        Large,
    }
}
