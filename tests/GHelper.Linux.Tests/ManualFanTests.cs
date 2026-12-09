// Manual fan follower math, zero-RPM policy, and EC probe tests.

using GHelper.Linux.Fan;

namespace GHelper.Linux.Tests;

public static class ManualFanTests
{
    // Always-on test curve: 30C->10%, 40C->20%, 50C->40%, flat 40% thereafter
    private static byte[] AlwaysOnCurve() => new byte[]
    {
        30, 40, 50, 60, 70, 80, 90, 100,
        10, 20, 40, 40, 40, 40, 40, 40,
    };

    // Zero-RPM CPU curve: 0% below 80C, 30% -> 100% from 80C to 95C
    private static byte[] CpuZeroRpmCurve() => new byte[]
    {
        30, 50, 70, 79, 80, 85, 90, 95,
        0,  0,  0,  0,  30, 50, 75, 100,
    };

    // Zero-RPM GPU curve: 0% below 60C, 25% -> 100% from 60C to 84C
    private static byte[] GpuZeroRpmCurve() => new byte[]
    {
        30, 45, 55, 59, 60, 68, 76, 84,
        0,  0,  0,  0,  25, 45, 70, 100,
    };

    public static void RunAll()
    {
        Console.WriteLine();
        Console.WriteLine("--- ManualFanMath ---");

        Harness.Scenario("Interpolate_BelowFirstPoint_UsesFirstPwm", _ =>
            Harness.AssertEqual(10, ManualFanMath.Interpolate(AlwaysOnCurve(), 20), "duty at 20C"));

        Harness.Scenario("Interpolate_AboveLastPoint_UsesLastPwm", _ =>
            Harness.AssertEqual(40, ManualFanMath.Interpolate(AlwaysOnCurve(), 120), "duty at 120C"));

        Harness.Scenario("Interpolate_ExactPoint", _ =>
            Harness.AssertEqual(20, ManualFanMath.Interpolate(AlwaysOnCurve(), 40), "duty at 40C"));

        Harness.Scenario("Interpolate_Midpoint_IsLinear", _ =>
            Harness.AssertEqual(30, ManualFanMath.Interpolate(AlwaysOnCurve(), 45), "duty at 45C"));

        Harness.Scenario("Interpolate_DuplicateTempPoints_NoDivByZero", _ =>
        {
            var c = new byte[] { 30, 40, 40, 60, 70, 80, 90, 100, 10, 20, 35, 40, 40, 40, 40, 40 };
            Harness.AssertEqual(20, ManualFanMath.Interpolate(c, 40), "duty at duplicated 40C");
            Harness.AssertEqual(35, ManualFanMath.Interpolate(c, 41), "duty at 41C");
        });

        Harness.Scenario("Interpolate_WrongLength_ReturnsMinusOne", _ =>
            Harness.AssertEqual(-1, ManualFanMath.Interpolate(new byte[3], 50), "bad curve"));

        Harness.Scenario("ZeroRpmThreshold_ExtractsFirstSpinPoint", _ =>
        {
            Harness.AssertEqual(80, ManualFanMath.ZeroRpmThreshold(CpuZeroRpmCurve()), "CPU 80C threshold");
            Harness.AssertEqual(60, ManualFanMath.ZeroRpmThreshold(GpuZeroRpmCurve()), "GPU 60C threshold");
            Harness.AssertEqual(-1, ManualFanMath.ZeroRpmThreshold(AlwaysOnCurve()), "always-on curve has no zero-RPM zone");
            Harness.AssertEqual(-1, ManualFanMath.ZeroRpmThreshold(new byte[16]), "all-zero curve returns -1");
            Harness.AssertEqual(-1, ManualFanMath.ZeroRpmThreshold(new byte[4]), "invalid length returns -1");
        });

        Harness.Scenario("ClampMonotonic_EnforcesNonDecreasingTempsAndDuties", _ =>
        {
            var falling = new byte[]
            {
                30, 50, 45, 60, 70, 80, 90, 100,
                0,  30, 20, 50, 40, 75, 120, 100,
            };
            var clamped = ManualFanMath.ClampMonotonic(falling);
            Harness.AssertEqual("30,50,50,60,70,80,90,100", string.Join(",", clamped[..8]), "monotonic temps");
            Harness.AssertEqual("0,30,30,50,50,75,100,100", string.Join(",", clamped[8..]), "monotonic duties");
        });

        Harness.Scenario("ApplyShift_ZeroFollowsOwn", _ =>
            Harness.AssertEqual(50.0, ManualFanMath.ApplyShift(50, 80, 0), "shift 0"));

        Harness.Scenario("ApplyShift_HundredFollowsMax", _ =>
            Harness.AssertEqual(80.0, ManualFanMath.ApplyShift(50, 80, 100), "shift 100"));

        Harness.Scenario("ApplyShift_FiftyIsHalfway", _ =>
            Harness.AssertEqual(65.0, ManualFanMath.ApplyShift(50, 80, 50), "shift 50"));

        Harness.Scenario("ApplyShift_OwnHotterThanOther_NoChange", _ =>
            Harness.AssertEqual(80.0, ManualFanMath.ApplyShift(80, 50, 50), "own is max"));

        Harness.Scenario("ApplyAvg_Blend", _ =>
        {
            Harness.AssertEqual(40.0, ManualFanMath.ApplyAvg(40, 90, 0), "avg 0 = cpu");
            Harness.AssertEqual(90.0, ManualFanMath.ApplyAvg(40, 90, 100), "avg 100 = gpu");
            Harness.AssertEqual(65.0, ManualFanMath.ApplyAvg(40, 90, 50), "avg 50 = mid");
        });

        Harness.Scenario("ClampDuty_ZeroStaysOff", _ =>
            Harness.AssertEqual(0, ManualFanMath.ClampDuty(0), "off stays off"));

        Harness.Scenario("ClampDuty_FloorTwenty_CapHundred", _ =>
        {
            Harness.AssertEqual(20, ManualFanMath.ClampDuty(1), "1 -> 20");
            Harness.AssertEqual(20, ManualFanMath.ClampDuty(19), "19 -> 20");
            Harness.AssertEqual(55, ManualFanMath.ClampDuty(55), "55 passes");
            Harness.AssertEqual(100, ManualFanMath.ClampDuty(150), "150 -> 100");
        });

        Harness.Scenario("ToDuty255_ScaleAndMyAsusParity", _ =>
        {
            Harness.AssertEqual(0, ManualFanMath.ToDuty255(0), "0%");
            Harness.AssertEqual(0x4C, ManualFanMath.ToDuty255(30), "30%");
            Harness.AssertEqual(0x59, ManualFanMath.ToDuty255(35), "35%");
            Harness.AssertEqual(127, ManualFanMath.ToDuty255(50), "50%");
            Harness.AssertEqual(0x99, ManualFanMath.ToDuty255(60), "60%");
            Harness.AssertEqual(255, ManualFanMath.ToDuty255(100), "100%");
        });

        Harness.Scenario("Average_EmptyAndRolling", _ =>
        {
            Harness.AssertEqual(-1.0, ManualFanMath.Average(new Queue<int>()), "empty window");
            var q = new Queue<int>(new[] { 40, 50, 60 });
            Harness.AssertEqual(50.0, ManualFanMath.Average(q), "avg of 40,50,60");
        });

        Console.WriteLine();
        Console.WriteLine("--- ManualFanPolicy ---");

        var own = new FanBlend(Window: 1, Shift: 0, Avg: -1, ZeroHysteresis: 8, MinSpinSeconds: 0, MaxDuty: 70, MaxStepUp: 100, MaxStepDown: 100);
        byte[] DualCurve(int fan) => fan == 1 ? GpuZeroRpmCurve() : CpuZeroRpmCurve();

        Harness.Scenario("Policy_AlwaysOnCurve_FollowsOwnSensor", _ =>
        {
            var step = new ManualFanPolicy().Next(45, 50, 2, own, _ => AlwaysOnCurve());
            Harness.AssertEqual("30,40", string.Join(",", step.Duty!), "cpu 45C, gpu 50C");
        });

        Harness.Scenario("Policy_ZeroRpm_StaysOffInLinearInterpolationGap", _ =>
        {
            // Curve has 70C->0%, 80C->30%. Linear interpolation at 75C would be 15% (clamped to 20%),
            // but Schmitt trigger keeps the fan at 0% until threshold (80C) is reached.
            var gapCurve = new byte[]
            {
                30, 50, 70, 80, 85, 90, 95, 100,
                0,  0,  0,  30, 50, 75, 90, 100,
            };
            var p = new ManualFanPolicy();
            Harness.AssertEqual(0, p.Next(75, 40, 1, own, _ => gapCurve).Duty![0], "75C stays 0%");
            Harness.AssertEqual(30, p.Next(80, 40, 1, own, _ => gapCurve).Duty![0], "80C spins up to 30%");
        });

        Harness.Scenario("Policy_ZeroRpm_SchmittTriggerHysteresis", _ =>
        {
            var p = new ManualFanPolicy();
            // Below 80C -> 0%
            Harness.AssertEqual(0, p.Next(79, 40, 1, own, DualCurve).Duty![0], "79C stays off");
            // Reaches 80C -> spins up to 30%
            Harness.AssertEqual(30, p.Next(80, 40, 1, own, DualCurve).Duty![0], "80C spins up");
            // Inside deadband (72 < temp < 80) -> coasts smoothly at 20% floor without chattering
            Harness.AssertEqual(20, p.Next(75, 40, 1, own, DualCurve).Duty![0], "75C holds 20%");
            Harness.AssertEqual(20, p.Next(73, 40, 1, own, DualCurve).Duty![0], "73C holds 20%");
            // Drops to turnOff (80 - 8 = 72C) -> stops
            Harness.AssertEqual(0, p.Next(72, 40, 1, own, DualCurve).Duty![0], "72C stops fan");
            // Re-warming below 80C stays off until 80C
            Harness.AssertEqual(0, p.Next(76, 40, 1, own, DualCurve).Duty![0], "76C stays off until 80C");
        });

        Harness.Scenario("Policy_ZeroRpm_MinSpinHold", _ =>
        {
            var holdBlend = new FanBlend(Window: 1, Shift: 0, Avg: -1, ZeroHysteresis: 8, MinSpinSeconds: 3, MaxDuty: 70, MaxStepUp: 100, MaxStepDown: 100);
            var p = new ManualFanPolicy();
            Harness.AssertEqual(30, p.Next(80, 40, 1, holdBlend, DualCurve).Duty![0], "tick 1: spin up");
            Harness.AssertEqual(20, p.Next(60, 40, 1, holdBlend, DualCurve).Duty![0], "tick 2: hold min spin");
            Harness.AssertEqual(20, p.Next(60, 40, 1, holdBlend, DualCurve).Duty![0], "tick 3: hold min spin");
            Harness.AssertEqual(0, p.Next(60, 40, 1, holdBlend, DualCurve).Duty![0], "tick 4: release to 0%");
        });

        Harness.Scenario("Policy_AlderLakeMicroSpikeRejected_FastAttackBypassed", _ =>
        {
            var smoothBlend = new FanBlend(Window: 4, Shift: 0, Avg: -1, ZeroHysteresis: 8, MinSpinSeconds: 0, MaxDuty: 70, MaxStepUp: 100, MaxStepDown: 100);
            var p = new ManualFanPolicy();
            p.Next(50, 40, 1, smoothBlend, DualCurve);
            p.Next(50, 40, 1, smoothBlend, DualCurve);
            p.Next(50, 40, 1, smoothBlend, DualCurve);
            // Single 1s spike to 82C -> 4-tick avg is 58C < 80C -> fan stays at 0%
            Harness.AssertEqual(0, p.Next(82, 40, 1, smoothBlend, DualCurve).Duty![0], "1s 82C spike rejected");
            // Heavy sustained jump to 91C (>= CpuFastAttackTemp 90C) -> bypasses averaging immediately, capped at 70%
            int fastDuty = p.Next(91, 40, 1, smoothBlend, DualCurve).Duty![0];
            Harness.AssertEqual(70, fastDuty, "fast-attack at 91C capped at 70%");
        });

        Harness.Scenario("Policy_AsymmetricThresholds_IndependentSensors", _ =>
        {
            var p = new ManualFanPolicy();
            // CPU 75C (< 80C) and GPU 45C (< 60C) -> both 0%
            Harness.AssertEqual("0,0", string.Join(",", p.Next(75, 45, 2, own, DualCurve).Duty!), "both below threshold");
            // CPU 75C (< 80C) and GPU 60C (>= 60C) -> CPU 0%, GPU 25%
            Harness.AssertEqual("0,25", string.Join(",", p.Next(75, 60, 2, own, DualCurve).Duty!), "only GPU spins at 60C");
        });

        Harness.Scenario("Policy_D3ColdGpu_SilenceAndSharedHeatpipeAssist", _ =>
        {
            var p = new ManualFanPolicy();
            // dGPU in D3cold (gpu=0), CPU at 82C -> CPU spins (38%), GPU stays 0%
            var s1 = p.Next(82, 0, 2, own, DualCurve);
            Harness.Assert(!p.HeatpipeAssist, "assist off at 82C");
            Harness.AssertEqual("38,0", string.Join(",", s1.Duty!), "GPU fan 0% while D3cold at 82C CPU");

            // CPU hits 88C (>= HeatpipeAssistOn) -> GPU fan assists via CPU curve (65%)
            var s2 = p.Next(88, 0, 2, own, DualCurve);
            Harness.Assert(p.HeatpipeAssist, "assist on at 88C");
            Harness.AssertEqual("65,65", string.Join(",", s2.Duty!), "GPU fan assists at 88C CPU");

            // CPU drops to 82C (> HeatpipeAssistOff 80C) -> assist stays latched
            var s3 = p.Next(82, 0, 2, own, DualCurve);
            Harness.Assert(p.HeatpipeAssist, "assist stays latched above 80C");
            Harness.Assert(s3.Duty![1] > 0, "GPU fan still assisting at 82C");

            // CPU drops to 80C (<= HeatpipeAssistOff) -> assist releases, GPU fan returns to 0%
            var s4 = p.Next(80, 0, 2, own, DualCurve);
            Harness.Assert(!p.HeatpipeAssist, "assist released at 80C");
            Harness.AssertEqual(0, s4.Duty![1], "GPU fan 0% after assist release");
        });

        Harness.Scenario("Policy_OverheatPerSensor_InstantaneousCpu95_Gpu85", _ =>
        {
            var smoothBlend = new FanBlend(Window: 4, Shift: 0, Avg: -1, MaxDuty: 70, MaxStepUp: 100, MaxStepDown: 100);
            var p = new ManualFanPolicy();
            p.Next(40, 40, 2, smoothBlend, DualCurve);
            p.Next(40, 40, 2, smoothBlend, DualCurve);
            p.Next(40, 40, 2, smoothBlend, DualCurve);

            // Instantaneous CPU 95C triggers MaxDuty (70%) on both fans despite cold history
            Harness.AssertEqual("70,70", string.Join(",", p.Next(95, 40, 2, smoothBlend, DualCurve).Duty!), "CPU 95C overheat capped at 70%");
            Harness.Assert(p.Overheat, "overheat latched");

            // GPU at 80C (>= GpuOverheatOff 78C) keeps overheat latched even when CPU cools to 60C
            Harness.AssertEqual("70,70", string.Join(",", p.Next(60, 80, 2, smoothBlend, DualCurve).Duty!), "GPU 80C holds overheat at 70%");

            // Both under clear thresholds (CPU < 88C and GPU < 78C) -> overheat clears
            p.Next(60, 77, 2, smoothBlend, DualCurve);
            Harness.Assert(!p.Overheat, "overheat cleared below 88C/78C");
        });

        Harness.Scenario("Policy_GradualRampAnd70PercentCap", _ =>
        {
            var gradual = new FanBlend(Window: 1, Shift: 0, Avg: -1, ZeroHysteresis: 8, MinSpinSeconds: 0, MaxDuty: 70, MaxStepUp: 8, MaxStepDown: 6);
            var p = new ManualFanPolicy();
            // Even on sudden 95C overheat from 0%, fan starts gently at 20% and steps +8%/s up to 70% max
            Harness.AssertEqual(20, p.Next(95, 40, 1, gradual, DualCurve).Duty![0], "tick 1: gentle 20% start");
            Harness.AssertEqual(28, p.Next(95, 40, 1, gradual, DualCurve).Duty![0], "tick 2: +8% -> 28%");
            Harness.AssertEqual(36, p.Next(95, 40, 1, gradual, DualCurve).Duty![0], "tick 3: +8% -> 36%");
            for (int i = 0; i < 6; i++)
                p.Next(95, 40, 1, gradual, DualCurve);
            Harness.AssertEqual(70, p.Next(95, 40, 1, gradual, DualCurve).Duty![0], "caps at 70% max");
            // Cooling down ramps smoothly -6%/s before stopping at 0%
            Harness.AssertEqual(64, p.Next(50, 40, 1, gradual, DualCurve).Duty![0], "cool tick 1: -6% -> 64%");
        });

        Harness.Scenario("Policy_CpuTempLost_GiveBackOnThird", _ =>
        {
            var p = new ManualFanPolicy();
            var s1 = p.Next(0, 50, 2, own, DualCurve);
            var s2 = p.Next(-1, 50, 2, own, DualCurve);
            var s3 = p.Next(0, 50, 2, own, DualCurve);
            Harness.Assert(s1.Duty == null && !s1.GiveBack && !s2.GiveBack, "two misses hold");
            Harness.Assert(s3.GiveBack, "third miss gives back to BIOS");
        });

        Console.WriteLine();
        Console.WriteLine("--- EcProbe ---");

        Harness.Scenario("Probe_Ok", _ =>
        {
            var p = EcProbe.Parse("probe ok lpc 18 2 3100 2900");
            Harness.Assert(p.Ok && p.Link == "lpc" && p.Version == 18 && p.Fans == 2 && p.Rpm0 == 3100, "fields");
            Harness.AssertEqual<string?>(null, p.Reject(3000), "tach within 15%");
            Harness.AssertEqual<string?>(null, p.Reject(0), "no hwmon tach");
        });

        Harness.Scenario("Probe_HidLinkThreeFans", _ =>
        {
            var p = EcProbe.Parse("probe ok hid 5 3 900 800 700");
            Harness.Assert(p.Ok && p.Link == "hid" && p.Version == 5 && p.Fans == 3 && p.Rpm0 == 900, "fields");
        });

        Harness.Scenario("Probe_TachMismatchRejected", _ =>
            Harness.AssertEqual<string?>("tach ec=3100 hwmon=5000",
                EcProbe.Parse("probe ok lpc 18 2 3100 2900").Reject(5000), "foreign EC"));

        Harness.Scenario("Probe_NoReason", _ =>
            Harness.AssertEqual<string?>("odm", EcProbe.Parse("probe no odm").Reject(3000), "reason"));

        Harness.Scenario("Probe_OldHelperRejected", _ =>
            Harness.AssertEqual<string?>("helper", EcProbe.Parse("probe 18 2 3100 2900").Reject(3000), "old reply"));
    }
}
