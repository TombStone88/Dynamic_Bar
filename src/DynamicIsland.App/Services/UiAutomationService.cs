using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using DynamicIsland.App.Native;

namespace DynamicIsland.App.Services
{
    public sealed record UiActionResult(
        bool Success,
        string Message,
        Rect Bounds,
        string MatchedName
    );

    public sealed class UiElementInfo
    {
        public string Name { get; init; } = string.Empty;
        public string ControlType { get; init; } = string.Empty;
        public string AutomationId { get; init; } = string.Empty;
        [JsonIgnore] public int X { get; init; }
        [JsonIgnore] public int Y { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public int CenterX { get; init; }
        public int CenterY { get; init; }
    }

    /// <summary>
    /// Inspects the active foreground Windows application via UI Automation
    /// and returns a compact list of interactive UI elements for LLM screen guidance.
    /// </summary>
    public static class UiAutomationService
    {
        public const int MaxElements = 120;

        public sealed record UnderMouseElementInfo(string Name, string ControlType, string AutomationId, Rect Bounds);

        public static event Action<Rect, string>? HighlightRequested;
        public static event Action<IReadOnlyList<(int Number, Rect Bounds)>>? NumberedCandidatesRequested;

        private static readonly object DisambiguationLock = new();
        private static UnderMouseElementInfo? _elementUnderMouseOnSpeechStart;
        private static List<(AutomationElement Element, string Name, Rect Bounds)> _pendingDisambiguation = new();

        private static readonly JsonSerializerOptions CompactJsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private delegate bool EnumChildProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumChildProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        /// <summary>
        /// Resolves the target application window handle. If TombBar/LARA itself currently holds
        /// foreground focus (e.g. after clicking the Dynamic Island), falls back to the top-most
        /// visible non-Buddy application window in Z-order.
        /// </summary>
        internal static IntPtr ResolveTargetWindowHandle(out uint targetPid)
        {
            targetPid = 0;
            IntPtr fg = User32.GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                User32.GetWindowThreadProcessId(fg, out uint pid);
                if (pid != 0 && pid != (uint)Environment.ProcessId)
                {
                    targetPid = pid;
                    return fg;
                }
            }

            IntPtr foundHwnd = IntPtr.Zero;
            uint foundPid = 0;

            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd) || IsIconic(hwnd))
                    return true;

