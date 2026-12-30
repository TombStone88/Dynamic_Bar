using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using DynamicIsland.App.Native;

namespace DynamicIsland.App.Services
{
    /// <summary>
    /// Provides Skydive-style smooth mouse cursor gliding, Win32 SendInput clicking,
    /// paced Unicode typing, and allowlisted keyboard shortcut execution.
    /// </summary>
    public static class MouseAutomationService
    {
        private const uint INPUT_MOUSE = 0;
        private const uint MOUSEEVENTF_MOVE = 0x0001;
        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        private const uint MOUSEEVENTF_WHEEL = 0x0800;
        private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
        private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
        private const int WHEEL_DELTA = 120;

        private const int SM_XVIRTUALSCREEN = 76;
        private const int SM_YVIRTUALSCREEN = 77;
        private const int SM_CXVIRTUALSCREEN = 78;
        private const int SM_CYVIRTUALSCREEN = 79;

        private const ushort VK_CONTROL = 0x11;
        private const ushort VK_RETURN = 0x0D;
        private const ushort VK_TAB = 0x09;
        private const ushort VK_ESCAPE = 0x1B;
        private const ushort VK_BACK = 0x08;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetCursorPos(int x, int y);

        public static readonly IReadOnlyDictionary<string, (bool RequiresCtrl, ushort VirtualKey)> AllowedShortcuts =
            new Dictionary<string, (bool RequiresCtrl, ushort VirtualKey)>(StringComparer.OrdinalIgnoreCase)
            {
                ["enter"] = (false, VK_RETURN),
                ["tab"] = (false, VK_TAB),
                ["escape"] = (false, VK_ESCAPE),
                ["backspace"] = (false, VK_BACK),
                ["ctrl+l"] = (true, 0x4C),
                ["ctrl+t"] = (true, 0x54),
                ["ctrl+w"] = (true, 0x57),
                ["ctrl+f"] = (true, 0x46),
                ["ctrl+s"] = (true, 0x53),
                ["ctrl+a"] = (true, 0x41),
                ["ctrl+c"] = (true, 0x43),
                ["ctrl+v"] = (true, 0x56)
            };

        public static async Task MoveCursorSmoothlyAsync(
            double targetX,
            double targetY,
            int durationMs = 320,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();

            if (!GetCursorPos(out POINT start))
            {
                SetCursorPos((int)Math.Round(targetX), (int)Math.Round(targetY));
                return;
            }

            int endX = (int)Math.Round(targetX);
            int endY = (int)Math.Round(targetY);

            if (durationMs <= 0 || (Math.Abs(endX - start.X) <= 2 && Math.Abs(endY - start.Y) <= 2))
            {
                SetCursorPos(endX, endY);
                return;
            }

            const int frameMs = 16;
            int steps = Math.Max(1, durationMs / frameMs);

            for (int i = 1; i <= steps; i++)
            {
                ct.ThrowIfCancellationRequested();

                double t = (double)i / steps;
                // Ease-out cubic interpolation
                double eased = 1.0 - Math.Pow(1.0 - t, 3.0);

                int curX = (int)Math.Round(start.X + (endX - start.X) * eased);
                int curY = (int)Math.Round(start.Y + (endY - start.Y) * eased);
                SendAbsoluteMouseMove(curX, curY);

                if (i < steps)
                {
                    await Task.Delay(frameMs, ct).ConfigureAwait(false);
                }
            }
        }

        private static (int AbsX, int AbsY) ToVirtualAbsoluteCoordinates(double x, double y)
        {
            int vLeft = User32.GetSystemMetrics(SM_XVIRTUALSCREEN);
            int vTop = User32.GetSystemMetrics(SM_YVIRTUALSCREEN);
            int vWidth = Math.Max(1, User32.GetSystemMetrics(SM_CXVIRTUALSCREEN));
            int vHeight = Math.Max(1, User32.GetSystemMetrics(SM_CYVIRTUALSCREEN));

            int absX = Math.Clamp((int)Math.Round(((x - vLeft) * 65535.0) / Math.Max(1, vWidth - 1)), 0, 65535);
            int absY = Math.Clamp((int)Math.Round(((y - vTop) * 65535.0) / Math.Max(1, vHeight - 1)), 0, 65535);
            return (absX, absY);
        }

        private static void SendAbsoluteMouseMove(double x, double y)
        {
            SetCursorPos((int)Math.Round(x), (int)Math.Round(y));
            var (absX, absY) = ToVirtualAbsoluteCoordinates(x, y);
            var moveInput = new[]
            {
                new User32.INPUT
                {
                    Type = INPUT_MOUSE,
                    U = new User32.INPUTUNION
                    {
                        mi = new User32.MOUSEINPUT
                        {
                            dx = absX,
                            dy = absY,
                            dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
                        }
                    }
                }
            };
            User32.SendInput(1, moveInput, Marshal.SizeOf<User32.INPUT>());
        }

