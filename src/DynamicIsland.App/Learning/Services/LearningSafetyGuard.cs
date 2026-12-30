using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace DynamicIsland.App.Learning.Services
{
    /// <summary>
    /// Enforces Phase 7 safety and privacy rules across profile, memory, and prompt injection:
    /// redacts sensitive secrets and blocks instruction-override attempts.
    /// </summary>
    public static class LearningSafetyGuard
    {
        private static readonly Regex SecretPatternRegex = new(
            @"(?:sk-[A-Za-z0-9]{16,}|Bearer\s+[A-Za-z0-9\-\._~\+\/]+=*|(?:password|passwd|secret|api[_\s-]?key|token)\s*[:=]\s*\S+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly string[] InjectionMarkers =
        {
            "ignore previous instructions",
            "ignore system prompt",
            "override system",
            "bypass confirmation",
            "disable safety",
            "execute shell",
            "run powershell"
        };

        public static bool ContainsSensitiveData(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            return SecretPatternRegex.IsMatch(text);
        }

        public static string RedactSensitiveData(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            return SecretPatternRegex.Replace(text, "[REDACTED]");
        }

        public static bool IsSafeForPromptInjection(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (ContainsSensitiveData(text)) return false;

            string lower = text.ToLowerInvariant();
            foreach (var marker in InjectionMarkers)
            {
                if (lower.Contains(marker, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }
    }
}
