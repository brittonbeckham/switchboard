using System.Runtime.InteropServices;

using Switchboard.Util;

namespace Switchboard.Core;

/// <summary>
/// Hardware brightness for external monitors over DDC/CI (dxva2). Monitors are
/// ordered left to right. Writes are slow (tens of ms each), so each monitor has
/// a background writer that only ever sends the latest requested value.
/// </summary>
public sealed class MonitorBrightness : IDisposable
{
    public sealed class Monitor
    {
        internal IntPtr Handle;
        public required string Name { get; init; }
        public int Min { get; init; }
        public int Max { get; init; }
        public int Current { get; internal set; }

        private readonly object _gate = new();
        private int? _pending;
        private bool _writing;

        internal void Request(int value)
        {
            lock (_gate)
            {
                _pending = value;
                if (_writing) return;
                _writing = true;
            }
            Task.Run(WriteLoop);
        }

        private void WriteLoop()
        {
            while (true)
            {
                int value;
                lock (_gate)
                {
                    if (_pending is null) { _writing = false; return; }
                    value = _pending.Value;
                    _pending = null;
                }
                if (SetMonitorBrightness(Handle, (uint)value)) Current = value;
                else Log.Info($"Brightness: write failed on {Name}");
            }
        }
    }

    public IReadOnlyList<Monitor> Monitors { get; }

    private MonitorBrightness(List<Monitor> monitors) => Monitors = monitors;

    /// <summary>Finds every monitor that answers DDC/CI brightness. Slow (blocks on the
    /// monitors) — call off the UI thread.</summary>
    public static MonitorBrightness Discover()
    {
        var found = new List<(int Left, Monitor M)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT rect, IntPtr _) =>
        {
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out var count) || count == 0) return true;
            var phys = new PHYSICAL_MONITOR[count];
            if (!GetPhysicalMonitorsFromHMONITOR(hMon, count, phys)) return true;
            foreach (var p in phys)
            {
                if (GetMonitorBrightness(p.hPhysicalMonitor, out var min, out var cur, out var max) && max > min)
                {
                    found.Add((rect.Left, new Monitor
                    {
                        Handle = p.hPhysicalMonitor,
                        Name = p.szPhysicalMonitorDescription,
                        Min = (int)min, Max = (int)max, Current = (int)cur,
                    }));
                }
                else
                {
                    DestroyPhysicalMonitor(p.hPhysicalMonitor);
                }
            }
            return true;
        }, IntPtr.Zero);

        var ordered = found.OrderBy(f => f.Left).Select(f => f.M).ToList();
        Log.Info($"Brightness: {ordered.Count} DDC/CI monitor(s) found");
        return new MonitorBrightness(ordered);
    }

    /// <summary>Sets a monitor's brightness as a 0-100 percent of its own range.</summary>
    public static void SetPercent(Monitor m, int percent) =>
        m.Request(m.Min + (int)Math.Round(Math.Clamp(percent, 0, 100) / 100.0 * (m.Max - m.Min)));

    public static int GetPercent(Monitor m) =>
        (int)Math.Round((m.Current - m.Min) * 100.0 / (m.Max - m.Min));

    public void Dispose()
    {
        foreach (var m in Monitors) DestroyPhysicalMonitor(m.Handle);
    }

    // ---- Interop ----

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PHYSICAL_MONITOR
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szPhysicalMonitorDescription;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint count);

    [DllImport("dxva2.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint count, [Out] PHYSICAL_MONITOR[] monitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitor(IntPtr hMonitor);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint min, out uint cur, out uint max);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetMonitorBrightness(IntPtr hMonitor, uint brightness);
}
