using System;
using System.Runtime.InteropServices;

namespace DynamicIsland.App.Native
{
    /// <summary>
    /// Win32 User32.dll P/Invoke declarations for window management.
    /// </summary>
    public static class User32
    {
        // Extended Window Styles
        public const int GWL_EXSTYLE = -20;
        public const int WS_EX_TOOLWINDOW = 0x00000080;
        public const int WS_EX_NOACTIVATE = 0x08000000;
        public const int WS_EX_TRANSPARENT = 0x00000020;

        // Input structures for SendInput
        public const uint INPUT_KEYBOARD = 1;
        public const uint KEYEVENTF_UNICODE = 0x0004;
        public const uint KEYEVENTF_KEYUP = 0x0002;

        // Hotkey constants
        public const int WM_HOTKEY = 0x0312;
        public const uint MOD_ALT = 0x0001;
        public const uint MOD_CONTROL = 0x0002;
        public const uint MOD_SHIFT = 0x0004;
        public const uint MOD_WIN = 0x0008;
        public const uint MOD_NOREPEAT = 0x4000;
        public const int HOTKEY_ID_VOICE = 9001;
        public const uint VK_Q = 0x51;
        public const uint VK_SPACE = 0x20;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int nIndex);

        public const int SM_CXSCREEN = 0;
        public const int SM_CYSCREEN = 1;

