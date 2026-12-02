using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace OsNet.Tools.AmdShaders;

/// <summary>One indirect buffer: its dwords, each one's annotation (Mesa's register name for a register's value), and the IBs it calls.</summary>
internal sealed class IndirectBuffer(string title)
{
    public string Title { get; } = title;
    public List<uint> Dwords { get; } = [];
    public List<string> Names { get; } = [];
    /// <summary>The IBs an INDIRECT_BUFFER packet of this one calls, in order, each after the dword count it follows.</summary>
    public List<(int After, IndirectBuffer Buffer)> Calls { get; } = [];
}

/// <summary>
/// One submission as RADV_DEBUG=dumpibs printed it: its IBs in order (the preamble, then the command buffer's), and
/// what the marker before it said: "PIPELINE-INDEX CAPTURE NAME".
/// </summary>
internal sealed record Submission(string Pipeline, IReadOnlyList<IndirectBuffer> Buffers)
{
    public int Index => int.Parse(Pipeline.Split(' ')[0], CultureInfo.InvariantCulture);
    public int Variant => int.Parse(Pipeline.Split(' ')[1], CultureInfo.InvariantCulture);
}

/// <summary>
/// Reads what RADV_DEBUG=dumpibs prints (Mesa's <c>ac_parse_ib()</c>, <c>src/amd/common/ac_parse_ib.c</c>): each dword
/// on a line of its own, at the start of the line indented four spaces per nesting level, then Mesa's decoding of it.
/// Only the dwords are taken as data; a register value's annotation supplies its name for listings and for
/// <see cref="RegisterClasses"/>. A line that looks like a dword at another depth fails the read, so a change to the
/// printing on a Mesa update shows up as an error, not as wrong data.
/// </summary>
internal static partial class IbDump
{
    [GeneratedRegex(@"\x1b\[[0-9;]*m")]
    private static partial Regex Colour();

    [GeneratedRegex(@"^( *)([0-9a-f]{8}|\?{8})(?: +(.*))?$")]
    private static partial Regex Dword();

    [GeneratedRegex(@"^-+ (.+) begin - (\w+) -+$")]
    private static partial Regex Begin();

    [GeneratedRegex(@"^-+ (.+) end - (\w+) -+$")]
    private static partial Regex End();

    [GeneratedRegex(@"^ +-+ nested (begin|end) -+$")]
    private static partial Regex Nested();

    /// <summary>The submissions after each <see cref="Capture.Marker"/> line, one per pipeline, in order.</summary>
    public static List<Submission> Read(string path)
    {
        var submissions = new List<Submission>();
        string pipeline = null;
        List<IndirectBuffer> buffers = null;
        var stack = new Stack<IndirectBuffer>();
        int lineNumber = 0;
        foreach (string raw in File.ReadLines(path))
        {
            lineNumber++;
            string line = Colour().Replace(raw, "").TrimEnd();
            if (line.StartsWith(Capture.Marker, StringComparison.Ordinal))
            {
                if (stack.Count != 0)
                    throw Error("a capture marker inside an IB");
                if (pipeline != null)
                    submissions.Add(new Submission(pipeline, buffers));
                string rest = line[Capture.Marker.Length..];
                pipeline = rest == "end" ? null : rest;
                buffers = [];
                continue;
            }
            if (pipeline == null)
                continue;
            Match match;
            if ((match = Begin().Match(line)).Success && stack.Count == 0)
            {
                if (match.Groups[2].Value != "GFX" && match.Groups[2].Value != "COMPUTE")
                    throw Error($"an IB for {match.Groups[2].Value}");
                var buffer = new IndirectBuffer(match.Groups[1].Value);
                buffers.Add(buffer);
                stack.Push(buffer);
            }
            else if ((match = End().Match(line)).Success && stack.Count == 1)
            {
                stack.Pop();
            }
            else if ((match = Nested().Match(line)).Success && stack.Count != 0)
            {
                if (match.Groups[1].Value == "begin")
                {
                    var nested = new IndirectBuffer("nested");
                    stack.Peek().Calls.Add((stack.Peek().Dwords.Count, nested));
                    stack.Push(nested);
                }
                else if (stack.Count > 1)
                {
                    stack.Pop();
                }
                else
                {
                    throw Error("a nested IB's end outside one");
                }
            }
            else if ((match = Dword().Match(line)).Success && stack.Count != 0 && match.Groups[1].Length < 4 * (stack.Count - 1) + 9)
            {
                if (match.Groups[1].Length != 4 * (stack.Count - 1))
                    throw Error($"a dword at depth {match.Groups[1].Length / 4} inside an IB at depth {stack.Count - 1}");
                if (match.Groups[2].Value[0] == '?')
                    throw Error("a packet runs past its IB's end");
                stack.Peek().Dwords.Add(uint.Parse(match.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                string text = match.Groups[3].Value;
                int arrow = text.IndexOf(" <-", StringComparison.Ordinal);
                stack.Peek().Names.Add(arrow > 0 ? text[..arrow].Trim() : "");
            }
        }
        if (stack.Count != 0 || pipeline != null)
            throw new FormatException($"{path}: the dump ends inside a capture (did the worker fail?)");
        return submissions;

        FormatException Error(string message) => new FormatException($"{path}:{lineNumber}: {message}");
    }
}
