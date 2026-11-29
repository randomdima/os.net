using System.Text.Json;
using OsNet.Ui.Text;

namespace OsNet.Ui.Tests;

/// <summary>UAX #14 against ICU's line breaking (4-apps/ui/tests/reference/text/breaks.json): the reference pages' texts, every pair of classes, probes.</summary>
public class LineBreakerTests
{
    /// <summary>South East Asian text (class SA): ICU breaks it with dictionaries, which U1 does not have.</summary>
    private static bool NeedsDictionary(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            int code = char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? char.ConvertToUtf32(text[i], text[++i]) : text[i];
            if (LineBreakData.Of(code) % 64 == (int)LineBreakClass.SA)
                return true;
        }
        return false;
    }

    [Fact]
    public void BreaksAreIcusAsChromiumBreaksLines()
    {
        using JsonDocument reference = JsonDocument.Parse(File.ReadAllText(Repository.Path("4-apps/ui/tests/reference/text/breaks.json")));
        var breaks = new List<BreakOpportunity>();
        var mismatches = new List<string>();
        int compared = 0;
        foreach (JsonElement item in reference.RootElement.GetProperty("breaks").EnumerateArray())
        {
            string text = item[0].GetString()!;
            if (NeedsDictionary(text))
                continue;
            compared++;
            int[] theirs = item[1].EnumerateArray().Select(p => p.GetInt32()).ToArray();
            LineBreaker.FindBreaks(text, breaks);
            int[] ours = breaks.Select(b => b.Position).ToArray();
            if (!ours.SequenceEqual(theirs))
                mismatches.Add($"{Describe(text)}: ours [{string.Join(",", ours)}], ICU [{string.Join(",", theirs)}]");
        }
        Assert.True(mismatches.Count == 0, $"{mismatches.Count} of {compared} differ:\n" + string.Join("\n", mismatches.Take(40)));
        Assert.True(compared > 6100, $"only {compared} compared");
    }

    private static string Describe(string text)
    {
        var parts = new List<string>();
        for (int i = 0; i < text.Length; i++)
        {
            int code = char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? char.ConvertToUtf32(text[i], text[++i]) : text[i];
            parts.Add($"{code:X4}:{(LineBreakClass)(LineBreakData.Of(code) % 64)}");
        }
        return text.Length > 12 ? JsonSerializer.Serialize(text) : string.Join(" ", parts);
    }

    [Fact]
    public void MandatoryBreaksFollowLineEnds()
    {
        var breaks = new List<BreakOpportunity>();
        LineBreaker.FindBreaks("one\ntwo\r\nthree four", breaks);
        Assert.Equal([new BreakOpportunity(4, true), new BreakOpportunity(9, true), new BreakOpportunity(15, false)], breaks);
    }
}
