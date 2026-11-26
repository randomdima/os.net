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
            return 0;
        }

        public static int Points() => new Point(10, 20).Sum();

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
