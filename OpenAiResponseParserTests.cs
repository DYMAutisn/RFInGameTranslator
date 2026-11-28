using System;
using System.Text;

public static class OpenAiResponseParserTests {
    static int checks;
    static byte[] B(string s) { return Encoding.UTF8.GetBytes(s); }
    static void Check(bool ok, string name) { checks++; if (!ok) throw new Exception(name); }
    static void Json(string s, bool expected, string result) { string text, error; bool ok = OpenAiResponseParser.TryParseJson(B(s), 10000, 1000, out text, out error); Check(ok == expected && (ok ? text == result && error == null : text == null && error != null), "json: " + s); }
    static void Sse(string s, bool expected, string result) { string text, error; bool ok = OpenAiResponseParser.TryParseSse(B(s), 10000, 1000, out text, out error); Check(ok == expected && (ok ? text == result && error == null : text == null && error != null), "sse: " + s); }
    public static int Main() {
        const string body = "{\"choices\":[{\"index\":0,\"message\":{\"content\":\"你好😀\"}}]}";
        Json(body, true, "你好😀");
        Json("{\"choices\":[{\"message\":{\"content\":\"hi\"},\"finish_reason\":\"stop\"}]}", true, "hi");
        Json("{\"choices\":[{\"message\":{\"content\":\"hi\"},\"finish_reason\":\"length\"}]}", false, null);
        Json("{\"choices\":[{\"message\":{\"content\":\"hi\"},\"finish_reason\":\"content_filter\"}]}", false, null);
        Json("{\"error\":{},\"choices\":[]}", false, null);
        Json(body.Substring(0, body.Length - 1), false, null);
        Json("{\"choices\":[],\"choices\":[]}", false, null);
        Json("{\"choices\":[{\"message\":{\"content\":\"\\ud800\"}}]}", false, null);
        string first = "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"你\"},\"finish_reason\":null}]}\r\n\r\n";
        string second = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"好😀\"},\"finish_reason\":null}]}\r\n\r\n";
        string end = "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\r\n\r\ndata: [DONE]\r\n\r\n";
        Sse(": comment\r\n\r\n" + first + second + end, true, "你好😀");
        Sse(first + second + end.Replace("\r\n", "\n"), true, "你好😀");
        Sse(first + end.Replace("[DONE]", "[DONE] "), false, null);
        Sse(first + end.Substring(0, end.LastIndexOf("data: [DONE]", StringComparison.Ordinal)), false, null);
        Sse(first + end.Substring(0, end.Length - 2), false, null);
        Sse(first + end.Replace("stop", "length"), false, null);
        Sse(first + end.Replace("stop", "content_filter"), false, null);
        Sse(first + "data: {\"error\":{}}\n\n", false, null);
        Sse(first + end + "data: {}\n\n", false, null);
        Sse("data: {\"choices\":[\n" + "data: {\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", true, "ok");
        string text, error;
        Check(!OpenAiResponseParser.TryParseJson(B(body), B(body).Length - 1, 1000, out text, out error), "input limit");
        Check(!OpenAiResponseParser.TryParseJson(B(body), 10000, 9, out text, out error), "utf8 output limit");
        Check(OpenAiResponseParser.TryParseJson(B(body), 10000, 10, out text, out error), "utf8 output exact limit");
        Check(!OpenAiResponseParser.TryParseSse(B(first + second + end), 10000, 9, out text, out error), "sse output limit");
        Check(!OpenAiResponseParser.TryParseJson(new byte[] { 0xff }, 100, 100, out text, out error), "invalid utf8");
        Console.WriteLine("PASS " + checks + " checks"); return 0;
    }
}
