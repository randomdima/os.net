Console.WriteLine($"Hello from {typeof(Program).Assembly.GetName().Name}, loaded from the disk!");

// A type of a private library nothing has loaded yet, created and called by name, as plugins are (Tech-Debt L9).
Type greeter = Type.GetType("OsNet.Apps.DiskHelloLib.Greeter, diskhellolib", throwOnError: true);
object instance = Activator.CreateInstance(greeter);
string greeting = (string)greeter.GetMethod("Greet").Invoke(instance, ["diskhello"]);
Console.WriteLine($"diskhello: {instance} says {greeting}");
return 7;
