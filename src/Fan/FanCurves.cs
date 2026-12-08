using GHelper.Linux.Helpers;

namespace GHelper.Linux.Fan;

/// <summary>
/// Unified facade routing fan curve control between the direct EC follower
/// (<see cref="ManualFanService"/>) when active and the kernel asus-wmi hwmon
/// curve interface otherwise.
/// </summary>
public static class FanCurves
{
    /// <summary>Apply the saved curves of the current mode (mode switch).</summary>
    public static void ApplyMode(int mode)
    {
        ManualFanService.Sync();
        if (ManualFanService.Running)
        {
            ManualFanService.Nudge();
            return;
        }
        if (!AppConfig.IsMode("auto_apply_fans"))
            return;

        var wmi = App.Wmi;
        if (wmi == null)
            return;
        for (int fan = 0; fan < wmi.FanCount; fan++)
        {
            byte[] curve = AppConfig.GetFanConfig(fan);
            if (curve.Length == 16)
            {
                wmi.SetFanCurve(fan, curve);
                Logger.WriteLine($"AutoFans: Applied fan {fan} curve for mode {mode}");
            }
        }
    }

    /// <summary>Push one saved curve now. When the EC follower is running it
    /// reads saved curves directly, so nudge it for immediate re-evaluation.</summary>
    public static void Apply(int fan, byte[] curve)
    {
        if (ManualFanService.Running)
            ManualFanService.Nudge();
        else
            App.Wmi?.SetFanCurve(fan, curve);
    }

    /// <summary>Return fans to BIOS control until the next apply or mode switch.</summary>
    public static void Disable(int fans)
    {
        if (ManualFanService.Running)
        {
            ManualFanService.Stop();
            return;
        }
        for (int fan = 0; fan < fans; fan++)
            App.Wmi?.DisableFanCurve(fan);
    }

    public static bool IsActive(int fan) =>
        ManualFanService.Running || (App.Wmi?.IsFanCurveEnabled(fan) ?? false);
}
