using System;

public static class LongTextSplitterTests
{
    private static int checks;
    private static void Check(bool value, string name) { checks++; if (!value) { Console.Error.WriteLine("FAIL " + checks + ": " + name); throw new Exception(name); } }
    private static void Success(string text, int limit, int count) {
        string[] parts; Check(LongTextSplitter.TrySplit(text, limit, 100, out parts), "expected success");
        Check(String.Concat(parts) == text, "round trip"); Check(parts.Length == count, "part count");
        foreach (string part in parts) Check(part.Length <= limit, "size");
    }
    private static void Reject(string text, int limit, int count) { string[] parts; Check(!LongTextSplitter.TrySplit(text, limit, count, out parts) && parts == null, "expected rejection"); }
    public static int Main() {
        Success("hello world", 11, 1); Success("hello world", 6, 2);
        Success("abc\r\ndef", 5, 2); Success("ab. cd", 4, 2);
        Success("a\u0301 b", 3, 2); Success(new string('a', 499), 500, 1);
        Success(new string('a', 500), 500, 1); Reject(new string('a', 501), 500, 8);
        Reject("hello world", 6, 1); Reject("<b>hello</b>", 100, 3); Reject("{0} hello", 100, 3);
        Reject("hello 😀 world", 100, 3); Reject("a\ud800", 10, 3); Reject("x\u200dy", 10, 3);
        Reject("hello", 0, 3); Reject(" ", 10, 3); Reject("hello\0world", 100, 3);
        // An early preferred newline previously led into an unsplittable long word.
        string[] bounded;
        Check(LongTextSplitter.TrySplit("x\nab bbbbbbbb c", 10, 2, out bounded) && bounded.Length == 2 && String.Concat(bounded) == "x\nab bbbbbbbb c", "avoid early newline dead end");
        Check(LongTextSplitter.TrySplit("a\nb c d e f", 5, 3, out bounded) && String.Concat(bounded) == "a\nb c d e f" && bounded.Length <= 3, "respect part budget");
        Console.WriteLine("PASS " + checks + " checks"); return 0;
    }
}
