using System;
using System.Text.RegularExpressions;

namespace DynamicIsland.App.Services
{
    public enum BuddyCommandType
    {
        AppLaunch,
        WebSearch,
        VoiceTyping,
        WindowMinimize,
        WindowSwitch,
        WindowClose,
        Confirmation,
        WakeWordToggle,
        Unknown
    }

    public enum SearchEngineType
    {
        Google,
        YouTube,
        Web
    }

    public record BuddyCommand(
        BuddyCommandType Type,
        string RawText,
        string Parameter = "",
        SearchEngineType SearchEngine = SearchEngineType.Google,
        bool Confirmed = false,
        string DisplayDescription = ""
    );

    /// <summary>
    /// Local C# intent parser with support for natural variations, prefix stripping,
    /// and structured command routing. Never executes arbitrary shell strings or treats
    /// speech as executable code.
    /// </summary>
    public static class BuddyCommandParser
    {
        public static BuddyCommand Parse(string? rawText)
        {
            if (string.IsNullOrWhiteSpace(rawText))
            {
                return new BuddyCommand(BuddyCommandType.Unknown, "", DisplayDescription: "No command detected");
            }

            if (DictationService.Instance.IsActive)
            {
                return new BuddyCommand(BuddyCommandType.Unknown, rawText, DisplayDescription: "Dictation active");
            }

            string text = rawText.Trim().ToLowerInvariant();

            // 1. Clean punctuation and multiple spaces
            text = Regex.Replace(text, @"[^\w\s]", " ");
            text = Regex.Replace(text, @"\s+", " ").Trim();

            // 2. Strip conversational prefixes: "can you", "could you", "please", "hey buddy", "buddy"
            string[] prefixes = { "hey buddy ", "buddy ", "can you please ", "could you please ", "can you ", "could you ", "please ", "would you " };
            foreach (var prefix in prefixes)
            {
                if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    text = text.Substring(prefix.Length).Trim();
                    break;
                }
            }

            // 3. Confirmations ("yes", "confirm", "proceed" vs "no", "cancel")
            if (IsConfirmationPositive(text))
            {
                return new BuddyCommand(BuddyCommandType.Confirmation, rawText, Confirmed: true, DisplayDescription: "Confirmed");
            }
            if (IsConfirmationNegative(text))
            {
                return new BuddyCommand(BuddyCommandType.Confirmation, rawText, Confirmed: false, DisplayDescription: "Cancelled");
            }

            // 4. Wake-word toggle / mute
            if (text is "mute" or "mute buddy" or "mute microphone" or "mute mic" or "disable wake word" or "turn off wake word")
            {
                return new BuddyCommand(BuddyCommandType.WakeWordToggle, rawText, Parameter: "off", DisplayDescription: "Mute Wake-Word");
            }
            if (text is "unmute" or "unmute buddy" or "unmute microphone" or "unmute mic" or "enable wake word" or "turn on wake word")
            {
                return new BuddyCommand(BuddyCommandType.WakeWordToggle, rawText, Parameter: "on", DisplayDescription: "Enable Wake-Word");
            }

            // 5. Window Controls
            // 5a. Minimize
            if (text is "minimize" or "minimize window" or "minimize current window" or "minimize the current window" or "minimize this window")
            {
                return new BuddyCommand(BuddyCommandType.WindowMinimize, rawText, DisplayDescription: "Minimize Current Window");
            }

            // 5b. Close application (Destructive - requires confirmation!)
            if (text.StartsWith("close ") || text.StartsWith("exit ") || text.StartsWith("quit "))
            {
                string targetApp = ExtractAfter(text, new[] { "close ", "exit ", "quit " });
                if (!string.IsNullOrWhiteSpace(targetApp))
                {
                    return new BuddyCommand(BuddyCommandType.WindowClose, rawText, Parameter: targetApp, DisplayDescription: $"Close {targetApp}");
                }
            }

            // 5c. Switch to application
            if (text.StartsWith("switch to ") || text.StartsWith("go to ") || text.StartsWith("bring up ") || text.StartsWith("focus "))
            {
                string targetApp = ExtractAfter(text, new[] { "switch to ", "go to ", "bring up ", "focus " });
                if (!string.IsNullOrWhiteSpace(targetApp))
                {
                    return new BuddyCommand(BuddyCommandType.WindowSwitch, rawText, Parameter: targetApp, DisplayDescription: $"Switch to {targetApp}");
                }
            }

