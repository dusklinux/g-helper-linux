namespace GHelper.Linux.Fan;

/// <summary>
/// Temperature &amp; hysteresis knobs for the manual EC follower:
///   Window         rolling average in ticks (fan_hysteresis, default 4)
///   Shift          own vs hotter sensor weight 0-100 (fan_shift, default 0 = independent)
///   Avg            fixed CPU/GPU mix 0-100 (fan_avg, default -1 = off)
///   ZeroHysteresis °C deadband below curve's zero-RPM threshold before stopping (default 8)
///   MinSpinSeconds minimum seconds a fan stays spinning once started (default 8)
///   MaxDuty        maximum fan duty percent cap (default 70)
///   MaxStepUp      maximum duty % increase per 1s tick (default 8)
///   MaxStepDown    maximum duty % decrease per 1s tick (default 6)
/// </summary>
public readonly record struct FanBlend(
    int Window,
    int Shift,
    int Avg,
    int ZeroHysteresis = 8,
    int MinSpinSeconds = 8,
    int MaxDuty = 70,
    int MaxStepUp = 8,
    int MaxStepDown = 6);

/// <summary>One tick: duty percent per fan (null = nothing to send), or
/// GiveBack when the fans must go back to the BIOS.</summary>
public readonly record struct FanStep(int[]? Duty, bool GiveBack);

/// <summary>
/// Temperatures to fan duty for the manual EC follower:
///   - 4-tick rolling average (suppresses 1s Alder Lake micro-spikes) with
///     instantaneous fast-attack bypass on sudden heavy loads (CPU &gt;= 90°C, GPU &gt;= 78°C)
///   - Curve-driven Schmitt-trigger zero-RPM hysteresis + minimum spin hold
///     (prevents 0%&lt;-&gt;20% chattering near threshold)
///   - Independent CPU/GPU sensors by default; when the dGPU is D3cold/suspended
///     (gpu &lt;= 0), GPU fan stays at 0% unless shared-heatpipe CPU assist engages (&gt;= 88°C)
///   - Instantaneous per-sensor overheat guard: ramps smoothly to MaxDuty (default 70%)
///     at CPU &gt;= 95°C or GPU &gt;= 85°C until CPU &lt; 88°C and GPU &lt; 78°C
///   - Slew-rate limiter: gradual ramp-up (+8%/s from 20% start) and ramp-down (-6%/s),
///     hard-capped at MaxDuty (default 70%) to protect fan bearings
///   - Sensor-loss fail-safe: 3 consecutive invalid CPU readings return fans to BIOS
/// </summary>
public sealed class ManualFanPolicy
{
    public const int DefaultMaxDuty = 70;

    public const int CpuOverheatOn = 95;
    public const int CpuOverheatOff = 88;
    public const int GpuOverheatOn = 85;
    public const int GpuOverheatOff = 78;

    public const int CpuFastAttackTemp = 90;
    public const int GpuFastAttackTemp = 78;

    public const int HeatpipeAssistOn = 88;
    public const int HeatpipeAssistOff = 80;

    private const int MaxTempFailures = 3;

    private readonly Queue<int> _cpu = new();
    private readonly Queue<int> _gpu = new();
    private int _tempFailures;
    private bool _heatpipeAssist;

    private bool[] _spinning = new bool[3];
    private int[] _spinTicks = new int[3];
    private int[] _lastDuty = new int[3];

    public bool Overheat { get; private set; }
    public bool HeatpipeAssist => _heatpipeAssist;

