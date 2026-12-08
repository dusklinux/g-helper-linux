// Firmware PPT bounds resolution/sanitization and LinuxAsusWmi fan curve / 0-RPM tests.

using System.Reflection;
using System.Runtime.CompilerServices;
using GHelper.Linux.Mode;
using GHelper.Linux.Platform.Linux;

namespace GHelper.Linux.Tests;

public static class PowerLimitBoundsTests
{
    public static void RunAll()
    {
        Console.WriteLine();
        Console.WriteLine("--- PowerLimitBounds & LinuxAsusWmi ---");

        Harness.Scenario("PowerLimitBounds_Resolve_FirmwareWins", _ =>
        {
            var b = PowerLimitBounds.Resolve(new AttrRange(28, 140, 1, 80), fallbackMin: 5, fallbackMax: 150);
            Harness.AssertEqual(28, b.Min, "min");
            Harness.AssertEqual(140, b.Max, "max");
            Harness.Assert(b.FromFirmware, "from firmware");
        });

        Harness.Scenario("PowerLimitBounds_Resolve_FallsBackWhenInvalidOrNull", _ =>
        {
            var bNull = PowerLimitBounds.Resolve(null, fallbackMin: 5, fallbackMax: 150);
            Harness.AssertEqual(5, bNull.Min, "null min");
            Harness.AssertEqual(150, bNull.Max, "null max");
            Harness.Assert(!bNull.FromFirmware, "null not from firmware");

            var bInverted = PowerLimitBounds.Resolve(new AttrRange(100, 50, 1, 80), fallbackMin: 5, fallbackMax: 150);
            Harness.AssertEqual(5, bInverted.Min, "inverted min");
            Harness.AssertEqual(150, bInverted.Max, "inverted max");
            Harness.Assert(!bInverted.FromFirmware, "inverted not from firmware");
        });

        Harness.Scenario("PowerLimitBounds_For_ReadsFakeWmi", _ =>
        {
            var wmi = new FakeAsusWmi { AttributeRangeResult = new AttrRange(35, 135, 1, 80) };
            var b = PowerLimitBounds.For(wmi, AsusAttributes.PptPl1Spl, 5, 150);
            Harness.AssertEqual(35, b.Min, "For min");
            Harness.AssertEqual(135, b.Max, "For max");
            Harness.Assert(b.FromFirmware, "For from firmware");
        });

        Harness.Scenario("PowerLimitBounds_Sanitize_DropsPoisonAndClampsOutOfRange", _ =>
        {
            var fw = PowerLimitBounds.Resolve(new AttrRange(28, 140, 1, 80), fallbackMin: 5, fallbackMax: 150);
            Harness.AssertEqual(-1, fw.Sanitize(5, poisonFloor: 5), "poisoned 5W dropped");
            Harness.AssertEqual(28, fw.Sanitize(20, poisonFloor: 5), "20W below fw min clamped to 28W");
            Harness.AssertEqual(140, fw.Sanitize(160, poisonFloor: 5), "160W above fw max clamped to 140W");
            Harness.AssertEqual(95, fw.Sanitize(95, poisonFloor: 5), "95W preserved");

            var fallback = PowerLimitBounds.Resolve(null, fallbackMin: 5, fallbackMax: 150);
            Harness.AssertEqual(-1, fallback.Sanitize(200, poisonFloor: 5), "above fallback max rejected");
        });

        Harness.Scenario("LinuxAsusWmi_GetFanRpm_ZeroRpmDoesNotFallbackToNvidiaSmi", sb =>
        {
            string hwmonDir = Path.Combine(sb.TempRoot, "fake-hwmon-rpm");
            Directory.CreateDirectory(hwmonDir);
            File.WriteAllText(Path.Combine(hwmonDir, "fan1_input"), "0\n");
            File.WriteAllText(Path.Combine(hwmonDir, "fan2_input"), "0\n");

            var wmi = (LinuxAsusWmi)RuntimeHelpers.GetUninitializedObject(typeof(LinuxAsusWmi));
            typeof(LinuxAsusWmi)
                .GetField("_asusFanRpmHwmonDir", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(wmi, hwmonDir);

            // Must return 0 directly (not -1 and not a negative nvidia-smi percentage encoding).
            Harness.AssertEqual(0, wmi.GetFanRpm(0), "CPU fan 0 RPM");
            Harness.AssertEqual(0, wmi.GetFanRpm(1), "GPU fan 0 RPM");

            File.WriteAllText(Path.Combine(hwmonDir, "fan2_input"), "3100\n");
            Harness.AssertEqual(3100, wmi.GetFanRpm(1), "GPU fan 3100 RPM");
        });

        Harness.Scenario("LinuxAsusWmi_SetFanCurve_WritesMonotonicPointsForKernel74", sb =>
        {
            string curveDir = Path.Combine(sb.TempRoot, "fake-hwmon-curve");
            Directory.CreateDirectory(curveDir);
            for (int i = 1; i <= 8; i++)
            {
                File.WriteAllText(Path.Combine(curveDir, $"pwm1_auto_point{i}_temp"), "0\n");
                File.WriteAllText(Path.Combine(curveDir, $"pwm1_auto_point{i}_pwm"), "0\n");
            }
            File.WriteAllText(Path.Combine(curveDir, "pwm1_enable"), "2\n");

            var wmi = (LinuxAsusWmi)RuntimeHelpers.GetUninitializedObject(typeof(LinuxAsusWmi));
            typeof(LinuxAsusWmi)
                .GetField("_asusFanCurveHwmonDir", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(wmi, curveDir);

            var nonMonotonic = new byte[]
            {
                30, 50, 45, 60, 70, 80, 90, 100,
                0,  40, 30, 60, 50, 80, 90, 100,
            };
            wmi.SetFanCurve(0, nonMonotonic);

            int prevTemp = -1, prevPwm = -1;
            for (int i = 1; i <= 8; i++)
            {
                int t = int.Parse(File.ReadAllText(Path.Combine(curveDir, $"pwm1_auto_point{i}_temp")).Trim());
                int p = int.Parse(File.ReadAllText(Path.Combine(curveDir, $"pwm1_auto_point{i}_pwm")).Trim());
                Harness.Assert(t >= prevTemp, $"point {i} temp {t} >= {prevTemp}");
                Harness.Assert(p >= prevPwm, $"point {i} pwm {p} >= {prevPwm}");
                prevTemp = t;
                prevPwm = p;
            }
            Harness.AssertEqual("1", File.ReadAllText(Path.Combine(curveDir, "pwm1_enable")).Trim(), "pwm1_enable=1");
        });
    }
}
