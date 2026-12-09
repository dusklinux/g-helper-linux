using GHelper.Linux.Helpers;
using GHelper.Linux.I18n;
using GHelper.Linux.Platform.Linux;

namespace GHelper.Linux.Fan;

/// <summary>
/// Direct EC manual fan follower. A 1 s loop feeds CPU/GPU temps to
/// <see cref="ManualFanPolicy"/> and sends duties through <see cref="EcFanChannel"/>
/// (gpu-helper ec-fanctl as root, the ASUS EC HealthyTable path). Runs while
/// "fan_manual" is on and the active mode has auto_apply_fans. Fans return to
/// BIOS control on stop, app exit, helper death, 5 s watchdog timeout, or
/// sustained CPU sensor loss.
/// </summary>
public static class ManualFanService
{
    public const string ConfigKey = "fan_manual";

    private const int TickMs = 1000;
    private const int MaxHelperErrors = 5;
    private const int TempCpuDevId = 0x00120094;
    private const int TempGpuDevId = 0x00120097;

    private static readonly object _lock = new();
    private static System.Timers.Timer? _timer;
    private static int _busy;
    private static bool _unsupported; // Probe failed once; do not respawn on every mode switch
    private static EcFanChannel? _channel;
    private static ManualFanPolicy _policy = new();
    private static int _fans;
    private static int _errors;

    public static bool Enabled => AppConfig.Is(ConfigKey);
    public static bool Running { get; private set; }

    /// <summary>Fans window status text: live duties while running, failure reason, or "" when stopped.</summary>
    public static event Action<string>? StatusChanged;

    /// <summary>Match the follower to config. Called on mode switches and user toggles.
    /// interactive allows a pkexec prompt; mode switches only try sudo -n.</summary>
    public static void Sync(bool interactive = false)
    {
        lock (_lock)
        {
            if (interactive)
                _unsupported = false;
            if (!Enabled || !AppConfig.IsMode("auto_apply_fans"))
            {
                Stop();
                return;
            }
            if (_unsupported)
                return;
            if (!Start(interactive) && interactive)
                AppConfig.Set(ConfigKey, 0);
        }
    }

    /// <summary>Trigger an immediate off-thread tick if running, so EC manual mode
    /// and updated curves take effect without waiting for the next 1 s timer edge
    /// (used after mode switches, resume, curve edits, and PPT/GPU writes).</summary>
    public static void Nudge()
    {
        if (!Running)
            return;
        Task.Run(Tick);
    }

    // Caller holds _lock.
    private static bool Start(bool interactive)
    {
        if (Running)
            return true;
        if (App.Wmi is not LinuxAsusWmi wmi)
            return Fail(unsupported: true);

        var channel = EcFanChannel.Open(interactive, wmi.GetFanRpm(0), out bool authFailed);
        if (channel == null)
            return Fail(unsupported: !authFailed);

        _channel = channel;
        _fans = channel.Probe.Fans;
        _policy = new ManualFanPolicy();
        _errors = 0;
        _timer = new System.Timers.Timer(TickMs);
        _timer.Elapsed += (_, _) => Tick();
        _timer.Start();
        Running = true;
        Logger.WriteLine($"ManualFan: started, {_fans} fans, {channel.Probe.Link} link, table {channel.Probe.Version}");
        // Apply immediately rather than waiting 1 s for the first timer tick.
        Task.Run(Tick);
        return true;
    }

    private static bool Fail(bool unsupported)
    {
        _unsupported = unsupported;
        Status(Labels.Get(unsupported ? "manual_fan_unsupported" : "sysfiles_auth_cancelled"));
        return false;
    }

    /// <summary>Stop and hand the fans back to the BIOS.</summary>
    public static void Stop()
    {
        lock (_lock)
        {
            if (!Running)
                return;
            Running = false;
            _timer?.Stop();
            _timer?.Dispose();
            _timer = null;
            _channel?.Dispose();
            _channel = null;
            Status("");
            Logger.WriteLine("ManualFan: stopped");
        }
    }

    private static void Status(string text) => StatusChanged?.Invoke(text);

    private static void Tick()
    {
        if (!Running || Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return;
        try
        {
            // Hold the lock so Stop cannot release the EC mid-write.
            lock (_lock)
            {
                if (Running)
                    TickCore();
            }
        }
        catch (Exception e)
        {
            Logger.WriteLine($"ManualFan: tick error: {e.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    private static void TickCore()
    {
        var channel = _channel;
        if (App.Wmi is not LinuxAsusWmi wmi || channel == null)
            return;

        bool wasHot = _policy.Overheat;
        bool wasAssist = _policy.HeatpipeAssist;
        var blend = new FanBlend(
            Window: AppConfig.Get("fan_hysteresis", 4),
            Shift: AppConfig.Get("fan_shift", 0),
            Avg: AppConfig.Get("fan_avg", -1),
            ZeroHysteresis: AppConfig.Get("fan_zero_hysteresis", 8),
            MinSpinSeconds: AppConfig.Get("fan_min_spin_sec", 8),
            MaxDuty: AppConfig.Get("fan_max_duty", ManualFanPolicy.DefaultMaxDuty),
            MaxStepUp: AppConfig.Get("fan_step_up", 8),
            MaxStepDown: AppConfig.Get("fan_step_down", 6));

        var step = _policy.Next(wmi.DeviceGet(TempCpuDevId), wmi.DeviceGet(TempGpuDevId), _fans, blend, Curve);

        if (_policy.Overheat != wasHot)
            Logger.WriteLine($"ManualFan: overheat {(_policy.Overheat ? "on, full speed" : "off")}");
        if (_policy.HeatpipeAssist != wasAssist)
            Logger.WriteLine($"ManualFan: shared-heatpipe CPU assist {(_policy.HeatpipeAssist ? "on" : "off")}");

        if (step.GiveBack)
        {
            // No CPU temp = flying blind; hand fans back to BIOS immediately.
            Logger.WriteLine("ManualFan: CPU temp unavailable, stopping");
            Task.Run(Stop);
            return;
        }
        if (step.Duty == null)
            return;

        if (!channel.Set(step.Duty.Select(ManualFanMath.ToDuty255).ToArray()))
        {
            if (!channel.Alive || ++_errors >= MaxHelperErrors)
            {
                Logger.WriteLine("ManualFan: EC not answering, stopping");
                Task.Run(Stop);
            }
            return;
        }

        _errors = 0;
        string summary = string.Join("  ", step.Duty.Select((d, fan) =>
            $"{(fan == 0 ? "CPU" : fan == 1 ? "GPU" : "Mid")} {d}%"));
        if (_policy.Overheat)
            summary += " (Overheat)";
        Status(summary);
    }

    private static byte[] Curve(int fan)
    {
        byte[] curve = AppConfig.GetFanConfig(fan);
        return curve.Length == 16 ? curve : AppConfig.GetDefaultCurve(fan);
    }
}
