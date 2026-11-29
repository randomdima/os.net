using System;
using System.Collections.Generic;

namespace OsNet.Host
{
    /// <summary>
    /// Configuration keys from the kernel command line: space-separated tokens, where <c>name=value</c> sets a key and
    /// a bare <c>flag</c> sets it to <c>true</c>. Dots in a name separate sections (<c>Shell.MaxFailures=2</c> is
    /// <c>Shell:MaxFailures</c>) unless the name already uses colons, so a key can still contain a dot.
    /// </summary>
    public static class KernelCommandLine
    {
        public static IEnumerable<KeyValuePair<string, string>> Parse(string text)
        {
            foreach (string token in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = token.IndexOf('=');
                string name = equals < 0 ? token : token.Substring(0, equals);
                if (name.Length == 0)
                    continue;
                if (!name.Contains(':'))
                    name = name.Replace('.', ':');
                yield return new KeyValuePair<string, string>(name, equals < 0 ? "true" : token.Substring(equals + 1));
            }
        }
    }
}
