using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace DynamicIsland.App.Services
{
    public readonly record struct LayoutRect(int Left, int Top, int Width, int Height);

    public sealed record WindowCandidate(IntPtr Handle, string ProcessName, string Title);

    public sealed record WindowSnapshot(IntPtr Handle, LayoutRect Rect, bool WasMaximized, bool WasMinimized);

    public sealed record WindowResolutionResult(
        bool Success,
        IReadOnlyList<WindowCandidate> Windows,
        string? ErrorMessage = null
    );

    /// <summary>
    /// Handles MRU window tracking, multi-monitor/taskbar-aware window layouts, move verification, and undo.
    /// </summary>
    public sealed class WindowLayoutService
    {
        public static WindowLayoutService Instance { get; } = new();

        private readonly object _lock = new();
        private readonly List<IntPtr> _mruHandles = new();
        private readonly Stack<IReadOnlyList<WindowSnapshot>> _undoStack = new();
        private IntPtr _lastMinimizedHwnd = IntPtr.Zero;
        private readonly int _ownProcessId = Environment.ProcessId;

        private static readonly HashSet<string> ExcludedClassNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW",
            "Windows.UI.Core.CoreWindow", "NotifyIconOverflowWindow"
        };

        public void RecordForegroundWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsEligibleWindowHandle(hwnd)) return;

            lock (_lock)
            {
                _mruHandles.Remove(hwnd);
                _mruHandles.Insert(0, hwnd);
                if (_mruHandles.Count > 24)
                {
                    _mruHandles.RemoveRange(24, _mruHandles.Count - 24);
                }
            }
        }

        public IReadOnlyList<IntPtr> GetMruHandlesSnapshot()
        {
            lock (_lock)
            {
                _mruHandles.RemoveAll(h => !IsWindow(h));
                return _mruHandles.ToList();
            }
        }

        public bool IsEligibleWindowHandle(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd))
                return false;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == _ownProcessId) return false;

            var cls = new StringBuilder(64);
            GetClassName(hwnd, cls, cls.Capacity);
            if (ExcludedClassNames.Contains(cls.ToString()))
                return false;

            var title = new StringBuilder(256);
            GetWindowText(hwnd, title, title.Capacity);
            if (string.IsNullOrWhiteSpace(title.ToString()))
                return false;

            return true;
        }

        public static IReadOnlyList<WindowCandidate> OrderByMru(
            IEnumerable<WindowCandidate> openWindows,
            IReadOnlyList<IntPtr> mruHandles)
        {
            var rank = new Dictionary<IntPtr, int>();
            for (int i = 0; i < mruHandles.Count; i++)
            {
                rank[mruHandles[i]] = i;
            }

            return openWindows
                .OrderBy(w => rank.TryGetValue(w.Handle, out int idx) ? idx : int.MaxValue)
                .ToList();
        }

        public static WindowResolutionResult ResolveTargets(
            IReadOnlyList<string> targetSpecs,
            IntPtr activeWhenSpeechStarted,
            IReadOnlyList<WindowCandidate> openWindows,
            IReadOnlyList<IntPtr> mruHandles,
            Func<IntPtr, bool>? isMinimizedCheck = null,
            bool excludeMinimizedForActive = true,
            IntPtr lastMinimizedHwnd = default)
        {
            var ordered = OrderByMru(openWindows, mruHandles);
            if (ordered.Count == 0)
            {
                return new WindowResolutionResult(false, Array.Empty<WindowCandidate>(), "No eligible open windows were found.");
            }

            bool IsMin(IntPtr h) => isMinimizedCheck != null ? isMinimizedCheck(h) : false;

            var resolved = new List<WindowCandidate>();
            var specs = targetSpecs.Count == 0 ? new[] { "this" } : targetSpecs.ToArray();

            foreach (string rawSpec in specs)
            {
                string spec = (rawSpec ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(spec)) continue;

                string lower = spec.ToLowerInvariant();
                if (lower is "this" or "current" or "active" or "this window" or "current window")
                {
                    WindowCandidate? match = null;
                    if (!excludeMinimizedForActive && lastMinimizedHwnd != IntPtr.Zero)
                    {
                        match = ordered.FirstOrDefault(w => w.Handle == lastMinimizedHwnd);
                    }
                    match ??= ordered.FirstOrDefault(w =>
                        w.Handle == activeWhenSpeechStarted && (!excludeMinimizedForActive || !IsMin(w.Handle)));
                    match ??= ordered.FirstOrDefault(w => !excludeMinimizedForActive || !IsMin(w.Handle));
                    match ??= ordered[0];

                    if (!resolved.Any(r => r.Handle == match.Handle)) resolved.Add(match);
                    continue;
                }

                if (lower is "these two" or "both" or "them" or "two")
                {
                    var topTwo = ordered.Take(2).ToList();
                    if (topTwo.Count < 2)
                    {
                        return new WindowResolutionResult(false, topTwo, "Fewer than two eligible windows are open.");
                    }
                    foreach (var w in topTwo)
                    {
                        if (!resolved.Any(r => r.Handle == w.Handle)) resolved.Add(w);
                    }
                    continue;
                }

                if (lower is "the last one" or "last one" or "last" or "previous" or "previous window")
                {
                    var last = ordered.FirstOrDefault(w => w.Handle != activeWhenSpeechStarted) ?? ordered.Skip(1).FirstOrDefault() ?? ordered[0];
                    if (!resolved.Any(r => r.Handle == last.Handle)) resolved.Add(last);
                    continue;
                }

                // Exact HWND string support
                if (long.TryParse(spec, out long hwndNum) && hwndNum > 0)
                {
                    var byHandle = ordered.FirstOrDefault(w => w.Handle == new IntPtr(hwndNum));
                    if (byHandle != null)
                    {
                        if (!resolved.Any(r => r.Handle == byHandle.Handle)) resolved.Add(byHandle);
                        continue;
                    }
                }

                // Match by process name or title
                var matches = ordered
                    .Where(w =>
                        w.ProcessName.Contains(spec, StringComparison.OrdinalIgnoreCase) ||
                        w.Title.Contains(spec, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (matches.Count == 0)
                {
                    return new WindowResolutionResult(
                        false,
                        Array.Empty<WindowCandidate>(),
                        $"'{spec}' is not open. Ask the user if they want to open it.");
                }

                if (matches.Count > 1)
                {
                    string choices = string.Join(", ", matches.Take(4).Select(m => $"\"{m.Title}\""));
                    return new WindowResolutionResult(
                        false,
                        matches,
                        $"More than one window matches '{spec}': {choices}. Ask the user which one they want.");
                }

                if (!resolved.Any(r => r.Handle == matches[0].Handle))
                {
                    resolved.Add(matches[0]);
                }
            }

            if (resolved.Count == 0)
            {
                return new WindowResolutionResult(false, Array.Empty<WindowCandidate>(), "No matching windows were found.");
            }

            return new WindowResolutionResult(true, resolved);
        }

        public static IReadOnlyList<LayoutRect> ComputeLayoutRects(LayoutRect work, string layout, int count)
        {
            if (count <= 0) return Array.Empty<LayoutRect>();

            string norm = layout.Trim().ToLowerInvariant().Replace("-", "_").Replace(" ", "_");
            int halfW = work.Width / 2;
            int halfH = work.Height / 2;

            switch (norm)
            {
                case "left":
                    return Enumerable.Repeat(new LayoutRect(work.Left, work.Top, halfW, work.Height), count).ToList();
                case "right":
                    return Enumerable.Repeat(new LayoutRect(work.Left + halfW, work.Top, work.Width - halfW, work.Height), count).ToList();
                case "top":
                    return Enumerable.Repeat(new LayoutRect(work.Left, work.Top, work.Width, halfH), count).ToList();
                case "bottom":
                    return Enumerable.Repeat(new LayoutRect(work.Left, work.Top + halfH, work.Width, work.Height - halfH), count).ToList();
                case "side_by_side":
                {
                    var list = new List<LayoutRect>(count);
                    int colW = work.Width / count;
                    for (int i = 0; i < count; i++)
                    {
                        int x = work.Left + i * colW;
                        int w = (i == count - 1) ? (work.Left + work.Width - x) : colW;
                        list.Add(new LayoutRect(x, work.Top, w, work.Height));
                    }
                    return list;
                }
                case "thirds":
                {
                    int cols = Math.Max(3, count);
                    int colW = work.Width / cols;
                    var list = new List<LayoutRect>(count);
                    for (int i = 0; i < count; i++)
                    {
                        int x = work.Left + i * colW;
                        int w = (i == cols - 1) ? (work.Left + work.Width - x) : colW;
                        list.Add(new LayoutRect(x, work.Top, w, work.Height));
                    }
                    return list;
                }
                case "quarters":
                {
                    var quads = new[]
                    {
                        new LayoutRect(work.Left, work.Top, halfW, halfH),
                        new LayoutRect(work.Left + halfW, work.Top, work.Width - halfW, halfH),
                        new LayoutRect(work.Left, work.Top + halfH, halfW, work.Height - halfH),
                        new LayoutRect(work.Left + halfW, work.Top + halfH, work.Width - halfW, work.Height - halfH)
                    };
                    return quads.Take(count).ToList();
                }
                default:
                    return Array.Empty<LayoutRect>();
            }
        }

        public (bool Success, string Message) ApplyLayout(
            string layout,
            IReadOnlyList<string> targets,
            IntPtr activeWhenSpeechStarted)
        {
            string norm = (layout ?? string.Empty).Trim().ToLowerInvariant().Replace("-", "_").Replace(" ", "_");
            if (norm == "undo")
            {
                return UndoLastLayout();
            }

            var openWindows = RunningWindowFinderService.Instance.GetRunningWindows()
                .Select(w => new WindowCandidate(w.Handle, w.ProcessName, w.Title))
                .Where(w => IsEligibleWindowHandle(w.Handle))
                .ToList();

            bool isRestore = norm == "restore";
            var mru = GetMruHandlesSnapshot();
            IntPtr lastMin;
            lock (_lock) { lastMin = _lastMinimizedHwnd; }

            var resolution = ResolveTargets(
                targets,
                activeWhenSpeechStarted,
                openWindows,
                mru,
                isMinimizedCheck: IsIconic,
                excludeMinimizedForActive: !isRestore,
                lastMinimizedHwnd: lastMin);
            if (!resolution.Success)
            {
                return (false, resolution.ErrorMessage ?? "Could not resolve target windows.");
            }

            var windows = resolution.Windows;
            var snapshots = CaptureSnapshots(windows.Select(w => w.Handle));

            if (norm is "maximise" or "maximize")
            {
                if (windows.Count == 1 && IsZoomed(windows[0].Handle))
                    return (true, $"'{windows[0].Title}' is already maximized.");

                var blockedMax = new List<string>();
                foreach (var w in windows)
                {
                    if (IsWindowElevatedBlocked(w.Handle))
                    {
                        blockedMax.Add(w.Title);
                        continue;
                    }
                    ShowWindow(w.Handle, SW_MAXIMIZE);
                    System.Threading.Thread.Sleep(50);
                    if (!IsZoomed(w.Handle))
                        blockedMax.Add(w.Title);
                }
                if (blockedMax.Count > 0)
                    return (false, $"Windows blocked maximizing: {string.Join(", ", blockedMax)} (it may be running as administrator).");

                PushUndo(snapshots);
                return (true, $"Maximized {FormatNames(windows)}.");
            }

            if (norm is "minimise" or "minimize")
            {
                if (windows.Count == 1 && IsIconic(windows[0].Handle))
                    return (true, $"'{windows[0].Title}' is already minimized.");

                var blockedMin = new List<string>();
                foreach (var w in windows)
                {
                    if (IsWindowElevatedBlocked(w.Handle))
                    {
                        blockedMin.Add(w.Title);
                        continue;
                    }
                    ShowWindow(w.Handle, SW_MINIMIZE);
                    System.Threading.Thread.Sleep(50);
                    if (!IsIconic(w.Handle))
                    {
                        blockedMin.Add(w.Title);
                    }
                    else
                    {
                        lock (_lock) { _lastMinimizedHwnd = w.Handle; }
                    }
                }
                if (blockedMin.Count > 0)
                    return (false, $"Windows blocked minimizing: {string.Join(", ", blockedMin)} (it may be running as administrator).");

                PushUndo(snapshots);
                return (true, $"Minimized {FormatNames(windows)}.");
            }

            if (norm == "restore")
            {
                var blockedRestore = new List<string>();
                foreach (var w in windows)
                {
                    if (IsWindowElevatedBlocked(w.Handle))
                    {
                        blockedRestore.Add(w.Title);
                        continue;
                    }
                    bool wasMin = IsIconic(w.Handle);
                    bool wasMax = IsZoomed(w.Handle);
                    if (!wasMin && !wasMax) continue;

                    ShowWindow(w.Handle, SW_RESTORE);
                    System.Threading.Thread.Sleep(50);
                    if ((wasMin && IsIconic(w.Handle)) || (wasMax && IsZoomed(w.Handle)))
                        blockedRestore.Add(w.Title);
                }
                if (blockedRestore.Count > 0)
                    return (false, $"Windows blocked restoring: {string.Join(", ", blockedRestore)} (it may be running as administrator).");

                PushUndo(snapshots);
                return (true, $"Restored {FormatNames(windows)}.");
            }

            if (norm == "swap")
            {
                if (windows.Count < 2)
                {
                    return (false, "Need two windows to swap.");
                }
                var r0 = snapshots[0].Rect;
                var r1 = snapshots[1].Rect;
                bool ok0 = MoveAndVerify(windows[0].Handle, r1, out string? err0);
                bool ok1 = MoveAndVerify(windows[1].Handle, r0, out string? err1);
                if (!ok0 || !ok1)
                {
                    return (false, err0 ?? err1 ?? "Windows blocked swapping one or more windows (for example, an admin app).");
                }
                PushUndo(snapshots);
                return (true, $"Swapped {windows[0].Title} and {windows[1].Title}.");
            }

            // Positional layout: use the monitor of the primary target window (work area excludes taskbar)
            var work = GetMonitorWorkArea(windows[0].Handle);
            var targetRects = ComputeLayoutRects(work, norm, windows.Count);
            if (targetRects.Count != windows.Count)
            {
                return (false, $"Unsupported layout '{layout}'.");
            }

            var blocked = new List<string>();
            for (int i = 0; i < windows.Count; i++)
            {
                if (!MoveAndVerify(windows[i].Handle, targetRects[i], out string? err))
                {
                    blocked.Add(err ?? windows[i].Title);
                }
            }

            if (blocked.Count > 0)
            {
                return (false, $"Windows blocked moving: {string.Join(", ", blocked)} (it may be running as administrator).");
            }

            PushUndo(snapshots);
            return (true, $"Arranged {FormatNames(windows)} ({layout}).");
        }

        public (bool Success, string Message) UndoLastLayout()
        {
            IReadOnlyList<WindowSnapshot>? snapshots;
            lock (_lock)
            {
                if (_undoStack.Count == 0)
                    return (false, "Nothing to undo.");
                snapshots = _undoStack.Pop();
            }

            var blocked = new List<string>();
            foreach (var snap in snapshots)
            {
                if (!IsWindow(snap.Handle)) continue;

                if (snap.WasMinimized)
                {
                    ShowWindow(snap.Handle, SW_MINIMIZE);
                }
                else if (snap.WasMaximized)
                {
                    ShowWindow(snap.Handle, SW_MAXIMIZE);
                }
                else
                {
                    if (!MoveAndVerify(snap.Handle, snap.Rect, out string? err))
                    {
                        blocked.Add(err ?? "window");
                    }
                }
            }

            if (blocked.Count > 0)
            {
                return (false, $"Windows blocked restoring: {string.Join(", ", blocked)}.");
            }
            return (true, "Restored previous window layout.");
        }

        private void PushUndo(IReadOnlyList<WindowSnapshot> snapshots)
        {
            lock (_lock)
            {
                _undoStack.Push(snapshots);
            }
        }

        private static List<WindowSnapshot> CaptureSnapshots(IEnumerable<IntPtr> handles)
        {
            var list = new List<WindowSnapshot>();
            foreach (var h in handles)
            {
                GetWindowRect(h, out var r);
                var rect = new LayoutRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
                bool isMax = IsZoomed(h);
                bool isMin = IsIconic(h);
                list.Add(new WindowSnapshot(h, rect, isMax, isMin));
            }
            return list;
        }

        private static bool IsWindowElevatedBlocked(IntPtr hwnd)
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            return pid != 0 && BrowserTabService.IsProcessElevated(pid) && !BrowserTabService.IsCurrentProcessElevated();
        }

        private static bool MoveAndVerify(IntPtr hwnd, LayoutRect target, out string? error)
        {
            error = null;
            if (IsWindowElevatedBlocked(hwnd))
            {
                error = GetWindowTitleSafe(hwnd);
                return false;
            }
            if (IsZoomed(hwnd) || IsIconic(hwnd))
            {
                ShowWindow(hwnd, SW_RESTORE);
            }

            bool moved = SetWindowPos(hwnd, IntPtr.Zero, target.Left, target.Top, target.Width, target.Height,
                SWP_NOZORDER | SWP_NOACTIVATE);

            if (!moved)
            {
                error = GetWindowTitleSafe(hwnd);
                return false;
            }

            if (!GetWindowRect(hwnd, out var actual))
            {
                error = GetWindowTitleSafe(hwnd);
                return false;
            }

            // Allow ~24px tolerance for Windows 10/11 invisible DWM resize borders and min-width constraints
            int actualW = actual.Right - actual.Left;
            int actualH = actual.Bottom - actual.Top;
            bool posOk = Math.Abs(actual.Left - target.Left) <= 24 && Math.Abs(actual.Top - target.Top) <= 24;
            bool sizeOk = Math.Abs(actualW - target.Width) <= 32 && Math.Abs(actualH - target.Height) <= 32;
            if (!posOk || !sizeOk)
            {
                error = GetWindowTitleSafe(hwnd);
                return false;
            }

            return true;
        }

        private static LayoutRect GetMonitorWorkArea(IntPtr hwnd)
        {
            IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(hMon, ref mi))
            {
                var w = mi.rcWork;
                return new LayoutRect(w.Left, w.Top, w.Right - w.Left, w.Bottom - w.Top);
            }
            return new LayoutRect(0, 0, GetSystemMetrics(0), GetSystemMetrics(1));
        }

        private static string GetWindowTitleSafe(IntPtr hwnd)
        {
            var sb = new StringBuilder(128);
            GetWindowText(hwnd, sb, sb.Capacity);
            return string.IsNullOrWhiteSpace(sb.ToString()) ? "window" : sb.ToString().Trim();
        }

        private static string FormatNames(IReadOnlyList<WindowCandidate> windows) =>
            string.Join(", ", windows.Select(w => string.IsNullOrWhiteSpace(w.ProcessName) ? w.Title : w.ProcessName));

        private const int SW_RESTORE = 9;
        private const int SW_MAXIMIZE = 3;
        private const int SW_MINIMIZE = 6;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint MONITOR_DEFAULTTONEAREST = 2;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);
    }
}
