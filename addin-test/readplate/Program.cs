// usage: ReadPlate <part.ipt> <out.json>
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using ShaperAddIn;

namespace ShaperAddIn { public class ShaperException : Exception { public ShaperException(string m) : base(m) { } } }

static class Program
{
    [DllImport("oleaut32.dll", PreserveSig = false)]
    static extern void GetActiveObject(ref Guid clsid, IntPtr reserved, [MarshalAs(UnmanagedType.IUnknown)] out object obj);

    [STAThread]
    static void Main(string[] args)
    {
        var clsid = Type.GetTypeFromProgID("Inventor.Application").GUID;
        GetActiveObject(ref clsid, IntPtr.Zero, out var o);
        var app = (Inventor.Application)o;
        var plate = PocketCad.ReadPlate(app, PocketCad.Find(app, args[0]));
        var plan = PocketCad.Compute(plate, new PocketSettings());
        File.WriteAllText(args[1], new JsonObject
        {
            ["outer"] = plate.Outer.ToText(),
            ["holes"] = new JsonArray(plate.Holes.Select(h => (JsonNode)h.ToText()).ToArray()),
            ["arcs"] = new JsonArray(plate.OuterArcs.Select(a => (JsonNode)new JsonArray(a.X, a.Y, a.R)).ToArray()),
            ["pockets"] = plan.Layout.Pockets.Count, ["axes"] = string.Join(",", plan.Layout.Axes),
            ["symmetry"] = plan.Layout.Symmetry, ["side"] = plan.Layout.Side, ["angle"] = plan.Layout.Angle,
        }.ToJsonString());
        Console.WriteLine($"holes {plate.Holes.Count}, pockets {plan.Layout.Pockets.Count}, axes [{string.Join(",", plan.Layout.Axes)}], symmetry {plan.Layout.Symmetry:0.###}, lattice {plan.Layout.Side}/{plan.Layout.Angle}");
    }
}
