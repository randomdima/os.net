using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OsNet.GpuHarness
{
    /// <summary>
    /// Python's text forms, so the harness and the system test print and write what their Python versions did: float
    /// repr and %-formatting (exact, round half to even), repr of strings, bytes and lists, str.splitlines and
    /// str.strip, json.dump with indent=2 and sort_keys, and the families of exceptions Python's code caught.
    /// </summary>
    public static class Py
    {
        /// <summary>time.monotonic(), in seconds.</summary>
        public static double Monotonic() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

        /// <summary>repr(float): the shortest round-trip digits, fixed between 1e-4 and 1e16, else 1e+16 style.</summary>
        public static string Float(double x)
        {
            if (double.IsNaN(x))
                return "nan";
            if (double.IsInfinity(x))
                return x > 0 ? "inf" : "-inf";
            if (x == 0)
                return double.IsNegative(x) ? "-0.0" : "0.0";
            string text = x.ToString("R", CultureInfo.InvariantCulture);
            bool negative = text[0] == '-';
            if (negative)
                text = text[1..];
            int exponent = 0;
            int e = text.IndexOfAny(['E', 'e']);
            if (e >= 0)
            {
                exponent = int.Parse(text[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                text = text[..e];
            }
            int dot = text.IndexOf('.', StringComparison.Ordinal);
            string digits = dot < 0 ? text : text[..dot] + text[(dot + 1)..];
            int point = (dot < 0 ? text.Length : dot) + exponent;
            int leading = 0;
            while (leading < digits.Length - 1 && digits[leading] == '0')
                leading++;
            digits = digits[leading..].TrimEnd('0');
            point -= leading;
            if (digits.Length == 0)
                digits = "0";
            int scientific = point - 1;
            string body;
            if (scientific < -4 || scientific >= 16)
                body = digits[0] + (digits.Length > 1 ? "." + digits[1..] : "") + "e" + (scientific < 0 ? "-" : "+")
                       + Math.Abs(scientific).ToString("00", CultureInfo.InvariantCulture);
            else if (point <= 0)
                body = "0." + new string('0', -point) + digits;
            else if (point >= digits.Length)
                body = digits + new string('0', point - digits.Length) + ".0";
            else
                body = digits[..point] + "." + digits[point..];
            return (negative ? "-" : "") + body;
        }

        /// <summary>f"{x:.<paramref name="digits"/>f}": the exact binary value rounded half to even.</summary>
        public static string Fixed(double x, int digits)
        {
            if (double.IsNaN(x))
                return "nan";
            if (double.IsInfinity(x))
                return x > 0 ? "inf" : "-inf";
            bool negative = double.IsNegative(x);
            long bits = BitConverter.DoubleToInt64Bits(Math.Abs(x));
            int exponent = (int)((bits >> 52) & 0x7FF);
            long mantissa = bits & ((1L << 52) - 1);
            if (exponent == 0)
                exponent = 1;
            else
                mantissa |= 1L << 52;
            exponent -= 1075;
            BigInteger numerator = mantissa * BigInteger.Pow(10, digits);
            BigInteger denominator = BigInteger.One;
            if (exponent >= 0)
                numerator <<= exponent;
            else
                denominator <<= -exponent;
            BigInteger quotient = BigInteger.DivRem(numerator, denominator, out BigInteger remainder);
            int half = (remainder * 2).CompareTo(denominator);
            if (half > 0 || (half == 0 && !quotient.IsEven))
                quotient += 1;
            string text = quotient.ToString(CultureInfo.InvariantCulture).PadLeft(digits + 1, '0');
            if (digits > 0)
                text = text[..^digits] + "." + text[^digits..];
            return (negative ? "-" : "") + text;
        }

        /// <summary>round(x, digits).</summary>
        public static double Round(double x, int digits) => double.Parse(Fixed(x, digits), CultureInfo.InvariantCulture);

        /// <summary>str(int).</summary>
        public static string Int(long value) => value.ToString(CultureInfo.InvariantCulture);

        /// <summary>repr(str).</summary>
        public static string Repr(string s)
        {
            char quote = s.Contains('\'', StringComparison.Ordinal) && !s.Contains('"', StringComparison.Ordinal) ? '"' : '\'';
            var text = new StringBuilder().Append(quote);
            foreach (Rune rune in s.EnumerateRunes())
            {
                int c = rune.Value;
                if (c == quote || c == '\\')
                    text.Append('\\').Append((char)c);
                else if (c == '\t')
                    text.Append("\\t");
                else if (c == '\n')
                    text.Append("\\n");
                else if (c == '\r')
                    text.Append("\\r");
                else if (c < 0x20 || c == 0x7F)
                    text.Append(CultureInfo.InvariantCulture, $"\\x{c:x2}");
                else if (c < 0x7F || Printable(rune))
                    text.Append(rune.ToString());
                else if (c <= 0xFF)
                    text.Append(CultureInfo.InvariantCulture, $"\\x{c:x2}");
                else if (c <= 0xFFFF)
                    text.Append(CultureInfo.InvariantCulture, $"\\u{c:x4}");
                else
                    text.Append(CultureInfo.InvariantCulture, $"\\U{c:x8}");
            }
            return text.Append(quote).ToString();
        }

        private static bool Printable(Rune rune)
        {
            switch (Rune.GetUnicodeCategory(rune))
            {
                case UnicodeCategory.Control:
                case UnicodeCategory.Format:
                case UnicodeCategory.Surrogate:
                case UnicodeCategory.PrivateUse:
                case UnicodeCategory.OtherNotAssigned:
                case UnicodeCategory.LineSeparator:
                case UnicodeCategory.ParagraphSeparator:
                case UnicodeCategory.SpaceSeparator:
                    return rune.Value == ' ';
                default:
                    return true;
            }
        }

        /// <summary>repr(bytes).</summary>
        public static string Repr(ReadOnlySpan<byte> bytes)
        {
            char quote = bytes.Contains((byte)'\'') && !bytes.Contains((byte)'"') ? '"' : '\'';
            var text = new StringBuilder("b").Append(quote);
            foreach (byte b in bytes)
            {
                if (b == quote || b == '\\')
                    text.Append('\\').Append((char)b);
                else if (b == '\t')
                    text.Append("\\t");
                else if (b == '\n')
                    text.Append("\\n");
                else if (b == '\r')
                    text.Append("\\r");
                else if (b < 0x20 || b >= 0x7F)
                    text.Append(CultureInfo.InvariantCulture, $"\\x{b:x2}");
                else
                    text.Append((char)b);
            }
            return text.Append(quote).ToString();
        }

        /// <summary>repr(list of str).</summary>
        public static string Repr(IEnumerable<string> list) => "[" + string.Join(", ", list.Select(Repr)) + "]";

        /// <summary>repr(list of int).</summary>
        public static string Repr(IEnumerable<int> list) => "[" + string.Join(", ", list.Select(v => Int(v))) + "]";

        /// <summary>str() of a value read from or built as JSON: None, True, an int or float as Python holds it.</summary>
        public static string Str(JsonNode node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String
            ? value.GetValue<string>() : Repr(node);

        /// <summary>repr() of a value read from or built as JSON.</summary>
        public static string Repr(JsonNode node)
        {
            switch (node)
            {
                case null:
                    return "None";
                case JsonObject o:
                    return "{" + string.Join(", ", o.Select(p => Repr(p.Key) + ": " + Repr(p.Value))) + "}";
                case JsonArray a:
                    return "[" + string.Join(", ", a.Select(Repr)) + "]";
                default:
                    var value = (JsonValue)node;
                    return value.GetValueKind() switch
                    {
                        JsonValueKind.String => Repr(value.GetValue<string>()),
                        JsonValueKind.True => "True",
                        JsonValueKind.False => "False",
                        JsonValueKind.Null => "None",
                        _ => NumberText(value),
                    };
            }
        }

        /// <summary>A JSON number as Python holds it: an int when written without a point or exponent, else a float.</summary>
        private static string NumberText(JsonValue value)
        {
            if (value.TryGetValue(out JsonElement element))
            {
                string raw = element.GetRawText();
                return raw.IndexOfAny(['.', 'e', 'E']) >= 0 ? Float(element.GetDouble())
                    : BigInteger.Parse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            }
            if (value.TryGetValue(out int i))
                return Int(i);
            if (value.TryGetValue(out long l))
                return Int(l);
            if (value.TryGetValue(out double d))
                return Float(d);
            if (value.TryGetValue(out float f))
                return Float(f);
            return value.ToJsonString();
        }

        /// <summary>A JSON value's number as a float.</summary>
        public static double Number(JsonNode node)
        {
            var value = (JsonValue)node;
            if (value.TryGetValue(out JsonElement element))
                return element.GetDouble();
            if (value.TryGetValue(out int i))
                return i;
            if (value.TryGetValue(out long l))
                return l;
            if (value.TryGetValue(out float f))
                return f;
            return value.GetValue<double>();
        }

        /// <summary>Python's truth of a JSON value.</summary>
        public static bool Truthy(JsonNode node) => node switch
        {
            null => false,
            JsonObject o => o.Count > 0,
            JsonArray a => a.Count > 0,
            JsonValue v => v.GetValueKind() switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False or JsonValueKind.Null => false,
                JsonValueKind.String => v.GetValue<string>().Length > 0,
                _ => Number(v) != 0,
            },
            _ => true,
        };

        /// <summary>Python's == between two JSON values (1 == 1.0).</summary>
        public static bool Equal(JsonNode a, JsonNode b)
        {
            if (a is null || b is null)
                return a is null && b is null;
            if (a is JsonValue va && b is JsonValue vb && va.GetValueKind() == JsonValueKind.Number && vb.GetValueKind() == JsonValueKind.Number)
                return Number(va) == Number(vb);
            return JsonNode.DeepEquals(a, b);
        }

        /// <summary>json.dumps(node, indent=2, sort_keys=True): ASCII only, floats in repr form.</summary>
        public static string JsonDump(JsonNode node)
        {
            var text = new StringBuilder();
            WriteJson(text, node, 0);
            return text.ToString();
        }

        private static void WriteJson(StringBuilder text, JsonNode node, int level)
        {
            switch (node)
            {
                case null:
                    text.Append("null");
                    return;
                case JsonObject o:
                    if (o.Count == 0)
                    {
                        text.Append("{}");
                        return;
                    }
                    text.Append("{\n");
                    bool first = true;
                    foreach (KeyValuePair<string, JsonNode> pair in o.OrderBy(p => p.Key, StringComparer.Ordinal))
                    {
                        if (!first)
                            text.Append(",\n");
                        first = false;
                        text.Append(' ', 2 * (level + 1));
                        JsonString(text, pair.Key);
                        text.Append(": ");
                        WriteJson(text, pair.Value, level + 1);
                    }
                    text.Append('\n').Append(' ', 2 * level).Append('}');
                    return;
                case JsonArray a:
                    if (a.Count == 0)
                    {
                        text.Append("[]");
                        return;
                    }
                    text.Append("[\n");
                    for (int i = 0; i < a.Count; i++)
                    {
                        if (i > 0)
                            text.Append(",\n");
                        text.Append(' ', 2 * (level + 1));
                        WriteJson(text, a[i], level + 1);
                    }
                    text.Append('\n').Append(' ', 2 * level).Append(']');
                    return;
                default:
                    var value = (JsonValue)node;
                    switch (value.GetValueKind())
                    {
                        case JsonValueKind.String:
                            JsonString(text, value.GetValue<string>());
                            return;
                        case JsonValueKind.True:
                            text.Append("true");
                            return;
                        case JsonValueKind.False:
                            text.Append("false");
                            return;
                        case JsonValueKind.Null:
                            text.Append("null");
                            return;
                        default:
                            text.Append(NumberText(value));
                            return;
                    }
            }
        }

        private static void JsonString(StringBuilder text, string s)
        {
            text.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': text.Append("\\\""); break;
                    case '\\': text.Append("\\\\"); break;
                    case '\n': text.Append("\\n"); break;
                    case '\r': text.Append("\\r"); break;
                    case '\t': text.Append("\\t"); break;
                    case '\b': text.Append("\\b"); break;
                    case '\f': text.Append("\\f"); break;
                    default:
                        if (c < 0x20 || c > 0x7E)
                            text.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
                        else
                            text.Append(c);
                        break;
                }
            }
            text.Append('"');
        }

        /// <summary>bytes.decode("ascii", "replace").</summary>
        public static string Ascii(ReadOnlySpan<byte> bytes)
        {
            var text = new StringBuilder(bytes.Length);
            foreach (byte b in bytes)
                text.Append(b < 0x80 ? (char)b : '\uFFFD');
            return text.ToString();
        }

        /// <summary>str.splitlines().</summary>
        public static List<string> SplitLines(string s)
        {
            var lines = new List<string>();
            int start = 0, i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                if (c is '\n' or '\r' or '\v' or '\f' or '\x1c' or '\x1d' or '\x1e' or '\x85' or (char)0x2028 or (char)0x2029)
                {
                    lines.Add(s[start..i]);
                    if (c == '\r' && i + 1 < s.Length && s[i + 1] == '\n')
                        i++;
                    start = ++i;
                }
                else
                    i++;
            }
            if (start < s.Length)
                lines.Add(s[start..]);
            return lines;
        }

        /// <summary>str.strip(): Python's whitespace, which includes U+001C-U+001F.</summary>
        public static string Strip(string s)
        {
            static bool Space(char c) => char.IsWhiteSpace(c) || c is >= '\x1c' and <= '\x1f';
            int start = 0, end = s.Length;
            while (start < end && Space(s[start]))
                start++;
            while (end > start && Space(s[end - 1]))
                end--;
            return s[start..end];
        }

        /// <summary>str.split(): runs of whitespace, no empty fields.</summary>
        public static string[] Split(string s) => s.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);

        /// <summary>Universal newlines, as text=True reads a child's output.</summary>
        public static string UniversalNewlines(string s) => s.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

        /// <summary>What Python caught as OSError: file, socket and process errors (socket.timeout included).</summary>
        public static bool IsOSError(Exception e) => e is IOException or SocketException or UnauthorizedAccessException or Win32Exception;

        /// <summary>What Python caught as ValueError: malformed numbers, images and JSON.</summary>
        public static bool IsValueError(Exception e) => e is FormatException or JsonException or OverflowException;

        /// <summary>str(e) as Python's exception would read.</summary>
        public static string Describe(Exception e)
        {
            switch (e)
            {
                case FileNotFoundException f:
                    return $"[Errno 2] No such file or directory: {Repr(f.FileName ?? QuotedPath(f.Message))}";
                case DirectoryNotFoundException d:
                    return $"[Errno 2] No such file or directory: {Repr(QuotedPath(d.Message))}";
                case UnauthorizedAccessException u:
                    return $"[Errno 13] Permission denied: {Repr(QuotedPath(u.Message))}";
                case SocketException s:
                    // .NET appends the endpoint to the message; Python's is strerror alone.
                    return s.SocketErrorCode == SocketError.TimedOut ? "timed out"
                        : $"[Errno {s.NativeErrorCode}] {new SocketException((int)s.SocketErrorCode).Message}";
                case IOException { InnerException: SocketException inner }:
                    return Describe(inner);
                default:
                    return e.Message;
            }
        }

        private static string QuotedPath(string message)
        {
            int first = message.IndexOf('\'', StringComparison.Ordinal), last = message.LastIndexOf('\'');
            return first >= 0 && last > first ? message[(first + 1)..last] : message;
        }
    }
}
