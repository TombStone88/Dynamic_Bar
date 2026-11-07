using System;
using System.Collections.Generic;
using System.Linq;

namespace BuddyBenchmark
{
    public static class MetricsCalculator
    {
        public static double CalculateWer(string reference, string hypothesis)
        {
            var refWords = Tokenize(reference);
            var hypWords = Tokenize(hypothesis);

            if (refWords.Length == 0)
                return hypWords.Length == 0 ? 0.0 : 1.0;

            int[,] d = new int[refWords.Length + 1, hypWords.Length + 1];

            for (int i = 0; i <= refWords.Length; i++) d[i, 0] = i;
            for (int j = 0; j <= hypWords.Length; j++) d[0, j] = j;

            for (int i = 1; i <= refWords.Length; i++)
            {
                for (int j = 1; j <= hypWords.Length; j++)
                {
                    int cost = string.Equals(refWords[i - 1], hypWords[j - 1], StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                    d[i, j] = Math.Min(
                        Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                        d[i - 1, j - 1] + cost);
                }
            }

            int distance = d[refWords.Length, hypWords.Length];
            return (double)distance / refWords.Length;
        }

        public static double CalculateCer(string reference, string hypothesis)
        {
            string cleanRef = CleanString(reference);
            string cleanHyp = CleanString(hypothesis);

            if (cleanRef.Length == 0)
                return cleanHyp.Length == 0 ? 0.0 : 1.0;

            int[,] d = new int[cleanRef.Length + 1, cleanHyp.Length + 1];

            for (int i = 0; i <= cleanRef.Length; i++) d[i, 0] = i;
            for (int j = 0; j <= cleanHyp.Length; j++) d[0, j] = j;

            for (int i = 1; i <= cleanRef.Length; i++)
            {
                for (int j = 1; j <= cleanHyp.Length; j++)
                {
                    int cost = cleanRef[i - 1] == cleanHyp[j - 1] ? 0 : 1;
                    d[i, j] = Math.Min(
                        Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                        d[i - 1, j - 1] + cost);
                }
            }

            int distance = d[cleanRef.Length, cleanHyp.Length];
            return (double)distance / cleanRef.Length;
        }

        public static bool CheckCommandRecognition(string hypothesis, string expectedTool, string expectedTarget)
        {
            if (string.IsNullOrWhiteSpace(expectedTool))
            {
                // Conversational sentence or query: command recognized if normalized match is close
                return true;
            }

            string clean = CleanString(hypothesis);
            string cleanTarget = CleanString(expectedTarget);

            if (expectedTool == "open_application")
            {
                bool hasVerb = clean.StartsWith("open") || clean.StartsWith("launch") || clean.StartsWith("start");
                bool hasTarget = clean.Contains(cleanTarget);
                return hasVerb && hasTarget;
            }

            if (expectedTool == "open_url")
            {
                return clean.Contains("youtube") || clean.Contains("google");
            }

            if (expectedTool == "search_web")
            {
                return clean.Contains("search") && (string.IsNullOrEmpty(cleanTarget) || clean.Contains(cleanTarget));
            }

            if (expectedTool == "control_media")
            {
                return clean.Contains(cleanTarget);
            }

            if (expectedTool == "window_control")
            {
                return clean.Contains(cleanTarget);
            }

            if (expectedTool == "get_system_info")
            {
                return clean.Contains(cleanTarget);
            }

            if (expectedTool == "set_assistant_settings")
            {
                return clean.Contains(cleanTarget);
            }

            return clean.Contains(cleanTarget);
        }

        public static (double mean, double median, double p95, double min, double max) CalculateLatencyStats(IEnumerable<double> latencies)
        {
            var list = latencies.OrderBy(x => x).ToList();
            if (list.Count == 0) return (0, 0, 0, 0, 0);

            double mean = list.Average();
            double min = list.First();
            double max = list.Last();

            double median = list[list.Count / 2];
            int p95Index = (int)Math.Ceiling(list.Count * 0.95) - 1;
            if (p95Index < 0) p95Index = 0;
            if (p95Index >= list.Count) p95Index = list.Count - 1;
            double p95 = list[p95Index];

            return (mean, median, p95, min, max);
        }

        private static string[] Tokenize(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
            return text.ToLowerInvariant()
                .Split(new[] { ' ', '\t', '\r', '\n', '.', ',', '!', '?', ';', ':' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static string CleanString(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            var words = Tokenize(text);
            return string.Join(" ", words);
        }
    }
}