        // Process security & access rights
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint TOKEN_QUERY = 0x0008;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint processAccess, bool bInheritHandle, uint processId);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool GetTokenInformation(IntPtr TokenHandle, int TokenInformationClass, IntPtr TokenInformation, uint TokenInformationLength, out uint ReturnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);

        // SetWindowPos Flags
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_FRAMECHANGED = 0x0020;

        // ShowWindow Commands
        public const int SW_HIDE = 0;
        public const int SW_SHOWNORMAL = 1;
        public const int SW_SHOWMINIMIZED = 2;
        public const int SW_MAXIMIZE = 3;
        public const int SW_SHOW = 5;
        public const int SW_MINIMIZE = 6;
        public const int SW_RESTORE = 9;

        [DllImport("user32.dll", EntryPoint = "ShowWindow", SetLastError = true)]
        private static extern bool NativeShowWindow(IntPtr hWnd, int nCmdShow);

        public static bool ShowWindow(IntPtr hWnd, int nCmdShow)
        {
            if (nCmdShow is SW_MINIMIZE or SW_SHOWMINIMIZED)
            {
                var stack = new System.Diagnostics.StackTrace(1, true);
                var frame = stack.GetFrame(0);
                string caller = frame != null ? $"{frame.GetMethod()?.DeclaringType?.Name}.{frame.GetMethod()?.Name}" : "unknown";
                Services.BuddyDiagnostics.Log("User32", $"[ALERT] ShowWindow called with SW_MINIMIZE for HWND {hWnd} by {caller}!");
                Services.BuddyDiagnostics.LogDebugCsv("minimize_window", "minimize_window", "window_minimized", caller, hWnd.ToString(), 1.0);

                if (Services.DictationService.Instance.IsActive)
                {
                    Services.BuddyDiagnostics.Log("User32", $"[BLOCKED] ShowWindow(SW_MINIMIZE) blocked during dictation for HWND {hWnd} by {caller}!");
                    Services.BuddyDiagnostics.LogDebugCsv("blocked_minimize", "blocked_minimize", "window_minimized_blocked", caller, hWnd.ToString(), 1.0);
                    return false;
                }
            }
            return NativeShowWindow(hWnd, nCmdShow);
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        public const uint WM_CLOSE = 0x0010;
        public const uint WM_SYSCOMMAND = 0x0112;
        public const int SC_CLOSE = 0xF060;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("user32.dll")]
        public static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        public static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT
        {
            public uint Type;
            public INPUTUNION U;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct INPUTUNION
        {
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        public static Action<string>? UnicodeStringHandler { get; set; }

        /// <summary>
        /// Sends a string of text to the foreground window using SendInput with Unicode characters.
        /// Returns the number of events successfully inserted into the keyboard input stream.
        /// </summary>
        public static uint SendUnicodeString(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;

            if (UnicodeStringHandler != null)
            {
                UnicodeStringHandler(text);
                return (uint)(text.Length * 2);
            }

            var inputs = new INPUT[text.Length * 2];
            for (int i = 0; i < text.Length; i++)
            {
                inputs[i * 2] = new INPUT
                {
                    Type = INPUT_KEYBOARD,
                    U = new INPUTUNION
                    {
                        ki = new KEYBDINPUT
                        {
                            wVk = 0,
                            wScan = text[i],
                            dwFlags = KEYEVENTF_UNICODE,
                            time = 0,
                            dwExtraInfo = IntPtr.Zero
                        }
                    }
                };
                inputs[i * 2 + 1] = new INPUT
                {
                    Type = INPUT_KEYBOARD,
                    U = new INPUTUNION
                    {
                        ki = new KEYBDINPUT
                        {
                            wVk = 0,
                            wScan = text[i],
                            dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP,
                            time = 0,
                            dwExtraInfo = IntPtr.Zero
                        }
                    }
                };
            }

            int cbSize = Marshal.SizeOf<INPUT>();
            uint sent = SendInput((uint)inputs.Length, inputs, cbSize);
            if (sent == 0)
            {
                int err = Marshal.GetLastWin32Error();
                Services.BuddyDiagnostics.Log("User32", $"SendInput returned 0, error={err}, cbSize={cbSize}");
            }
            return sent;
        }

        public const ushort VK_TAB = 0x09;
        public const ushort VK_SHIFT = 0x10;
        public const ushort VK_CONTROL = 0x11;
        public const ushort VK_MENU = 0x12; // Alt
        public const ushort VK_LEFT = 0x25;
        public const ushort VK_RIGHT = 0x27;
        public const ushort VK_0 = 0x30;
        public const ushort VK_1 = 0x31;
        public const ushort VK_2 = 0x32;
        public const ushort VK_3 = 0x33;
        public const ushort VK_4 = 0x34;
        public const ushort VK_5 = 0x35;
        public const ushort VK_6 = 0x36;
        public const ushort VK_7 = 0x37;
        public const ushort VK_8 = 0x38;
        public const ushort VK_9 = 0x39;
        public const ushort VK_N = 0x4E;
        public const ushort VK_P = 0x50;
        public const ushort VK_T = 0x54;
        public const ushort VK_W = 0x57;
        public const ushort VK_F5 = 0x74;

        public static Action<ushort[]>? KeyCombinationHandler { get; set; }
        public static Func<ushort[], (uint Sent, int LastError)>? KeyCombinationResultHandler { get; set; }

        /// <summary>
        /// Sends a combination of keys (e.g. Ctrl+T, Ctrl+Shift+W) to the foreground window.
        /// Keys are pressed in order and released in reverse order.
        /// Returns the number of events inserted into the keyboard input stream and GetLastError.
        /// </summary>
        public static (uint Sent, int LastError) SendKeyCombination(params ushort[] keys)
        {
            if (keys == null || keys.Length == 0) return (0, 0);

            if (KeyCombinationResultHandler != null)
            {
                return KeyCombinationResultHandler(keys);
            }

            if (KeyCombinationHandler != null)
            {
                KeyCombinationHandler(keys);
                return ((uint)(keys.Length * 2), 0);
            }

            var inputs = new INPUT[keys.Length * 2];
            for (int i = 0; i < keys.Length; i++)
            {
                inputs[i] = new INPUT
                {
                    Type = INPUT_KEYBOARD,
                    U = new INPUTUNION
                    {
                        ki = new KEYBDINPUT
                        {
                            wVk = keys[i],
                            wScan = 0,
                            dwFlags = 0,
                            time = 0,
                            dwExtraInfo = IntPtr.Zero
                        }
                    }
                };
            }

            for (int i = 0; i < keys.Length; i++)
            {
                int keyIdx = keys.Length - 1 - i;
                inputs[keys.Length + i] = new INPUT
                {
                    Type = INPUT_KEYBOARD,
                    U = new INPUTUNION
                    {
                        ki = new KEYBDINPUT
                        {
                            wVk = keys[keyIdx],
                            wScan = 0,
                            dwFlags = KEYEVENTF_KEYUP,
                            time = 0,
                            dwExtraInfo = IntPtr.Zero
                        }
                    }
                };
            }

            int cbSize = Marshal.SizeOf<INPUT>();
            uint sent = SendInput((uint)inputs.Length, inputs, cbSize);
            int lastErr = sent == (uint)inputs.Length ? 0 : Marshal.GetLastWin32Error();
            return (sent, lastErr);
        }

        /// <summary>
        /// Applies WS_EX_TOOLWINDOW and WS_EX_NOACTIVATE to hide from alt-tab and prevent focus stealing,
        /// and informs Windows of the frame update.
        /// </summary>
        public static void ApplyToolWindowStyle(IntPtr hwnd)
        {
            var exStyle = (long)GetWindowLongPtr(hwnd, GWL_EXSTYLE);
            exStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, (IntPtr)exStyle);
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }

        public static void SetNoActivate(IntPtr hwnd, bool noActivate)
        {
            if (hwnd == IntPtr.Zero) return;
            var exStyle = (long)GetWindowLongPtr(hwnd, GWL_EXSTYLE);
            if (noActivate)
                exStyle |= WS_EX_NOACTIVATE;
            else
                exStyle &= ~WS_EX_NOACTIVATE;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, (IntPtr)exStyle);
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }

        public delegate void WinEventDelegate(
            IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

        [DllImport("user32.dll")]
        public static extern IntPtr SetWinEventHook(
            uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
            WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        /// <summary>
        /// Checks if a foreground window is fullscreen.
        /// </summary>
        public static bool IsFullscreen(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;

            GetWindowRect(hwnd, out RECT rect);
            int screenWidth = GetSystemMetrics(SM_CXSCREEN);
            int screenHeight = GetSystemMetrics(SM_CYSCREEN);

            return rect.Left <= 0 && rect.Top <= 0 &&
                   rect.Right >= screenWidth && rect.Bottom >= screenHeight;
        }
    }
}
