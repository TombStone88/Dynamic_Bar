using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;

namespace DynamicIsland.App.Services
{
    public enum CorrectionConfidenceLevel
    {
        None,
        Low,
        Medium,
        High
    }

    /// <summary>
    /// Represents the structured result of speech normalization, preserving the original
    /// raw transcription while providing a safe, contextually corrected canonical transcript.
    /// </summary>
    public sealed record SpeechNormalizationResult
    {
        public required string RawTranscript { get; init; }
        public required string NormalizedTranscript { get; init; }
        public double Confidence { get; init; } = 1.0;
        public bool WasModified { get; init; }
        public CorrectionConfidenceLevel CorrectionConfidence { get; init; } = CorrectionConfidenceLevel.None;
        public bool RequiresClarification { get; init; }
        public string? ClarificationTarget { get; init; }
        public string? ClarificationPrompt { get; init; }
        public string? DetectedAppKey { get; init; }
        public string? DetectedIntent { get; init; }
        public IReadOnlyList<string> AppliedTransformations { get; init; } = Array.Empty<string>();
    }

    /// <summary>
    /// Dedicated, deterministic speech normalization and Hinglish/Indian English command adapter.
    /// Operates in &lt;0.05ms without LLM latency. Grounds corrections in command context to protect
    /// arbitrary conversational sentences, person names, and technical terms from false alterations.
    /// </summary>
    public static class BuddySpeechNormalizer
    {
        // ── Pre-compiled Regular Expressions for Maximum Performance ────────────
        private static readonly Regex YouTubeVariantRegex = new(@"\b(you\s+tube|u\s*tube|utube|you\s+do|u\s+do)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex YouTubeCommandContextRegex = new(@"\b(search|find|play|open|launch|go to)\s+(youtube|you\s+tube|u\s*tube|utube|you\s+do|u\s+do)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex YouTubeCommandScopeRegex = new(
            @"^(?:(search|find)\s+(?:you\s*tube|u\s*tube|utube|you\s+do|u\s+do)(?:\s+for)?(?:\s+.*)?|" +
            @"(?:you\s*tube|u\s*tube|utube)\s+search(?:\s+for)?(?:\s+.*)?|" +
            @"(?:search|find)\s+.+?\s+(?:on|in)\s+(?:you\s*tube|u\s*tube|utube)|" +
            @"play\s+.+?\s+on\s+(?:you\s*tube|u\s*tube|utube)|" +
            @"(?:open|launch|start|go to)\s+(?:you\s*tube|u\s*tube|utube))$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex NotepadRegex = new(@"\bnote\s+pad\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex VsCodeRegex = new(@"\b(vs\s+code|v\s+s\s+code|visual\s+studio\s+code)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex FileExplorerRegex = new(@"\bfile\s+explorer\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex GoogleChromeRegex = new(@"\bgoogle\s+chrome\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

        private static readonly Regex PolitePrefixRegex = new(@"^(can you please|please can you|could you please|please could you|can you|could you|please|buddy|hey buddy|zara)\s+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex PoliteSuffixRegex = new(@"\s+(please|for me|now|right now|zara|yaar|bhai)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex LaunchCommandRegex = new(@"^(open|launch|start|run|go to|oh been|o been|oben|hope on)\s+(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SwitchCommandRegex = new(@"^(switch\s+to|switch\s+over\s+to|switch|focus|show|bring\s+up)\s+(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex CloseCommandRegex = new(@"^(close|exit|terminate|kill)\s+(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SearchCommandRegex = new(@"^(search|find|lookup|look up)\s+(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex HinglishMusicRegex = new(@"\b(gaana|gana|music|song|songs)\s+(chalao|chala do|chala de|bajao|baja do|baja de|play karo)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex HinglishOpenSuffixRegex = new(@"^(?<target>.+?)\s+(kholo|khol do|khol de|open karo|open kardo|start karo|chalao|chala do|chala de)(\s+(please|zara|bhai))?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex HinglishOpenPrefixRegex = new(@"^(kholo|khol do|chalao|chala do|open karo)\s+(?<target>.+?)(\s+(please|zara))?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex HinglishCloseSuffixRegex = new(@"^(?<target>.+?)\s+(band karo|band kar do|band kardo)(\s+(please|zara))?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex HinglishClosePrefixRegex = new(@"^(band karo|band kar do)\s+(?<target>.+?)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex HinglishSearchSuffixRegex = new(@"^(?<query>.+?)\s+(search karo|dhoondo|dhoond do)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex HinglishSearchPrefixRegex = new(@"^(search karo|dhoondo|dhoond do)\s+(?<query>.+?)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex StutterVerbRegex = new(@"\b(search|open|launch|find|play|close|minimize|maximize)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // ── Configurable Application Vocabulary ──────────────────────────────────
        public sealed class AppVocabularyEntry
        {
            public required string CanonicalKey { get; init; }
            public required string DisplayName { get; init; }
            public required IReadOnlyList<string> StandardNames { get; init; }
            public required IReadOnlyList<string> HighConfidencePhoneticVariations { get; init; }
            public required IReadOnlyList<string> MediumConfidencePhoneticVariations { get; init; }
            public required IReadOnlyList<string> Aliases { get; init; }
        }

        private static readonly List<AppVocabularyEntry> Vocabulary = new()
        {
            new AppVocabularyEntry
            {
                CanonicalKey = "chatgpt",
                DisplayName = "ChatGPT",
                StandardNames = new[] { "chatgpt", "chat gpt", "chat g p t" },
                HighConfidencePhoneticVariations = new[] { "chat gpt", "chat g p t" },
                MediumConfidencePhoneticVariations = Array.Empty<string>(),
                Aliases = new[] { "chat gpt", "chat g p t" }
            },
            new AppVocabularyEntry
            {
                CanonicalKey = "chrome",
                DisplayName = "Google Chrome",
                StandardNames = new[] { "chrome", "google chrome" },
                HighConfidencePhoneticVariations = new[] { "chorme", "crome", "goolge chrome", "google chorme" },
                MediumConfidencePhoneticVariations = new[] { "grown", "crown", "crow", "room" },
                Aliases = new[] { "browser", "my browser", "the browser", "web browser", "internet" }
            },
            new AppVocabularyEntry
            {
                CanonicalKey = "notepad",
                DisplayName = "Notepad",
                StandardNames = new[] { "notepad", "note pad" },
                HighConfidencePhoneticVariations = new[] { "nodepad", "notepadd", "notepads", "not pad", "not paid", "not bad", "knot bad", "knot pad" },
                MediumConfidencePhoneticVariations = new[] { "not bear", "not beer", "not pain", "not bed", "knot bed" },
                Aliases = new[] { "text editor", "simple editor" }
            },
            new AppVocabularyEntry
            {
                CanonicalKey = "calc",
                DisplayName = "Calculator",
                StandardNames = new[] { "calculator", "calc" },
                HighConfidencePhoneticVariations = new[] { "calculater", "calculated", "kalkulator", "calcy" },
                MediumConfidencePhoneticVariations = new[] { "calculation" },
                Aliases = new[] { "math", "math tool" }
            },
            new AppVocabularyEntry
            {
                CanonicalKey = "settings",
                DisplayName = "Settings",
                StandardNames = new[] { "settings", "windows settings" },
                HighConfidencePhoneticVariations = new[] { "setting", "windows setting", "system setting", "system settings" },
                MediumConfidencePhoneticVariations = new[] { "control panel" },
                Aliases = new[] { "preferences", "config" }
            },
            new AppVocabularyEntry
            {
                CanonicalKey = "spotify",
                DisplayName = "Spotify",
                StandardNames = new[] { "spotify" },
                HighConfidencePhoneticVariations = new[] { "spoty", "spotifi", "spotfy", "sportify" },
                MediumConfidencePhoneticVariations = new[] { "music" },
                Aliases = new[] { "music player", "songs player" }
            },
            new AppVocabularyEntry
            {
                CanonicalKey = "vscode",
                DisplayName = "Visual Studio Code",
                StandardNames = new[] { "vscode", "vs code", "v s code", "visual studio code" },
                HighConfidencePhoneticVariations = new[] { "vs code", "v s code", "code" },
                MediumConfidencePhoneticVariations = new[] { "studio code" },
                Aliases = new[] { "editor", "code editor", "ide" }
            },
            new AppVocabularyEntry
            {
                CanonicalKey = "terminal",
                DisplayName = "Terminal",
                StandardNames = new[] { "terminal", "powershell", "cmd", "command prompt" },
                HighConfidencePhoneticVariations = new[] { "power shell", "terminel" },
                MediumConfidencePhoneticVariations = new[] { "shell" },
                Aliases = new[] { "console", "command line" }
            },
            new AppVocabularyEntry
            {
                CanonicalKey = "explorer",
                DisplayName = "File Explorer",
                StandardNames = new[] { "explorer", "file explorer" },
                HighConfidencePhoneticVariations = new[] { "file explore", "explorar" },
                MediumConfidencePhoneticVariations = new[] { "files" },
                Aliases = new[] { "my files", "file manager" }
            },
            new AppVocabularyEntry
            {
                CanonicalKey = "steam",
                DisplayName = "Steam",
                StandardNames = new[] { "steam" },
                HighConfidencePhoneticVariations = new[] { "steem", "stem" },
                MediumConfidencePhoneticVariations = new[] { "games" },
                Aliases = new[] { "game launcher" }
            }
        };

        // ── Main Entry Point ─────────────────────────────────────────────────
        /// <summary>
        /// Normalizes raw transcripts into a structured result. Preserves the original raw text,
        /// applies evidence-based phonetic and Hinglish adaptations, and marks ambiguous corrections
        /// for user confirmation rather than aggressive silent overwrites.
        /// </summary>
        public static SpeechNormalizationResult Normalize(string? raw, double confidence = 1.0)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return new SpeechNormalizationResult
                {
                    RawTranscript = "",
                    NormalizedTranscript = "",
                    Confidence = 0.0,
                    WasModified = false
                };
            }

            string original = raw.Trim();
            var transformations = new List<string>();

            // 1. Basic acoustic hygiene (Punctuation, Vosk tokens, whitespace)
            string text = CleanAcousticTokens(original, transformations);

            // 2. Identify command intent context (English & Hinglish framing)
            bool isCommandContext = HasCommandIntent(text, out string commandType, out string actionVerb, out string extractedSubject);

            // 3. Process Hinglish command grammar into canonical English forms
            string hinglishNormalized = NormalizeHinglishGrammar(text, transformations);
            if (hinglishNormalized != text)
            {
                text = hinglishNormalized;
                isCommandContext = HasCommandIntent(text, out commandType, out actionVerb, out extractedSubject);
            }

            // 4. Stutter / repetitive token cleaning
            string deStuttered = CleanAcousticRepetitions(text, transformations);
            if (deStuttered != text)
            {
                text = deStuttered;
                if (IsInsideYouTubeCommand(text))
                {
                    string ytReplaced = YouTubeVariantRegex.Replace(text, "youtube");
                    if (ytReplaced != text)
                    {
                        transformations.Add("Treated 'you tube' variant as 'youtube' inside command");
                        text = ytReplaced;
                    }
                }
                isCommandContext = HasCommandIntent(text, out commandType, out actionVerb, out extractedSubject);
            }

            // 5. ChatGPT Spoken Variant Normalization
            string chatGptNormalized = NormalizeChatGptCommands(text, transformations, out string? chatGptAppKey);
            if (chatGptNormalized != text)
            {
                text = chatGptNormalized;
                isCommandContext = true;
                commandType = "ApplicationLaunch";
                actionVerb = "open";
                extractedSubject = "chatgpt";
            }

            // 5. Context-aware Application Vocabulary Normalization
            // STRICT RULE: Only apply application name phonetics if command framing is present!
            CorrectionConfidenceLevel correctionLevel = CorrectionConfidenceLevel.None;
            bool requiresClarification = false;
            string? clarificationTarget = null;
            string? clarificationPrompt = null;
            string? detectedAppKey = null;

            if (isCommandContext)
            {
                var appNorm = TryNormalizeApplicationName(commandType, actionVerb, extractedSubject);
                if (appNorm.WasMatched)
                {
                    detectedAppKey = appNorm.MatchedAppKey;
                    correctionLevel = appNorm.ConfidenceLevel;

                    if (appNorm.ConfidenceLevel == CorrectionConfidenceLevel.High)
                    {
                        if (appNorm.ReplacementText != text)
                        {
                            transformations.Add($"Normalized command to canonical '{appNorm.ReplacementText}'");
                            text = appNorm.ReplacementText;
                        }
                    }
                    else if (appNorm.ConfidenceLevel == CorrectionConfidenceLevel.Medium)
                    {
                        // Ambiguous correction (e.g. "open room" -> "open chrome")
                        // Do NOT overwrite automatically; trigger clarification!
                        requiresClarification = true;
                        clarificationTarget = appNorm.ReplacementText;
                        clarificationPrompt = $"Did you mean \"{appNorm.ReplacementText}\"?";
                        transformations.Add($"Ambiguous app reference '{appNorm.OriginalTarget}' matched '{appNorm.CanonicalName}' (flagged for clarification)");
                    }
                }
            }

            // 6. Generic media / browser natural phrasing
            if (text is "open my browser" or "open the browser" or "run browser")
            {
                transformations.Add("Mapped natural alias 'browser' -> 'open chrome'");
                text = "open chrome";
                detectedAppKey = "chrome";
            }
            else if (text is "launch browser")
            {
                transformations.Add("Mapped natural alias 'launch browser' -> 'launch chrome'");
                text = "launch chrome";
                detectedAppKey = "chrome";
            }
            else if (text is "listen to music" or "i want to listen to music" or "play some music")
            {
                transformations.Add("Mapped natural alias 'listen to music' -> 'play music'");
                text = "play music";
            }

            bool wasModified = !string.Equals(original.Trim(), text, StringComparison.OrdinalIgnoreCase);

            return new SpeechNormalizationResult
            {
                RawTranscript = original,
                NormalizedTranscript = text,
                Confidence = confidence,
                WasModified = wasModified,
                CorrectionConfidence = correctionLevel,
                RequiresClarification = requiresClarification,
                ClarificationTarget = clarificationTarget,
                ClarificationPrompt = clarificationPrompt,
                DetectedAppKey = detectedAppKey,
                DetectedIntent = isCommandContext ? commandType : "Conversation",
                AppliedTransformations = transformations
            };
        }

        // ── Helper: Basic Acoustic Hygiene ───────────────────────────────────
        private static string CleanAcousticTokens(string raw, List<string> transformations)
        {
            string text = raw.Trim().ToLowerInvariant();

            // Strip Vosk unk markers
            if (text.Contains("[unk]"))
            {
                text = text.Replace("[unk]", " ");
                transformations.Add("Removed [unk] marker");
            }

            // Strip trailing Whisper sentence punctuation
            string trimmedPunct = text.TrimEnd('.', '?', '!', ',', ';', ':', '"', '\'').Trim();
            if (trimmedPunct != text)
            {
                text = trimmedPunct;
            }

            // Normalize compound common apps and acoustic command variants
            // Only normalize "you tube", "u tube", "utube" inside YouTube commands
            if (IsInsideYouTubeCommand(text))
            {
                if (YouTubeCommandContextRegex.IsMatch(text))
                {
                    string newText = YouTubeCommandContextRegex.Replace(text, "$1 youtube");
                    if (newText != text)
                    {
                        transformations.Add("Normalized acoustic variant to 'youtube'");
                        text = newText;
                    }
                }
                string ytReplaced = YouTubeVariantRegex.Replace(text, "youtube");
                if (ytReplaced != text)
                {
                    transformations.Add("Treated 'you tube' variant as 'youtube' inside command");
                    text = ytReplaced;
                }
            }
            text = NotepadRegex.Replace(text, "notepad");
            text = VsCodeRegex.Replace(text, "vscode");
            text = FileExplorerRegex.Replace(text, "explorer");
            text = GoogleChromeRegex.Replace(text, "chrome");

            // Strip multiple whitespace
            text = WhitespaceRegex.Replace(text, " ").Trim();
            return text;
        }

        // ── Helper: Hinglish Grammar Adapter ─────────────────────────────────
        private static string NormalizeHinglishGrammar(string text, List<string> transformations)
        {
            string t = text.Trim();

            // 1. Music / Playback Hinglish commands
            // "gaana chalao", "gaana bajao", "music chalao", "song chalao"
            if (HinglishMusicRegex.IsMatch(t))
            {
                transformations.Add("Adapted Hinglish music command to 'play music'");
                return "play music";
            }

            // 2. Open command suffix forms: "<target> kholo", "<target> open karo", "<target> chalao"
            // E.g. "chrome kholo", "calculator open karo", "spotify chalao", "notepad khol do"
            var openSuffixMatch = HinglishOpenSuffixRegex.Match(t);
            if (openSuffixMatch.Success)
            {
                string target = openSuffixMatch.Groups["target"].Value.Trim();
                if (!string.IsNullOrEmpty(target))
                {
                    transformations.Add($"Adapted Hinglish suffix command '{t}' -> 'open {target}'");
                    return $"open {target}";
                }
            }

            // 3. Open command prefix forms: "kholo <target>", "chalao <target>", "open karo <target>"
            // E.g. "kholo chrome", "chalao spotify"
            var openPrefixMatch = HinglishOpenPrefixRegex.Match(t);
            if (openPrefixMatch.Success)
            {
                string target = openPrefixMatch.Groups["target"].Value.Trim();
                if (!string.IsNullOrEmpty(target))
                {
                    transformations.Add($"Adapted Hinglish prefix command '{t}' -> 'open {target}'");
                    return $"open {target}";
                }
            }

            // 4. Close command forms: "<target> band karo", "band karo <target>"
            // E.g. "chrome band karo", "band karo notepad"
            var closeSuffixMatch = HinglishCloseSuffixRegex.Match(t);
            if (closeSuffixMatch.Success)
            {
                string target = closeSuffixMatch.Groups["target"].Value.Trim();
                if (!string.IsNullOrEmpty(target))
                {
                    transformations.Add($"Adapted Hinglish close command '{t}' -> 'close {target}'");
                    return $"close {target}";
                }
            }

            var closePrefixMatch = HinglishClosePrefixRegex.Match(t);
            if (closePrefixMatch.Success)
            {
                string target = closePrefixMatch.Groups["target"].Value.Trim();
                if (!string.IsNullOrEmpty(target))
                {
                    transformations.Add($"Adapted Hinglish close command '{t}' -> 'close {target}'");
                    return $"close {target}";
                }
            }

            // 5. Search command forms: "<query> search karo", "search karo <query>", "<query> dhoondo"
            var searchSuffixMatch = HinglishSearchSuffixRegex.Match(t);
            if (searchSuffixMatch.Success)
            {
                string query = searchSuffixMatch.Groups["query"].Value.Trim();
                if (!string.IsNullOrEmpty(query))
                {
                    transformations.Add($"Adapted Hinglish search command '{t}' -> 'search google for {query}'");
                    return $"search google for {query}";
                }
            }

            var searchPrefixMatch = HinglishSearchPrefixRegex.Match(t);
            if (searchPrefixMatch.Success)
            {
                string query = searchPrefixMatch.Groups["query"].Value.Trim();
                if (!string.IsNullOrEmpty(query))
                {
                    transformations.Add($"Adapted Hinglish search command '{t}' -> 'search google for {query}'");
                    return $"search google for {query}";
                }
            }

            return t;
        }

        // ── Helper: Command Intent Detection ─────────────────────────────────
        private static bool HasCommandIntent(string text, out string commandType, out string actionVerb, out string subject)
        {
            commandType = "Conversation";
            actionVerb = "";
            subject = "";

            if (string.IsNullOrWhiteSpace(text)) return false;

            string norm = text.Trim().ToLowerInvariant();

            // Strip polite prefixes for analysis
            string clean = PolitePrefixRegex.Replace(norm, "").Trim();

            // 1. Application Launch Framing
            var launchMatch = LaunchCommandRegex.Match(clean);
            if (launchMatch.Success)
            {
                commandType = "ApplicationLaunch";
                string rawVerb = launchMatch.Groups[1].Value.ToLowerInvariant();
                actionVerb = (rawVerb is "oh been" or "o been" or "oben" or "hope on" or "start" or "run" or "go to") ? "open" : rawVerb;
                subject = launchMatch.Groups[2].Value.Trim();
                return true;
            }

            // 2. Application Switch / Focus Framing
            var switchMatch = SwitchCommandRegex.Match(clean);
            if (switchMatch.Success)
            {
                commandType = "WindowSwitch";
                string rawVerb = switchMatch.Groups[1].Value.ToLowerInvariant();
                actionVerb = (rawVerb is "switch" or "switch over to" or "bring up") ? "switch to" : rawVerb;
                subject = switchMatch.Groups[2].Value.Trim();
                return true;
            }

            // 3. Window / App Closure Framing
            var closeMatch = CloseCommandRegex.Match(clean);
            if (closeMatch.Success)
            {
                commandType = "WindowControl";
                actionVerb = closeMatch.Groups[1].Value.ToLowerInvariant();
                subject = closeMatch.Groups[2].Value.Trim();
                return true;
            }

            // 3. Web Search Framing
            var searchMatch = SearchCommandRegex.Match(clean);
            if (searchMatch.Success)
            {
                commandType = "WebSearch";
                actionVerb = searchMatch.Groups[1].Value.ToLowerInvariant();
                subject = searchMatch.Groups[2].Value.Trim();
                return true;
            }

            // 4. Media Control Framing
            if (clean is "play" or "resume" or "pause" or "stop" or "next" or "skip" or "previous" or "play music" or "pause music")
            {
                commandType = "MediaControl";
                actionVerb = "play";
                subject = clean;
                return true;
            }

            return false;
        }

        // ── Helper: Application Name Normalization ───────────────────────────
        private readonly struct AppMatchResult
        {
            public bool WasMatched { get; init; }
            public string MatchedAppKey { get; init; }
            public string CanonicalName { get; init; }
            public string OriginalTarget { get; init; }
            public string ReplacementText { get; init; }
            public CorrectionConfidenceLevel ConfidenceLevel { get; init; }
        }

        private static AppMatchResult TryNormalizeApplicationName(string commandType, string actionVerb, string rawSubject)
        {
            if (commandType != "ApplicationLaunch" && commandType != "WindowControl" && commandType != "WindowSwitch")
            {
                return default;
            }

            string subject = rawSubject.Trim().ToLowerInvariant();
            subject = PoliteSuffixRegex.Replace(subject, "").Trim();
            subject = Regex.Replace(subject, @"^(the|my|a|an)\s+", "").Trim();

            string verb;
            if (commandType == "WindowSwitch")
            {
                verb = (actionVerb is "switch" or "switch over to" or "bring up") ? "switch to" : actionVerb;
                if (string.IsNullOrEmpty(verb))
                {
                    verb = "switch to";
                }
            }
            else if (commandType == "WindowControl")
            {
                verb = (actionVerb is "exit" or "terminate" or "kill") ? "close" : actionVerb;
                if (string.IsNullOrEmpty(verb))
                {
                    verb = "close";
                }
            }
            else
            {
                verb = (actionVerb is "start" or "run" or "go to" or "oh been" or "o been" or "oben" or "hope on") ? "open" : actionVerb;
                if (string.IsNullOrEmpty(verb))
                {
                    verb = "open";
                }
            }

            foreach (var entry in Vocabulary)
            {
                string canonicalName = entry.StandardNames[0];
                string canonicalAction = $"{verb} {canonicalName}";

                // Exact match with standard names
                foreach (var std in entry.StandardNames)
                {
                    if (subject == std)
                    {
                        return new AppMatchResult
                        {
                            WasMatched = true,
                            MatchedAppKey = entry.CanonicalKey,
                            CanonicalName = canonicalName,
                            OriginalTarget = subject,
                            ReplacementText = canonicalAction,
                            ConfidenceLevel = CorrectionConfidenceLevel.High
                        };
                    }
                }

                // High-confidence phonetic variation (e.g. "nodepad", "calculater", "calculated")
                foreach (var varName in entry.HighConfidencePhoneticVariations)
                {
                    if (subject == varName)
                    {
                        return new AppMatchResult
                        {
                            WasMatched = true,
                            MatchedAppKey = entry.CanonicalKey,
                            CanonicalName = canonicalName,
                            OriginalTarget = subject,
                            ReplacementText = canonicalAction,
                            ConfidenceLevel = CorrectionConfidenceLevel.High
                        };
                    }
                }

                // Medium-confidence phonetic variation (e.g. "grown", "crown", "room")
                // Only matched when explicitly in an application command framing!
                foreach (var medName in entry.MediumConfidencePhoneticVariations)
                {
                    if (subject == medName)
                    {
                        // Special rule for "grown" / "crown": If preceded by "open" / "launch", high similarity to "chrome"
                        CorrectionConfidenceLevel level = (medName is "grown" or "crown")
                            ? CorrectionConfidenceLevel.High
                            : CorrectionConfidenceLevel.Medium;

                        return new AppMatchResult
                        {
                            WasMatched = true,
                            MatchedAppKey = entry.CanonicalKey,
                            CanonicalName = canonicalName,
                            OriginalTarget = subject,
                            ReplacementText = canonicalAction,
                            ConfidenceLevel = level
                        };
                    }
                }

                // Aliases (e.g. "browser" -> "chrome", "text editor" -> "notepad")
                foreach (var alias in entry.Aliases)
                {
                    if (subject == alias)
                    {
                        return new AppMatchResult
                        {
                            WasMatched = true,
                            MatchedAppKey = entry.CanonicalKey,
                            CanonicalName = canonicalName,
                            OriginalTarget = subject,
                            ReplacementText = canonicalAction,
                            ConfidenceLevel = CorrectionConfidenceLevel.High
                        };
                    }
                }
            }

            return default;
        }

        // ── Helper: Acoustic Stutter Cleaning ────────────────────────────────
        private static string CleanAcousticRepetitions(string text, List<string> transformations)
        {
            var matches = StutterVerbRegex.Matches(text);
            if (matches.Count >= 2)
            {
                int lastIdx = matches[matches.Count - 1].Index;
                string candidate = text.Substring(lastIdx).Trim();
                if (candidate.Split(' ').Length >= 2)
                {
                    transformations.Add($"Deduplicated stuttered verb '{matches[matches.Count - 1].Value}'");
                    return candidate;
                }
            }
            return text;
        }

        // ── Helper: YouTube & Google Search Command Scope Detection ──────────
        private static bool IsInsideYouTubeCommand(string text)
        {
            string clean = PolitePrefixRegex.Replace(text.Trim(), "").Trim();
            clean = PoliteSuffixRegex.Replace(clean, "").Trim();
            return YouTubeCommandScopeRegex.IsMatch(clean);
        }

        private static string NormalizeChatGptCommands(string text, List<string> transformations, out string? appKey)
        {
            appKey = null;
            string t = text.Trim();

            string prefix = "";
            var prefixMatch = PolitePrefixRegex.Match(t);
            if (prefixMatch.Success)
            {
                prefix = prefixMatch.Value;
            }
            string core = PolitePrefixRegex.Replace(t, "").Trim();
            string suffix = "";
            var suffixMatch = PoliteSuffixRegex.Match(core);
            if (suffixMatch.Success)
            {
                suffix = suffixMatch.Value;
                core = PoliteSuffixRegex.Replace(core, "").Trim();
            }

            if (core is "chat gpt" or "chat g p t" or "chatgpt" or "open chatgpt" or "open chat gpt" or "open chat g p t"
                or "launch chat gpt" or "launch chatgpt" or "start chatgpt" or "start chat gpt" or "go to chatgpt" or "go to chat gpt")
            {
                appKey = "chatgpt";
                transformations.Add("Normalized ChatGPT command to 'open chatgpt'");
                return $"{prefix}open chatgpt{suffix}".Trim();
            }

            return t;
        }

        /// <summary>
        /// Matches a bare or slightly misheard app name (e.g. "not beer", "not bear", "not paid")
        /// against the application vocabulary table without altering normal conversation.
        /// </summary>
        public static bool TryMatchAppPhonetic(string bareInput, out string displayName)
        {
            displayName = string.Empty;
            if (string.IsNullOrWhiteSpace(bareInput)) return false;

            string clean = WhitespaceRegex.Replace(bareInput.Trim().ToLowerInvariant(), " ");
            clean = Regex.Replace(clean, @"^(the|my|a|an)\s+", "").Trim();

            foreach (var entry in Vocabulary)
            {
                if (entry.StandardNames.Contains(clean, StringComparer.OrdinalIgnoreCase) ||
                    entry.HighConfidencePhoneticVariations.Contains(clean, StringComparer.OrdinalIgnoreCase) ||
                    entry.MediumConfidencePhoneticVariations.Contains(clean, StringComparer.OrdinalIgnoreCase) ||
                    entry.Aliases.Contains(clean, StringComparer.OrdinalIgnoreCase))
                {
                    displayName = entry.DisplayName;
                    return true;
                }
            }

            return false;
        }
    }
}
