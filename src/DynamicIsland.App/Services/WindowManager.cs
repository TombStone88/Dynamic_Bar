using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using DynamicIsland.App.Native;

namespace DynamicIsland.App.Services
{
    /// <summary>
    /// Manages the native window properties: positioning, transparency, hit-testing,
    /// and extended window styles (WS_EX_TOOLWINDOW, WS_EX_NOACTIVATE).
    /// </summary>
    public class WindowManager : IDisposable
    {
        private readonly Window _window;
        private IntPtr _hwnd;
        private bool _disposed;

        /// <summary>
        /// The fixed width of the master transparent window (large enough for any island state).
        /// </summary>
        public const double MasterWindowWidth = 500;

        /// <summary>
        /// The fixed height of the master transparent window.
        /// </summary>
        public const double MasterWindowHeight = 260;

        /// <summary>
        /// The top offset from the screen edge (14px as per spec).
        /// </summary>
        public const double TopOffset = 14;

        public WindowManager(Window window)
        {
            _window = window ?? throw new ArgumentNullException(nameof(window));
        }

        /// <summary>
        /// Configures the window for the Dynamic Island: size, position, transparency, extended styles.
        /// Call from OnSourceInitialized.
        /// </summary>
        public void Initialize()
        {
            _hwnd = new WindowInteropHelper(_window).Handle;
            if (_hwnd == IntPtr.Zero)
                throw new InvalidOperationException("Window handle is not available.");

            // Apply extended window styles
            User32.ApplyToolWindowStyle(_hwnd);

            // Position the window
            CenterOnPrimaryMonitor();
        }

        /// <summary>
        /// Centers the master window horizontally on the primary monitor, flush at the top bezel
        /// with internal 14px margin to allow ambient red glow feathering without window border clipping.
        /// </summary>
        public void CenterOnPrimaryMonitor()
        {
            var screenWidth = SystemParameters.PrimaryScreenWidth;
            _window.Left = (screenWidth - MasterWindowWidth) / 2;
            _window.Top = 0;
        }

        /// <summary>
        /// Gets the window handle.
        /// </summary>
        public IntPtr Handle => _hwnd;

        public void SetInputFocusable(bool focusable)
        {
            if (_hwnd == IntPtr.Zero) return;
            User32.SetNoActivate(_hwnd, noActivate: !focusable);
            if (focusable)
            {
                _window.Activate();
            }
        }

        private bool _isHotkeyRegistered;

        /// <summary>
        /// Registers a global hotkey (Ctrl+Q) for Buddy voice assistant activation.
        /// Prevents duplicate registrations and logs warnings on failure.
        /// </summary>
        public bool RegisterVoiceHotkey()
        {
            if (_hwnd == IntPtr.Zero) return false;
            if (_isHotkeyRegistered) return true;

            // Register Ctrl + Q (MOD_CONTROL | MOD_NOREPEAT, VK_Q = 0x51)
            bool success = User32.RegisterHotKey(_hwnd, User32.HOTKEY_ID_VOICE,
                User32.MOD_CONTROL | User32.MOD_NOREPEAT, User32.VK_Q);

            _isHotkeyRegistered = success;

            if (success)
            {
                Debug.WriteLine("[WindowManager] Global shortcut Ctrl+Q successfully registered for Buddy Voice Assistant.");
            }
            else
            {
                int error = Marshal.GetLastWin32Error();
                Debug.WriteLine($"[WindowManager] WARNING: Failed to register Ctrl+Q hotkey (Win32 Error: {error}). Another application may already hold this shortcut.");
            }

            return success;
        }

        /// <summary>
        /// Unregisters the voice hotkey cleanly.
        /// </summary>
        public void UnregisterVoiceHotkey()
        {
            if (_hwnd != IntPtr.Zero && _isHotkeyRegistered)
            {
                User32.UnregisterHotKey(_hwnd, User32.HOTKEY_ID_VOICE);
                _isHotkeyRegistered = false;
                Debug.WriteLine("[WindowManager] Global shortcut Ctrl+Q unregistered.");
            }
        }

        /// <summary>
        /// Re-registers the voice hotkey after lifecycle transitions or display/window resets.
        /// </summary>
        public bool ReRegisterVoiceHotkey()
        {
            UnregisterVoiceHotkey();
            return RegisterVoiceHotkey();
        }

        /// <summary>
        /// Adds a WndProc hook for handling hotkey messages.
        /// Returns an IDisposable to remove the hook.
        /// </summary>
        public void AddHook(HwndSourceHook hook)
        {
            var source = HwndSource.FromHwnd(_hwnd);
            source?.AddHook(hook);
        }

        public void RemoveHook(HwndSourceHook hook)
        {
            var source = HwndSource.FromHwnd(_hwnd);
            source?.RemoveHook(hook);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            UnregisterVoiceHotkey();
        }
    }
}