                User32.GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == 0 || pid == (uint)Environment.ProcessId)
                    return true;

                var classSb = new StringBuilder(128);
                GetClassName(hwnd, classSb, classSb.Capacity);
                string cls = classSb.ToString();
                if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW" or "Windows.UI.Core.CoreWindow")
                    return true;

                var titleSb = new StringBuilder(256);
                if (User32.GetWindowText(hwnd, titleSb, titleSb.Capacity) <= 0)
                    return true;

                if (User32.GetWindowRect(hwnd, out var rect) &&
                    (rect.Right - rect.Left) > 80 && (rect.Bottom - rect.Top) > 80)
                {
                    foundHwnd = hwnd;
                    foundPid = pid;
                    return false;
                }

                return true;
            }, IntPtr.Zero);

            targetPid = foundPid;
            return foundHwnd;
        }

        private static AutomationElement? ResolveForegroundSearchRoot(IntPtr fgHwnd)
        {
            var classSb = new StringBuilder(128);
            GetClassName(fgHwnd, classSb, classSb.Capacity);
            string fgClass = classSb.ToString();

            if (string.Equals(fgClass, "ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase))
            {
                IntPtr coreWindowHwnd = IntPtr.Zero;
                EnumChildWindows(fgHwnd, (childHwnd, _) =>
                {
                    var sb = new StringBuilder(128);
                    GetClassName(childHwnd, sb, sb.Capacity);
                    if (string.Equals(sb.ToString(), "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase))
                    {
                        coreWindowHwnd = childHwnd;
                        return false;
                    }
                    return true;
                }, IntPtr.Zero);

                if (coreWindowHwnd != IntPtr.Zero)
                {
                    var coreRoot = AutomationElement.FromHandle(coreWindowHwnd);
                    if (coreRoot != null)
                        return coreRoot;
                }
            }

            return AutomationElement.FromHandle(fgHwnd);
        }

        public static string GetForegroundUiTreeJson(int maxElements = MaxElements, string? query = null)
        {
            var elements = GetForegroundElements(maxElements, query);
            return JsonSerializer.Serialize(elements, CompactJsonOptions);
        }

        public static IReadOnlyList<UiElementInfo> GetForegroundElements(int maxElements = MaxElements, string? query = null)
        {
            var results = new List<UiElementInfo>();
            int cap = Math.Clamp(maxElements, 1, MaxElements);
            string? filter = string.IsNullOrWhiteSpace(query) ? null : query.Trim();

            try
            {
                IntPtr fg = ResolveTargetWindowHandle(out uint pid);
                if (fg == IntPtr.Zero || pid == 0)
                    return results;

                var root = ResolveForegroundSearchRoot(fg);
                if (root == null)
                    return results;

                var interactiveCondition = new OrCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));

                var fullCondition = new OrCondition(
                    interactiveCondition,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Pane),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Image),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Custom));

                var prioritizedInputs = new List<UiElementInfo>();
                var otherControls = new List<UiElementInfo>();

                // In Chrome/Edge/Brave/browsers, locate visible inner webpage Document node(s)
                // and collect interactive controls (Hyperlink, Button, Edit, etc.) inside Document FIRST,
                // skipping non-interactive Pane elements like "DrawingCanvas" unless no controls exist.
                bool isBrowser = IsBrowserProcess(pid);
                if (isBrowser)
                {
                    var docElements = root.FindAll(
                        TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));

                    for (int d = 0; d < docElements.Count && (prioritizedInputs.Count + otherControls.Count) < cap; d++)
                    {
                        try
                        {
                            var docEl = docElements[d];
                            var docCurrent = docEl.Current;
                            if (docCurrent.IsOffscreen)
                                continue;
                            var docRect = docCurrent.BoundingRectangle;
                            if (docRect.IsEmpty || docRect.Width <= 0 || docRect.Height <= 0)
                                continue;

                            ScanScope(docEl, interactiveCondition, cap, filter, prioritizedInputs, otherControls, skipNonInteractivePanes: true);
                        }
                        catch
                        {
                            // Document element may have disappeared mid-enumeration
                        }
                    }

                    // Only scan browser chrome if webpage Document had fewer than half the cap
                    if ((prioritizedInputs.Count + otherControls.Count) < cap / 2)
                    {
                        var chromeInputs = new List<UiElementInfo>();
                        var chromeOthers = new List<UiElementInfo>();
                        ScanScope(root, interactiveCondition, cap - (prioritizedInputs.Count + otherControls.Count), filter, chromeInputs, chromeOthers, skipNonInteractivePanes: true);
                        otherControls.AddRange(chromeInputs);
                        otherControls.AddRange(chromeOthers);
                    }

                    // Only fall back to Panes/Images/Custom if no interactive controls were found at all
                    if (prioritizedInputs.Count == 0 && otherControls.Count == 0)
                    {
                        ScanScope(root, fullCondition, cap, filter, prioritizedInputs, otherControls, skipNonInteractivePanes: false);
                    }
                }
                else
                {
                    // Always scan interactive controls (Button, Edit, MenuItem, ListItem, etc.) FIRST
                    // so XAML/WinUI3 layout Panes never exhaust the element cap.
                    ScanScope(root, interactiveCondition, cap, filter, prioritizedInputs, otherControls, skipNonInteractivePanes: true);
                    if (prioritizedInputs.Count == 0 && otherControls.Count == 0)
                    {
                        ScanScope(root, fullCondition, cap, filter, prioritizedInputs, otherControls, skipNonInteractivePanes: false);
                    }
                }

                // Only inject a synthetic DrawingCanvas for drawing apps, explicit canvas/draw filters, or empty control trees
                bool hasAnyControls = prioritizedInputs.Count > 0 || otherControls.Count > 0;
                bool hasLargeCanvas = prioritizedInputs.Any(e => e.Width >= 250 && e.Height >= 250) ||
                                      otherControls.Any(e => e.Width >= 250 && e.Height >= 250);
                bool isDrawingApp = IsDrawingProcess(pid);
                bool explicitCanvasQuery = filter != null &&
                                           (filter.Contains("canvas", StringComparison.OrdinalIgnoreCase) ||
                                            filter.Contains("draw", StringComparison.OrdinalIgnoreCase) ||
                                            filter.Contains("paint", StringComparison.OrdinalIgnoreCase));

                if (ShouldInjectSyntheticDrawingCanvas(isDrawingApp, explicitCanvasQuery, hasAnyControls, hasLargeCanvas) &&
                    User32.GetWindowRect(fg, out var winRect))
                {
                    int w = Math.Max(100, (winRect.Right - winRect.Left) - 80);
                    int h = Math.Max(100, (winRect.Bottom - winRect.Top) - 250);
                    int x = winRect.Left + 40;
                    int y = winRect.Top + 190;
                    prioritizedInputs.Add(new UiElementInfo
                    {
                        Name = "DrawingCanvas",
                        ControlType = "Pane",
                        AutomationId = "WindowCanvas",
                        X = x,
                        Y = y,
                        Width = w,
                        Height = h,
                        CenterX = x + (w / 2),
                        CenterY = y + (h / 2)
                    });
                }

                results.AddRange(prioritizedInputs.Take(cap));
                if (results.Count < cap)
                {
                    results.AddRange(otherControls.Take(cap - results.Count));
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[UiAutomationService] Inspection error: {ex.Message}");
            }

            return results;
        }

        public static bool ShouldInjectSyntheticDrawingCanvas(
            bool isDrawingApp,
            bool explicitCanvasQuery,
            bool hasAnyControls,
            bool hasLargeCanvas)
        {
            if (hasLargeCanvas) return false;
            return isDrawingApp || explicitCanvasQuery || !hasAnyControls;
        }

        private static bool IsDrawingProcess(uint pid)
        {
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                string name = proc.ProcessName.ToLowerInvariant();
                return name is "mspaint" or "paint" or "krita" or "gimp" or "inkscape" or "sketchbook";
            }
            catch
            {
                return false;
            }
        }

        private static bool IsBrowserProcess(uint pid)
        {
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                string name = proc.ProcessName.ToLowerInvariant();
                return name is "chrome" or "msedge" or "brave" or "firefox" or "opera" or "vivaldi" or "arc";
            }
            catch
            {
                return false;
            }
        }

        private static void ScanScope(
            AutomationElement scopeRoot,
            System.Windows.Automation.Condition condition,
            int cap,
            string? filter,
            List<UiElementInfo> prioritizedInputs,
            List<UiElementInfo> otherControls,
            bool skipNonInteractivePanes = false)
        {
            var found = scopeRoot.FindAll(TreeScope.Descendants, condition);

            for (int i = 0; i < found.Count && (prioritizedInputs.Count + otherControls.Count) < (cap * 2); i++)
            {
                try
                {
                    var el = found[i];
                    var current = el.Current;
                    if (current.IsOffscreen)
                        continue;

                    var rect = current.BoundingRectangle;
                    if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0 ||
                        double.IsInfinity(rect.X) || double.IsInfinity(rect.Y) ||
                        double.IsNaN(rect.X) || double.IsNaN(rect.Y))
                    {
                        continue;
                    }

                    string controlType = current.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? "Control";
                    if (skipNonInteractivePanes && controlType is "Pane" or "Image" or "Custom")
                        continue;

                    bool isLargeCanvas = controlType is "Pane" or "Image" or "Custom" &&
                                         rect.Width >= 250 && rect.Height >= 250;

                    if (controlType is "Pane" or "Image" or "Custom" && !isLargeCanvas)
                        continue;

                    string name = (current.Name ?? string.Empty).Trim();
                    string autoId = (current.AutomationId ?? string.Empty).Trim();
                    if (isLargeCanvas && string.IsNullOrEmpty(name))
                    {
                        name = "DrawingCanvas";
                    }

                    if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(autoId))
                        continue;

                    if (filter != null &&
                        !isLargeCanvas &&
                        !name.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                        !autoId.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (name.Length > 60)
                        name = name[..60];

                    if (controlType == "Text" && string.IsNullOrEmpty(name))
                        continue;

                    var info = new UiElementInfo
                    {
                        Name = name,
                        ControlType = controlType,
                        AutomationId = autoId,
                        X = (int)Math.Round(rect.X),
                        Y = (int)Math.Round(rect.Y),
                        Width = (int)Math.Round(rect.Width),
                        Height = (int)Math.Round(rect.Height),
                        CenterX = (int)Math.Round(rect.X + (rect.Width / 2.0)),
                        CenterY = (int)Math.Round(rect.Y + (rect.Height / 2.0))
                    };

                    bool isSearchOrInput = controlType is "Edit" or "ComboBox" ||
                                           name.Contains("Search", StringComparison.OrdinalIgnoreCase);

                    if (isSearchOrInput)
                    {
                        if (prioritizedInputs.Count < cap)
                            prioritizedInputs.Add(info);
                    }
                    else if (otherControls.Count < cap)
                    {
                        otherControls.Add(info);
                    }
                }
                catch
                {
                    // Element may have disappeared mid-enumeration
                }
            }
        }

        public static void CapturePointUnderMouseOnSpeechStart()
        {
            try
            {
                if (!GetCursorPos(out var pt))
                {
                    _elementUnderMouseOnSpeechStart = null;
                    return;
                }

                var el = AutomationElement.FromPoint(new Point(pt.X, pt.Y));
                if (el == null)
                {
                    _elementUnderMouseOnSpeechStart = null;
                    return;
                }

                var cur = el.Current;
                if (cur.ProcessId == Environment.ProcessId)
                {
                    _elementUnderMouseOnSpeechStart = null;
                    return;
                }

                string name = cur.Name?.Trim() ?? string.Empty;
                string type = cur.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? string.Empty;
                string id = cur.AutomationId?.Trim() ?? string.Empty;
                var bounds = SafeGetBounds(el);
                _elementUnderMouseOnSpeechStart = new UnderMouseElementInfo(name, type, id, bounds);
            }
            catch
            {
                _elementUnderMouseOnSpeechStart = null;
            }
        }

        /// <summary>
        /// Pure priority helper for "this": item under mouse when speaking started -> selected item -> focused item.
        /// </summary>
        public static string? ResolveThisTargetPriority(string? underMouse, string? selected, string? focused)
        {
            if (!string.IsNullOrWhiteSpace(underMouse)) return underMouse.Trim();
            if (!string.IsNullOrWhiteSpace(selected)) return selected.Trim();
            if (!string.IsNullOrWhiteSpace(focused)) return focused.Trim();
            return null;
        }

        public static bool IsSafeToRepeat(string? targetLabel)
        {
            if (string.IsNullOrWhiteSpace(targetLabel)) return true;
            string lower = targetLabel.Trim().ToLowerInvariant();
            return !(lower.Contains("delete") || lower.Contains("remove") ||
                     lower.Contains("send") || lower.Contains("submit") ||
                     lower.Contains("pay") || lower.Contains("buy") ||
                     lower.Contains("checkout") || lower.Contains("order") ||
                     lower.Contains("uninstall") || lower.Contains("shut down") ||
                     lower.Contains("shutdown"));
        }

        public static async Task<UiActionResult> InvokeElementAsync(
            string? automationId,
            string? name,
            string? controlType = null,
            CancellationToken ct = default)
        {
            try
            {
                ct.ThrowIfCancellationRequested();

                string? rawChoice = !string.IsNullOrWhiteSpace(name) ? name.Trim() : automationId?.Trim();
                if (int.TryParse(rawChoice, out int chosenNumber) && chosenNumber >= 1)
                {
                    (AutomationElement Element, string Name, Rect Bounds)? picked = null;
                    lock (DisambiguationLock)
                    {
                        if (chosenNumber <= _pendingDisambiguation.Count)
                        {
                            picked = _pendingDisambiguation[chosenNumber - 1];
                            _pendingDisambiguation.Clear();
                        }
                    }

                    if (picked != null)
                    {
                        return await InvokeSpecificElementAsync(picked.Value.Element, picked.Value.Name, picked.Value.Bounds, ct).ConfigureAwait(false);
                    }
                }

                var lookup = await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    return FindForegroundMatches(automationId, name, controlType, editableOnly: false);
                }, ct).ConfigureAwait(false);

                if (lookup.Count == 0)
                {
                    string target = !string.IsNullOrWhiteSpace(name) ? name : (automationId ?? "element");
                    return new UiActionResult(false, $"Could not find visible enabled UI element '{target}' in the active window.", Rect.Empty, target);
                }

                if (lookup.Count > 1)
                {
                    var numbered = lookup.Take(6).Select((m, i) => (i + 1, m.Bounds)).ToList();
                    lock (DisambiguationLock)
                    {
                        _pendingDisambiguation = lookup.Take(6).ToList();
                    }
                    NumberedCandidatesRequested?.Invoke(numbered);

                    string options = string.Join(", ", lookup.Take(6).Select((m, i) => $"{i + 1}: {m.Name}"));
                    string target = !string.IsNullOrWhiteSpace(name) ? name : (automationId ?? "item");
                    return new UiActionResult(false, $"Multiple items match '{target}': {options}. Ask the user which number they want.", Rect.Empty, target);
                }

                var single = lookup[0];
                lock (DisambiguationLock) { _pendingDisambiguation.Clear(); }
                return await InvokeSpecificElementAsync(single.Element, single.Name, single.Bounds, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[UiAutomationService] InvokeElementAsync error: {ex.Message}");
                return new UiActionResult(false, $"Failed to invoke UI element: {ex.Message}", Rect.Empty, name ?? automationId ?? "");
            }
        }

        private static async Task<UiActionResult> InvokeSpecificElementAsync(
            AutomationElement element,
            string matchedName,
            Rect bounds,
            CancellationToken ct)
        {
            if (!bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0)
            {
                HighlightRequested?.Invoke(bounds, matchedName);
            }

            IntPtr fgBefore = ResolveTargetWindowHandle(out _);
            string titleBefore = GetWindowTitleSafe(fgBefore);
            string? focusBefore = TryGetFocusedRuntimeId();
            string stateBefore = TryGetElementStateSnapshot(element);

            if (!bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0)
            {
                double centerX = bounds.Left + (bounds.Width / 2.0);
                double centerY = bounds.Top + (bounds.Height / 2.0);
                await MouseAutomationService.MoveCursorSmoothlyAsync(centerX, centerY, 180, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();

            string? usedMethod = await Task.Run(() =>
            {
                if (element.TryGetCurrentPattern(InvokePattern.Pattern, out object? invokeObj) && invokeObj is InvokePattern invokePattern)
                {
                    invokePattern.Invoke();
                    return "invoke";
                }
                if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? selectObj) && selectObj is SelectionItemPattern selectPattern)
                {
                    selectPattern.Select();
                    return "select";
                }
                if (element.TryGetCurrentPattern(TogglePattern.Pattern, out object? toggleObj) && toggleObj is TogglePattern togglePattern)
                {
                    togglePattern.Toggle();
                    return "toggle";
                }
                return (string?)null;
            }, ct).ConfigureAwait(false);

            if (usedMethod == null && !bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0)
            {
                double centerX = bounds.Left + (bounds.Width / 2.0);
                double centerY = bounds.Top + (bounds.Height / 2.0);
                var clickRes = await MouseAutomationService.ClickAtAsync(centerX, centerY, "left", matchedName, ct).ConfigureAwait(false);
                if (!clickRes.Success)
                    return new UiActionResult(false, clickRes.ResultMessage, bounds, matchedName);
                usedMethod = "click";
            }

            if (usedMethod == null)
            {
                return new UiActionResult(false, $"Element '{matchedName}' does not support invoke, select, toggle, or click.", bounds, matchedName);
            }

            await Task.Delay(90, ct).ConfigureAwait(false);
            bool changed = HasStateChanged(fgBefore, titleBefore, focusBefore, element, stateBefore);

            if (!changed && usedMethod != "click" && IsSafeToRepeat(matchedName) &&
                !bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0)
            {
                double centerX = bounds.Left + (bounds.Width / 2.0);
                double centerY = bounds.Top + (bounds.Height / 2.0);
                await MouseAutomationService.ClickAtAsync(centerX, centerY, "left", matchedName, ct).ConfigureAwait(false);
                await Task.Delay(90, ct).ConfigureAwait(false);
                changed = HasStateChanged(fgBefore, titleBefore, focusBefore, element, stateBefore);
            }

            if (!changed)
            {
                return new UiActionResult(false, $"Tried '{matchedName}', but nothing changed on screen.", bounds, matchedName);
            }

            return new UiActionResult(true, $"Clicked '{matchedName}'.", bounds, matchedName);
        }

        private static bool HasStateChanged(
            IntPtr fgBefore,
            string titleBefore,
            string? focusBefore,
            AutomationElement element,
            string stateBefore)
        {
            IntPtr fgAfter = ResolveTargetWindowHandle(out _);
            if (fgAfter != fgBefore) return true;
            if (!string.Equals(titleBefore, GetWindowTitleSafe(fgAfter), StringComparison.Ordinal)) return true;
            if (!string.Equals(focusBefore, TryGetFocusedRuntimeId(), StringComparison.Ordinal)) return true;
            if (!string.Equals(stateBefore, TryGetElementStateSnapshot(element), StringComparison.Ordinal)) return true;
            return false;
        }

        private static string GetWindowTitleSafe(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return string.Empty;
            var sb = new StringBuilder(256);
            User32.GetWindowText(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        private static string? TryGetFocusedRuntimeId()
        {
            try
            {
                var f = AutomationElement.FocusedElement;
                if (f == null) return null;
                return string.Join(".", f.GetRuntimeId());
            }
            catch { return null; }
        }

        private static string TryGetElementStateSnapshot(AutomationElement element)
        {
            try
            {
                var cur = element.Current;
                string sel = element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? sObj) && sObj is SelectionItemPattern sp
                    ? sp.Current.IsSelected.ToString() : "";
                string tog = element.TryGetCurrentPattern(TogglePattern.Pattern, out object? tObj) && tObj is TogglePattern tp
                    ? tp.Current.ToggleState.ToString() : "";
                return $"{cur.IsOffscreen}|{cur.IsEnabled}|{sel}|{tog}";
            }
            catch { return "gone"; }
        }

        public static UiActionResult SetElementText(string? automationId, string? name, string text)
        {
            try
            {
                var element = FindForegroundElement(automationId, name, controlType: null, editableOnly: true);
                if (element == null)
                {
                    string target = !string.IsNullOrWhiteSpace(name) ? name : (automationId ?? "input field");
                    return new UiActionResult(false, $"Could not find editable field '{target}' in the foreground window.", Rect.Empty, target);
                }

                string matchedName = GetDisplayName(element, name, automationId);
                Rect bounds = SafeGetBounds(element);

                if (element.TryGetCurrentPattern(ValuePattern.Pattern, out object? valueObj) &&
                    valueObj is ValuePattern valuePattern &&
                    !valuePattern.Current.IsReadOnly)
                {
                    valuePattern.SetValue(text);
                    return new UiActionResult(true, $"Entered text into '{matchedName}'.", bounds, matchedName);
                }

                // Fallback: focus element and type safely via SendInput Unicode
                element.SetFocus();
                Thread.Sleep(100);
                uint sent = User32.SendUnicodeString(text);
                if (sent > 0 || text.Length == 0)
                {
                    return new UiActionResult(true, $"Typed text into '{matchedName}'.", bounds, matchedName);
                }

                return new UiActionResult(false, $"Could not enter text into '{matchedName}'.", bounds, matchedName);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[UiAutomationService] SetElementText error: {ex.Message}");
                return new UiActionResult(false, $"Failed to set text: {ex.Message}", Rect.Empty, name ?? automationId ?? "");
            }
        }

        private static List<(AutomationElement Element, string Name, Rect Bounds)> FindForegroundMatches(
            string? automationId,
            string? name,
            string? controlType,
            bool editableOnly)
        {
            var results = new List<(AutomationElement, string, Rect)>();
            IntPtr fg = ResolveTargetWindowHandle(out uint pid);
            if (fg == IntPtr.Zero || pid == 0) return results;

            var root = ResolveForegroundSearchRoot(fg);
            if (root == null) return results;

            System.Windows.Automation.Condition condition = editableOnly
                ? new OrCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox))
                : System.Windows.Automation.Condition.TrueCondition;

            var all = root.FindAll(TreeScope.Descendants, condition);

            string targetId = automationId?.Trim() ?? string.Empty;
            string targetName = name?.Trim() ?? string.Empty;
            string targetType = controlType?.Trim() ?? string.Empty;

            if (!string.IsNullOrEmpty(targetId))
            {
                for (int i = 0; i < all.Count; i++)
                {
                    try
                    {
                        var el = all[i];
                        var cur = el.Current;
                        if (cur.IsOffscreen || !cur.IsEnabled) continue;
                        if (string.Equals(cur.AutomationId?.Trim(), targetId, StringComparison.OrdinalIgnoreCase))
                        {
                            results.Add((el, GetDisplayName(el, name, automationId), SafeGetBounds(el)));
                            return results;
                        }
                    }
                    catch { }
                }
            }

            if (!string.IsNullOrEmpty(targetName))
            {
                var exactMatches = new List<(AutomationElement, string, Rect)>();
                var partialMatches = new List<(AutomationElement, string, Rect)>();

                for (int i = 0; i < all.Count; i++)
                {
                    try
                    {
                        var el = all[i];
                        var cur = el.Current;
                        if (cur.IsOffscreen || !cur.IsEnabled) continue;

                        if (!string.IsNullOrEmpty(targetType))
                        {
                            string elType = cur.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? "";
                            if (!string.Equals(elType, targetType, StringComparison.OrdinalIgnoreCase))
                                continue;
                        }

                        string elName = cur.Name?.Trim() ?? "";
                        if (string.Equals(elName, targetName, StringComparison.OrdinalIgnoreCase))
                        {
                            exactMatches.Add((el, elName, SafeGetBounds(el)));
                        }
                        else if (elName.Contains(targetName, StringComparison.OrdinalIgnoreCase))
                        {
                            partialMatches.Add((el, elName, SafeGetBounds(el)));
                        }
                    }
                    catch { }
                }

                if (exactMatches.Count > 0) return exactMatches;
                if (partialMatches.Count > 0) return partialMatches;
            }

            return results;
        }

        private static AutomationElement? FindForegroundElement(
            string? automationId,
            string? name,
            string? controlType,
            bool editableOnly)
        {
            var matches = FindForegroundMatches(automationId, name, controlType, editableOnly);
            if (matches.Count > 0) return matches[0].Element;

            IntPtr fg = ResolveTargetWindowHandle(out uint pid);
            if (fg == IntPtr.Zero || pid == 0) return null;
            var root = ResolveForegroundSearchRoot(fg);
            if (root == null) return null;
            System.Windows.Automation.Condition condition = editableOnly
                ? new OrCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox))
                : System.Windows.Automation.Condition.TrueCondition;
            var all = root.FindAll(TreeScope.Descendants, condition);

            // 3. For editable fields (e.g., Windows 11 Notepad Document/Edit), fall back to the first visible Document or Edit control
            if (editableOnly)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    try
                    {
                        var el = all[i];
                        var cur = el.Current;
                        if (cur.IsOffscreen) continue;
                        if (cur.ControlType == ControlType.Document || cur.ControlType == ControlType.Edit)
                        {
                            return el;
                        }
                    }
                    catch { }
                }
            }

            return null;
        }

        private static string GetDisplayName(AutomationElement element, string? fallbackName, string? fallbackId)
        {
            try
            {
                string n = element.Current.Name?.Trim() ?? "";
                if (!string.IsNullOrEmpty(n)) return n;
            }
            catch { }
            return !string.IsNullOrWhiteSpace(fallbackName) ? fallbackName.Trim() : (fallbackId?.Trim() ?? "element");
        }

        private static Rect SafeGetBounds(AutomationElement element)
        {
            try
            {
                var rect = element.Current.BoundingRectangle;
                if (!rect.IsEmpty && rect.Width > 0 && rect.Height > 0 &&
                    !double.IsInfinity(rect.X) && !double.IsInfinity(rect.Y))
                {
                    return rect;
                }
            }
            catch { }
            return Rect.Empty;
        }

        /// <summary>
        /// Fast (&lt;20ms) snapshot of the active foreground window, selected UI items (e.g. Explorer files/folders),
        /// focused text selection, and clipboard preview for "open this" / "summarize this" commands.
        /// </summary>
        public static string GetActiveContextJson()
        {
            string windowTitle = string.Empty;
            string processName = string.Empty;
            string focusedName = string.Empty;
            string focusedType = string.Empty;
            string selectedText = string.Empty;
            var selectedItems = new List<string>();
            string clipboardPreview = string.Empty;

            try
            {
                IntPtr fgHwnd = ResolveTargetWindowHandle(out uint pid);
                if (fgHwnd != IntPtr.Zero)
                {
                    var sb = new StringBuilder(512);
                    if (User32.GetWindowText(fgHwnd, sb, sb.Capacity) > 0)
                    {
                        windowTitle = sb.ToString();
                    }

                    if (pid != 0)
                    {
                        try
                        {
                            using var proc = Process.GetProcessById((int)pid);
                            processName = proc.ProcessName;
                        }
                        catch { }
                    }

                    var root = ResolveForegroundSearchRoot(fgHwnd) ?? AutomationElement.FromHandle(fgHwnd);
                    if (root != null)
                    {
                        var selCondition = new PropertyCondition(SelectionItemPattern.IsSelectedProperty, true);
                        var selected = root.FindAll(TreeScope.Descendants, selCondition);
                        if (selected != null)
                        {
                            for (int i = 0; i < selected.Count && selectedItems.Count < 10; i++)
                            {
                                try
                                {
                                    string itemName = selected[i].Current.Name?.Trim() ?? string.Empty;
                                    if (!string.IsNullOrEmpty(itemName) && !selectedItems.Contains(itemName))
                                    {
                                        selectedItems.Add(itemName);
                                    }
                                }
                                catch { }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("UiAutomationService", $"GetActiveContext foreground warning: {ex.Message}");
            }

            try
            {
                var focused = AutomationElement.FocusedElement;
                if (focused != null)
                {
                    var cur = focused.Current;
                    focusedName = cur.Name?.Trim() ?? string.Empty;
                    focusedType = cur.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? string.Empty;

                    if (focused.TryGetCurrentPattern(TextPattern.Pattern, out object? tpObj) && tpObj is TextPattern tp)
                    {
                        var ranges = tp.GetSelection();
                        if (ranges != null && ranges.Length > 0)
                        {
                            string sel = ranges[0].GetText(1000)?.Trim() ?? string.Empty;
                            if (!string.IsNullOrEmpty(sel))
                            {
                                selectedText = sel;
                            }
                        }
                    }
                }
            }
            catch { }

            try
            {
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher != null)
                {
                    clipboardPreview = dispatcher.Invoke(() =>
                    {
                        try
                        {
                            if (Clipboard.ContainsText())
                            {
                                string txt = Clipboard.GetText()?.Trim() ?? string.Empty;
                                return txt.Length > 800 ? txt[..800] + "..." : txt;
                            }
                        }
                        catch { }
                        return string.Empty;
                    });
                }
            }
            catch { }

            return JsonSerializer.Serialize(new
            {
                windowTitle,
                processName,
                elementUnderMouse = _elementUnderMouseOnSpeechStart == null ? null : new
                {
                    name = _elementUnderMouseOnSpeechStart.Name,
                    controlType = _elementUnderMouseOnSpeechStart.ControlType,
                    automationId = _elementUnderMouseOnSpeechStart.AutomationId
                },
                focusedElement = string.IsNullOrEmpty(focusedName) ? null : new { name = focusedName, controlType = focusedType },
                selectedItems,
                selectedText = string.IsNullOrEmpty(selectedText) ? null : selectedText,
                clipboardPreview = string.IsNullOrEmpty(clipboardPreview) ? null : clipboardPreview
            }, CompactJsonOptions);
        }
    }
}
