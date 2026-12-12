// Loads ShaperAddIn.dll and JIT-compiles every method, to find what stops Inventor activating it.
using System;
using System.Reflection;
using System.Runtime.CompilerServices;

AppDomain.CurrentDomain.AssemblyResolve += (_, e) => e.Name.StartsWith("Autodesk.Inventor.Interop") ? Assembly.LoadFrom(@"C:\Program Files\Autodesk\Inventor 2027\Bin\Public Assemblies\Autodesk.Inventor.Interop.dll") : null;
var asm = Assembly.LoadFrom(args[0]);
Console.WriteLine("loaded");
int bad = 0;
Type[] types;
try { types = asm.GetTypes(); }
catch (ReflectionTypeLoadException e) { foreach (var le in e.LoaderExceptions) Console.WriteLine("TYPELOAD " + le.Message); types = Array.FindAll(e.Types, t => t != null); bad++; }
foreach (var t in types)
    foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
    {
        if (m.IsAbstract || m.ContainsGenericParameters) continue;
        try { RuntimeHelpers.PrepareMethod(m.MethodHandle); }
        catch (Exception e) { bad++; Console.WriteLine($"JIT {t.FullName}.{m.Name}: {e.GetType().Name}: {e.Message}"); }
    }
try { Activator.CreateInstance(asm.GetType("ShaperAddIn.AddIn")); Console.WriteLine("ctor ok"); }
catch (Exception e) { bad++; Console.WriteLine("CTOR " + (e.InnerException ?? e)); }
Console.WriteLine(bad == 0 ? "all ok" : $"{bad} problem(s)");
