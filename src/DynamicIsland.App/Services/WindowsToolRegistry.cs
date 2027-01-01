using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DynamicIsland.App.Intelligence;
using DynamicIsland.App.Native;
using Microsoft.Win32;

namespace DynamicIsland.App.Services
{
    public record ToolExecutionResult(
        bool Success,
        string ResultMessage,
        string? DiscoveredPath = null,
        bool RequiresConfirmation = false,
        string PendingAction = "",
        string PendingTarget = "",
        string? ImageBase64 = null
    );

    /// <summary>
    /// Extensible, allowlisted C# Windows Tool Registry for native desktop actions.
    /// Safely interfaces with Windows APIs, process management, and file navigation.
    /// Strictly blocks arbitrary shell commands and executes structured desktop actions.
    /// </summary>
    public sealed class WindowsToolRegistry
    {
        // ── Win32 Battery Status API ───────────────────────────────────────
        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

        public static event Action<bool?>? MicrophoneMuteToggled;
        public static event Action<bool?>? WakeWordToggled;
        public static event Action<System.Windows.Rect, string>? OverlayHighlightRequested;
        public static event Action? ClearOverlayRequested;

        // ── Test Mocking / Execution Hooks ─────────────────────────────────

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts application launch / foregrounding.
        /// Prevents automated tests from launching or focusing real desktop applications.
        /// </summary>
        public static Func<string, ToolExecutionResult?>? ApplicationExecutionHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts confirmed application closing.
        /// </summary>
        public static Func<string, ToolExecutionResult?>? ConfirmedCloseHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts web searches and URL navigation.
        /// </summary>
        public static Func<string, ToolExecutionResult?>? UrlLaunchHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts folder navigation.
        /// </summary>
        public static Func<string, ToolExecutionResult?>? FolderLaunchHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts file opening.
        /// </summary>
        public static Func<string, ToolExecutionResult?>? FileLaunchHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts window control (minimize, maximize).
        /// </summary>
        public static Func<string, string, ToolExecutionResult?>? WindowControlHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts foreground UI tree inspection.
        /// </summary>
        public static Func<ToolExecutionResult?>? UiInspectionHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts screen overlay highlight requests.
        /// </summary>
        public static Func<double, double, double, double, string, ToolExecutionResult?>? OverlayHighlightHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts UI element invocation/clicking.
        /// </summary>
        public static Func<string?, string?, string?, ToolExecutionResult?>? UiInvokeHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts UI element text entry.
        /// </summary>
        public static Func<string?, string?, string, ToolExecutionResult?>? UiSetTextHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts coordinate mouse clicks.
        /// </summary>
        public static Func<double, double, string, string?, ToolExecutionResult?>? MouseClickHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts coordinate mouse drags.
        /// </summary>
        public static Func<double, double, double, double, string, string?, ToolExecutionResult?>? MouseDragHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts mouse wheel scrolling.
        /// </summary>
        public static Func<string, int, ToolExecutionResult?>? ScrollHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts SendInput text typing.
        /// </summary>
        public static Func<string, bool, ToolExecutionResult?>? TypeTextHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts allowlisted keyboard shortcuts.
        /// </summary>
        public static Func<string, ToolExecutionResult?>? ShortcutHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts wait_seconds calls.
        /// </summary>
        public static Func<double, ToolExecutionResult?>? WaitSecondsHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts on-demand screen captures.
        /// </summary>
        public static Func<ToolExecutionResult?>? ScreenCaptureHandler { get; set; }

        /// <summary>
        /// Optional test hook for unit testing get_active_context without live UI Automation/clipboard.
        /// </summary>
        public static Func<ToolExecutionResult?>? ActiveContextHandler { get; set; }

        public static Func<string, string, ToolExecutionResult?>? SavePromptChoiceHandler { get; set; }

        public static IntPtr LastActiveWindowHandle { get; set; } = IntPtr.Zero;

        // ── Safe Intelligence Tool Allowlist & Definitions ──────────────────

        public static readonly IReadOnlySet<string> AllowedIntelligenceTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "get_system_info",
            "list_open_windows",
            "open_application",
            "open_installed_app",
            "open_url",
            "search_web",
            "open_folder",
            "open_file",
            "find_files",
            "open_project_in_vscode",
            "window_control",
            "control_media",
            "set_assistant_settings",
            "inspect_ui_tree",
            "get_active_context",
            "highlight_screen_element",
            "invoke_ui_element",
            "set_ui_element_text",
            "click_screen_coordinates",
            "drag_screen_coordinates",
            "scroll_screen",
            "type_text",
            "press_shortcut",
            "wait_seconds",
            "capture_screen",
            "manage_timer",
            "explain_selection",
            "browser_tab"
        };

