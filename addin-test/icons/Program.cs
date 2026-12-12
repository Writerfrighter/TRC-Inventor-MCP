// Builds every ribbon icon out of process and prints any error with its stack.
using System;
foreach (var k in new[] { "bolt", "bearing", "shaft", "library", "center", "belt", "check", "pockets", "panel" })
{
    try { var s = ShaperAddIn.Icons.Small(k); var l = ShaperAddIn.Icons.Large(k); Console.WriteLine($"{k}: ok {s?.GetType()}"); }
    catch (Exception e) { Console.WriteLine($"{k}: {e}"); Environment.ExitCode = 1; }
}