    /// <summary>curve(fan) gives the 16-byte curve of a fan. A CPU temp
    /// &lt;= 0 skips the tick; three in a row give the fans back.</summary>
    public FanStep Next(int cpu, int gpu, int fans, FanBlend blend, Func<int, byte[]> curve)
    {
        if (cpu <= 0)
            return new(null, ++_tempFailures >= MaxTempFailures);
        _tempFailures = 0;

        if (fans > _spinning.Length)
        {
            Array.Resize(ref _spinning, fans);
            Array.Resize(ref _spinTicks, fans);
            Array.Resize(ref _lastDuty, fans);
        }

        int window = Math.Clamp(blend.Window, 1, 30);
        Push(_cpu, cpu, window);
        if (gpu > 0)
            Push(_gpu, gpu, window);
        else
            _gpu.Clear();

        // Instantaneous per-sensor overheat guard (zero rolling-average lag).
        bool hotNow = cpu >= CpuOverheatOn || (gpu > 0 && gpu >= GpuOverheatOn);
        bool coolEnough = cpu < CpuOverheatOff && (gpu <= 0 || gpu < GpuOverheatOff);
        Overheat = hotNow || (Overheat && !coolEnough);

        double avgCpu = ManualFanMath.Average(_cpu);
        double effCpu = cpu >= CpuFastAttackTemp ? Math.Max(avgCpu, cpu) : avgCpu;

        bool gpuOk = _gpu.Count > 0;
        double avgGpu = gpuOk ? ManualFanMath.Average(_gpu) : -1;
        double effGpu = gpuOk && gpu >= GpuFastAttackTemp ? Math.Max(avgGpu, gpu) : avgGpu;

        double cpuSrc, gpuSrc;
        if (gpuOk)
        {
            _heatpipeAssist = false;
            if (blend.Avg >= 0)
            {
                cpuSrc = gpuSrc = ManualFanMath.ApplyAvg(effCpu, effGpu, blend.Avg);
            }
            else
            {
                cpuSrc = ManualFanMath.ApplyShift(effCpu, effGpu, blend.Shift);
                gpuSrc = ManualFanMath.ApplyShift(effGpu, effCpu, blend.Shift);
            }
        }
        else
        {
            // dGPU is in D3cold/Eco: never feed CPU temp into the lower GPU curve.
            // Only engage shared-heatpipe assist if CPU itself gets very hot.
            cpuSrc = effCpu;
            _heatpipeAssist = effCpu >= HeatpipeAssistOn || (_heatpipeAssist && effCpu > HeatpipeAssistOff);
            gpuSrc = _heatpipeAssist ? effCpu : -1;
        }

        int deadband = Math.Clamp(blend.ZeroHysteresis, 0, 25);
        int minSpin = Math.Clamp(blend.MinSpinSeconds, 0, 60);
        int maxDuty = Math.Clamp(blend.MaxDuty, 20, 100);
        int stepUp = Math.Clamp(blend.MaxStepUp, 1, 100);
        int stepDown = Math.Clamp(blend.MaxStepDown, 1, 100);

        var duty = new int[fans];
        for (int fan = 0; fan < fans; fan++)
        {
            int target;
            if (Overheat)
            {
                target = maxDuty;
                _spinning[fan] = true;
                _spinTicks[fan] = Math.Min(_spinTicks[fan] + 1, int.MaxValue - 1);
            }
            // GPU fan while dGPU is D3cold/asleep.
            else if (fan == 1 && !gpuOk)
            {
                if (!_heatpipeAssist)
                {
                    target = 0;
                    _spinning[fan] = false;
                    _spinTicks[fan] = 0;
                }
                else
                {
                    // Shared-heatpipe assist: drive GPU fan from CPU's curve.
                    target = Math.Min(maxDuty, Math.Max(20, ManualFanMath.ClampDuty(ManualFanMath.Interpolate(curve(0), effCpu))));
                    _spinning[fan] = true;
                    _spinTicks[fan] = Math.Min(_spinTicks[fan] + 1, int.MaxValue - 1);
                }
            }
            else
            {
                byte[] c = curve(fan);
                double src = fan == 1 ? gpuSrc : cpuSrc;
                int turnOn = ManualFanMath.ZeroRpmThreshold(c);
                int rawDuty = ManualFanMath.Interpolate(c, src);

                if (turnOn < 0)
                {
                    // Always-on curve (or all-zero curve): direct interpolation with 20% floor.
                    int d = ManualFanMath.ClampDuty(rawDuty);
                    target = d > 0 ? Math.Min(maxDuty, d) : 0;
                    _spinning[fan] = target > 0;
                    _spinTicks[fan] = target > 0 ? Math.Min(_spinTicks[fan] + 1, int.MaxValue - 1) : 0;
                }
                else
                {
                    // Curve-driven Schmitt-trigger zero-RPM hysteresis.
                    int turnOff = turnOn - deadband;
                    if (!_spinning[fan])
                    {
                        if (src >= turnOn)
                        {
                            _spinning[fan] = true;
                            _spinTicks[fan] = 1;
                            target = Math.Min(maxDuty, Math.Max(20, ManualFanMath.ClampDuty(rawDuty)));
                        }
                        else
                        {
                            target = 0;
                            _spinTicks[fan] = 0;
                        }
                    }
                    else
                    {
                        if (src <= turnOff && _spinTicks[fan] >= minSpin)
                        {
                            _spinning[fan] = false;
                            _spinTicks[fan] = 0;
                            target = 0;
                        }
                        else
                        {
                            _spinTicks[fan] = Math.Min(_spinTicks[fan] + 1, int.MaxValue - 1);
                            target = Math.Min(maxDuty, Math.Max(20, ManualFanMath.ClampDuty(rawDuty)));
                        }
                    }
                }
            }

            // Smooth slew-rate limiting: gradual ramp-up from 20% and ramp-down, capped at maxDuty.
            int prev = _lastDuty[fan];
            int next;
            if (target <= 0)
            {
                next = (stepDown >= 100 || prev <= 20) ? 0 : Math.Max(20, prev - stepDown);
            }
            else
            {
                target = Math.Clamp(target, 20, maxDuty);
                if (prev <= 0)
                    next = stepUp >= 100 ? target : 20;
                else if (target > prev)
                    next = Math.Min(target, prev + stepUp);
                else
                    next = Math.Max(target, prev - stepDown);
            }

            _lastDuty[fan] = next;
            duty[fan] = next;
        }

        return new(duty, false);
    }

    private static void Push(Queue<int> q, int value, int window)
    {
        q.Enqueue(value);
        while (q.Count > window)
            q.Dequeue();
    }
}