        public static IReadOnlyList<AssistantToolDefinition> GetSafeIntelligenceToolDefinitions()
        {
            return new List<AssistantToolDefinition>
            {
                new()
                {
                    Name = "get_system_info",
                    Description = "Gets Windows system status such as battery level, storage space, running apps, or overall system summary.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["query_type"] = new
                            {
                                type = "string",
                                @enum = new[] { "system_summary", "battery", "storage", "running_apps" },
                                description = "Type of system information to retrieve (default: 'system_summary')."
                            }
                        },
                        required = new[] { "query_type" }
                    }
                },
                new()
                {
                    Name = "list_open_windows",
                    Description = "Lists currently open visible application window titles and process names only (cannot see screen pixels or page content). Do NOT use this when the user asks what is on their screen—use capture_screen instead.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>(),
                        required = Array.Empty<string>()
                    }
                },
                new()
                {
                    Name = "open_application",
                    Description = "Opens or activates an installed desktop application (e.g. Chrome, Notepad, Visual Studio Code, Calculator, Explorer, Terminal, Spotify).",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["app_name"] = new
                            {
                                type = "string",
                                description = "Name of the application to open or focus, e.g. 'chrome', 'notepad', 'vscode', 'calc'."
                            }
                        },
                        required = new[] { "app_name" }
                    }
                },
                new()
                {
                    Name = "search_web",
                    Description = "Searches Google or YouTube in the current browser tab by default (or default browser Edge if none is in front). Set new_tab=true ONLY if user says 'new tab'. Never use this just to open YouTube homepage—use open_url instead.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["query"] = new
                            {
                                type = "string",
                                description = "The search query string."
                            },
                            ["engine"] = new
                            {
                                type = "string",
                                @enum = new[] { "google", "youtube" },
                                description = "Use 'google' by default unless the user explicitly asks for YouTube/videos."
                            },
                            ["new_tab"] = new
                            {
                                type = "boolean",
                                description = "Default false (current tab). Set true ONLY when user says 'in new tab'."
                            }
                        },
                        required = new[] { "query" }
                    }
                },
                new()
                {
                    Name = "open_url",
                    Description = "Opens a URL in your default browser (Edge) in a new tab by default unless new_tab=false.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["url"] = new
                            {
                                type = "string",
                                description = "The URL or domain to open (e.g. 'https://www.youtube.com', 'github.com')."
                            },
                            ["new_tab"] = new
                            {
                                type = "boolean",
                                description = "Default true (opens in a new tab of default browser). Set false only if user explicitly asks to replace current tab."
                            }
                        },
                        required = new[] { "url" }
                    }
                },
                new()
                {
                    Name = "inspect_ui_tree",
                    Description = "Inspects interactive UI elements (buttons, menus, tabs, inputs, list items) in the current foreground window or webpage and returns their centerX/centerY coordinates.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["query"] = new
                            {
                                type = "string",
                                description = "Optional case-insensitive keyword filter to match element names (e.g. 'new chat', 'search', 'submit')."
                            }
                        },
                        required = Array.Empty<string>()
                    }
                },
                new()
                {
                    Name = "highlight_screen_element",
                    Description = "Draws a click-through highlight box and label badge over a screen region to visually guide the user.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["x"] = new { type = "number", description = "Left X coordinate in screen pixels." },
                            ["y"] = new { type = "number", description = "Top Y coordinate in screen pixels." },
                            ["width"] = new { type = "number", description = "Width of the element in pixels (> 0)." },
                            ["height"] = new { type = "number", description = "Height of the element in pixels (> 0)." },
                            ["label"] = new { type = "string", description = "Short guidance label to display next to the highlight." }
                        },
                        required = new[] { "x", "y", "width", "height", "label" }
                    }
                },
                new()
                {
                    Name = "invoke_ui_element",
                    Description = "Clicks, selects, or toggles an interactive UI element in the current foreground window by automationId or name.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["automationId"] = new { type = "string", description = "Optional exact UI AutomationId of the control." },
                            ["name"] = new { type = "string", description = "Accessible name/label of the control to click or toggle." },
                            ["controlType"] = new { type = "string", description = "Optional UI Automation control type (e.g. 'Button', 'MenuItem', 'TabItem')." }
                        },
                        required = new[] { "name" }
                    }
                },
                new()
                {
                    Name = "set_ui_element_text",
                    Description = "Types or sets text into an editable field (Edit, Document, ComboBox) in the current foreground window.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["automationId"] = new { type = "string", description = "Optional exact UI AutomationId of the editable field." },
                            ["name"] = new { type = "string", description = "Accessible name/label of the editable field." },
                            ["text"] = new { type = "string", description = "The text to enter into the field." }
                        },
                        required = new[] { "name", "text" }
                    }
                },
                new()
                {
                    Name = "click_screen_coordinates",
                    Description = "Smoothly glides the mouse cursor to (x, y) screen coordinates, highlights the spot, and clicks.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["x"] = new { type = "number", description = "X coordinate in screen pixels." },
                            ["y"] = new { type = "number", description = "Y coordinate in screen pixels." },
                            ["button"] = new { type = "string", @enum = new[] { "left", "right" }, description = "Mouse button: 'left' or 'right' (default: 'left')." },
                            ["label"] = new { type = "string", description = "Optional short label to show on the highlight." }
                        },
                        required = new[] { "x", "y" }
                    }
                },
                new()
                {
                    Name = "drag_screen_coordinates",
                    Description = "Presses and holds the mouse button at (startX, startY), smoothly drags to (endX, endY), and releases. Use this to draw lines/shapes in Paint, drag sliders, or select regions.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["startX"] = new { type = "number", description = "Starting X coordinate in screen pixels." },
                            ["startY"] = new { type = "number", description = "Starting Y coordinate in screen pixels." },
                            ["endX"] = new { type = "number", description = "Ending X coordinate in screen pixels." },
                            ["endY"] = new { type = "number", description = "Ending Y coordinate in screen pixels." },
                            ["button"] = new { type = "string", @enum = new[] { "left", "right" }, description = "Mouse button: 'left' or 'right' (default: 'left')." },
                            ["label"] = new { type = "string", description = "Optional short label to show on the highlight." }
                        },
                        required = new[] { "startX", "startY", "endX", "endY" }
                    }
                },
                new()
                {
                    Name = "scroll_screen",
                    Description = "Scrolls the currently focused window vertically ('down' or 'up').",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["direction"] = new { type = "string", @enum = new[] { "down", "up" }, description = "Scroll direction: 'down' or 'up'." },
                            ["amount"] = new { type = "integer", description = "Number of scroll notches (1-10, default: 3)." }
                        },
                        required = new[] { "direction" }
                    }
                },
                new()
                {
                    Name = "type_text",
                    Description = "Types text into the currently focused window or input field, optionally pressing Enter afterwards.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["text"] = new { type = "string", description = "The text to type." },
                            ["pressEnter"] = new { type = "boolean", description = "Whether to press Enter after typing (default: false)." }
                        },
                        required = new[] { "text" }
                    }
                },
                new()
                {
                    Name = "press_shortcut",
                    Description = "Presses an allowlisted navigation or editing key/shortcut (enter, tab, escape, backspace, ctrl+l, ctrl+t, ctrl+w, ctrl+f, ctrl+s, ctrl+a, ctrl+c, ctrl+v).",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["shortcut"] = new { type = "string", description = "Allowlisted shortcut name, e.g. 'ctrl+l', 'enter', 'tab'." }
                        },
                        required = new[] { "shortcut" }
                    }
                },
                new()
                {
                    Name = "wait_seconds",
                    Description = "Waits briefly (clamped to 0.5–5.0 seconds) for an app window or web page to finish loading before inspecting or clicking.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["seconds"] = new { type = "number", description = "Duration in seconds to wait (0.5 to 5.0)." }
                        },
                        required = new[] { "seconds" }
                    }
                },
                new()
                {
                    Name = "get_active_context",
                    Description = "Use ONLY when the user refers to selected text, a selected file/folder, or clipboard content ('open this', 'summarize this'). Do NOT call before search_web.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>(),
                        required = Array.Empty<string>()
                    }
                },
                new()
                {
                    Name = "capture_screen",
                    Description = "Captures a live full-screen screenshot. For read-only questions ('what is on my screen?'), answer directly from the image without clicking or typing.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>(),
                        required = Array.Empty<string>()
                    }
                },
                new()
                {
                    Name = "browser_tab",
                    Description = "Controls browser tabs (close_tab, reopen_tab, new_tab, next_tab, previous_tab, tab_number, switch_by_name) and verifies the result. Never closes the browser on close_tab; ask before closing multiple tabs or the browser.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["action"] = new
                            {
                                type = "string",
                                @enum = new[] { "close_tab", "reopen_tab", "new_tab", "next_tab", "previous_tab", "tab_number", "switch_by_name" },
                                description = "Browser tab action."
                            },
                            ["tab_number"] = new { type = "integer", description = "Tab index 1..9 (for tab_number)." },
                            ["tab_query"] = new { type = "string", description = "Tab title/name substring (for switch_by_name)." }
                        },
                        required = new[] { "action" }
                    }
                },
                new()
                {
                    Name = "explain_selection",
                    Description = "Captures currently selected text (with clipboard restore) or visible on-screen error text so you can explain or summarise it as passive content. Use for 'explain this' or 'summarize this'.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>(),
                        required = Array.Empty<string>()
                    }
                },
                new()
                {
                    Name = "manage_timer",
                    Description = "Starts, lists, checks status, or cancels countdown timers and reminders (persisted across restarts). If a timer is already running, ask the user before setting replace=true.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["action"] = new
                            {
                                type = "string",
                                @enum = new[] { "start", "status", "list", "cancel" },
                                description = "Timer/reminder action to perform."
                            },
                            ["hours"] = new { type = "number", description = "Duration in hours (for start)." },
                            ["minutes"] = new { type = "number", description = "Duration in minutes (for start)." },
                            ["seconds"] = new { type = "number", description = "Additional duration in seconds (for start)." },
                            ["label"] = new { type = "string", description = "Reminder or timer label (e.g. 'drink water', 'Focus'), or target label/'all' when cancelling." },
                            ["replace"] = new { type = "boolean", description = "Set true ONLY after the user confirms replacing an already-running timer." }
                        },
                        required = new[] { "action" }
                    }
                },
                new()
                {
                    Name = "window_control",
                    Description = "Arranges, resizes, minimizes, maximizes, restores, swaps, switches to, or closes windows, and supports undo. Use targets/target_app with app names or 'this', 'these two', 'the last one', 'them'.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["action"] = new
                            {
                                type = "string",
                                @enum = new[]
                                {
                                    "left", "right", "top", "bottom",
                                    "side_by_side", "thirds", "quarters",
                                    "maximize", "minimize", "restore", "swap", "undo",
                                    "switch", "close", "close_all"
                                },
                                description = "Window layout or control action."
                            },
                            ["target_app"] = new { type = "string", description = "Single app/window name, or 'this', 'these two', 'the last one', 'them'." },
                            ["targets"] = new
                            {
                                type = "array",
                                items = new { type = "string" },
                                description = "One or more window names or references (e.g. ['Chrome', 'VS Code'] or ['these two'])."
                            },
                            ["window_handle"] = new { type = "string", description = "Optional exact HWND handle string from get_active_context or list_open_windows." }
                        },
                        required = new[] { "action" }
                    }
                },
                new()
                {
                    Name = "control_media",
                    Description = "Controls system media playback (play, pause, next, previous).",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["action"] = new
                            {
                                type = "string",
                                @enum = new[] { "play", "pause", "next", "previous" },
                                description = "Media playback action."
                            }
                        },
                        required = new[] { "action" }
                    }
                },
                new()
                {
                    Name = "set_assistant_settings",
                    Description = "Mutes/unmutes the microphone or enables/disables 'Hey Buddy' wake word.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["mute_microphone"] = new { type = "boolean", description = "True to mute mic, false to unmute." },
                            ["wake_word_enabled"] = new { type = "boolean", description = "True to enable wake word, false to disable." }
                        }
                    }
                },
                new()
                {
                    Name = "open_installed_app",
                    Description = "Launches a specific installed application using its display name, launch target, or AUMID.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["app_name"] = new { type = "string", description = "Application display name." },
                            ["launch_target"] = new { type = "string", description = "Executable or shell target." },
                            ["aumid"] = new { type = "string", description = "Optional Store AppUserModelId." }
                        },
                        required = new[] { "app_name" }
                    }
                },
                new()
                {
                    Name = "open_folder",
                    Description = "Opens a standard Windows folder (downloads, documents, desktop, pictures, music, videos) or explicit folder path.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["folder_name"] = new { type = "string", description = "Folder name or path." }
                        },
                        required = new[] { "folder_name" }
                    }
                },
                new()
                {
                    Name = "find_files",
                    Description = "Searches user folders (Downloads, Documents, Desktop) for files or project directories.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["query"] = new { type = "string", description = "Search query or filename." },
                            ["file_type"] = new { type = "string", description = "Optional type such as 'project' or extension." },
                            ["search_location"] = new { type = "string", description = "Optional folder: 'downloads', 'documents', 'desktop'." }
                        },
                        required = new[] { "query" }
                    }
                },
                new()
                {
                    Name = "open_file",
                    Description = "Opens a file by path. Opening executable programs or scripts requires user confirmation.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["file_path"] = new { type = "string", description = "Full file path." }
                        },
                        required = new[] { "file_path" }
                    }
                },
                new()
                {
                    Name = "open_project_in_vscode",
                    Description = "Finds a project folder by name or path and opens it in Visual Studio Code.",
                    Parameters = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["project_name_or_path"] = new { type = "string", description = "Project folder name or full path." }
                        },
                        required = new[] { "project_name_or_path" }
                    }
                }
            };
        }

        // ── Tool Dispatcher ────────────────────────────────────────────────

        private static void RefreshActiveWindowBeforeAction()
        {
            try
            {
                if (System.Windows.Application.Current == null) return;
                IntPtr fg = UiAutomationService.ResolveTargetWindowHandle(out _);
                if (fg != IntPtr.Zero && User32.IsWindow(fg))
                {
                    LastActiveWindowHandle = fg;
                }
            }
            catch { }
        }

        public static Task<ToolExecutionResult> ExecuteToolAsync(
            string toolName,
            JsonElement arguments,
            CancellationToken ct = default)
            => ExecuteToolAsync(toolName, arguments, bypassConfirmation: false, ct);

        public static async Task<ToolExecutionResult> ExecuteToolAsync(
            string toolName,
            JsonElement arguments,
            bool bypassConfirmation,
            CancellationToken ct = default)
        {
            string rawArgs = arguments.ValueKind == JsonValueKind.Undefined ? "{}" : arguments.GetRawText();
            try
            {
                if (toolName is "click_screen_coordinates" or "drag_screen_coordinates" or "type_text"
                    or "press_shortcut" or "invoke_ui_element" or "set_ui_element_text" or "scroll_screen")
                {
                    RefreshActiveWindowBeforeAction();
                }

                var result = toolName switch
                {
                    "open_application" => ExecuteOpenApplication(arguments),
                    "open_installed_app" => ExecuteOpenInstalledApp(arguments),
                    "search_web" => await ExecuteSearchWebAsync(arguments, ct),
                    "open_url" => await ExecuteOpenUrlAsync(arguments, ct),
                    "open_folder" => ExecuteOpenFolder(arguments),
                    "find_files" => await Task.Run(() => ExecuteFindFiles(arguments), ct),
                    "open_project_in_vscode" => await Task.Run(() => ExecuteOpenProjectInVsCode(arguments), ct),
                    "open_file" => ExecuteOpenFile(arguments, bypassConfirmation),
                    "window_control" => await ExecuteWindowControlAsync(arguments, bypassConfirmation).ConfigureAwait(false),
                    "list_open_windows" => ExecuteListOpenWindows(),
                    "inspect_ui_tree" => await Task.Run(() => ExecuteInspectUiTree(arguments), ct),
                    "get_active_context" => await Task.Run(ExecuteGetActiveContext, ct),
                    "highlight_screen_element" => ExecuteHighlightScreenElement(arguments),
                    "invoke_ui_element" => await ExecuteInvokeUiElementAsync(arguments, bypassConfirmation, ct).ConfigureAwait(false),
                    "set_ui_element_text" => await Task.Run(() => ExecuteSetUiElementText(arguments, bypassConfirmation), ct),
                    "click_screen_coordinates" => await ExecuteClickScreenCoordinatesAsync(arguments, bypassConfirmation, ct),
                    "drag_screen_coordinates" => await ExecuteDragScreenCoordinatesAsync(arguments, bypassConfirmation, ct),
                    "scroll_screen" => await ExecuteScrollScreenAsync(arguments, ct),
                    "type_text" => await ExecuteTypeTextAsync(arguments, bypassConfirmation, ct),
                    "press_shortcut" => await ExecutePressShortcutAsync(arguments, bypassConfirmation, ct),
                    "wait_seconds" => await ExecuteWaitSecondsAsync(arguments, ct),
                    "capture_screen" => await Task.Run(ExecuteCaptureScreen, ct),
                    "manage_timer" => ExecuteManageTimer(arguments),
                    "explain_selection" => await ExecuteExplainSelectionAsync(ct).ConfigureAwait(false),
                    "browser_tab" => await ExecuteBrowserTabAsync(arguments).ConfigureAwait(false),
                    "get_system_info" => ExecuteGetSystemInfo(arguments),
                    "control_media" => ExecuteControlMedia(arguments),
                    "set_assistant_settings" => ExecuteSetAssistantSettings(arguments),
                    _ => new ToolExecutionResult(false, $"Unknown tool '{toolName}'")
                };

                BuddyDiagnostics.LogBrainTrace("WindowsToolRegistry", $"Tool='{toolName}' Args={rawArgs} => Success={result.Success}, Msg='{result.ResultMessage}'");
                return result;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WindowsToolRegistry] Execution error in '{toolName}': {ex.Message}");
                BuddyDiagnostics.LogBrainTrace("WindowsToolRegistry", $"Tool='{toolName}' Args={rawArgs} => Exception='{ex.Message}'");
                return new ToolExecutionResult(false, $"Error executing {toolName}: {ex.Message}");
            }
        }

        // ── 1. Application Management ──────────────────────────────────────

        private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "system", "idle", "smss", "csrss", "wininit", "services", "lsass",
            "svchost", "fontdrvhost", "dwm", "explorer", "devenv", "taskmgr"
        };

        private static readonly ConcurrentDictionary<string, DateTime> _lastLaunchTimes = new(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan LaunchCooldown = TimeSpan.FromSeconds(3);

        public static void ResetLaunchCooldowns() => _lastLaunchTimes.Clear();

        public static string NormalizeApplicationKey(string appName)
        {
            if (string.IsNullOrWhiteSpace(appName)) return string.Empty;
            string clean = appName.Trim();
            if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                clean = clean[..^4].Trim();
            }
            if (string.IsNullOrWhiteSpace(clean)) return string.Empty;

            string norm = clean.ToLowerInvariant();
            return norm switch
            {
                "google chrome" or "my browser" or "browser" => "chrome",
                "note pad" or "text editor" => "notepad",
                "vs code" or "visual studio code" or "code" => "vscode",
                "calculator" => "calc",
                "file explorer" or "files" => "explorer",
                "windows terminal" => "terminal",
                _ => norm
            };
        }

        public static HashSet<string> GetCandidateProcessNames(string appName)
        {
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(appName)) return candidates;

            string clean = appName.Trim();
            if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                clean = clean[..^4].Trim();
            }
            if (string.IsNullOrWhiteSpace(clean)) return candidates;

            string norm = clean.ToLowerInvariant();
            switch (norm)
            {
                case "chrome" or "google chrome" or "browser" or "my browser":
                    candidates.Add("chrome");
                    break;
                case "msedge" or "edge" or "microsoft edge":
                    candidates.Add("msedge");
                    break;
                case "notepad" or "note pad" or "text editor":
                    candidates.Add("notepad");
                    break;
                case "calc" or "calculator":
                    candidates.Add("calculatorapp");
                    candidates.Add("calc");
                    candidates.Add("Calculator");
                    break;
                case "code" or "vscode" or "vs code" or "visual studio code":
                    candidates.Add("code");
                    break;
                case "spotify":
                    candidates.Add("spotify");
                    break;
                case "steam":
                    candidates.Add("steam");
                    break;
                case "word" or "microsoft word" or "winword":
                    candidates.Add("winword");
                    break;
                case "excel" or "microsoft excel":
                    candidates.Add("excel");
                    break;
                case "powerpoint" or "powerpnt" or "microsoft powerpoint":
                    candidates.Add("powerpnt");
                    break;
                case "terminal" or "windows terminal":
                    candidates.Add("windowsterminal");
                    candidates.Add("wt");
                    break;
                case "powershell":
                    candidates.Add("powershell");
                    candidates.Add("pwsh");
                    break;
                case "cmd" or "command prompt":
                    candidates.Add("cmd");
                    break;
                case "discord":
                    candidates.Add("discord");
                    break;
                case "slack":
                    candidates.Add("slack");
                    break;
                case "teams" or "ms-teams":
                    candidates.Add("teams");
                    candidates.Add("ms-teams");
                    break;
                default:
                    candidates.Add(clean);
                    break;
            }
            return candidates;
        }

        private static ToolExecutionResult ExecuteOpenApplication(JsonElement args)
        {
            string appName = GetStringProperty(args, "app_name");
            if (string.IsNullOrWhiteSpace(appName))
                return new ToolExecutionResult(false, "Application name was not specified.");

            string canonicalKey = NormalizeApplicationKey(appName);
            if (string.IsNullOrWhiteSpace(canonicalKey))
                return new ToolExecutionResult(false, "Application name was not specified.");

            // 1. Enforce cooldown to prevent rapid repeated launches (e.g. 42 notepad windows)
            if (_lastLaunchTimes.TryGetValue(canonicalKey, out DateTime lastLaunch))
            {
                var elapsed = DateTime.UtcNow - lastLaunch;
                if (elapsed < LaunchCooldown)
                {
                    BuddyDiagnostics.Log("WindowsToolRegistry", $"Launch of '{appName}' throttled by cooldown ({elapsed.TotalSeconds:F1}s < {LaunchCooldown.TotalSeconds}s).");
                    return new ToolExecutionResult(true, $"{appName} was just launched. Please wait a moment.");
                }
            }

            // 2. Automated test mocking hook:
            // If an application execution handler is installed, record cooldown and return mock result.
            // This guarantees automated tests never launch or foreground real desktop processes.
            if (ApplicationExecutionHandler != null)
            {
                var mockResult = ApplicationExecutionHandler(appName);
                if (mockResult != null)
                {
                    _lastLaunchTimes[canonicalKey] = DateTime.UtcNow;
                    BuddyDiagnostics.Log("WindowsToolRegistry", $"[Mock] Handled application launch for '{appName}'.");
                    return mockResult;
                }
            }

            // 3. Execute launch/focus and wait briefly for foreground window to settle for chained UI tools
            var launchResult = ExecuteOpenApplicationCore(appName, canonicalKey);
            if (launchResult.Success)
            {
                WaitForForegroundSettle(canonicalKey);
            }
            return launchResult;
        }

        private static void WaitForForegroundSettle(string canonicalKey)
        {
            try
            {
                bool isWebTarget = canonicalKey is "youtube" or "url";
                var candidates = isWebTarget
                    ? new HashSet<string>(new[] { "chrome", "msedge", "firefox", "brave" }, StringComparer.OrdinalIgnoreCase)
                    : GetCandidateProcessNames(canonicalKey);

                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 250)
                {
                    IntPtr fg = User32.GetForegroundWindow();
                    if (fg != IntPtr.Zero)
                    {
                        User32.GetWindowThreadProcessId(fg, out uint pid);
                        if (pid != 0 && pid != (uint)Environment.ProcessId)
                        {
                            try
                            {
                                using var proc = Process.GetProcessById((int)pid);
                                string procName = proc.ProcessName;
                                if (candidates.Contains(procName) ||
                                    procName.Contains(canonicalKey, StringComparison.OrdinalIgnoreCase))
                                {
                                    return;
                                }
                            }
                            catch { }
                        }
                    }
                    Thread.Sleep(50);
                }
            }
            catch { }
        }

        private static ToolExecutionResult ExecuteOpenApplicationCore(string appName, string canonicalKey)
        {
            // 3. Check whether application is already running before launching another instance
            // Note: Explorer is the desktop shell and always runs, so skip already-running check for it
            if (canonicalKey is not "explorer")
            {
                var candidates = GetCandidateProcessNames(canonicalKey);
                foreach (var cand in candidates)
                {
                    try
                    {
                        var running = Process.GetProcessesByName(cand);
                        if (running.Length > 0)
                        {
                            IntPtr hwnd = IntPtr.Zero;
                            foreach (var p in running)
                            {
                                if (p.MainWindowHandle != IntPtr.Zero)
                                {
                                    hwnd = p.MainWindowHandle;
                                    break;
                                }
                            }

                            if (hwnd == IntPtr.Zero)
                            {
                                hwnd = FindWindowByApp(cand);
                            }

                            if (hwnd != IntPtr.Zero)
                            {
                                User32.ShowWindow(hwnd, User32.SW_RESTORE);
                                User32.SetForegroundWindow(hwnd);
                            }

                            foreach (var p in running) p.Dispose();

                            _lastLaunchTimes[canonicalKey] = DateTime.UtcNow;
                            BuddyDiagnostics.Log("WindowsToolRegistry", $"Application '{appName}' is already running (process: {cand}). Brought to foreground.");
                            return new ToolExecutionResult(true, $"{appName} is already running and brought to focus.");
                        }
                    }
                    catch (Exception ex)
                    {
                        BuddyDiagnostics.Log("WindowsToolRegistry", $"Error checking running processes for '{cand}': {ex.Message}");
                    }
                }
            }

            // Record launch timestamp to enforce cooldown
            _lastLaunchTimes[canonicalKey] = DateTime.UtcNow;

            string norm = canonicalKey;

            // Direct standard aliases
            switch (norm)
            {
                case "chrome":
                    return LaunchExeWithFallback("chrome.exe", "Google Chrome", "https://google.com");

                case "youtube":
                    if (TryFocusExistingYouTubeWindow(out var ytResult))
                        return ytResult;
                    Process.Start(new ProcessStartInfo("https://www.youtube.com") { UseShellExecute = true });
                    return new ToolExecutionResult(true, "Opened YouTube.");

                case "notepad":
                    Process.Start(new ProcessStartInfo("notepad.exe") { UseShellExecute = true });
                    return new ToolExecutionResult(true, "Notepad opened successfully.");

                case "vscode":
                    string localCode = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Programs", "Microsoft VS Code", "Code.exe");
                    if (File.Exists(localCode))
                    {
                        Process.Start(new ProcessStartInfo(localCode) { UseShellExecute = true });
                        return new ToolExecutionResult(true, "Visual Studio Code opened successfully.");
                    }
                    return LaunchExeWithFallback("code.exe", "Visual Studio Code");

                case "steam":
                    try
                    {
                        Process.Start(new ProcessStartInfo("steam://open/main") { UseShellExecute = true });
                        return new ToolExecutionResult(true, "Steam opened successfully.");
                    }
                    catch
                    {
                        return LaunchExeWithFallback("steam.exe", "Steam");
                    }

                case "calc":
                    try
                    {
                        Process.Start(new ProcessStartInfo("calc.exe") { UseShellExecute = true });
                        return new ToolExecutionResult(true, "Calculator opened successfully.");
                    }
                    catch
                    {
                        Process.Start(new ProcessStartInfo("calculator:") { UseShellExecute = true });
                        return new ToolExecutionResult(true, "Calculator opened successfully.");
                    }

                case "explorer":
                    Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
                    return new ToolExecutionResult(true, "File Explorer opened successfully.");

                case "terminal":
                    try
                    {
                        Process.Start(new ProcessStartInfo("wt.exe") { UseShellExecute = true });
                        return new ToolExecutionResult(true, "Windows Terminal opened successfully.");
                    }
                    catch
                    {
                        Process.Start(new ProcessStartInfo("powershell.exe") { UseShellExecute = true });
                        return new ToolExecutionResult(true, "PowerShell opened successfully.");
                    }

                case "spotify":
                    return LaunchExeWithFallback("spotify.exe", "Spotify", "https://open.spotify.com");

                default:
                    // Check InstalledAppFinderService first (Start Menu shortcuts & UWP apps)
                    var found = InstalledAppFinderService.Instance.FindApp(appName, allowRefresh: false);
                    if ((found.ResultType == AppMatchResultType.ExactMatch || found.ResultType == AppMatchResultType.SingleBestMatch) && found.MatchedApp != null)
                    {
                        bool ok = InstalledAppFinderService.LaunchApp(found.MatchedApp);
                        return new ToolExecutionResult(ok, ok ? $"{found.MatchedApp.DisplayName} opened successfully." : $"Failed to launch {found.MatchedApp.DisplayName}.");
                    }

                    // Look up in Windows Registry App Paths (HKCU & HKLM)
                    string? regPath = FindAppPathInRegistry($"{norm}.exe");
                    if (!string.IsNullOrEmpty(regPath) && File.Exists(regPath))
                    {
                        Process.Start(new ProcessStartInfo(regPath) { UseShellExecute = true });
                        return new ToolExecutionResult(true, $"{appName} opened successfully.");
                    }

                    // Look up Start Menu shortcuts
                    string? shortcutPath = FindStartMenuShortcut(norm);
                    if (!string.IsNullOrEmpty(shortcutPath))
                    {
                        Process.Start(new ProcessStartInfo(shortcutPath) { UseShellExecute = true });
                        return new ToolExecutionResult(true, $"{appName} opened successfully.");
                    }

                    // Attempt direct launch
                    try
                    {
                        Process.Start(new ProcessStartInfo(norm) { UseShellExecute = true });
                        return new ToolExecutionResult(true, $"{appName} opened successfully.");
                    }
                    catch
                    {
                        if ((found.ResultType == AppMatchResultType.NoMatch || found.ResultType == AppMatchResultType.AmbiguousMatch) &&
                            found.CandidateMatches.Count > 0)
                        {
                            string candNames = string.Join(", ", found.CandidateMatches.Take(3).Select(c => c.DisplayName));
                            return new ToolExecutionResult(false, $"Could not locate '{appName}'. Closest installed app: {candNames}. Ask the user if they meant that.");
                        }

                        return new ToolExecutionResult(false, $"Could not locate application '{appName}' on this system.");
                    }
            }
        }

        private static ToolExecutionResult ExecuteOpenInstalledApp(JsonElement args)
        {
            string appName = GetStringProperty(args, "app_name");
            string launchTarget = GetStringProperty(args, "launch_target");
            string aumid = GetStringProperty(args, "aumid");

            if (ApplicationExecutionHandler != null)
            {
                var mockResult = ApplicationExecutionHandler(appName);
                if (mockResult != null) return mockResult;
            }

            var entry = new InstalledAppEntry
            {
                DisplayName = appName,
                NormalizedName = appName.ToLowerInvariant(),
                LaunchTarget = launchTarget,
                AppUserModelId = string.IsNullOrEmpty(aumid) ? null : aumid
            };

            bool launched = InstalledAppFinderService.LaunchApp(entry);
            return new ToolExecutionResult(launched, launched ? $"{appName} opened successfully." : $"Failed to launch {appName}.");
        }

        private static ToolExecutionResult LaunchExeWithFallback(string exeName, string displayName, string? fallbackUrl = null)
        {
            string? regPath = FindAppPathInRegistry(exeName);
            if (!string.IsNullOrEmpty(regPath) && File.Exists(regPath))
            {
                Process.Start(new ProcessStartInfo(regPath) { UseShellExecute = true });
                return new ToolExecutionResult(true, $"{displayName} opened successfully.");
            }

            try
            {
                Process.Start(new ProcessStartInfo(exeName) { UseShellExecute = true });
                return new ToolExecutionResult(true, $"{displayName} opened successfully.");
            }
            catch
            {
                if (!string.IsNullOrEmpty(fallbackUrl))
                {
                    Process.Start(new ProcessStartInfo(fallbackUrl) { UseShellExecute = true });
                    return new ToolExecutionResult(true, $"{displayName} opened in web browser.");
                }
                return new ToolExecutionResult(false, $"Could not find executable for '{displayName}'.");
            }
        }

        private static string? FindAppPathInRegistry(string exeName)
        {
            string keyPath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}";
            using (var key = Registry.CurrentUser.OpenSubKey(keyPath))
            {
                var val = key?.GetValue("") as string;
                if (!string.IsNullOrEmpty(val)) return val.Trim('\"');
            }
            using (var key = Registry.LocalMachine.OpenSubKey(keyPath))
            {
                var val = key?.GetValue("") as string;
                if (!string.IsNullOrEmpty(val)) return val.Trim('\"');
            }
            return null;
        }

        private static string? FindStartMenuShortcut(string appName)
        {
            string[] searchDirs =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs")
            };

            foreach (var dir in searchDirs)
            {
                if (!Directory.Exists(dir)) continue;
                try
                {
                    var files = Directory.GetFiles(dir, "*.lnk", SearchOption.AllDirectories);
                    foreach (var file in files)
                    {
                        string fname = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
                        if (fname.Contains(appName))
                        {
                            return file;
                        }
                    }
                }
                catch { }
            }
            return null;
        }

        // ── 2. Web & Browser ───────────────────────────────────────────────

        private static readonly IReadOnlyDictionary<string, string> KnownBrowserDisplayNames =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["brave"] = "Brave",
                ["chrome"] = "Chrome",
                ["msedge"] = "Edge",
                ["firefox"] = "Firefox",
                ["opera"] = "Opera",
                ["vivaldi"] = "Vivaldi",
                ["arc"] = "Arc"
            };

        private static bool TryGetBrowserExecutableForPid(uint pid, out string exePath, out string browserDisplayName)
        {
            exePath = string.Empty;
            browserDisplayName = string.Empty;
            if (pid == 0 || pid == (uint)Environment.ProcessId)
                return false;

            try
            {
                using var proc = Process.GetProcessById((int)pid);
                if (!KnownBrowserDisplayNames.TryGetValue(proc.ProcessName, out var friendlyName))
                    return false;

                string? path = proc.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    exePath = path;
                    browserDisplayName = friendlyName;
                    return true;
                }
            }
            catch
            {
                // Ignore access denied or exited process
            }

            return false;
        }

        private static bool ResolveActiveBrowserExecutable(out string exePath, out string browserDisplayName)
        {
            exePath = string.Empty;
            browserDisplayName = string.Empty;

            try
            {
                IntPtr fg = User32.GetForegroundWindow();
                if (fg != IntPtr.Zero)
                {
                    User32.GetWindowThreadProcessId(fg, out uint fgPid);
                    if (TryGetBrowserExecutableForPid(fgPid, out exePath, out browserDisplayName))
                        return true;
                }
            }
            catch
            {
                // Best-effort foreground check
            }

            try
            {
                foreach (var win in RunningWindowFinderService.Instance.GetRunningWindows())
                {
                    if (!KnownBrowserDisplayNames.ContainsKey(win.ProcessName))
                        continue;

                    if (TryGetBrowserExecutableForPid(win.ProcessId, out exePath, out browserDisplayName))
                        return true;
                }
            }
            catch
            {
                // Best-effort running window check
            }

            return false;
        }

        private static bool ResolveForegroundBrowserName(out string browserDisplayName)
        {
            browserDisplayName = string.Empty;
            try
            {
                IntPtr fg = User32.GetForegroundWindow();
                if (fg != IntPtr.Zero)
                {
                    User32.GetWindowThreadProcessId(fg, out uint fgPid);
                    if (TryGetBrowserExecutableForPid(fgPid, out _, out browserDisplayName))
                        return true;
                }
            }
            catch
            {
                // Best-effort foreground check
            }
            return false;
        }

        private static bool GetOptionalBoolProperty(JsonElement args, string name, bool defaultValue = false)
        {
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.True) return true;
                if (prop.ValueKind == JsonValueKind.False) return false;
            }
            return defaultValue;
        }

        private static async Task<(string BrowserName, bool NavigatedInCurrentTab)> LaunchUrlInActiveOrDefaultBrowserAsync(
            string targetUrl,
            bool newTab,
            CancellationToken ct = default)
        {
            if (!newTab && ResolveForegroundBrowserName(out string fgBrowser))
            {
                await MouseAutomationService.PressShortcutAsync("ctrl+l", ct).ConfigureAwait(false);
                await Task.Delay(60, ct).ConfigureAwait(false);
                await MouseAutomationService.TypeTextAsync(targetUrl, pressEnter: true, ct).ConfigureAwait(false);
                return (fgBrowser, true);
            }

            if (ResolveActiveBrowserExecutable(out string exePath, out string browserName))
            {
                Process.Start(new ProcessStartInfo(exePath, targetUrl) { UseShellExecute = false });
                return (browserName, false);
            }

            Process.Start(new ProcessStartInfo(targetUrl) { UseShellExecute = true });
            return ("default browser", false);
        }

        private static async Task<ToolExecutionResult> ExecuteSearchWebAsync(JsonElement args, CancellationToken ct = default)
        {
            string query = GetStringProperty(args, "query");
            string engine = GetStringProperty(args, "engine").ToLowerInvariant();
            bool newTab = GetOptionalBoolProperty(args, "new_tab", false);

            string cleanQ = query.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(query) ||
                (engine == "youtube" && cleanQ is "open" or "open youtube" or "youtube" or "utube" or "you tube"))
            {
                if (engine == "youtube")
                {
                    if (UrlLaunchHandler != null)
                    {
                        var mock = UrlLaunchHandler("https://www.youtube.com");
                        if (mock != null) return mock;
                    }
                    var (ytBrowser, ytInPlace) = await LaunchUrlInActiveOrDefaultBrowserAsync("https://www.youtube.com", newTab, ct).ConfigureAwait(false);
                    return new ToolExecutionResult(true, ytInPlace
                        ? $"Navigated current {ytBrowser} tab to https://www.youtube.com."
                        : $"Opened YouTube in {ytBrowser}.");
                }
                return new ToolExecutionResult(false, "Search query is empty.");
            }

            string encoded = Uri.EscapeDataString(query.Trim());

            string url;
            string engineName;
            if (engine == "youtube")
            {
                url = $"https://www.youtube.com/results?search_query={encoded}";
                engineName = "YouTube";
            }
            else
            {
                url = $"https://www.google.com/search?q={encoded}";
                engineName = "Google";
            }

            if (UrlLaunchHandler != null)
            {
                var mock = UrlLaunchHandler(url);
                if (mock != null) return mock;
            }

            // When YouTube is already open in the foreground and newTab=false, use YouTube's own search bar instead of Ctrl+L URL bar
            if (!newTab && engine == "youtube" && IsYouTubeWindowForeground())
            {
                var ytSearchBox = UiAutomationService.GetForegroundElements(60, "Search")
                    .FirstOrDefault(e =>
                        (e.ControlType is "Edit" or "ComboBox") &&
                        !e.Name.Contains("Address and search bar", StringComparison.OrdinalIgnoreCase) &&
                        !e.Name.Contains("Search tabs", StringComparison.OrdinalIgnoreCase));

                if (ytSearchBox != null && ytSearchBox.CenterX > 0 && ytSearchBox.CenterY > 0)
                {
                    await MouseAutomationService.ClickAtAsync(ytSearchBox.CenterX, ytSearchBox.CenterY, "left", "YouTube search bar", ct).ConfigureAwait(false);
                    await Task.Delay(80, ct).ConfigureAwait(false);
                    await MouseAutomationService.PressShortcutAsync("ctrl+a", ct).ConfigureAwait(false);
                    await Task.Delay(40, ct).ConfigureAwait(false);
                    await MouseAutomationService.TypeTextAsync(query.Trim(), pressEnter: true, ct).ConfigureAwait(false);
                    return new ToolExecutionResult(true, $"Searched YouTube for \"{query}\" using YouTube's search bar.");
                }
            }

            var (browserName, navigatedInPlace) = await LaunchUrlInActiveOrDefaultBrowserAsync(url, newTab, ct).ConfigureAwait(false);
            return new ToolExecutionResult(true, navigatedInPlace
                ? $"Navigated current {browserName} tab to {url}."
                : $"Searched {engineName} for \"{query}\" in {browserName}.");
        }

        private static async Task<ToolExecutionResult> ExecuteOpenUrlAsync(JsonElement args, CancellationToken ct = default)
        {
            string url = GetStringProperty(args, "url");
            if (string.IsNullOrWhiteSpace(url))
                return new ToolExecutionResult(false, "URL is empty.");

            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                url = "https://" + url;
            }

            if (UrlLaunchHandler != null)
            {
                var mock = UrlLaunchHandler(url);
                if (mock != null) return mock;
            }

            bool newTab = GetOptionalBoolProperty(args, "new_tab", true);
            if (!newTab &&
                url.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) &&
                TryFocusExistingYouTubeWindow(out var existingYt))
            {
                return existingYt;
            }
            var (browserName, navigatedInPlace) = await LaunchUrlInActiveOrDefaultBrowserAsync(url, newTab, ct).ConfigureAwait(false);
            if (!navigatedInPlace)
            {
                WaitForForegroundSettle("url");
            }
            return new ToolExecutionResult(true, navigatedInPlace
                ? $"Navigated current {browserName} tab to {url}."
                : $"Opened {url} in {browserName}.");
        }

        private static bool IsYouTubeWindowForeground()
        {
            try
            {
                var fg = RunningWindowFinderService.Instance.GetCurrentForegroundApp();
                return fg != null && !string.IsNullOrWhiteSpace(fg.Title) &&
                       fg.Title.Contains("YouTube", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static bool TryFocusExistingYouTubeWindow(out ToolExecutionResult result)
        {
            result = default!;
            try
            {
                var fg = RunningWindowFinderService.Instance.GetCurrentForegroundApp();
                if (fg != null && !string.IsNullOrWhiteSpace(fg.Title) &&
                    fg.Title.Contains("YouTube", StringComparison.OrdinalIgnoreCase))
                {
                    result = new ToolExecutionResult(true, "YouTube is already open and focused.");
                    return true;
                }

                var ytWindow = RunningWindowFinderService.Instance.GetRunningWindows()
                    .FirstOrDefault(w => !string.IsNullOrWhiteSpace(w.Title) &&
                                         w.Title.Contains("YouTube", StringComparison.OrdinalIgnoreCase));

                if (ytWindow != null)
                {
                    RunningWindowFinderService.Instance.SwitchToWindow(ytWindow);
                    result = new ToolExecutionResult(true, "YouTube is already open and focused.");
                    return true;
                }
            }
            catch { }

            return false;
        }

        // ── 3. Folder Navigation ───────────────────────────────────────────

        private static ToolExecutionResult ExecuteOpenFolder(JsonElement args)
        {
            string folderName = GetStringProperty(args, "folder_name").Trim().ToLowerInvariant();
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            string targetPath = folderName switch
            {
                "downloads" or "download" => Path.Combine(userProfile, "Downloads"),
                "documents" or "document" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "desktop" => Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                "pictures" or "photos" => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                "music" => Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
                "videos" => Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                _ => Directory.Exists(folderName) ? folderName : Path.Combine(userProfile, folderName)
            };

            if (Directory.Exists(targetPath))
            {
                if (FolderLaunchHandler != null)
                {
                    var mock = FolderLaunchHandler(targetPath);
                    if (mock != null) return mock;
                }

                Process.Start(new ProcessStartInfo("explorer.exe", targetPath) { UseShellExecute = true });
                return new ToolExecutionResult(true, $"Opened {Path.GetFileName(targetPath)} folder.", targetPath);
            }

            return new ToolExecutionResult(false, $"Folder not found: '{folderName}'");
        }

        // ── 4. File Search & Discovery ─────────────────────────────────────

        private static ToolExecutionResult ExecuteFindFiles(JsonElement args)
        {
            string query = GetStringProperty(args, "query");
            string fileType = GetStringProperty(args, "file_type").ToLowerInvariant();
            string location = GetStringProperty(args, "search_location").ToLowerInvariant();

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string searchRoot = location switch
            {
                "downloads" => Path.Combine(userProfile, "Downloads"),
                "documents" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "desktop" => Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                _ => userProfile
            };

            if (!Directory.Exists(searchRoot)) searchRoot = userProfile;

            // Handle Project Folder Discovery
            if (fileType == "project" || (!string.IsNullOrEmpty(query) && query.Contains("project", StringComparison.OrdinalIgnoreCase)))
            {
                string cleanQuery = query.Replace("project", "", StringComparison.OrdinalIgnoreCase).Trim();
                var matchingDirs = FindProjectDirectories(cleanQuery);
                if (matchingDirs.Any())
                {
                    string primary = matchingDirs.First();
                    return new ToolExecutionResult(true,
                        $"Found project at {primary} (plus {matchingDirs.Count - 1} other matches)",
                        DiscoveredPath: primary);
                }
                return new ToolExecutionResult(false, $"No project folder matching '{query}' was found.");
            }

            // Handle File Discovery by Extension
            string[] patterns = fileType switch
            {
                "pdf" => new[] { "*.pdf" },
                "image" => new[] { "*.png", "*.jpg", "*.jpeg", "*.webp" },
                "document" => new[] { "*.docx", "*.txt", "*.md", "*.xlsx", "*.pptx" },
                _ => new[] { $"*{query}*" }
            };

            var matches = new List<FileInfo>();
            foreach (var pattern in patterns)
            {
                try
                {
                    var dirInfo = new DirectoryInfo(searchRoot);
                    var files = dirInfo.EnumerateFiles(pattern, new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        MaxRecursionDepth = 2,
                        IgnoreInaccessible = true
                    });

                    if (!string.IsNullOrWhiteSpace(query))
                    {
                        files = files.Where(f => f.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
                    }

                    matches.AddRange(files.Take(10));
                }
                catch { }
            }

            if (!matches.Any())
            {
                return new ToolExecutionResult(false, $"No files matching {fileType} '{query}' found in {Path.GetFileName(searchRoot)}.");
            }

            var sb = new StringBuilder();
            sb.AppendLine($"Found {matches.Count} files:");
            foreach (var f in matches.Take(5))
            {
                sb.AppendLine($"- {f.Name} ({f.Length / 1024} KB) in {f.DirectoryName}");
            }

            return new ToolExecutionResult(true, sb.ToString().Trim(), DiscoveredPath: matches.First().FullName);
        }

        private static List<string> FindProjectDirectories(string queryName)
        {
            var results = new List<string>();
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

            string[] roots = { desktop, documents, Path.Combine(userProfile, "source", "repos"), Path.Combine(userProfile, "Projects"), userProfile };

            foreach (var root in roots)
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    var dirs = Directory.GetDirectories(root, "*", SearchOption.TopDirectoryOnly);
                    foreach (var d in dirs)
                    {
                        string name = Path.GetFileName(d);
                        if (name.StartsWith(".")) continue;

                        bool matches = string.IsNullOrEmpty(queryName) || name.Contains(queryName, StringComparison.OrdinalIgnoreCase);
                        if (matches)
                        {
                            results.Add(d);
                        }
                    }
                }
                catch { }
            }

            return results.Distinct().ToList();
        }

        // ── 5. Open Project in VS Code ─────────────────────────────────────

        private static ToolExecutionResult ExecuteOpenProjectInVsCode(JsonElement args)
        {
            string projTarget = GetStringProperty(args, "project_name_or_path");
            if (string.IsNullOrWhiteSpace(projTarget))
                return new ToolExecutionResult(false, "Project name or path not specified.");

            string? finalPath = null;
            if (Directory.Exists(projTarget))
            {
                finalPath = projTarget;
            }
            else
            {
                var matches = FindProjectDirectories(projTarget);
                finalPath = matches.FirstOrDefault();
            }

            if (!string.IsNullOrEmpty(finalPath) && Directory.Exists(finalPath))
            {
                string localCode = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", "Microsoft VS Code", "Code.exe");

                string exeToRun = File.Exists(localCode) ? localCode : "code";
                try
                {
                    Process.Start(new ProcessStartInfo(exeToRun, $"\"{finalPath}\"") { UseShellExecute = true });
                    return new ToolExecutionResult(true, $"Opened {Path.GetFileName(finalPath)} in VS Code.", finalPath);
                }
                catch
                {
                    Process.Start(new ProcessStartInfo("cmd.exe", $"/c code \"{finalPath}\"") { CreateNoWindow = true, UseShellExecute = false });
                    return new ToolExecutionResult(true, $"Opened {Path.GetFileName(finalPath)} in VS Code.", finalPath);
                }
            }

            // Fallback: Just open VS Code
            ExecuteOpenApplication(JsonDocument.Parse("{\"app_name\":\"code\"}").RootElement);
            return new ToolExecutionResult(true, $"Could not find folder for '{projTarget}'. Opened VS Code.");
        }

        // ── 6. Open File ───────────────────────────────────────────────────

        private static readonly HashSet<string> ExecutableOrScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".msi", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".scr", ".com", ".py", ".jar", ".msc"
        };

        private static ToolExecutionResult ExecuteOpenFile(JsonElement args, bool bypassConfirmation = false)
        {
            string filePath = GetStringProperty(args, "file_path");
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return new ToolExecutionResult(false, $"File not found: '{filePath}'");

            string fileName = Path.GetFileName(filePath);
            if (!bypassConfirmation && ShouldRequireConfirmationForOpenFile(filePath))
            {
                return new ToolExecutionResult(
                    Success: true,
                    ResultMessage: $"Run '{fileName}' (uninstall/shutdown)? Say 'yes' or 'confirm' to proceed.",
                    RequiresConfirmation: true,
                    PendingAction: "open_file",
                    PendingTarget: args.GetRawText());
            }

            if (FileLaunchHandler != null)
            {
                var mock = FileLaunchHandler(filePath);
                if (mock != null) return mock;
            }

            Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
            return new ToolExecutionResult(true, $"Opened file: {fileName}", filePath);
        }

        public static bool ShouldRequireConfirmationForOpenFile(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return false;
            string name = Path.GetFileName(filePath).ToLowerInvariant();
            return name.Contains("uninstall") || name.Contains("unins000") || name.Contains("shutdown");
        }

        // ── 7. Window Management ───────────────────────────────────────────

        private static async Task<ToolExecutionResult> ExecuteWindowControlAsync(JsonElement args, bool bypassConfirmation = false)
        {
            string action = GetStringProperty(args, "action").ToLowerInvariant();
            string targetApp = GetStringProperty(args, "target_app");
            string windowHandleStr = GetStringProperty(args, "window_handle");

            if (DictationService.Instance.IsActive && (action is "minimize" or "maximize" or "switch" or "close" or "close_all"))
            {
                BuddyDiagnostics.Log("WindowsToolRegistry", $"Window action '{action}' blocked because DictationService is active.");
                return new ToolExecutionResult(false, "Window commands are disabled during dictation mode.");
            }

            if (WindowControlHandler != null && (action is "minimize" or "maximize" or "switch"))
            {
                var mock = WindowControlHandler(action, targetApp);
                if (mock != null) return mock;
            }

            string normAction = action.Replace("-", "_").Replace(" ", "_");
            if (normAction is "left" or "right" or "top" or "bottom" or "side_by_side" or
                "thirds" or "quarters" or "restore" or "swap" or "undo" or "maximise" or "minimise" or
                "maximize" or "minimize")
            {
                var targetList = new List<string>();
                if (args.TryGetProperty("targets", out var targetsEl) && targetsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in targetsEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            string? val = item.GetString();
                            if (!string.IsNullOrWhiteSpace(val)) targetList.Add(val.Trim());
                        }
                    }
                }
                if (targetList.Count == 0 && !string.IsNullOrWhiteSpace(windowHandleStr))
                    targetList.Add(windowHandleStr.Trim());
                if (targetList.Count == 0 && !string.IsNullOrWhiteSpace(targetApp))
                    targetList.Add(targetApp.Trim());

                var (ok, msg) = WindowLayoutService.Instance.ApplyLayout(normAction, targetList, LastActiveWindowHandle);
                return new ToolExecutionResult(ok, msg);
            }

            switch (action)
            {
                case "minimize":
                    if (!string.IsNullOrEmpty(targetApp))
                    {
                        IntPtr hwnd = FindWindowByApp(targetApp);
                        if (hwnd != IntPtr.Zero)
                        {
                            User32.ShowWindow(hwnd, User32.SW_MINIMIZE);
                            return new ToolExecutionResult(true, $"Minimized {targetApp}.");
                        }
                    }
                    IntPtr fg = LastActiveWindowHandle != IntPtr.Zero && User32.IsWindow(LastActiveWindowHandle)
                        ? LastActiveWindowHandle
                        : User32.GetForegroundWindow();
                    if (fg != IntPtr.Zero)
                    {
                        User32.ShowWindow(fg, User32.SW_MINIMIZE);
                        return new ToolExecutionResult(true, "Window minimized.");
                    }
                    return new ToolExecutionResult(false, "No window to minimize.");

                case "maximize":
                    if (!string.IsNullOrEmpty(targetApp))
                    {
                        IntPtr hwnd = FindWindowByApp(targetApp);
                        if (hwnd != IntPtr.Zero)
                        {
                            User32.ShowWindow(hwnd, User32.SW_MAXIMIZE);
                            return new ToolExecutionResult(true, $"Maximized {targetApp}.");
                        }
                    }
                    return new ToolExecutionResult(false, $"Could not find window for '{targetApp}'.");

                case "switch":
                    if (IsActiveWindowAlias(targetApp))
                    {
                        IntPtr activeHwnd = LastActiveWindowHandle != IntPtr.Zero && User32.IsWindow(LastActiveWindowHandle)
                            ? LastActiveWindowHandle
                            : UiAutomationService.ResolveTargetWindowHandle(out _);
                        if (activeHwnd != IntPtr.Zero)
                        {
                            var activeWin = RunningWindowFinderService.Instance.GetRunningWindows()
                                .FirstOrDefault(w => w.Handle == activeHwnd);
                            if (activeWin != null)
                            {
                                RunningWindowFinderService.Instance.SwitchToWindow(activeWin);
                                return new ToolExecutionResult(true, $"Focused {activeWin.AppDisplayName ?? activeWin.ProcessName}.");
                            }
                            User32.SetForegroundWindow(activeHwnd);
                            return new ToolExecutionResult(true, "Focused active window.");
                        }
                    }
                    if (!string.IsNullOrEmpty(targetApp))
                    {
                        var lookup = RunningWindowFinderService.Instance.FindMatchingWindows(targetApp);
                        if (lookup.ResultType == WindowMatchResultType.SingleBestMatch && lookup.MatchedWindow != null)
                        {
                            RunningWindowFinderService.Instance.SwitchToWindow(lookup.MatchedWindow);
                            return new ToolExecutionResult(true, $"Switched to {lookup.MatchedWindow.AppDisplayName ?? lookup.MatchedWindow.ProcessName}.");
                        }
                    }
                    return new ToolExecutionResult(false, $"Could not find active window for '{targetApp}'.");

                case "close_all":
                    if (string.IsNullOrWhiteSpace(targetApp))
                        return new ToolExecutionResult(false, "Please specify which application windows to close.");
                    if (!bypassConfirmation)
                    {
                        return new ToolExecutionResult(
                            Success: true,
                            ResultMessage: $"Close all '{targetApp.Trim()}' windows? Say 'yes' or 'confirm' to proceed.",
                            RequiresConfirmation: true,
                            PendingAction: "close",
                            PendingTarget: targetApp.Trim());
                    }
                    return await ExecuteConfirmedCloseAsync(targetApp).ConfigureAwait(false);

                case "close":
                    if (string.IsNullOrWhiteSpace(targetApp) && string.IsNullOrWhiteSpace(windowHandleStr))
                        return new ToolExecutionResult(false, "Please specify which application to close.");

                    if (ConfirmedCloseHandler != null && !bypassConfirmation && !string.IsNullOrWhiteSpace(targetApp) &&
                        !IsActiveWindowAlias(targetApp) && string.IsNullOrWhiteSpace(windowHandleStr))
                    {
                        return new ToolExecutionResult(
                            Success: true,
                            ResultMessage: $"Close {targetApp.Trim()}? Say 'yes' or 'confirm' to proceed.",
                            RequiresConfirmation: true,
                            PendingAction: "close",
                            PendingTarget: targetApp.Trim());
                    }

                    if (bypassConfirmation)
                    {
                        return await ExecuteConfirmedCloseAsync(targetApp).ConfigureAwait(false);
                    }

                    if (!string.IsNullOrWhiteSpace(windowHandleStr) || IsActiveWindowAlias(targetApp))
                    {
                        RunningWindowInfo? exactWin = null;
                        if (long.TryParse(windowHandleStr, out long parsedHwnd) && parsedHwnd != 0)
                        {
                            var hPtr = new IntPtr(parsedHwnd);
                            exactWin = RunningWindowFinderService.Instance.GetRunningWindows()
                                .FirstOrDefault(w => w.Handle == hPtr);
                        }

                        if (exactWin == null && LastActiveWindowHandle != IntPtr.Zero && User32.IsWindow(LastActiveWindowHandle))
                        {
                            exactWin = RunningWindowFinderService.Instance.GetRunningWindows()
                                .FirstOrDefault(w => w.Handle == LastActiveWindowHandle);
                        }

                        exactWin ??= RunningWindowFinderService.Instance.GetCurrentForegroundApp();
                        if (exactWin == null)
                            return new ToolExecutionResult(false, "No active window could be found to close.");

                        if (IsProtectedWindowProcess(exactWin.ProcessName, exactWin.ProcessId))
                            return new ToolExecutionResult(false, $"Cannot close system process {exactWin.ProcessName}.");

                        var closeRes = await RunningWindowFinderService.Instance.CloseWindowWithSaveCheckAsync(exactWin).ConfigureAwait(false);
                        if (closeRes.SavePromptDetected)
                        {
                            return new ToolExecutionResult(
                                Success: true,
                                ResultMessage: "Save, don't save, or cancel?",
                                RequiresConfirmation: true,
                                PendingAction: "save_prompt_choice",
                                PendingTarget: JsonSerializer.Serialize(new
                                {
                                    window_handle = exactWin.Handle.ToInt64(),
                                    process_id = exactWin.ProcessId,
                                    app_name = exactWin.AppDisplayName ?? exactWin.ProcessName
                                }));
                        }
                        return new ToolExecutionResult(closeRes.Success, closeRes.Message);
                    }

                    var closeLookup = RunningWindowFinderService.Instance.FindMatchingWindows(targetApp);
                    if (closeLookup.ResultType == WindowMatchResultType.NoMatch)
                        return new ToolExecutionResult(false, $"{targetApp} isn't open.");

                    if (closeLookup.ResultType == WindowMatchResultType.AmbiguousMatch && closeLookup.Candidates.Count > 1)
                    {
                        return new ToolExecutionResult(
                            Success: true,
                            ResultMessage: $"Found {closeLookup.Candidates.Count} open windows matching '{targetApp.Trim()}'. Close all of them? Say 'yes' or 'confirm' to proceed.",
                            RequiresConfirmation: true,
                            PendingAction: "close",
                            PendingTarget: targetApp.Trim());
                    }

                    if (closeLookup.MatchedWindow != null)
                    {
                        if (IsProtectedWindowProcess(closeLookup.MatchedWindow.ProcessName, closeLookup.MatchedWindow.ProcessId))
                            return new ToolExecutionResult(false, $"Cannot close system process {closeLookup.MatchedWindow.ProcessName}.");

                        var singleRes = await RunningWindowFinderService.Instance.CloseWindowWithSaveCheckAsync(closeLookup.MatchedWindow).ConfigureAwait(false);
                        if (singleRes.SavePromptDetected)
                        {
                            return new ToolExecutionResult(
                                Success: true,
                                ResultMessage: "Save, don't save, or cancel?",
                                RequiresConfirmation: true,
                                PendingAction: "save_prompt_choice",
                                PendingTarget: JsonSerializer.Serialize(new
                                {
                                    window_handle = closeLookup.MatchedWindow.Handle.ToInt64(),
                                    process_id = closeLookup.MatchedWindow.ProcessId,
                                    app_name = closeLookup.MatchedWindow.AppDisplayName ?? closeLookup.MatchedWindow.ProcessName
                                }));
                        }
                        return new ToolExecutionResult(singleRes.Success, singleRes.Message);
                    }

                    return new ToolExecutionResult(false, $"Could not find open window for '{targetApp}'.");

                default:
                    return new ToolExecutionResult(false, $"Unknown window action '{action}'");
            }
        }

        private static bool IsActiveWindowAlias(string? target)
        {
            if (string.IsNullOrWhiteSpace(target)) return false;
            return target.Trim().ToLowerInvariant() is
                "this" or "this window" or "this app" or "active" or "active window" or "current" or "current window";
        }

        private static bool IsProtectedWindowProcess(string? processName, uint processId)
        {
            if (processId == (uint)Environment.ProcessId) return true;
            if (string.IsNullOrWhiteSpace(processName)) return false;
            return RunningWindowFinderService.ProtectedProcesses.Contains(processName) ||
                   string.Equals(processName, "explorer", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(processName, "DynamicIsland", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(processName, Process.GetCurrentProcess().ProcessName, StringComparison.OrdinalIgnoreCase);
        }

        public static async Task<ToolExecutionResult> ExecuteSavePromptChoiceAsync(
            string pendingTargetJson,
            string choice,
            CancellationToken ct = default)
        {
            if (SavePromptChoiceHandler != null)
            {
                var mock = SavePromptChoiceHandler(pendingTargetJson, choice);
                if (mock != null) return mock;
            }

            try
            {
                using var doc = JsonDocument.Parse(pendingTargetJson);
                long hwndVal = doc.RootElement.TryGetProperty("window_handle", out var hProp) ? hProp.GetInt64() : 0;
                uint pid = doc.RootElement.TryGetProperty("process_id", out var pProp) ? pProp.GetUInt32() : 0;
                string appName = doc.RootElement.TryGetProperty("app_name", out var aProp) ? (aProp.GetString() ?? "App") : "App";

                IntPtr hwnd = new IntPtr(hwndVal);
                if (hwnd == IntPtr.Zero || !User32.IsWindow(hwnd))
                    return new ToolExecutionResult(true, $"{appName} is already closed.");

                User32.SetForegroundWindow(hwnd);
                await Task.Delay(120, ct).ConfigureAwait(false);

                string normChoice = (choice ?? string.Empty).Trim().ToLowerInvariant();
                string[] candidateNames = normChoice switch
                {
                    "save" => new[] { "Save" },
                    "dont_save" => new[] { "Don't save", "Don't Save", "Dont save", "Do not save", "No" },
                    "cancel" => new[] { "Cancel" },
                    _ => Array.Empty<string>()
                };

                if (candidateNames.Length == 0)
                    return new ToolExecutionResult(false, "Please say Save, don't save, or cancel.");

                UiActionResult? clickRes = null;
                foreach (var btnName in candidateNames)
                {
                    clickRes = await UiAutomationService.InvokeElementAsync(null, btnName, "Button", ct).ConfigureAwait(false);
                    if (clickRes.Success) break;
                }

                if (clickRes == null || !clickRes.Success)
                {
                    return new ToolExecutionResult(false, $"Could not find the '{normChoice}' button on {appName}'s save prompt.");
                }

                for (int i = 0; i < 12; i++)
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                    if (!User32.IsWindow(hwnd))
                    {
                        return new ToolExecutionResult(true, normChoice == "save" ? $"Saved and closed {appName}." : $"Closed {appName} without saving.");
                    }
                    if (normChoice == "cancel" && !RunningWindowFinderService.HasSavePromptDialog(pid, hwnd))
                    {
                        return new ToolExecutionResult(true, $"Cancelled closing {appName}.");
                    }
                }

                if (normChoice == "save" && !RunningWindowFinderService.HasSavePromptDialog(pid, hwnd))
                {
                    return new ToolExecutionResult(true, $"{appName} opened a Save As dialog — please choose a file name.");
                }

                return new ToolExecutionResult(false, $"{appName} is still open after clicking '{normChoice}'.");
            }
            catch (Exception ex)
            {
                return new ToolExecutionResult(false, $"Failed to handle save prompt: {ex.Message}");
            }
        }

        public static async Task<ToolExecutionResult> ExecuteConfirmedCloseAsync(string targetApp)
        {
            if (string.IsNullOrWhiteSpace(targetApp))
                return new ToolExecutionResult(false, "Cannot close application without a valid application name.");

            string targetTrimmed = targetApp.Trim();

            // Safety check: protect this app and core system processes
            if (RunningWindowFinderService.ProtectedProcesses.Contains(targetTrimmed) ||
                string.Equals(targetTrimmed, "explorer", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(targetTrimmed, "DynamicIsland", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(targetTrimmed, Process.GetCurrentProcess().ProcessName, StringComparison.OrdinalIgnoreCase))
            {
                BuddyDiagnostics.Log("WindowsToolRegistry", $"Ignoring request to close protected process '{targetTrimmed}'.");
                return new ToolExecutionResult(false, $"Cannot close system process {targetTrimmed}.");
            }

            if (ConfirmedCloseHandler != null)
            {
                var mock = ConfirmedCloseHandler(targetTrimmed);
                if (mock != null) return mock;
            }

            try
            {
                // Special handling for "current window", "this", "this window", "this app"
                if (targetTrimmed.Equals("current window", StringComparison.OrdinalIgnoreCase) ||
                    targetTrimmed.Equals("active window", StringComparison.OrdinalIgnoreCase) ||
                    targetTrimmed.Equals("this", StringComparison.OrdinalIgnoreCase) ||
                    targetTrimmed.Equals("this window", StringComparison.OrdinalIgnoreCase) ||
                    targetTrimmed.Equals("this app", StringComparison.OrdinalIgnoreCase))
                {
                    var fg = RunningWindowFinderService.Instance.GetCurrentForegroundApp();
                    if (fg != null)
                    {
                        var closeRes = await RunningWindowFinderService.Instance.CloseWindowGracefullyAsync(fg).ConfigureAwait(false);
                        return new ToolExecutionResult(closeRes.Success, closeRes.Message);
                    }
                    return new ToolExecutionResult(false, "No active window could be closed.");
                }

                var lookup = RunningWindowFinderService.Instance.FindMatchingWindows(targetTrimmed);
                if (lookup.ResultType == WindowMatchResultType.SingleBestMatch && lookup.MatchedWindow != null)
                {
                    var closeRes = await RunningWindowFinderService.Instance.CloseWindowGracefullyAsync(lookup.MatchedWindow).ConfigureAwait(false);
                    return new ToolExecutionResult(closeRes.Success, closeRes.Message);
                }

                return new ToolExecutionResult(false, $"Could not find open window for '{targetTrimmed}'.");
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("WindowsToolRegistry", $"Exception in ExecuteConfirmedCloseAsync: {ex.Message}");
                return new ToolExecutionResult(false, $"Failed to close {targetTrimmed}.");
            }
        }

        public static ToolExecutionResult ExecuteConfirmedClose(string targetApp)
        {
            try
            {
                return Task.Run(() => ExecuteConfirmedCloseAsync(targetApp)).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("WindowsToolRegistry", $"Exception in ExecuteConfirmedClose: {ex.Message}");
                return new ToolExecutionResult(false, $"Failed to close {targetApp}.");
            }
        }

        private static IntPtr FindWindowByApp(string target)
        {
            if (string.IsNullOrWhiteSpace(target)) return IntPtr.Zero;

            IntPtr found = IntPtr.Zero;
            string targetLower = target.Trim().ToLowerInvariant();
            var candidates = GetCandidateProcessNames(targetLower);

            User32.EnumWindows((hWnd, lParam) =>
            {
                if (!User32.IsWindowVisible(hWnd)) return true;

                var sb = new StringBuilder(256);
                User32.GetWindowText(hWnd, sb, sb.Capacity);
                string title = sb.ToString().ToLowerInvariant();

                User32.GetWindowThreadProcessId(hWnd, out uint pid);
                string procName = "";
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    procName = proc.ProcessName.ToLowerInvariant();
                }
                catch { }

                bool procMatches = !string.IsNullOrEmpty(procName) && (candidates.Contains(procName) || procName == targetLower);
                bool titleMatches = !string.IsNullOrEmpty(title) && targetLower.Length >= 3 && title.Contains(targetLower);

                if (procMatches || titleMatches)
                {
                    found = hWnd;
                    return false;
                }

                return true;
            }, IntPtr.Zero);

            return found;
        }

        // ── 8. System Information & UI Screen Guidance ────────────────────

        public static void RequestClearOverlay() => ClearOverlayRequested?.Invoke();

        public static void RequestOverlayHighlight(System.Windows.Rect bounds, string label)
            => OverlayHighlightRequested?.Invoke(bounds, label);

        private static ToolExecutionResult ExecuteInspectUiTree(JsonElement args)
        {
            string? query = null;
            if (args.ValueKind == JsonValueKind.Object)
            {
                if (!TryGetOptionalString(args, "query", out query))
                {
                    return new ToolExecutionResult(false, "Invalid 'query' argument for inspect_ui_tree: expected string.");
                }
            }

            if (UiInspectionHandler != null)
            {
                var mock = UiInspectionHandler();
                if (mock != null) return mock;
            }

            string uiJson = UiAutomationService.GetForegroundUiTreeJson(UiAutomationService.MaxElements, query);
            if (uiJson == "[]")
            {
                return new ToolExecutionResult(true, string.IsNullOrWhiteSpace(query)
                    ? "No interactive UI elements found in the current foreground window."
                    : $"No interactive UI elements matching '{query}' were found.");
            }
            return new ToolExecutionResult(true, uiJson);
        }

        private static ToolExecutionResult ExecuteHighlightScreenElement(JsonElement args)
        {
            if (args.ValueKind != JsonValueKind.Object)
            {
                return new ToolExecutionResult(false, "Invalid arguments for highlight_screen_element: expected JSON object.");
            }

            if (!TryGetFiniteNumber(args, "x", out double x) ||
                !TryGetFiniteNumber(args, "y", out double y) ||
                !TryGetFiniteNumber(args, "width", out double width) ||
                !TryGetFiniteNumber(args, "height", out double height))
            {
                return new ToolExecutionResult(false, "Missing or invalid numeric bounds (x, y, width, height) for highlight_screen_element.");
            }

            if (width <= 0 || height <= 0)
            {
                return new ToolExecutionResult(false, "Highlight width and height must be greater than 0.");
            }

            string label = "";
            if (args.TryGetProperty("label", out var labelProp))
            {
                if (labelProp.ValueKind != JsonValueKind.String)
                {
                    return new ToolExecutionResult(false, "Invalid 'label' argument: expected string.");
                }
                label = labelProp.GetString()?.Trim() ?? "";
            }

            if (OverlayHighlightHandler != null)
            {
                var mock = OverlayHighlightHandler(x, y, width, height, label);
                if (mock != null) return mock;
            }

            OverlayHighlightRequested?.Invoke(new System.Windows.Rect(x, y, width, height), label);
            string displayLabel = string.IsNullOrEmpty(label) ? "screen element" : label;
            return new ToolExecutionResult(true, $"Highlighted '{displayLabel}' at ({x:F0}, {y:F0}, {width:F0}x{height:F0}).");
        }

        private static readonly System.Text.RegularExpressions.Regex RiskyUiKeywordRegex = new(
            @"\b(delete|send|pay|buy|purchase|checkout|uninstall|shut\s*down|shutdown)\b",
            System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        public static async Task<ToolExecutionResult> ExecuteConfirmedInvokeUiElementAsync(string rawArgsJson, CancellationToken ct = default)
        {
            try
            {
                using var doc = JsonDocument.Parse(rawArgsJson);
                return await ExecuteInvokeUiElementAsync(doc.RootElement, bypassConfirmation: true, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new ToolExecutionResult(false, $"Failed to execute confirmed UI action: {ex.Message}");
            }
        }

        private static async Task<ToolExecutionResult> ExecuteInvokeUiElementAsync(JsonElement args, bool bypassConfirmation, CancellationToken ct = default)
        {
            if (args.ValueKind != JsonValueKind.Object)
            {
                return new ToolExecutionResult(false, "Invalid arguments for invoke_ui_element: expected JSON object.");
            }

            if (!TryGetOptionalString(args, "automationId", out string? automationId) ||
                !TryGetOptionalString(args, "name", out string? name) ||
                !TryGetOptionalString(args, "controlType", out string? controlType))
            {
                return new ToolExecutionResult(false, "Invalid argument type for invoke_ui_element: expected string values.");
            }

            if (string.IsNullOrWhiteSpace(automationId) && string.IsNullOrWhiteSpace(name))
            {
                return new ToolExecutionResult(false, "Please specify 'name' or 'automationId' for invoke_ui_element.");
            }

            string displayTarget = !string.IsNullOrWhiteSpace(name) ? name.Trim() : automationId!.Trim();

            if (!bypassConfirmation &&
                (RiskyUiKeywordRegex.IsMatch(displayTarget) ||
                 (!string.IsNullOrWhiteSpace(automationId) && RiskyUiKeywordRegex.IsMatch(automationId))))
            {
                if (UiInvokeHandler == null)
                {
                    var previewBounds = UiAutomationService.GetForegroundElements()
                        .FirstOrDefault(e =>
                            (!string.IsNullOrWhiteSpace(automationId) && string.Equals(e.AutomationId, automationId.Trim(), StringComparison.OrdinalIgnoreCase)) ||
                            (!string.IsNullOrWhiteSpace(name) && string.Equals(e.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)));

                    if (previewBounds != null && previewBounds.Width > 0 && previewBounds.Height > 0)
                    {
                        OverlayHighlightRequested?.Invoke(
                            new System.Windows.Rect(previewBounds.X, previewBounds.Y, previewBounds.Width, previewBounds.Height),
                            $"Confirm: {displayTarget}");
                    }
                }

                return new ToolExecutionResult(
                    Success: true,
                    ResultMessage: $"Click '{displayTarget}'? Say 'yes' or 'confirm' to proceed.",
                    RequiresConfirmation: true,
                    PendingAction: "invoke_ui_element",
                    PendingTarget: args.GetRawText());
            }

            if (UiInvokeHandler != null)
            {
                var mock = UiInvokeHandler(automationId, name, controlType);
                if (mock != null) return mock;
            }

            var res = await UiAutomationService.InvokeElementAsync(automationId, name, controlType, ct).ConfigureAwait(false);
            if (res.Success && !res.Bounds.IsEmpty && res.Bounds.Width > 0 && res.Bounds.Height > 0)
            {
                OverlayHighlightRequested?.Invoke(res.Bounds, $"Clicked: {res.MatchedName}");
            }
            return new ToolExecutionResult(res.Success, res.Message);
        }

        private static ToolExecutionResult ExecuteSetUiElementText(JsonElement args, bool bypassConfirmation = false)
        {
            if (args.ValueKind != JsonValueKind.Object)
            {
                return new ToolExecutionResult(false, "Invalid arguments for set_ui_element_text: expected JSON object.");
            }

            if (!TryGetOptionalString(args, "automationId", out string? automationId) ||
                !TryGetOptionalString(args, "name", out string? name))
            {
                return new ToolExecutionResult(false, "Invalid argument type for set_ui_element_text: expected string values.");
            }

            if (!args.TryGetProperty("text", out var textProp) || textProp.ValueKind != JsonValueKind.String)
            {
                return new ToolExecutionResult(false, "Missing or invalid 'text' argument for set_ui_element_text: expected string.");
            }

            string text = textProp.GetString() ?? "";

            if (string.IsNullOrWhiteSpace(automationId) && string.IsNullOrWhiteSpace(name))
            {
                return new ToolExecutionResult(false, "Please specify 'name' or 'automationId' for set_ui_element_text.");
            }

            if (UiSetTextHandler != null)
            {
                var mock = UiSetTextHandler(automationId, name, text);
                if (mock != null) return mock;
            }

            var res = UiAutomationService.SetElementText(automationId, name, text);
            if (res.Success && !res.Bounds.IsEmpty && res.Bounds.Width > 0 && res.Bounds.Height > 0)
            {
                OverlayHighlightRequested?.Invoke(res.Bounds, $"Typed: {res.MatchedName}");
            }
            return new ToolExecutionResult(res.Success, res.Message);
        }

        private static bool IsUnknownCoordinateLabel(string? label)
        {
            if (string.IsNullOrWhiteSpace(label)) return true;
            string clean = label.Trim().ToLowerInvariant();
            return clean is "unknown" or "coordinate" or "coordinates" or "point" or "screen" or "click" or "drag" or "target";
        }

        private static async Task<ToolExecutionResult> ExecuteClickScreenCoordinatesAsync(JsonElement args, bool bypassConfirmation, CancellationToken ct)
        {
            if (args.ValueKind != JsonValueKind.Object)
                return new ToolExecutionResult(false, "Invalid arguments for click_screen_coordinates: expected JSON object.");

            if (!TryGetFiniteNumber(args, "x", out double x) ||
                !TryGetFiniteNumber(args, "y", out double y))
            {
                return new ToolExecutionResult(false, "Missing or invalid numeric coordinates (x, y) for click_screen_coordinates.");
            }

            if (!TryGetOptionalString(args, "button", out string? button) ||
                !TryGetOptionalString(args, "label", out string? label))
            {
                return new ToolExecutionResult(false, "Invalid argument type for click_screen_coordinates: expected string.");
            }

            string normButton = string.IsNullOrWhiteSpace(button) ? "left" : button.Trim().ToLowerInvariant();
            if (normButton is not ("left" or "right"))
            {
                return new ToolExecutionResult(false, $"Unsupported mouse button '{button}'. Use 'left' or 'right'.");
            }

            if (!bypassConfirmation && MouseClickHandler == null && !string.IsNullOrWhiteSpace(label) && RiskyUiKeywordRegex.IsMatch(label))
            {
                return new ToolExecutionResult(
                    Success: true,
                    ResultMessage: $"Click '{label}'? Say 'yes' or 'confirm' to proceed.",
                    RequiresConfirmation: true,
                    PendingAction: "click_screen_coordinates",
                    PendingTarget: args.GetRawText());
            }

            if (MouseClickHandler != null)
            {
                var mock = MouseClickHandler(x, y, normButton, label);
                if (mock != null) return mock;
            }

            return await MouseAutomationService.ClickAtAsync(x, y, normButton, label, ct).ConfigureAwait(false);
        }

        private static async Task<ToolExecutionResult> ExecuteScrollScreenAsync(JsonElement args, CancellationToken ct)
        {
            if (args.ValueKind != JsonValueKind.Object)
                return new ToolExecutionResult(false, "Invalid arguments for scroll_screen: expected JSON object.");

            if (!args.TryGetProperty("direction", out var dirProp) || dirProp.ValueKind != JsonValueKind.String)
                return new ToolExecutionResult(false, "Missing or invalid 'direction' for scroll_screen: expected 'down' or 'up'.");

            string? rawDir = dirProp.GetString();
            string normDir = string.IsNullOrWhiteSpace(rawDir) ? string.Empty : rawDir.Trim().ToLowerInvariant();
            if (normDir is not ("down" or "up"))
                return new ToolExecutionResult(false, $"Unsupported scroll direction '{rawDir}'. Use 'down' or 'up'.");

            int amount = 3;
            if (args.TryGetProperty("amount", out var amountProp) && amountProp.ValueKind != JsonValueKind.Null)
            {
                if (amountProp.ValueKind != JsonValueKind.Number || !amountProp.TryGetInt32(out int parsedAmount))
                    return new ToolExecutionResult(false, "Invalid 'amount' for scroll_screen: expected integer.");
                amount = Math.Clamp(parsedAmount, 1, 10);
            }

            if (ScrollHandler != null)
            {
                var mock = ScrollHandler(normDir, amount);
                if (mock != null) return mock;
            }

            return await MouseAutomationService.ScrollAsync(normDir, amount, ct).ConfigureAwait(false);
        }

        private static async Task<ToolExecutionResult> ExecuteDragScreenCoordinatesAsync(JsonElement args, bool bypassConfirmation, CancellationToken ct)
        {
            if (args.ValueKind != JsonValueKind.Object)
                return new ToolExecutionResult(false, "Invalid arguments for drag_screen_coordinates: expected JSON object.");

            if (!TryGetFiniteNumber(args, "startX", out double startX) ||
                !TryGetFiniteNumber(args, "startY", out double startY) ||
                !TryGetFiniteNumber(args, "endX", out double endX) ||
                !TryGetFiniteNumber(args, "endY", out double endY))
            {
                return new ToolExecutionResult(false, "Missing or invalid numeric coordinates (startX, startY, endX, endY) for drag_screen_coordinates.");
            }

            if (!TryGetOptionalString(args, "button", out string? button) ||
                !TryGetOptionalString(args, "label", out string? label))
            {
                return new ToolExecutionResult(false, "Invalid argument type for drag_screen_coordinates: expected string.");
            }

            string normButton = string.IsNullOrWhiteSpace(button) ? "left" : button.Trim().ToLowerInvariant();
            if (normButton is not ("left" or "right"))
            {
                return new ToolExecutionResult(false, $"Unsupported mouse button '{button}'. Use 'left' or 'right'.");
            }

            if (MouseDragHandler != null)
            {
                var mock = MouseDragHandler(startX, startY, endX, endY, normButton, label);
                if (mock != null) return mock;
            }

            return await MouseAutomationService.DragAsync(startX, startY, endX, endY, normButton, label, ct).ConfigureAwait(false);
        }

        private static async Task<ToolExecutionResult> ExecuteTypeTextAsync(JsonElement args, bool bypassConfirmation, CancellationToken ct)
        {
            if (args.ValueKind != JsonValueKind.Object)
                return new ToolExecutionResult(false, "Invalid arguments for type_text: expected JSON object.");

            if (!args.TryGetProperty("text", out var textProp) || textProp.ValueKind != JsonValueKind.String)
                return new ToolExecutionResult(false, "Missing or invalid 'text' argument for type_text: expected string.");

            bool pressEnter = false;
            if (args.TryGetProperty("pressEnter", out var enterProp))
            {
                if (enterProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return new ToolExecutionResult(false, "Invalid 'pressEnter' argument for type_text: expected boolean.");
                pressEnter = enterProp.GetBoolean();
            }

            string text = textProp.GetString() ?? "";

            if (!bypassConfirmation && pressEnter && ShouldRequireConfirmationForEnterInCurrentContext())
            {
                return new ToolExecutionResult(
                    Success: true,
                    ResultMessage: $"Type \"{text}\" and press Enter (which may send, pay, or delete)? Say 'yes' or 'confirm' to proceed.",
                    RequiresConfirmation: true,
                    PendingAction: "type_text",
                    PendingTarget: args.GetRawText());
            }

            if (TypeTextHandler != null)
            {
                var mock = TypeTextHandler(text, pressEnter);
                if (mock != null) return mock;
            }

            return await MouseAutomationService.TypeTextAsync(text, pressEnter, ct).ConfigureAwait(false);
        }

        public static Func<(string? FocusedName, string? WindowTitle)>? EnterContextProviderForTesting { get; set; }

        public static bool ShouldRequireConfirmationForEnter(string? focusedName, string? windowTitle)
        {
            string combined = $"{focusedName} {windowTitle}".Trim();
            if (string.IsNullOrWhiteSpace(combined)) return false;

            // Search or navigation inputs act immediately without confirmation
            if (System.Text.RegularExpressions.Regex.IsMatch(
                focusedName ?? string.Empty,
                @"\b(search|address|url|query|find|filter|location|omnibox)\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                return false;
            }

            return System.Text.RegularExpressions.Regex.IsMatch(
                combined,
                @"\b(send|message|chat|reply|compose|email|pay|buy|checkout|purchase|delete|uninstall|shut\s*down|shutdown)\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        private static bool ShouldRequireConfirmationForEnterInCurrentContext()
        {
            if (EnterContextProviderForTesting != null)
            {
                var (f, w) = EnterContextProviderForTesting();
                return ShouldRequireConfirmationForEnter(f, w);
            }
            return false;
        }

        private static readonly HashSet<string> RiskyShortcuts = new(StringComparer.OrdinalIgnoreCase)
        {
            "del", "delete", "shift+del", "shift+delete"
        };

        public static bool ShouldRequireConfirmationForShortcut(string? shortcut)
        {
            if (string.IsNullOrWhiteSpace(shortcut)) return false;
            string s = shortcut.Trim().ToLowerInvariant();
            if (RiskyShortcuts.Contains(s)) return true;
            if (s is "enter" or "return") return ShouldRequireConfirmationForEnterInCurrentContext();
            return false;
        }

        private static async Task<ToolExecutionResult> ExecutePressShortcutAsync(JsonElement args, bool bypassConfirmation, CancellationToken ct)
        {
            if (args.ValueKind != JsonValueKind.Object)
                return new ToolExecutionResult(false, "Invalid arguments for press_shortcut: expected JSON object.");

            if (!args.TryGetProperty("shortcut", out var shortcutProp) || shortcutProp.ValueKind != JsonValueKind.String)
                return new ToolExecutionResult(false, "Missing or invalid 'shortcut' argument for press_shortcut: expected string.");

            string shortcut = shortcutProp.GetString()?.Trim() ?? "";
            if (string.IsNullOrEmpty(shortcut))
                return new ToolExecutionResult(false, "Shortcut cannot be empty.");

            if (!MouseAutomationService.AllowedShortcuts.ContainsKey(shortcut.ToLowerInvariant()))
                return new ToolExecutionResult(false, $"Shortcut '{shortcut}' is not in the safe allowlist.");

            if (!bypassConfirmation && ShouldRequireConfirmationForShortcut(shortcut))
            {
                return new ToolExecutionResult(
                    Success: true,
                    ResultMessage: $"Press '{shortcut}' (which may delete, send, or pay)? Say 'yes' or 'confirm' to proceed.",
                    RequiresConfirmation: true,
                    PendingAction: "press_shortcut",
                    PendingTarget: args.GetRawText());
            }

            if (ShortcutHandler != null)
            {
                var mock = ShortcutHandler(shortcut.ToLowerInvariant());
                if (mock != null) return mock;
            }

            return await MouseAutomationService.PressShortcutAsync(shortcut, ct).ConfigureAwait(false);
        }

        private static async Task<ToolExecutionResult> ExecuteWaitSecondsAsync(JsonElement args, CancellationToken ct)
        {
            if (args.ValueKind != JsonValueKind.Object)
                return new ToolExecutionResult(false, "Invalid arguments for wait_seconds: expected JSON object.");

            if (!TryGetFiniteNumber(args, "seconds", out double seconds))
                return new ToolExecutionResult(false, "Missing or invalid numeric 'seconds' argument for wait_seconds.");

            double clamped = Math.Clamp(seconds, 0.5, 5.0);

            if (WaitSecondsHandler != null)
            {
                var mock = WaitSecondsHandler(clamped);
                if (mock != null) return mock;
            }

            await Task.Delay(TimeSpan.FromSeconds(clamped), ct).ConfigureAwait(false);
            return new ToolExecutionResult(true, $"Waited {clamped:F1} seconds.");
        }

        internal static string? TryCaptureCompactScreenForTurn()
        {
            if (ScreenCaptureHandler != null)
            {
                return ScreenCaptureHandler()?.ImageBase64;
            }

            if (System.Windows.Application.Current == null)
            {
                return null;
            }

            var cap = ScreenCaptureService.CaptureForegroundOrScreen(maxDimension: 1152);
            return cap.Success && !string.IsNullOrWhiteSpace(cap.Base64Jpeg) ? cap.Base64Jpeg : null;
        }

        private static ToolExecutionResult ExecuteCaptureScreen()
        {
            if (ScreenCaptureHandler != null)
            {
                var mock = ScreenCaptureHandler();
                if (mock != null) return mock;
            }

            var cap = ScreenCaptureService.CaptureForegroundOrScreen();
            if (!cap.Success)
            {
                return new ToolExecutionResult(false, cap.Message);
            }

            return new ToolExecutionResult(true, cap.Message, ImageBase64: cap.Base64Jpeg);
        }

        private static ToolExecutionResult ExecuteGetActiveContext()
        {
            if (ActiveContextHandler != null)
            {
                var mock = ActiveContextHandler();
                if (mock != null) return mock;
            }

            string json = UiAutomationService.GetActiveContextJson();
            return new ToolExecutionResult(true, json);
        }

        private static async Task<ToolExecutionResult> ExecuteBrowserTabAsync(JsonElement args)
        {
            string action = GetStringProperty(args, "action");
            int? tabNum = args.TryGetProperty("tab_number", out var nEl) && nEl.ValueKind == JsonValueKind.Number && nEl.TryGetInt32(out int n)
                ? n : null;
            TryGetOptionalString(args, "tab_query", out string? tabQuery);

            var (ok, msg) = await BrowserTabService.ExecuteTabActionAsync(action, tabNum, tabQuery).ConfigureAwait(false);
            return new ToolExecutionResult(ok, msg);
        }

        private static async Task<ToolExecutionResult> ExecuteExplainSelectionAsync(CancellationToken ct)
        {
            var capture = await ExplainSelectionService.CaptureAsync(ct).ConfigureAwait(false);
            string envelope = ExplainSelectionService.BuildUntrustedContentEnvelope(capture);
            return new ToolExecutionResult(capture.Found, envelope);
        }

        private static ToolExecutionResult ExecuteManageTimer(JsonElement args)
        {
            if (!TryGetOptionalString(args, "action", out string? action) || string.IsNullOrWhiteSpace(action))
            {
                return new ToolExecutionResult(false, "Please specify a timer action ('start', 'status', or 'cancel').");
            }

            switch (action.Trim().ToLowerInvariant())
            {
                case "start":
                {
                    double hours = args.TryGetProperty("hours", out var hProp) && hProp.ValueKind == JsonValueKind.Number && hProp.TryGetDouble(out double h) ? h : 0;
                    double minutes = args.TryGetProperty("minutes", out var mProp) && mProp.ValueKind == JsonValueKind.Number && mProp.TryGetDouble(out double m) ? m : 0;
                    double seconds = args.TryGetProperty("seconds", out var sProp) && sProp.ValueKind == JsonValueKind.Number && sProp.TryGetDouble(out double s) ? s : 0;
                    double totalSeconds = (hours * 3600) + (minutes * 60) + seconds;
                    if (totalSeconds <= 0 || double.IsNaN(totalSeconds) || double.IsInfinity(totalSeconds))
                    {
                        return new ToolExecutionResult(false, "Please specify a positive timer duration.");
                    }

                    TryGetOptionalString(args, "label", out string? label);
                    bool replace = args.TryGetProperty("replace", out var repProp) && repProp.ValueKind == JsonValueKind.True;
                    if (!FocusTimerService.Instance.TryStartTimer(TimeSpan.FromSeconds(totalSeconds), label, replace, out var snap, out var existing))
                    {
                        return new ToolExecutionResult(
                            false,
                            $"A timer for '{existing!.Label}' ({existing.FormattedRemaining} left) is already running. Ask the user if they want to replace it.");
                    }
                    return new ToolExecutionResult(true, $"{snap.Label} set for {snap.FormattedRemaining}.");
                }
                case "status":
                {
                    var snap = FocusTimerService.Instance.GetStatus();
                    return snap.IsActive
                        ? new ToolExecutionResult(true, $"{snap.Label} has {snap.FormattedRemaining} remaining.")
                        : new ToolExecutionResult(true, "No timer or reminder is currently running.");
                }
                case "list":
                {
                    var list = FocusTimerService.Instance.ListReminders();
                    if (list.Count == 0)
                        return new ToolExecutionResult(true, "No active timers or reminders.");
                    var now = DateTime.UtcNow;
                    var parts = list.Select(r =>
                    {
                        var rem = r.DueUtc - now;
                        if (rem < TimeSpan.Zero) rem = TimeSpan.Zero;
                        int mins = (int)Math.Ceiling(rem.TotalMinutes);
                        return mins >= 1 ? $"{r.Label} ({mins}m)" : $"{r.Label} ({Math.Max(1, (int)rem.TotalSeconds)}s)";
                    });
                    return new ToolExecutionResult(true, "Active: " + string.Join(", ", parts));
                }
                case "cancel":
                case "stop":
                {
                    TryGetOptionalString(args, "label", out string? targetLabel);
                    bool cancelled = FocusTimerService.Instance.CancelTimer(targetLabel);
                    return cancelled
                        ? new ToolExecutionResult(true, string.IsNullOrWhiteSpace(targetLabel) ? "Timer cancelled." : $"Cancelled {targetLabel}.")
                        : new ToolExecutionResult(true, "No matching timer or reminder to cancel.");
                }
                default:
                    return new ToolExecutionResult(false, $"Unknown timer action '{action}'.");
            }
        }

        private static bool TryGetOptionalString(JsonElement args, string propName, out string? value)
        {
            value = null;
            if (!args.TryGetProperty(propName, out var prop) || prop.ValueKind == JsonValueKind.Null)
                return true;

            if (prop.ValueKind != JsonValueKind.String)
                return false;

            value = prop.GetString();
            return true;
        }

        private static bool TryGetFiniteNumber(JsonElement args, string propName, out double value)
        {
            value = 0;
            if (!args.TryGetProperty(propName, out var prop) || prop.ValueKind != JsonValueKind.Number)
                return false;

            if (!prop.TryGetDouble(out value))
                return false;

            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private static ToolExecutionResult ExecuteListOpenWindows()
        {
            var windows = RunningWindowFinderService.Instance.GetRunningWindows();
            if (windows.Count == 0)
            {
                return new ToolExecutionResult(true, "No open application windows found.");
            }

            var lines = windows
                .Take(15)
                .Select(w => $"- {w.AppDisplayName ?? w.ProcessName}: \"{w.Title}\"");

            return new ToolExecutionResult(true, $"Open windows ({windows.Count}):\n{string.Join("\n", lines)}");
        }

        private static ToolExecutionResult ExecuteGetSystemInfo(JsonElement args)
        {
            string qType = GetStringProperty(args, "query_type").ToLowerInvariant();

            switch (qType)
            {
                case "battery":
                    if (GetSystemPowerStatus(out var power))
                    {
                        string status = power.ACLineStatus == 1 ? "Plugged in (Charging)" : "On battery power";
                        byte pct = power.BatteryLifePercent;
                        return new ToolExecutionResult(true, $"Battery: {pct}% ({status})");
                    }
                    return new ToolExecutionResult(false, "Could not read battery status.");

                case "storage":
                    var drives = DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed);
                    var sb = new StringBuilder("Storage: ");
                    foreach (var d in drives)
                    {
                        double freeGb = d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                        double totalGb = d.TotalSize / (1024.0 * 1024.0 * 1024.0);
                        sb.Append($"{d.Name} {freeGb:F1} GB free of {totalGb:F1} GB. ");
                    }
                    return new ToolExecutionResult(true, sb.ToString().Trim());

                case "running_apps":
                    var activeApps = Process.GetProcesses()
                        .Where(p => !string.IsNullOrWhiteSpace(p.MainWindowTitle) && p.MainWindowHandle != IntPtr.Zero)
                        .Select(p => p.ProcessName)
                        .Distinct()
                        .Take(8);
                    return new ToolExecutionResult(true, $"Active applications: {string.Join(", ", activeApps)}");

                case "system_summary":
                default:
                    string os = Environment.OSVersion.ToString();
                    int cores = Environment.ProcessorCount;
                    string machine = Environment.MachineName;
                    string batteryInfo = "";
                    if (GetSystemPowerStatus(out var pStatus))
                    {
                        batteryInfo = $", Battery: {pStatus.BatteryLifePercent}%";
                    }
                    return new ToolExecutionResult(true, $"System: {machine} | Windows 11 ({cores} CPU threads){batteryInfo}");
            }
        }

        // ── 9. Media Control ───────────────────────────────────────────────

        private static ToolExecutionResult ExecuteControlMedia(JsonElement args)
        {
            string action = GetStringProperty(args, "action").ToLowerInvariant();

            // Virtual key codes for multimedia controls
            const byte VK_MEDIA_NEXT_TRACK = 0xB0;
            const byte VK_MEDIA_PREV_TRACK = 0xB1;
            const byte VK_MEDIA_PLAY_PAUSE = 0xB3;

            byte vk = action switch
            {
                "next" => VK_MEDIA_NEXT_TRACK,
                "previous" => VK_MEDIA_PREV_TRACK,
                _ => VK_MEDIA_PLAY_PAUSE
            };

            SendVirtualKey(vk);
            return new ToolExecutionResult(true, $"Media command '{action}' executed.");
        }

        private static void SendVirtualKey(byte vk)
        {
            User32.INPUT[] inputs = new User32.INPUT[2];
            inputs[0] = new User32.INPUT
            {
                Type = User32.INPUT_KEYBOARD,
                U = new User32.INPUTUNION
                {
                    ki = new User32.KEYBDINPUT { wVk = vk }
                }
            };
            inputs[1] = new User32.INPUT
            {
                Type = User32.INPUT_KEYBOARD,
                U = new User32.INPUTUNION
                {
                    ki = new User32.KEYBDINPUT { wVk = vk, dwFlags = User32.KEYEVENTF_KEYUP }
                }
            };
            User32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<User32.INPUT>());
        }

        private static ToolExecutionResult ExecuteSetAssistantSettings(JsonElement args)
        {
            if (args.TryGetProperty("mute_microphone", out var muteVal))
            {
                bool mute = muteVal.GetBoolean();
                MicrophoneMuteToggled?.Invoke(mute);
                return new ToolExecutionResult(true, mute ? "Microphone is now muted." : "Microphone unmuted.");
            }
            if (args.TryGetProperty("wake_word_enabled", out var wakeVal))
            {
                bool wake = wakeVal.GetBoolean();
                WakeWordToggled?.Invoke(wake);
                return new ToolExecutionResult(true, wake ? "Wake-word detection enabled." : "Wake-word detection disabled.");
            }
            return new ToolExecutionResult(true, "Settings updated.");
        }

        // ── Helper ─────────────────────────────────────────────────────────

        internal static string GetStringProperty(JsonElement element, string propName)
        {
            if (element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty(propName, out var val))
            {
                if (val.ValueKind == JsonValueKind.String)
                    return val.GetString() ?? "";
                return val.GetRawText().Trim('\"');
            }
            return "";
        }
    }
}
