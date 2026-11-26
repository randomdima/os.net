namespace OsNet.Apps.Fault
{
    public static class Program
    {
        public static int Main()
        {
            System.Console.WriteLine("fault: about to throw");
            Fail(3);
            return 0;
        }

        private static void Fail(int depth)
        {
            if (depth == 0)
                throw new System.InvalidOperationException("deliberate failure");
            Fail(depth - 1);
        }
    }
}
