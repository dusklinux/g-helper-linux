using GHelper.Linux.Platform;
using GHelper.Linux.Platform.Linux;

namespace GHelper.Linux.Mode;

/// <summary>
/// Watt bounds for one CPU power-limit attribute (PL1 / PL2 / fPPT).
///
/// The asus-armoury backend publishes min_value/max_value per attribute and
/// rejects writes outside them with EINVAL. Firmware bounds win when readable;
/// the model table is the fallback for legacy-only kernels and non-ASUS backends.
/// </summary>
public sealed record PowerLimitBounds(int Min, int Max, bool FromFirmware)
{
    public static PowerLimitBounds Resolve(AttrRange? range, int fallbackMin, int fallbackMax)
    {
        bool hasMin = range != null && range.Min > 0;
        bool hasMax = range != null && range.Max > 0;
        int min = hasMin ? range!.Min : fallbackMin;
        int max = hasMax ? range!.Max : fallbackMax;
        if (max < min)
            return new PowerLimitBounds(fallbackMin, fallbackMax, false);
        return new PowerLimitBounds(min, max, hasMin || hasMax);
    }

    public static PowerLimitBounds For(IHardwareControl? wmi, AttrDef attr, int fallbackMin, int fallbackMax)
        => Resolve(wmi?.GetAttributeRange(attr), fallbackMin, fallbackMax);

    public bool Contains(int watts) => watts >= Min && watts <= Max;

    /// <summary>
    /// Watts safe to send, or -1 when the saved value is a poisoned legacy
    /// floor readback (issue #151) rather than user intent. Anything else is
    /// clamped into the legal firmware range.
    /// </summary>
    public int Sanitize(int watts, int poisonFloor)
    {
        if (watts <= poisonFloor)
            return -1;
        if (!FromFirmware && watts > Max)
            return -1;
        return Math.Clamp(watts, Min, Max);
    }
}
