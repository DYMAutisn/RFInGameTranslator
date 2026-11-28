using System;
using System.Collections.Generic;
using System.Globalization;

// Standalone and deliberately conservative. Limits are UTF-16 code units, not tokens or bytes.
public static class LongTextSplitter
{
    public static bool TrySplit(string source, int maxUnits, int maxParts, out string[] parts)
    {
        parts = null;
        if (String.IsNullOrWhiteSpace(source) || maxUnits < 1 || maxParts < 1) return false;
        // Rich text and placeholders require a structured parser; do not guess.
        foreach (char c in source)
            if (c == '<' || c == '>' || c == '{' || c == '}' || c == '[' || c == ']' || c == '%' || c == '$' || c == '\\' || (Char.IsControl(c) && c != '\r' && c != '\n' && c != '\t')) return false;
        // Text element boundaries protect surrogate pairs and combining sequences on supported runtimes.
        int[] elements;
        try { elements = StringInfo.ParseCombiningCharacters(source); }
        catch (ArgumentException) { return false; }
        for (int i = 0; i < source.Length; i++) {
            if (Char.IsHighSurrogate(source[i])) { if (i + 1 >= source.Length || !Char.IsLowSurrogate(source[++i])) return false; }
            else if (Char.IsLowSurrogate(source[i])) return false;
        }
        // Legacy .NET grapheme segmentation is not UAX #29 complete. Refuse inputs
        // containing supplementary characters or joiners instead of splitting them.
        foreach (char c in source)
            if (Char.IsSurrogate(c) || c == '\u200d' || c == '\ufe0f' || c == '\ufe0e') return false;
        // Compute which legal boundaries can reach the end within the remaining
        // part budget. A preferred early newline must not make a later long word
        // impossible to split when a valid later boundary exists.
        var positions = new List<int>();
        var ranks = new List<int>();
        positions.Add(0); ranks.Add(0);
        for (int i = 1; i < elements.Length; i++) {
            int pos = elements[i]; char prev = source[pos - 1];
            if (prev == '\r' && source[pos] == '\n') continue;
            int rank = prev == '\n' ? 3 : (prev == '.' || prev == '!' || prev == '?' || prev == '。' || prev == '！' || prev == '？') ? 2 : (prev == ' ' || prev == '\t') ? 1 : 0;
            if (rank > 0) { positions.Add(pos); ranks.Add(rank); }
        }
        positions.Add(source.Length); ranks.Add(0);
        int n = positions.Count, impossible = Int32.MaxValue;
        int[] required = new int[n]; required[n - 1] = 0;
        for (int i = n - 2; i >= 0; i--) {
            int best = impossible;
            for (int j = i + 1; j < n && positions[j] - positions[i] <= maxUnits; j++)
                if (required[j] != impossible && required[j] < best) best = required[j];
            required[i] = best == impossible ? impossible : best + 1;
        }
        if (required[0] > maxParts) return false;
        var result = new List<string>();
        int current = 0;
        while (current < n - 1) {
            if (source.Length - positions[current] <= maxUnits) {
                result.Add(source.Substring(positions[current])); break;
            }
            int chosen = -1, rank = -1, budget = maxParts - result.Count - 1;
            for (int j = current + 1; j < n - 1 && positions[j] - positions[current] <= maxUnits; j++) {
                if (required[j] > budget) continue;
                if (ranks[j] > rank || (ranks[j] == rank && (chosen < 0 || positions[j] > positions[chosen]))) { chosen = j; rank = ranks[j]; }
            }
            if (chosen < 0) return false;
            result.Add(source.Substring(positions[current], positions[chosen] - positions[current]));
            current = chosen;
        }
        parts = result.ToArray(); return true;
    }
}