            // 6. Web Searching
            // 6a. YouTube
            if (text.StartsWith("search youtube for ") || text.StartsWith("youtube "))
            {
                string query = ExtractAfter(text, new[] { "search youtube for ", "youtube " });
                if (!string.IsNullOrWhiteSpace(query))
                {
                    return new BuddyCommand(BuddyCommandType.WebSearch, rawText, Parameter: query, SearchEngine: SearchEngineType.YouTube, DisplayDescription: $"Search YouTube for \"{query}\"");
                }
            }
            if (text.EndsWith(" on youtube"))
            {
                string query = text.Substring(0, text.Length - " on youtube".Length);
                query = ExtractAfter(query, new[] { "search for ", "search ", "find " });
                if (!string.IsNullOrWhiteSpace(query))
                {
                    return new BuddyCommand(BuddyCommandType.WebSearch, rawText, Parameter: query, SearchEngine: SearchEngineType.YouTube, DisplayDescription: $"Search YouTube for \"{query}\"");
                }
            }

            // 6b. Google
            if (text.StartsWith("search google for ") || text.StartsWith("google "))
            {
                string query = ExtractAfter(text, new[] { "search google for ", "google " });
                if (!string.IsNullOrWhiteSpace(query))
                {
                    return new BuddyCommand(BuddyCommandType.WebSearch, rawText, Parameter: query, SearchEngine: SearchEngineType.Google, DisplayDescription: $"Google \"{query}\"");
                }
            }

            // 6c. Generic Web Search
            if (text.StartsWith("search the web for ") || text.StartsWith("search web for ") || text.StartsWith("search for "))
            {
                string query = ExtractAfter(text, new[] { "search the web for ", "search web for ", "search for " });
                if (!string.IsNullOrWhiteSpace(query))
                {
                    return new BuddyCommand(BuddyCommandType.WebSearch, rawText, Parameter: query, SearchEngine: SearchEngineType.Web, DisplayDescription: $"Search the web for \"{query}\"");
                }
            }

            // 7. Voice Typing / Dictation
            if (text.StartsWith("type ") || text.StartsWith("dictate ") || text.StartsWith("write "))
            {
                string dictation = ExtractAfter(rawText.Trim(), new[] { "type ", "dictate ", "write ", "Type ", "Dictate ", "Write " });
                return new BuddyCommand(BuddyCommandType.VoiceTyping, rawText, Parameter: dictation, DisplayDescription: $"Type: \"{dictation}\"");
            }

            // 8. Application Launching
            // Known aliases
            string[] launchKeywords = { "open ", "launch ", "start ", "run " };
            foreach (var kw in launchKeywords)
            {
                if (text.StartsWith(kw))
                {
                    string target = text.Substring(kw.Length).Trim();
                    string resolvedApp = ResolveAppName(target);
                    return new BuddyCommand(BuddyCommandType.AppLaunch, rawText, Parameter: resolvedApp, DisplayDescription: $"Open {resolvedApp}");
                }
            }

            // Fallback for direct app names without "open" (e.g. "chrome", "steam", "calculator")
            string directApp = ResolveAppName(text);
            if (!string.Equals(directApp, text, StringComparison.OrdinalIgnoreCase))
            {
                return new BuddyCommand(BuddyCommandType.AppLaunch, rawText, Parameter: directApp, DisplayDescription: $"Open {directApp}");
            }

            // 9. Do not silently execute unrecognised speech or noise as arbitrary typing
            return new BuddyCommand(BuddyCommandType.Unknown, rawText, DisplayDescription: "Didn't understand, please repeat");
        }

        private static string ResolveAppName(string target)
        {
            return target switch
            {
                "chrome" or "google chrome" => "Chrome",
                "steam" => "Steam",
                "code" or "vs code" or "visual studio code" or "visual studio" => "Visual Studio Code",
                "calculator" or "calc" => "Calculator",
                "notepad" or "note pad" => "Notepad",
                "explorer" or "file explorer" or "files" => "Explorer",
                "terminal" or "windows terminal" or "cmd" or "powershell" => "Terminal",
                "settings" or "windows settings" => "Settings",
                "browser" or "internet" or "edge" or "microsoft edge" => "Chrome",
                _ => char.ToUpperInvariant(target[0]) + target.Substring(1)
            };
        }

        private static string ExtractAfter(string source, string[] markers)
        {
            foreach (var marker in markers)
            {
                int idx = source.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    return source.Substring(idx + marker.Length).Trim();
                }
            }
            return source.Trim();
        }

        private static bool IsConfirmationPositive(string text)
        {
            return text is "yes" or "yeah" or "yep" or "confirm" or "proceed" or "sure" or "do it" or "ok" or "okay" or "affirmative";
        }

        private static bool IsConfirmationNegative(string text)
        {
            return text is "no" or "nope" or "cancel" or "stop" or "abort" or "don't" or "never mind" or "negative";
        }
    }
}
