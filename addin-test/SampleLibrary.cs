// A small stand-in for a CAD library, for CI: empty files with public part numbers or made-up names, at
// the paths Program.cs checks, beside look-alikes that come first when the ranking breaks.
// "assembly.iam > a.ipt, b.ipt" is an assembly that uses those parts.
using System;
using System.IO;
using System.Text;

static class SampleLibrary
{
    const string Files = """
        CTRE\Pneumatics\Manifold.iam > Body.ipt
        CTRE\Pneumatics\Body.ipt
        CTRE\Pneumatics\PCM.ipt
        CTRE\Power Distribution Panel.ipt
        Fasteners\M4 Screw 100mm.ipt
        Fasteners\M5 Screw 10mm.ipt
        Gobilda\1120-0005-0144.ipt
        Gobilda\1501-0006-0050.ipt
        Gobilda\1611-0514-0006\1611-0514-0006.iam > 1611-0514-0006.ipt, Shield.ipt
        Gobilda\1611-0514-0006\1611-0514-0006.ipt
        Gobilda\1611-0514-0006\Shield.ipt
        Gobilda\1611-0514-0008.ipt
        Gobilda\2106-4008-0400.ipt
        Gobilda\2106-4008-4000.ipt
        Gobilda\2800-0004-0010.ipt
        Gobilda\2800-0004-0012.ipt
        Gobilda\2802-0004-0010.ipt
        Gobilda\3310-0014-0036.ipt
        Gobilda\3422-0014-0036.ipt
        Gobilda\3422-0014-0060.ipt
        Gobilda\3625-0014-0096.ipt
        Gobilda\3626-0014-0072\3626-0014-0072.iam > Tire.ipt
        Gobilda\3626-0014-0072\Tire.ipt
        Gobilda\5203-2402-0003.ipt
        Gobilda\5203-2402-0014.ipt
        Gobilda\5203-2402-0019.ipt
        REV\Gripper.iam > A.ipt
        REV\A.ipt
        REV\Adapter for 21-1650.ipt
        REV\GT2 Pulley\Shim.ipt
        REV\Neo_motor_REV-21-1650.ipt
        REV\REV-11-1850.ipt
        REV\REV-11-1852.ipt
        REV\REV-11-1855.ipt
        REV\REV-21-1651.ipt
        REV\REV-21-2003.ipt
        REV\REV-21-4418.ipt
        REV\REV-31-1153.ipt
        REV\REV-31-1595.ipt
        REV\REV-41-1305.ipt
        REV\REV-41-1307.ipt
        REV\REV-41-1338.ipt
        REV\REV-41-1361.ipt
        REV\REV-41-1670.ipt
        REV\REV-41-1673.ipt
        VEX\2 in Wheel.ipt
        VEX\4 in Wheel, Traction.ipt
        VEX\Bearing_375_Hex.ipt
        VEX\Bearing_500_Hex_217-3875.ipt
        VEX\Bearing_500_Round.ipt
        VEX\Hex Shaft Spacer 0.5in.ipt
        VEX\Shaft_Hex_375.ipt
        VEX\Shaft_Hex_500_VexPro_217-4002_5000.ipt
        VEX\Wheel Tread 4 in.ipt
        WCP\Kraken_X44_WCP-0941.ipt
        WCP\Kraken_X60_WCP-0940.ipt
        WCP\Kraken_X60_Mounting_Plate.ipt
        WCP\WCP-0663.ipt
        WCP\WCP-0691.ipt
        """;

    public static string Create()
    {
        string root = Directory.CreateTempSubdirectory("shaper_sample_").FullName;
        foreach (var line in Files.Split('\n', StringSplitOptions.TrimEntries))
        {
            var asm = line.Split(" > ");
            string file = Path.Combine(root, asm[0]);
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            // Inventor keeps the names of an assembly's parts as UTF-16 text; that is all Library reads
            File.WriteAllText(file, asm.Length > 1 ? asm[1].Replace(", ", "\0") + "\0" : "", new UnicodeEncoding(false, false));
        }
        return root;
    }
}
