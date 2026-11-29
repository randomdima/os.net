using System.Runtime.CompilerServices;

// Exit code 0 when calling into the absent assembly raised FileNotFoundException and the app carried on.
try
{
    Console.WriteLine($"missing: unexpectedly got {UseLibrary()}");
    return 1;
}
catch (FileNotFoundException e)
{
    Console.WriteLine($"missing: caught {e.GetType().Name}: {e.Message}");
}
Console.WriteLine($"missing: still running, {6 * 7}");
return 0;

[MethodImpl(MethodImplOptions.NoInlining)]
static int UseLibrary() => OsNet.Apps.MissingLib.Library.Answer();
