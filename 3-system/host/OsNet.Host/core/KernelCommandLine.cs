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

        /// <summary>
        /// The first value of <c>name=value</c> in <paramref name="text"/>, as the nucleus reads its options (where the host's
        /// configuration takes the last); null if absent.
        /// </summary>
        public static string FirstValue(string text, string name)
        {
            foreach (string token in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (token.Length > name.Length && token[name.Length] == '=' && token.StartsWith(name, StringComparison.Ordinal))
                    return token.Substring(name.Length + 1);
            }
            return null;
        }

        /// <summary>
        /// A reload's new command line keeps this boot's <c>watchdog=</c> when it sets none itself, so a guarded machine stays
        /// guarded however it is reloaded (Remote-Diagnostics-Plan.md A7): the device's own entry sets it, the run image's,
        /// which the device reloads into, does not.
        /// </summary>
        public static string WithInheritedWatchdog(string newLine, string currentLine)
            => FirstValue(currentLine, "watchdog") is { } seconds && FirstValue(newLine, "watchdog") == null ? newLine + " watchdog=" + seconds : newLine;
    }
}
