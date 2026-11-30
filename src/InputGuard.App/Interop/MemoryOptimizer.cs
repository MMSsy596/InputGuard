using System.Runtime;

namespace InputGuard.App.Interop;

/// <summary>
/// Gently compacts managed heaps and trims cold startup/transient pages from the OS WorkingSet
/// without blocking UI responsiveness.
/// </summary>
public static class MemoryOptimizer
{
    private static long _lastTrimTickMs;

    public static void TrimWorkingSetThrottled(int minIntervalMs = 4000)
    {
        long now = Environment.TickCount64;
        long prev = Interlocked.Read(ref _lastTrimTickMs);
        if (now - prev < minIntervalMs)
        {
            return;
        }

        Interlocked.Exchange(ref _lastTrimTickMs, now);
        _ = Task.Run(() =>
        {
            try
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
                nint proc = NativeMethods.GetCurrentProcess();
                NativeMethods.SetProcessWorkingSetSize(proc, -1, -1);
                NativeMethods.K32EmptyWorkingSet(proc);
            }
            catch
            {
                // Ignore non-critical OS memory trim hints
            }
        });
    }
}
