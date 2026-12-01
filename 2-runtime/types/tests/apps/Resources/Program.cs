using System.Reflection;
using System.Resources;
using System.Text;

namespace OsNet.Apps.Resources
{
    /// <summary>
    /// Reads manifest resources as libraries do: its own file through a stream and the names list, its own strings
    /// through a <see cref="ResourceManager"/> (as ASP.NET's string classes read theirs), and the framework's code page
    /// tables (<c>codepages.nlp</c> in System.Text.Encoding.CodePages). Returns 0 when all hold, else the first check
    /// that did not.
    /// </summary>
    public static class Program
    {
        private const string Greeting = "Hello from a manifest resource.";

        public static int Main()
        {
            Assembly assembly = typeof(Program).Assembly;
            string[] names = assembly.GetManifestResourceNames();
            Console.WriteLine("resources: " + string.Join(", ", names.Order()));
            if (!names.Contains("greeting.txt") || !names.Contains("OsNet.Apps.Resources.Strings.resources"))
                return 1;

            using (Stream stream = assembly.GetManifestResourceStream("greeting.txt"))
            {
                if (stream == null)
                    return 2;
                string text = new StreamReader(stream, Encoding.UTF8).ReadToEnd();
                Console.WriteLine("resources: greeting.txt: " + text.Trim());
                if (text.TrimEnd() != Greeting)
                    return 3;
            }
            if (assembly.GetManifestResourceStream("missing.txt") != null || assembly.GetManifestResourceInfo("greeting.txt") == null)
                return 4;

            string managed = new ResourceManager("OsNet.Apps.Resources.Strings", assembly).GetString("Greeting");
            Console.WriteLine("resources: Strings.Greeting: " + managed);
            if (managed != "Hello from a ResourceManager.")
                return 5;

            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            string euro = Encoding.GetEncoding(1252).GetString(new byte[] { 0x80 });
            Console.WriteLine("resources: 0x80 in code page 1252: " + euro);
            return euro == "€" ? 0 : 6;
        }
    }
}
