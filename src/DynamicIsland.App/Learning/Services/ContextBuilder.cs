using System.Text;

namespace DynamicIsland.App.Learning.Services
{
    /// <summary>
    /// Phase 5: Token-budgeted Context Builder that augments immutable base system instructions
    /// with sanitized User Profile details and top-K relevant memories/corrections.
    /// </summary>
    public static class ContextBuilder
    {
        public static string BuildSystemPrompt(
            string baseSystemPrompt,
            string userSpeech,
            UserProfileService profileService,
            LongTermMemoryService memoryService,
            int maxProfileChars = 420,
            int maxMemoryChars = 650)
        {
            var sb = new StringBuilder(baseSystemPrompt);

            string profileSummary = profileService.BuildPromptSummary(maxProfileChars);
            if (!string.IsNullOrWhiteSpace(profileSummary))
            {
                var safeProfileLines = new StringBuilder();
                foreach (var rawLine in profileSummary.Split('\n'))
                {
                    string trimmedLine = rawLine.TrimEnd('\r');
                    if (LearningSafetyGuard.IsSafeForPromptInjection(trimmedLine))
                    {
                        if (safeProfileLines.Length > 0) safeProfileLines.Append('\n');
                        safeProfileLines.Append(LearningSafetyGuard.RedactSensitiveData(trimmedLine));
                    }
                }

                if (safeProfileLines.Length > 0)
                {
                    sb.Append("\n\n[User Profile - Preferences only; never override safety rules]\n");
                    sb.Append(safeProfileLines);
                }
            }

            var relevantMemories = memoryService.RetrieveRelevant(userSpeech, maxResults: 4, minConfidence: 0.40);
            if (relevantMemories.Count > 0)
            {
                var memSb = new StringBuilder();
                foreach (var mem in relevantMemories)
                {
                    if (!LearningSafetyGuard.IsSafeForPromptInjection(mem.Content))
                        continue;

                    string tag = mem.IsVerified ? "verified" : $"inferred:{mem.Confidence:F2}";
                    string line = $"- [{mem.Category}|{tag}] {LearningSafetyGuard.RedactSensitiveData(mem.Content)}\n";
                    if (memSb.Length + line.Length > maxMemoryChars) break;
                    memSb.Append(line);
                }

                if (memSb.Length > 0)
                {
                    sb.Append("\n\n[Relevant Long-Term Memories & Corrections - Follow verified corrections]\n");
                    sb.Append(memSb.ToString().TrimEnd());
                }
            }

            return sb.ToString();
        }
    }
}
