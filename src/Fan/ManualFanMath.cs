namespace GHelper.Linux.Fan;

/// <summary>Pure math for the manual fan follower and curve normalization.</summary>
public static class ManualFanMath
{
    /// <summary>Duty percent for temp from a 16-byte curve (8 temps + 8 pwm %).
    /// Linear between points, flat outside.</summary>
    public static int Interpolate(byte[] curve, double temp)
    {
        if (curve.Length != 16)
            return -1;
        if (temp <= curve[0])
            return curve[8];
        if (temp >= curve[7])
            return curve[15];
        for (int i = 1; i < 8; i++)
        {
            if (temp > curve[i])
                continue;
            int t0 = curve[i - 1], t1 = curve[i];
            int p0 = curve[8 + i - 1], p1 = curve[8 + i];
            if (t1 == t0)
                return p1;
            return (int)Math.Round(p0 + (p1 - p0) * (temp - t0) / (t1 - t0));
        }
        return curve[15];
    }

    /// <summary>
    /// Extract the zero-RPM spin-up threshold temperature from a 16-byte curve.
    /// Returns the temperature of the first point with non-zero duty when preceded
    /// by a 0% zone (curve[8] == 0). Returns -1 if the curve has no zero-RPM zone
    /// (always-on curve or all-zero curve).
    /// </summary>
    public static int ZeroRpmThreshold(byte[] curve)
    {
        if (curve.Length != 16 || curve[8] > 0)
            return -1;

        for (int i = 1; i < 8; i++)
        {
            if (curve[8 + i] > 0)
                return curve[i];
        }

        return -1;
    }

    /// <summary>
    /// Return a monotonic non-decreasing copy of a 16-byte fan curve (both
    /// temperatures and duty percentages non-decreasing, duties clamped to 0..100).
    /// Linux 7.4+ asus-wmi rejects falling curves with EINVAL.
    /// </summary>
    public static byte[] ClampMonotonic(byte[] curve)
    {
        if (curve.Length != 16)
            return curve;

        var result = new byte[16];
        int temp = 0, fan = 0;
        for (int i = 0; i < 8; i++)
        {
            temp = Math.Max(temp, curve[i]);
            fan = Math.Clamp(Math.Max(fan, curve[8 + i]), 0, 100);
            result[i] = (byte)Math.Min(temp, 255);
            result[8 + i] = (byte)fan;
        }
        return result;
    }

    /// <summary>Weight own temp against the hotter of the two.
    /// shift 0 = own only, 100 = follow max.</summary>
    public static double ApplyShift(double own, double other, int shift)
    {
        shift = Math.Clamp(shift, 0, 100);
        double max = Math.Max(own, other);
        return (own * (100 - shift) + max * shift) / 100.0;
    }

    /// <summary>Blend cpu and gpu temps. avg 0 = cpu only, 100 = gpu only.</summary>
    public static double ApplyAvg(double cpu, double gpu, int avg)
    {
        avg = Math.Clamp(avg, 0, 100);
        return (cpu * (100 - avg) + gpu * avg) / 100.0;
    }

    /// <summary>Firmware parity: 0 stays off, otherwise 20-100.</summary>
    public static int ClampDuty(int pct)
    {
        if (pct <= 0)
            return 0;
        return Math.Clamp(pct, 20, 100);
    }

    public static int ToDuty255(int pct) => Math.Clamp(pct, 0, 100) * 255 / 100;

    /// <summary>Rolling average of the last N samples.</summary>
    public static double Average(Queue<int> window)
    {
        if (window.Count == 0)
            return -1;
        double sum = 0;
        foreach (int v in window)
            sum += v;
        return sum / window.Count;
    }
}
