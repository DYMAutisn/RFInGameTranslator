using System;
using System.Collections.Generic;
using System.Text;

// Standalone, buffered parser. Limits are UTF-8 bytes, not characters. No network I/O.
public static class OpenAiResponseParser
{
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

    // On failure text is null; error is a diagnostic, not server-provided content.
    public static bool TryParseJson(byte[] bytes, int maxInputBytes, int maxOutputBytes, out string text, out string error)
    {
        text = null; error = null;
        try {
            string json = Decode(bytes, maxInputBytes, maxOutputBytes);
            var root = Object(new JsonReader(json).Read());
            RejectError(root);
            var choices = Array(Get(root, "choices"));
            if (choices.Count != 1) throw new FormatException();
            var choice = Object(choices[0]); CheckIndex(choice);
            CheckFinish(choice, false);
            var message = Object(Get(choice, "message"));
            string result = StringValue(Get(message, "content"));
            CheckOutput(result, maxOutputBytes);
            text = result; return true;
        } catch (Exception ex) { if (!(ex is FormatException) && !(ex is ArgumentException) && !(ex is OverflowException)) throw; error = "Invalid, incomplete, rejected, or oversized response."; return false; }
    }

    public static bool TryParseSse(byte[] bytes, int maxInputBytes, int maxOutputBytes, out string text, out string error)
    {
        text = null; error = null;
        try {
            string s = Decode(bytes, maxInputBytes, maxOutputBytes);
            var output = new StringBuilder(); var data = new List<string>();
            bool done = false, finished = false, sawContent = false, pending = false;
            int pos = 0;
            while (pos < s.Length) {
                int start = pos;
                while (pos < s.Length && s[pos] != '\r' && s[pos] != '\n') pos++;
                if (pos == s.Length) throw new FormatException(); // incomplete line/frame
                string line = s.Substring(start, pos - start);
                if (s[pos++] == '\r' && pos < s.Length && s[pos] == '\n') pos++;
                if (line.Length == 0) {
                    pending = false;
                    if (data.Count == 0) continue;
                    if (done) throw new FormatException();
                    string payload = String.Join("\n", data.ToArray()); data.Clear();
                    if (payload == "[DONE]") { if (!finished || !sawContent) throw new FormatException(); done = true; continue; }
                    var root = Object(new JsonReader(payload).Read()); RejectError(root);
                    var choices = Array(Get(root, "choices"));
                    // OpenAI usage-only terminal chunk may have an empty choices array.
                    if (choices.Count == 0) { if (!finished) throw new FormatException(); continue; }
                    if (choices.Count != 1 || finished) throw new FormatException();
                    var choice = Object(choices[0]); CheckIndex(choice);
                    object deltaValue;
                    if (choice.TryGetValue("delta", out deltaValue)) {
                        var delta = Object(deltaValue); object content;
                        if (delta.TryGetValue("content", out content) && content != null) {
                            string part = StringValue(content); output.Append(part); sawContent = true;
                            CheckOutput(output.ToString(), maxOutputBytes);
                        }
                    } else throw new FormatException();
                    finished = CheckFinish(choice, true);
                } else if (line[0] != ':') {
                    pending = true;
                    int colon = line.IndexOf(':'); string field = colon < 0 ? line : line.Substring(0, colon);
                    string value = colon < 0 ? "" : line.Substring(colon + 1);
                    if (value.StartsWith(" ", StringComparison.Ordinal)) value = value.Substring(1);
                    if (field == "event" && value == "error") throw new FormatException();
                    if (field == "data") data.Add(value);
                }
            }
            if (!done || data.Count != 0 || pending) throw new FormatException();
            text = output.ToString(); return true;
        } catch (Exception ex) { if (!(ex is FormatException) && !(ex is ArgumentException) && !(ex is OverflowException)) throw; error = "Invalid, incomplete, rejected, or oversized response."; return false; }
    }

