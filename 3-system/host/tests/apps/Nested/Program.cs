using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using NestedLib;

// nested: an AssemblyLoadContext of its own, as Blazor Native's views make one per guest (Desktop-Plan.md DT3). Prints a
// line per check and exits with the number that failed.
int failed = 0;
void Check(bool passed, string what)
{
    Console.WriteLine($"nested: {(passed ? "ok" : "FAILED")}: {what}");
    failed += passed ? 0 : 1;
}

Check(Probe.Next() == 1, "the app's own copy counts 1");
WeakReference weak = null;
var thread = new Thread(() =>
{
    try
    {
        weak = InContext(Check);
    }
    catch (Exception e)
    {
        Check(false, "in the context: " + e);
    }
}) { Name = "nested probe" };
thread.Start();
thread.Join();
Check(Probe.Count == 1, "the app's copy untouched by the context's");
var watch = System.Diagnostics.Stopwatch.StartNew();
while (weak != null && weak.IsAlive && watch.ElapsedMilliseconds < 10_000)
{
    GC.Collect();
    GC.WaitForPendingFinalizers();
    Thread.Sleep(50);
}
Check(weak != null && !weak.IsAlive, $"the context unloaded ({watch.ElapsedMilliseconds} ms)");
return failed;

[MethodImpl(MethodImplOptions.NoInlining)]
static WeakReference InContext(Action<bool, string> check)
{
    var context = new ProbeContext(AppContext.BaseDirectory);
    Assembly library = context.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, "nestedlib.dll"));
    check(AssemblyLoadContext.GetLoadContext(library) == context, "GetLoadContext names the context");
    Type probe = library.GetType("NestedLib.Probe", throwOnError: true)!;
    check(probe != typeof(Probe), "the context's Probe is a type of its own");
    check((int)probe.GetMethod("Next")!.Invoke(null, null)! == 1, "the context's copy has statics of its own");
    check((Type)probe.GetProperty("Contract")!.GetValue(null)! == typeof(OsNet.Apps.IAppManager), "OsNet.Abstractions is the shared copy");
    object token = Activator.CreateInstance(library.GetType("NestedLib.Token", throwOnError: true)!)!;
    object holder = Activator.CreateInstance(library.GetType("NestedLib.Holder", throwOnError: true)!, token)!;
    check(holder.GetType().GetProperty("Token")!.GetValue(holder) == token && token is not Token, "reflection binds the context's own types");
    context.Unload();
    return new WeakReference(context);
}

/// <summary>Resolves the app's private assemblies from its directory, as Blazor Native's guest context does.</summary>
sealed class ProbeContext(string directory) : AssemblyLoadContext("nested probe", isCollectible: true)
{
    protected override Assembly Load(AssemblyName name)
    {
        string path = Path.Combine(directory, name.Name + ".dll");
        return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
    }
}
