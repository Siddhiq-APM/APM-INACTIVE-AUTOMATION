using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace ApmIa;

/// <summary>Keeps Windows awake while monitoring. The execution-state flag is per-thread,
/// so every call happens on one dedicated thread that lives as long as the process.</summary>
public sealed class SleepGuard
{
    const uint Continuous = 0x80000000, SystemRequired = 0x1;
    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
    readonly BlockingCollection<uint> requests = [];

    public SleepGuard()
    {
        new Thread(() => { foreach (var f in requests.GetConsumingEnumerable()) SetThreadExecutionState(f); })
        { IsBackground = true, Name = "SleepGuard" }.Start();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PowerStatus { public byte AcLine, BatteryFlag, BatteryPercent, SystemStatus; public int LifeTime, FullLifeTime; }
    [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out PowerStatus status);

    /// <summary>On battery Windows limits the request below and may sleep anyway. Unknown (255) counts as plugged in.</summary>
    public static bool OnBattery => OperatingSystem.IsWindows() && GetSystemPowerStatus(out var s) && s.AcLine == 0;

    public void Enable() => requests.Add(Continuous | SystemRequired);
    public void Disable() => requests.Add(Continuous);
}
