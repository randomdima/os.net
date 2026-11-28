// htmlview PATH [--size WxH] [--offscreen] [--dump PATH] [--check] [--hold]: shows a markup file full screen
// (UI-Engine-Plan.md §4.11). The engine's layers arrive in U1.1-U1.8; until then the viewer reads the file and says so.
if (args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
{
    Console.WriteLine("htmlview: usage: htmlview PATH [--size WxH] [--offscreen] [--dump PATH] [--check] [--hold]");
    return 2;
}
string path = args[0];
if (!File.Exists(path))
{
    Console.WriteLine($"htmlview: {path}: no such file");
    return 2;
}
Console.WriteLine($"htmlview: {path}: {new FileInfo(path).Length} bytes; the engine does not render yet (UI-Engine-Plan.md §6, U1.1-U1.8)");
return 3;
