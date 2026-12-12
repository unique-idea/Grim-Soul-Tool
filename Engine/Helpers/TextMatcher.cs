using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Engine.Helpers
{
    /// <summary>
    /// Fuzzy text comparison utilities for noisy OCR output (e.g. matching "PLE THICKET" to "PINE THICKET").
    /// Uses normalized Levenshtein similarity plus word-window matching for extra leading/trailing OCR noise.
    /// </summary>
    public static class TextMatcher
    {
        /// <summary>
        /// Uppercases text, replaces non-alphanumeric characters with spaces, and collapses repeated whitespace.
        /// </summary>
        public static string Normalize(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;

            string cleaned = Regex.Replace(text.ToUpperInvariant(), @"[^A-Z0-9\s]", " ");
            return Regex.Replace(cleaned, @"\s+", " ").Trim();
        }

        /// <summary>
        /// Computes standard Levenshtein edit distance between two strings.
        /// </summary>
        public static int LevenshteinDistance(string source, string target)
        {
            if (string.IsNullOrEmpty(source)) return target?.Length ?? 0;
            if (string.IsNullOrEmpty(target)) return source.Length;

            int n = source.Length;
            int m = target.Length;
            int[] prev = new int[m + 1];
            int[] curr = new int[m + 1];

            for (int j = 0; j <= m; j++)
                prev[j] = j;

            for (int i = 1; i <= n; i++)
            {
                curr[0] = i;
                char sc = source[i - 1];
                for (int j = 1; j <= m; j++)
                {
                    int cost = (sc == target[j - 1]) ? 0 : 1;
                    curr[j] = Math.Min(
                        Math.Min(prev[j] + 1, curr[j - 1] + 1),
                        prev[j - 1] + cost);
                }

                (prev, curr) = (curr, prev);
            }

            return prev[m];
        }

        /// <summary>
        /// Returns similarity score in [0.0, 1.0] between scanned OCR text and an expected target phrase.
        /// Evaluates both full-string similarity and sliding word-window similarity if extra OCR tokens exist.
        /// </summary>
        public static double CalculateSimilarity(string? scannedText, string? expectedText)
        {
            string a = Normalize(scannedText);
            string b = Normalize(expectedText);

            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
                return 0.0;

            if (a.Equals(b, StringComparison.Ordinal))
                return 1.0;

            if (a.Contains(b, StringComparison.Ordinal))
                return 1.0;

            double bestScore = ComputeDirectSimilarity(a, b);

            // Check sliding word windows if scanned text has more words than expected target (e.g. "| PLE THICKET 1")
            string[] aWords = a.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string[] bWords = b.Split(' ', StringSplitOptions.RemoveEmptyEntries);

            if (aWords.Length > bWords.Length && bWords.Length > 0)
            {
                int winSize = bWords.Length;
                for (int i = 0; i <= aWords.Length - winSize; i++)
                {
                    string window = string.Join(" ", aWords.Skip(i).Take(winSize));
                    double score = ComputeDirectSimilarity(window, b);
                    if (score > bestScore)
                        bestScore = score;
                }
            }

            return bestScore;
        }

        /// <summary>
        /// Returns true if scanned OCR text is sufficiently similar to expected text (default threshold: 0.70 = 70%).
        /// </summary>
        public static bool IsSimilar(string? scannedText, string? expectedText, double minSimilarity = 0.70)
        {
            return CalculateSimilarity(scannedText, expectedText) >= minSimilarity;
        }

        /// <summary>
        /// Returns true if scanned OCR text is similar to any of the expected target phrases,
        /// outputting the highest similarity score found.
        /// </summary>
        public static bool IsSimilarToAny(string? scannedText, IEnumerable<string> expectedTargets, out double bestScore, double minSimilarity = 0.70)
        {
            bestScore = 0.0;
            if (string.IsNullOrWhiteSpace(scannedText) || expectedTargets == null)
                return false;

            foreach (var target in expectedTargets)
            {
                double score = CalculateSimilarity(scannedText, target);
                if (score > bestScore)
                    bestScore = score;
            }

            return bestScore >= minSimilarity;
        }

        private static double ComputeDirectSimilarity(string a, string b)
        {
            int maxLen = Math.Max(a.Length, b.Length);
            if (maxLen == 0) return 1.0;

            int dist = LevenshteinDistance(a, b);
            return Math.Clamp(1.0 - ((double)dist / maxLen), 0.0, 1.0);
        }
    }
}
