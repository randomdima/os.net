namespace OsNet.Apps.DiskHelloLib
{
    public sealed class Greeter
    {
        private readonly string _greeting = "found by name";

        public string Greet(string who) => _greeting + ", " + who;

        public override string ToString() => "a greeter";
    }
}
