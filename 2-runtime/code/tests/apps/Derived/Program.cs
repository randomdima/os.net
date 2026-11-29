using OsNet.Apps.Objects;

namespace OsNet.Apps.Derived
{
    /// <summary>Exit code: the sum of what objects.dll's <see cref="Dispatch"/> returns for this app's subclasses, 1656 when each call reaches the right method.</summary>
    public static class Program
    {
        public static int Main()
            => Dispatch.Speak(new Cat()) + Dispatch.Name(new Kitten()) + Dispatch.Legs(new Kitten()) + Dispatch.Speak(new Kitten())
               + Dispatch.Area(new Hexagon());
    }

    public sealed class Cat : Animal
    {
        public override int Speak() => 7;
    }

    /// <summary>Its Legs is Dog's sealed override: a direct call there stays right.</summary>
    public class Kitten : Dog
    {
        public override int Speak() => 9;

        public override int Name() => 900;
    }

    public sealed class Hexagon : IArea
    {
        public int Area() => 700;
    }
}