        public static async Task<ToolExecutionResult> ClickAtAsync(
            double x,
            double y,
            string button = "left",
            string? label = null,
            CancellationToken ct = default)
        {
            string normButton = string.IsNullOrWhiteSpace(button) ? "left" : button.Trim().ToLowerInvariant();
            if (normButton is not ("left" or "right"))
            {
                return new ToolExecutionResult(false, $"Unsupported mouse button '{button}'. Use 'left' or 'right'.");
            }

            await MoveCursorSmoothlyAsync(x, y, 320, ct).ConfigureAwait(false);

            string highlightLabel = string.IsNullOrWhiteSpace(label) ? $"Click ({normButton})" : label.Trim();
            WindowsToolRegistry.RequestOverlayHighlight(new Rect(x - 18, y - 18, 36, 36), highlightLabel);

            await Task.Delay(60, ct).ConfigureAwait(false);

            uint downFlag = normButton == "right" ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_LEFTDOWN;
            uint upFlag = normButton == "right" ? MOUSEEVENTF_RIGHTUP : MOUSEEVENTF_LEFTUP;
            var (absX, absY) = ToVirtualAbsoluteCoordinates(x, y);

            var downInput = new[]
            {
                new User32.INPUT
                {
                    Type = INPUT_MOUSE,
                    U = new User32.INPUTUNION
                    {
                        mi = new User32.MOUSEINPUT
                        {
                            dx = absX,
                            dy = absY,
                            dwFlags = downFlag | MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
                        }
                    }
                }
            };
            var upInput = new[]
            {
                new User32.INPUT
                {
                    Type = INPUT_MOUSE,
                    U = new User32.INPUTUNION
                    {
                        mi = new User32.MOUSEINPUT
                        {
                            dx = absX,
                            dy = absY,
                            dwFlags = upFlag | MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
                        }
                    }
                }
            };

            if (User32.SendInput(1, downInput, Marshal.SizeOf<User32.INPUT>()) != 1)
            {
                return new ToolExecutionResult(false, $"Mouse click at ({x:F0}, {y:F0}) was blocked by the OS or an elevated window.");
            }
            await Task.Delay(45, ct).ConfigureAwait(false);
            if (User32.SendInput(1, upInput, Marshal.SizeOf<User32.INPUT>()) != 1)
            {
                return new ToolExecutionResult(false, $"Mouse release at ({x:F0}, {y:F0}) was blocked by the OS or an elevated window.");
            }

            return new ToolExecutionResult(true, $"Clicked {normButton} button at ({x:F0}, {y:F0}).");
        }

        public static async Task<ToolExecutionResult> DragAsync(
            double startX,
            double startY,
            double endX,
            double endY,
            string button = "left",
            string? label = null,
            CancellationToken ct = default)
        {
            string normButton = string.IsNullOrWhiteSpace(button) ? "left" : button.Trim().ToLowerInvariant();
            if (normButton is not ("left" or "right"))
            {
                return new ToolExecutionResult(false, $"Unsupported mouse button '{button}'. Use 'left' or 'right'.");
            }

            await MoveCursorSmoothlyAsync(startX, startY, 220, ct).ConfigureAwait(false);

            double minX = Math.Min(startX, endX);
            double minY = Math.Min(startY, endY);
            double boxW = Math.Max(24, Math.Abs(endX - startX));
            double boxH = Math.Max(24, Math.Abs(endY - startY));
            string highlightLabel = string.IsNullOrWhiteSpace(label) ? $"Drag ({normButton})" : label.Trim();
            WindowsToolRegistry.RequestOverlayHighlight(new Rect(minX, minY, boxW, boxH), highlightLabel);

            uint downFlag = normButton == "right" ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_LEFTDOWN;
            uint upFlag = normButton == "right" ? MOUSEEVENTF_RIGHTUP : MOUSEEVENTF_LEFTUP;

            var (startAbsX, startAbsY) = ToVirtualAbsoluteCoordinates(startX, startY);
            var downInput = new[]
            {
                new User32.INPUT
                {
                    Type = INPUT_MOUSE,
                    U = new User32.INPUTUNION
                    {
                        mi = new User32.MOUSEINPUT
                        {
                            dx = startAbsX,
                            dy = startAbsY,
                            dwFlags = downFlag | MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
                        }
                    }
                }
            };

            if (User32.SendInput(1, downInput, Marshal.SizeOf<User32.INPUT>()) != 1)
            {
                return new ToolExecutionResult(false, $"Mouse drag start at ({startX:F0}, {startY:F0}) was blocked by the OS or an elevated window.");
            }

            try
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
                await MoveCursorSmoothlyAsync(endX, endY, 380, ct).ConfigureAwait(false);
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
            finally
            {
                // Always release mouse button even if cancelled mid-drag
                var (endAbsX, endAbsY) = ToVirtualAbsoluteCoordinates(endX, endY);
                var upInput = new[]
                {
                    new User32.INPUT
                    {
                        Type = INPUT_MOUSE,
                        U = new User32.INPUTUNION
                        {
                            mi = new User32.MOUSEINPUT
                            {
                                dx = endAbsX,
                                dy = endAbsY,
                                dwFlags = upFlag | MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
                            }
                        }
                    }
                };
                User32.SendInput(1, upInput, Marshal.SizeOf<User32.INPUT>());
            }

            return new ToolExecutionResult(true, $"Dragged {normButton} mouse from ({startX:F0}, {startY:F0}) to ({endX:F0}, {endY:F0}).");
        }

