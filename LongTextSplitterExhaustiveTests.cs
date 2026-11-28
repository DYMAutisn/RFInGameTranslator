using System;
using System.Collections.Generic;
using System.Globalization;

// Standalone fake-data test: compile together with the production LongTextSplitter.cs.
public static class LongTextSplitterExhaustiveTests
{
    static long cases, successes, failures;
    static readonly char[] Alphabet = { 'a', ' ', '.', '\n', '\r', '\t', '\u0301' };

    // Forward reachability by exact number of segments, independent of the splitter's
    // backward minimum-parts calculation and its preferred-boundary ranking.
    static bool Feasible(string text, int limit, int budget)
    {
        if (String.IsNullOrWhiteSpace(text) || limit < 1 || budget < 1) return false;
        bool[] element = new bool[text.Length + 1];
        foreach (int p in StringInfo.ParseCombiningCharacters(text)) element[p] = true;
        element[text.Length] = true;
        bool[] reached = new bool[text.Length + 1]; reached[0] = true;
        for (int step = 0; step < budget; step++) {
            bool[] next = new bool[text.Length + 1];
            for (int start = 0; start < text.Length; start++) if (reached[start]) {
                for (int end = start + 1; end <= text.Length && end - start <= limit; end++) {
                    bool legal = end == text.Length || (element[end] && !(text[end - 1] == '\r' && text[end] == '\n') &&
                        (text[end - 1] == '\n' || text[end - 1] == '.' || text[end - 1] == ' ' || text[end - 1] == '\t'));
                    if (legal) next[end] = true;
                }
            }
            if (next[text.Length]) return true;
            reached = next;
        }
        return false;
    }
    static string Show(string s) { return s.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t").Replace("\u0301", "\\u0301"); }
    static void Test(string text, int limit, int budget)
    {
        cases++;
        bool expected = Feasible(text, limit, budget);
        string[] parts;
        bool actual = LongTextSplitter.TrySplit(text, limit, budget, out parts);
        string context = "text=[" + Show(text) + "] limit=" + limit + " budget=" + budget;
        if (actual != expected) throw new Exception("feasibility mismatch " + context + " expected=" + expected + " actual=" + actual);
        if (!actual) { failures++; if (parts != null) throw new Exception("rejection produced parts " + context); return; }
        successes++;
        if (parts == null || parts.Length < 1 || parts.Length > budget || String.Concat(parts) != text)
            throw new Exception("reassembly/count " + context);
        for (int i = 0; i < parts.Length; i++) {
            if (parts[i].Length == 0 || parts[i].Length > limit) throw new Exception("part length " + context);
            if (i + 1 < parts.Length && parts[i].EndsWith("\r") && parts[i + 1].StartsWith("\n"))
                throw new Exception("CRLF split " + context);
        }
    }
    static void Generate(char[] buffer, int index)
    {
        if (index == buffer.Length) {
            string s = new string(buffer);
            for (int limit = 1; limit <= 6; limit++) for (int budget = 1; budget <= 4; budget++) Test(s, limit, budget);
            return;
        }
        foreach (char c in Alphabet) { buffer[index] = c; Generate(buffer, index + 1); }
    }
    public static int Main()
    {
        try {
            for (int len = 0; len <= 6; len++) Generate(new char[len], 0);
            Console.WriteLine("PASS cases=" + cases + " accepted=" + successes + " rejected=" + failures + " alphabet=7 lengths=0..6 limits=1..6 budgets=1..4");
            return 0;
        } catch (Exception ex) { Console.Error.WriteLine("FAIL after cases=" + cases + ": " + ex.Message); return 1; }
    }
}
