using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace BatteryTray.Core;

internal static class MemoryOptimizer
{
    private const int ProcessPowerThrottling = 4;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr hProcess, int processInformationClass, ref ProcessPowerThrottlingState processInformation, int processInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool K32EmptyWorkingSet(IntPtr hProcess);

    private static readonly object Gate = new();
    private static System.Threading.Timer? _trimTimer;
    private static long _lastTrimTicks;

    public static void ApplyProcessEcoMode()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            proc.PriorityClass = ProcessPriorityClass.BelowNormal;

            var state = new ProcessPowerThrottlingState
            {
                Version = 1,
                ControlMask = ProcessPowerThrottlingExecutionSpeed,
                StateMask = ProcessPowerThrottlingExecutionSpeed,
            };
            SetProcessInformation(proc.Handle, ProcessPowerThrottling, ref state, Marshal.SizeOf<ProcessPowerThrottlingState>());

            ThreadPool.SetMinThreads(1, 1);
            ThreadPool.SetMaxThreads(4, 4);
        }
        catch (Exception ex)
        {
            Log.Error("MemoryOptimizer.EcoMode", ex);
        }
    }

    public static void ScheduleTrim(int delayMs = 2000)
    {
        lock (Gate)
        {
            _trimTimer ??= new System.Threading.Timer(_ => TrimNow(), null, Timeout.Infinite, Timeout.Infinite);
            _trimTimer.Change(delayMs, Timeout.Infinite);
        }
    }

    public static void TrimNow()
    {
        long now = Environment.TickCount64;
        long prev = Volatile.Read(ref _lastTrimTicks);
        if (prev != 0 && now - prev < 10_000) return;
        Volatile.Write(ref _lastTrimTicks, now);

        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();

            using var proc = Process.GetCurrentProcess();
            K32EmptyWorkingSet(proc.Handle);
        }
        catch { }
    }
}