        public static Task<ToolExecutionResult> ScrollAsync(
            string direction,
            int notches = 3,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(direction))
            {
                return Task.FromResult(new ToolExecutionResult(false, "Scroll direction cannot be empty. Use 'down' or 'up'."));
            }

            string normDir = direction.Trim().ToLowerInvariant();
            if (normDir is not ("down" or "up"))
            {
                return Task.FromResult(new ToolExecutionResult(false, $"Unsupported scroll direction '{direction}'. Use 'down' or 'up'."));
            }

            int clampedNotches = Math.Clamp(notches, 1, 10);
            int delta = (normDir == "down" ? -1 : 1) * clampedNotches * WHEEL_DELTA;

            var input = new[]
            {
                new User32.INPUT
                {
                    Type = INPUT_MOUSE,
                    U = new User32.INPUTUNION
                    {
                        mi = new User32.MOUSEINPUT
                        {
                            mouseData = unchecked((uint)delta),
                            dwFlags = MOUSEEVENTF_WHEEL
                        }
                    }
                }
            };

            uint sent = User32.SendInput(1, input, Marshal.SizeOf<User32.INPUT>());
            if (sent != 1)
            {
                return Task.FromResult(new ToolExecutionResult(false, $"Scroll {normDir} was blocked by the OS or an elevated window."));
            }

            return Task.FromResult(new ToolExecutionResult(true, $"Scrolled {normDir} ({clampedNotches} notches)."));
        }

        public static async Task<ToolExecutionResult> TypeTextAsync(
            string text,
            bool pressEnter = false,
            CancellationToken ct = default)
        {
            if (text == null)
            {
                return new ToolExecutionResult(false, "Text cannot be null.");
            }

            foreach (char ch in text)
            {
                ct.ThrowIfCancellationRequested();
                uint sent = User32.SendUnicodeString(ch.ToString());
                if (sent == 0)
                {
                    return new ToolExecutionResult(false, "Typing was blocked by the active window.");
                }
                await Task.Delay(15, ct).ConfigureAwait(false);
            }

            if (pressEnter)
            {
                ct.ThrowIfCancellationRequested();
                SendKey(VK_RETURN);
            }

            return new ToolExecutionResult(true, pressEnter ? $"Typed \"{text}\" and pressed Enter." : $"Typed \"{text}\".");
        }

        public static Task<ToolExecutionResult> PressShortcutAsync(string shortcut, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(shortcut))
            {
                return Task.FromResult(new ToolExecutionResult(false, "Shortcut cannot be empty."));
            }

            string norm = shortcut.Trim().ToLowerInvariant();
            if (!AllowedShortcuts.TryGetValue(norm, out var binding))
            {
                return Task.FromResult(new ToolExecutionResult(false, $"Shortcut '{shortcut}' is not in the safe allowlist."));
            }

            if (binding.RequiresCtrl)
            {
                var inputs = new User32.INPUT[4];
                inputs[0] = CreateKeyInput(VK_CONTROL, keyUp: false);
                inputs[1] = CreateKeyInput(binding.VirtualKey, keyUp: false);
                inputs[2] = CreateKeyInput(binding.VirtualKey, keyUp: true);
                inputs[3] = CreateKeyInput(VK_CONTROL, keyUp: true);

                uint sent = User32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<User32.INPUT>());
                if (sent != inputs.Length)
                {
                    return Task.FromResult(new ToolExecutionResult(false, $"Shortcut '{norm}' could not be delivered (foreground window may be elevated)."));
                }
            }
            else
            {
                uint sent = SendKey(binding.VirtualKey);
                if (sent != 2)
                {
                    return Task.FromResult(new ToolExecutionResult(false, $"Key '{norm}' could not be delivered."));
                }
            }

            return Task.FromResult(new ToolExecutionResult(true, $"Pressed shortcut '{norm}'."));
        }

        private static uint SendKey(ushort vk)
        {
            var inputs = new User32.INPUT[2];
            inputs[0] = CreateKeyInput(vk, keyUp: false);
            inputs[1] = CreateKeyInput(vk, keyUp: true);
            return User32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<User32.INPUT>());
        }

        private static User32.INPUT CreateKeyInput(ushort vk, bool keyUp)
        {
            return new User32.INPUT
            {
                Type = User32.INPUT_KEYBOARD,
                U = new User32.INPUTUNION
                {
                    ki = new User32.KEYBDINPUT
                    {
                        wVk = vk,
                        dwFlags = keyUp ? User32.KEYEVENTF_KEYUP : 0
                    }
                }
            };
        }
    }
}
