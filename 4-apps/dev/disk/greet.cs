// Compiled on os.net by Roslyn: `run csc /disk/greet.cs`, then `run greet`.
using System;
using System.Linq;

Console.WriteLine("Hello from C# compiled on os.net!");
var squares = Enumerable.Range(1, 10).Select(i => i * i);
Console.WriteLine($"squares: {string.Join(", ", squares)}");
Console.WriteLine($"{Environment.ProcessorCount} CPUs, {Environment.OSVersion}");
return squares.Sum() % 256;
