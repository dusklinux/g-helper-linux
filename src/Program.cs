using Avalonia;
using Avalonia.Skia;
using Avalonia.Wayland;
using GHelper.Linux;
using GHelper.Linux.Cli;
using GHelper.Linux.Helpers;
using GHelper.Linux.Platform.Linux;

class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        SetGpuPreferenceEnv();

        var rc = ResourceExtractorCli.TryDispatch(args);
        if (rc.HasValue)
        {
            Environment.Exit(rc.Value);
            return;
        }

        // "ghelper --osk" toggles the on-screen keyboard of a running
        // instance (hotkey/controller-chord friendly). When no instance is
        // running, normal startup continues and App opens the keyboard.
        if (args.Contains("--osk") && CommandIpc.TrySend("toggle-osk"))
            return;

        // Last-resort logging: capture fatal exceptions to the log file before
        // the process dies (stderr is swallowed under Steam game mode).
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Logger.WriteLine($"FATAL unhandled exception: {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Logger.WriteLine($"Unobserved task exception: {e.Exception}");
            e.SetObserved();
        };

        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
            && !string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase))
        {
            Logger.WriteLine("FATAL: G-Helper for Linux requires a Wayland session (WAYLAND_DISPLAY is unset).");
            Console.Error.WriteLine("Error: G-Helper Linux is configured as Wayland-only and requires an active Wayland compositor.");
            Environment.Exit(1);
            return;
        }

        // Acquire the single-instance lock BEFORE extracting native libs/helpers so a
        // second launch never overwrites or stops the running ghelper-audio helper.
        if (!App.TryAcquireSingleInstanceLock())
        {
            Console.Error.WriteLine("g-helper: another instance is already running - exiting");
            CommandIpc.TrySend("show");
            Environment.Exit(0);
            return;
        }

        NativeLibExtractor.ExtractAndLoad();

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UseWayland()
            .With(BuildWaylandOptions())
            .UseSkia()
            .UseHarfBuzz()
            .LogToTrace();

    private static WaylandPlatformOptions BuildWaylandOptions()
    {
        var opts = new WaylandPlatformOptions();
        return opts;
    }

    private static void SetGpuPreferenceEnv()
    {
        if (IsExplicitNvidiaOffload() || IsNvidiaPrimaryGpu())
            return;

        SetIfUnset("__NV_PRIME_RENDER_OFFLOAD", "0");
        SetIfUnset("__GLX_VENDOR_LIBRARY_NAME", "mesa");
        SetIfUnset("DRI_PRIME", "0");

        string eglVendors = DiscoverNonNvidiaJsonManifests(
            "/etc/glvnd/egl_vendor.d",
            "/usr/share/glvnd/egl_vendor.d");
        if (!string.IsNullOrEmpty(eglVendors))
            SetIfUnset("__EGL_VENDOR_LIBRARY_FILENAMES", eglVendors);

        string vkIcds = DiscoverNonNvidiaJsonManifests(
            "/etc/vulkan/icd.d",
            "/usr/share/vulkan/icd.d");
        if (!string.IsNullOrEmpty(vkIcds))
        {
            SetIfUnset("VK_DRIVER_FILES", vkIcds);
            SetIfUnset("VK_ICD_FILENAMES", vkIcds);
        }
    }

    private static bool IsExplicitNvidiaOffload()
    {
        if (Environment.GetEnvironmentVariable("__NV_PRIME_RENDER_OFFLOAD") == "1")
            return true;
        if (string.Equals(Environment.GetEnvironmentVariable("__GLX_VENDOR_LIBRARY_NAME"), "nvidia", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(Environment.GetEnvironmentVariable("GBM_BACKEND"), "nvidia-drm", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static bool IsNvidiaPrimaryGpu()
    {
        try
        {
            // Honor Hyprland/Aquamarine primary DRM device when configured.
            string? aqDevices = Environment.GetEnvironmentVariable("AQ_DRM_DEVICES");
            if (!string.IsNullOrEmpty(aqDevices))
            {
                string? first = aqDevices.Split(':', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (!string.IsNullOrEmpty(first))
                {
                    string resolved = File.ResolveLinkTarget(first, returnFinalTarget: true)?.FullName ?? first;
                    string card = Path.GetFileName(resolved);
                    string vendorPath = Path.Combine("/sys/class/drm", card, "device/vendor");
                    if (File.Exists(vendorPath))
                    {
                        string vendor = File.ReadAllText(vendorPath).Trim();
                        return vendor.StartsWith("0x10de", StringComparison.OrdinalIgnoreCase);
                    }
                }
            }

            // Passive PCI fallback: NVIDIA is primary if it is boot_vga (without a non-NVIDIA boot_vga)
            // or if it is the sole display controller on the bus.
            const string pciRoot = "/sys/bus/pci/devices";
            if (!Directory.Exists(pciRoot))
                return false;

            bool hasNvidia = false, hasOther = false;
            bool nvidiaBootVga = false, otherBootVga = false;

            foreach (var dev in Directory.EnumerateDirectories(pciRoot))
            {
                string clsPath = Path.Combine(dev, "class");
                if (!File.Exists(clsPath))
                    continue;
                string cls = File.ReadAllText(clsPath).Trim();
                if (!cls.StartsWith("0x0300", StringComparison.Ordinal)
                    && !cls.StartsWith("0x0302", StringComparison.Ordinal))
                    continue;

                string vendorPath = Path.Combine(dev, "vendor");
                if (!File.Exists(vendorPath))
                    continue;
                string vendor = File.ReadAllText(vendorPath).Trim();
                string bootPath = Path.Combine(dev, "boot_vga");
                bool isBoot = File.Exists(bootPath) && File.ReadAllText(bootPath).Trim() == "1";

                if (vendor.StartsWith("0x10de", StringComparison.OrdinalIgnoreCase))
                {
                    hasNvidia = true;
                    if (isBoot)
                        nvidiaBootVga = true;
                }
                else
                {
                    hasOther = true;
                    if (isBoot)
                        otherBootVga = true;
                }
            }

            return hasNvidia && (!hasOther || (nvidiaBootVga && !otherBootVga));
        }
        catch
        {
            return false;
        }
    }

    private static string DiscoverNonNvidiaJsonManifests(params string[] dirs)
    {
        var byName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var dir in dirs)
        {
            try
            {
                if (!Directory.Exists(dir))
                    continue;
                foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
                {
                    string name = Path.GetFileName(file);
                    if (name.Contains("nvidia", StringComparison.OrdinalIgnoreCase))
                        continue;
                    byName.TryAdd(name, file);
                }
            }
            catch { }
        }

        if (byName.Count == 0)
            return "";

        return string.Join(":", byName
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Value));
    }

    private static void SetIfUnset(string name, string value)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
            Environment.SetEnvironmentVariable(name, value);
    }
}
