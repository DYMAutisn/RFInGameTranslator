using System;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Networking;

/// <summary>
/// Offline request construction and response parsing for cloud translation APIs.
/// No method sends a request. The caller owns and disposes the returned request.
/// Endpoint must be a trusted HTTPS URL for the provider's translation operation,
/// with no query, fragment, or embedded credentials. The caller is responsible for
/// selecting and trusting the host and for not logging requests, headers, or bodies.
/// </summary>
public static class CloudTranslation
{
    [Serializable] private sealed class AzureInput { public string Text; }
    [Serializable] private sealed class AzureTranslation { public string text; public string to; }
    [Serializable] private sealed class AzureResult { public AzureTranslation[] translations; }
    [Serializable] private sealed class AzureResults { public AzureResult[] items; }
    [Serializable] private sealed class GoogleTranslation { public string translatedText; }
    [Serializable] private sealed class GoogleData { public GoogleTranslation[] translations; }
    [Serializable] private sealed class GoogleResult { public GoogleData data; }

    /// <summary>Builds a POST for Azure Translator v3. Source may be null, empty, or auto.</summary>
    public static UnityWebRequest CreateAzureRequest(string endpoint, string key, string region,
        string source, string target, string text)
    {
        string url = ValidateEndpoint(endpoint);
        ValidateKey(key);
        if (string.IsNullOrWhiteSpace(region) || region.IndexOf('\r') >= 0 || region.IndexOf('\n') >= 0)
            throw new ArgumentException("A valid region is required.", "region");
        if (text == null) throw new ArgumentNullException("text");
        string from = MapLanguage(source, true, true);
        string to = MapLanguage(target, false, true);
        // The query consists exclusively of these fixed parameters; credentials stay in headers.
        url += "?api-version=3.0&to=" + Uri.EscapeDataString(to);
        if (from != null) url += "&from=" + Uri.EscapeDataString(from);
        string body = "[" + JsonUtility.ToJson(new AzureInput { Text = text }) + "]";
        UnityWebRequest request = CreateJsonPost(url, body);
        try {
            request.SetRequestHeader("Ocp-Apim-Subscription-Key", key);
            request.SetRequestHeader("Ocp-Apim-Subscription-Region", region);
            return request;
        } catch { request.Dispose(); throw; }
    }

    /// <summary>Builds a POST for Google Cloud Translation Basic v2. Source may be auto.</summary>
    public static UnityWebRequest CreateGoogleRequest(string endpoint, string key,
        string source, string target, string text)
    {
        string url = ValidateEndpoint(endpoint);
        ValidateKey(key);
        if (text == null) throw new ArgumentNullException("text");
        string from = MapLanguage(source, true, false);
        string to = MapLanguage(target, false, false);
        // Null source is omitted by JsonUtility on supported Unity versions; explicitly
        // construct the optional property so auto-detection does not depend on that behavior.
        string body = "{\"q\":" + JsonString(text) + ",\"target\":" + JsonString(to)
            + ",\"format\":\"text\"" + (from == null ? "" : ",\"source\":" + JsonString(from)) + "}";
        UnityWebRequest request = CreateJsonPost(url, body);
        try {
            request.SetRequestHeader("X-Goog-Api-Key", key);
            return request;
        } catch { request.Dispose(); throw; }
    }

    /// <summary>Returns the first translated text, or false for an invalid/error response.
    /// Does not expose the response body or log errors.</summary>
    public static bool TryParseAzureResponse(string json, out string translatedText)
    {
        translatedText = null;
        if (string.IsNullOrWhiteSpace(json)) return false;
        string value = json.Trim();
        if (!value.StartsWith("[", StringComparison.Ordinal) || !value.EndsWith("]", StringComparison.Ordinal)) return false;
        try {
            AzureResults result = JsonUtility.FromJson<AzureResults>("{\"items\":" + value + "}");
            if (result == null || result.items == null || result.items.Length == 0 || result.items[0] == null ||
                result.items[0].translations == null || result.items[0].translations.Length == 0 ||
                result.items[0].translations[0] == null || result.items[0].translations[0].text == null) return false;
            translatedText = result.items[0].translations[0].text;
            return true;
        } catch (ArgumentException) { return false; }
    }

    /// <summary>Parses a Basic v2 response and HTML-decodes translatedText once.</summary>
    public static bool TryParseGoogleResponse(string json, out string translatedText)
    {
        translatedText = null;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try {
            GoogleResult result = JsonUtility.FromJson<GoogleResult>(json);
            if (result == null || result.data == null || result.data.translations == null ||
                result.data.translations.Length == 0 || result.data.translations[0] == null ||
                result.data.translations[0].translatedText == null) return false;
            translatedText = WebUtility.HtmlDecode(result.data.translations[0].translatedText);
            return true;
        } catch (ArgumentException) { return false; }
    }

    private static UnityWebRequest CreateJsonPost(string url, string body)
    {
        UnityWebRequest request = new UnityWebRequest(url, "POST");
        try {
            request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body));
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json; charset=utf-8");
            // Never forward credential-bearing headers automatically to a redirect target.
            request.redirectLimit = 0;
            return request;
        } catch { request.Dispose(); throw; }
    }

    [Serializable] private sealed class JsonStringHolder { public string value; }
    private static string JsonString(string value)
    {
        string holder = JsonUtility.ToJson(new JsonStringHolder { value = value });
        // JsonUtility serializes this single field as {"value":<JSON string>}.
        int colon = holder.IndexOf(':');
        return holder.Substring(colon + 1, holder.Length - colon - 2);
    }

    private static string ValidateEndpoint(string endpoint)
    {
        Uri uri;
        if (string.IsNullOrWhiteSpace(endpoint) || !Uri.TryCreate(endpoint, UriKind.Absolute, out uri) ||
            uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) || endpoint.IndexOf('?') >= 0 || endpoint.IndexOf('#') >= 0)
            throw new ArgumentException("Endpoint must be a trusted HTTPS URL without user info, query or fragment.", "endpoint");
        return uri.AbsoluteUri;
    }

    private static void ValidateKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.IndexOf('\r') >= 0 || key.IndexOf('\n') >= 0)
            throw new ArgumentException("A valid API key is required.", "key");
    }

    // Common UI names and Chinese variants map to provider-specific language tags.
    // Other well-formed tags pass through; provider support is not verified offline.
    private static string MapLanguage(string language, bool source, bool azure)
    {
        string value = language == null ? "" : language.Trim();
        if (value.Length == 0 || value.Equals("auto", StringComparison.OrdinalIgnoreCase) || value == "自动检测") {
            if (source) return null;
            throw new ArgumentException("Target language is required.", "target");
        }
        switch (value.ToLowerInvariant()) {
            case "简体中文": case "中文": case "zh": case "zh-cn": case "zh-hans": case "zh-sg":
                return azure ? "zh-Hans" : "zh-CN";
            case "繁体中文": case "zh-tw": case "zh-hant": case "zh-hk": case "zh-mo":
                return azure ? "zh-Hant" : "zh-TW";
            case "英语": case "英文": return "en";
            case "日语": case "日文": return "ja";
            case "韩语": case "韩文": return "ko";
            case "法语": return "fr";
            case "德语": return "de";
            case "西班牙语": return "es";
            case "俄语": return "ru";
        }
        if (value.Length > 35 || !Regex.IsMatch(value, "^[A-Za-z]{2,8}(-[A-Za-z0-9]{1,8})*$"))
            throw new ArgumentException("Invalid language tag.", source ? "source" : "target");
        return value;
    }
}