    private static string Decode(byte[] bytes, int input, int output) {
        if (bytes == null || input <= 0 || output <= 0 || bytes.Length > input) throw new FormatException();
        string value = Utf8.GetString(bytes);
        if (value.Length > 0 && value[0] == '\ufeff') value = value.Substring(1);
        return value;
    }
    private static void CheckOutput(string s, int max) { if (Utf8.GetByteCount(s) > max) throw new FormatException(); }
    private static void RejectError(Dictionary<string, object> root) { if (root.ContainsKey("error")) throw new FormatException(); }
    private static void CheckIndex(Dictionary<string, object> choice) { object v; if (choice.TryGetValue("index", out v) && (!(v is JsonNumber) || ((JsonNumber)v).Value != "0")) throw new FormatException(); }
    private static bool CheckFinish(Dictionary<string, object> choice, bool streaming) {
        object value; if (!choice.TryGetValue("finish_reason", out value) || value == null) return false;
        if (StringValue(value) != "stop") throw new FormatException(); return true;
    }
    private static object Get(Dictionary<string, object> d, string key) { object v; if (!d.TryGetValue(key, out v)) throw new FormatException(); return v; }
    private static Dictionary<string, object> Object(object v) { var d = v as Dictionary<string, object>; if (d == null) throw new FormatException(); return d; }
    private static List<object> Array(object v) { var a = v as List<object>; if (a == null) throw new FormatException(); return a; }
    private static string StringValue(object v) { var s = v as string; if (s == null) throw new FormatException(); return s; }
    private sealed class JsonNumber { public string Value; public JsonNumber(string value) { Value = value; } }

    // Strict JSON reader with duplicate-key and nesting-depth checks; no external dependencies.
    private sealed class JsonReader {
        private readonly string s; private int p;
        public JsonReader(string value) { s = value; }
        private void Ws() { while (p < s.Length && (s[p] == ' ' || s[p] == '\t' || s[p] == '\n' || s[p] == '\r')) p++; }
        private bool Eat(char c) { Ws(); if (p < s.Length && s[p] == c) { p++; return true; } return false; }
        public object Read() { object v = Value(0); Ws(); if (p != s.Length) throw new FormatException(); return v; }
        private object Value(int depth) {
            if (depth > 64) throw new FormatException(); Ws(); if (p >= s.Length) throw new FormatException();
            if (s[p] == '"') return Str();
            if (Eat('{')) { var d = new Dictionary<string, object>(StringComparer.Ordinal); if (Eat('}')) return d; do { Ws(); if (p >= s.Length || s[p] != '"') throw new FormatException(); string k = Str(); if (!Eat(':') || d.ContainsKey(k)) throw new FormatException(); d.Add(k, Value(depth + 1)); if (Eat('}')) return d; } while (Eat(',')); throw new FormatException(); }
            if (Eat('[')) { var a = new List<object>(); if (Eat(']')) return a; do { a.Add(Value(depth + 1)); if (Eat(']')) return a; } while (Eat(',')); throw new FormatException(); }
            if (Literal("true")) return true; if (Literal("false")) return false; if (Literal("null")) return null;
            int start = p; if (p < s.Length && s[p] == '-') p++;
            if (p >= s.Length) throw new FormatException();
            if (s[p] == '0') p++; else { if (s[p] < '1' || s[p] > '9') throw new FormatException(); while (p < s.Length && s[p] >= '0' && s[p] <= '9') p++; }
            if (p < s.Length && s[p] == '.') { p++; Digits(); }
            if (p < s.Length && (s[p] == 'e' || s[p] == 'E')) { p++; if (p < s.Length && (s[p] == '+' || s[p] == '-')) p++; Digits(); }
            return new JsonNumber(s.Substring(start, p - start));
        }
        private void Digits() { int start = p; while (p < s.Length && s[p] >= '0' && s[p] <= '9') p++; if (start == p) throw new FormatException(); }
        private bool Literal(string v) { if (p + v.Length > s.Length || String.CompareOrdinal(s, p, v, 0, v.Length) != 0) return false; p += v.Length; return true; }
        private int Hex() { if (p + 4 > s.Length) throw new FormatException(); int n = 0; for (int i = 0; i < 4; i++) { char c = s[p++]; int x = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1; if (x < 0) throw new FormatException(); n = n * 16 + x; } return n; }
        private string Str() {
            if (s[p++] != '"') throw new FormatException(); var b = new StringBuilder();
            while (p < s.Length) { char c = s[p++]; if (c == '"') { string result = b.ToString(); Utf8.GetByteCount(result); return result; }
                if (c < 32) throw new FormatException();
                if (c == '\\') { if (p >= s.Length) throw new FormatException(); c = s[p++]; switch (c) { case '"': case '\\': case '/': b.Append(c); break; case 'b': b.Append('\b'); break; case 'f': b.Append('\f'); break; case 'n': b.Append('\n'); break; case 'r': b.Append('\r'); break; case 't': b.Append('\t'); break; case 'u': b.Append((char)Hex()); break; default: throw new FormatException(); } } else b.Append(c);
            } throw new FormatException();
        }
    }
}
