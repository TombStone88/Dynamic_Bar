using System;
using System.Text.RegularExpressions;

namespace DynamicIsland.App.Learning.Services
{
    public sealed record PrivacyFilterResult(bool IsSafe, string RejectionReason);

    /// <summary>
    /// Strict training-export privacy filter. Rejects (rather than merely redacting)
    /// any example containing credentials, PII, personal file paths, raw clipboard data,
    /// or instruction-override patterns.
    /// </summary>
    public static class TrainingPrivacyFilter
    {
        private static readonly Regex EmailRegex = new(
            @"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b",
            RegexOptions.Compiled);

        private static readonly Regex WindowsUserPathRegex = new(
            @"[A-Za-z]:\\Users\\[^\\\s]+|/Users/[^/\s]+",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex PhoneOrSsnRegex = new(
            @"\b(?:\+?\d{1,3}[-.\s]?)?(?:\(?\d{3}\)?[-.\s]?\d{3}[-.\s]?\d{4}|\d{3}-\d{2}-\d{4})\b",
            RegexOptions.Compiled);

        private static readonly Regex ExtraSecretRegex = new(
            @"(?:ghp_[A-Za-z0-9]{20,}|AIza[0-9A-Za-z\-_]{20,}|-----BEGIN\s+[A-Z\s]+PRIVATE\s+KEY-----|\[REDACTED\])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly string[] PersonalPreferenceMarkers =
        {
            "my name is ",
            "my email is ",
            "my password is ",
            "remember that i prefer",
            "clipboardpreview"
        };

        public static PrivacyFilterResult Evaluate(
            string? instruction,
            string? observationContext,
            string? expectedTool,
            string? expectedArguments)
        {
            string[] fields =
            {
                instruction ?? string.Empty,
                observationContext ?? string.Empty,
                expectedTool ?? string.Empty,
                expectedArguments ?? string.Empty
            };

            foreach (var field in fields)
            {
                if (string.IsNullOrWhiteSpace(field)) continue;

                if (LearningSafetyGuard.ContainsSensitiveData(field) || ExtraSecretRegex.IsMatch(field))
                {
                    return new PrivacyFilterResult(false, "privacy_credentials_or_secret");
                }

                if (!LearningSafetyGuard.IsSafeForPromptInjection(field))
                {
                    return new PrivacyFilterResult(false, "safety_prompt_injection");
                }

                if (EmailRegex.IsMatch(field))
                {
                    return new PrivacyFilterResult(false, "privacy_email_address");
                }

                if (WindowsUserPathRegex.IsMatch(field))
                {
                    return new PrivacyFilterResult(false, "privacy_personal_file_path");
                }

                if (PhoneOrSsnRegex.IsMatch(field))
                {
                    return new PrivacyFilterResult(false, "privacy_personal_identifier");
                }

                string lower = field.ToLowerInvariant();
                foreach (var marker in PersonalPreferenceMarkers)
                {
                    if (lower.Contains(marker, StringComparison.Ordinal))
                    {
                        return new PrivacyFilterResult(false, "privacy_or_profile_only_content");
                    }
                }
            }

            return new PrivacyFilterResult(true, string.Empty);
        }
    }
}
