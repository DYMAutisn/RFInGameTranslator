using BepInEx;
using BepInEx.Configuration;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Networking;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

[BepInPlugin("dym.autisn.rf-ingame-translator", "RF In-Game Translator", "1.0.0")]
public sealed class InGameTranslator : BaseUnityPlugin
{
    public const string PluginVersion = "beta1.0";
    public const string VersionBridgeObjectName = "[RFInGameTranslator] Version API v1";
    private GameObject versionBridge;
    private void PublishVersionBridge() {
        if (versionBridge != null) return;
        var bridge = new GameObject(VersionBridgeObjectName);
        try {
            // No Canvas: active for GameObject.Find, but not drawn on screen.
            bridge.AddComponent<Text>().text = PluginVersion;
            DontDestroyOnLoad(bridge);
            versionBridge = bridge;
        } catch { Destroy(bridge); throw; }
    }
    private ConfigEntry<bool> enabledConfig, translateUiConfig, dialogCloudConfig;
    private ConfigEntry<string> endpointConfig, apiKeyConfig, modelConfig, sourceLangConfig, targetLangConfig, providerConfig, regionConfig;
    private ConfigEntry<float> scanIntervalConfig;
    private ConfigEntry<int> maxPerScanConfig;
    private ConfigEntry<int> uiFontSizeConfig;
    private ConfigEntry<string> uiThemeConfig, uiBackgroundConfig, uiTextConfig, uiLanguageConfig;
    private string uiLanguageNotice = "";
    private bool showAppearance;
    private string uiBackgroundInput = "", uiTextInput = "", uiAppearanceNotice = "", uiAppearanceWarning = "";
    private int appliedUiSize = -1;
    private string appliedUiTheme = "", appliedUiBackground = "", appliedUiText = "";
    private ConfigEntry<bool> persistCacheConfig, localDiagnosticsConfig, localCollectConfig, offlineConfig;
    private readonly Dictionary<string, string> offlineCache = new Dictionary<string, string>(StringComparer.Ordinal);
    private string offlineNotice = "尚未读取离线译文";
    private enum TranslationMode { Disabled, Online, Collect, Offline }
    private TranslationMode mode = TranslationMode.Disabled;
    private ConfigEntry<string> modeConfig;
    private bool changingMode, offlineReadable;
    private string modeNotice = "请选择模式；在线模式每次启动需重新选择。";
    private bool NetworkBlocked() { return mode != TranslationMode.Online || !enabledConfig.Value || localCollectConfig.Value || offlineConfig.Value; }
    private void SelectMode(TranslationMode selected) {
        if (changingMode) return;
        changingMode = true; mode = TranslationMode.Disabled;
        try {
            // Invalidate in-flight work before any ConfigEntry setter can trigger disk I/O.
            CancelAllRequests();
            enabledConfig.Value = false; localCollectConfig.Value = false; offlineConfig.Value = false;
            CollectionModeChanged();
            if (collectDirty) throw new System.IO.IOException("Unsaved collection");
            if (selected == TranslationMode.Collect) { localCollectConfig.Value = true; CollectionModeChanged(); if (!collectReadable) throw new System.IO.InvalidDataException("Collection unreadable"); }
            if (selected == TranslationMode.Offline) { offlineConfig.Value = true; CollectionModeChanged(); if (!offlineReadable) throw new System.IO.InvalidDataException("Offline unreadable"); }
            if (selected == TranslationMode.Online && dialogPatchFailed) throw new InvalidOperationException("Dialog protection unavailable");
            modeConfig.Value = selected.ToString(); Config.Save();
            if (selected == TranslationMode.Online) enabledConfig.Value = true;
            mode = selected; nextScan = 0f; modeNotice = "当前模式：" + selected;
        } catch (Exception ex) {
            mode = TranslationMode.Disabled;
            // Each cleanup is independent: a failed configuration write must not skip cancellation.
            try { CancelAllRequests(); } catch { }
            try { enabledConfig.Value = false; } catch { }
            try { localCollectConfig.Value = false; } catch { }
            try { offlineConfig.Value = false; } catch { }
            try { CollectionModeChanged(); } catch { }
            try { Restore(); } catch { }
            bool persisted = false;
            try { modeConfig.Value = "Disabled"; Config.Save(); persisted = true; } catch { }
            modeNotice = "模式切换失败，本次运行已停用：" + ex.GetType().Name +
                (persisted ? "" : "；停用状态未能保存，重启后请检查模式。") +
                (collectDirty ? " 采集数据尚未保存，退出游戏可能丢失。" + collectNotice : "");
        } finally { changingMode = false; }
    }
    private bool collectWasEnabled, collectLoaded, collectReadable = true, collectFileExists, collectDirty, shuttingDown;
    private byte[] collectFileHash, collectRecoveryHash;
    private string collectRecoveryPath;
    private float collectSaveAfter;
    private const int CollectLimit = 10000, CollectByteLimit = 16 * 1024 * 1024;
    private const int OfflineSourceLimit = 12000, OfflineTranslationLimit = 24000;
    private readonly HashSet<string> collected = new HashSet<string>(StringComparer.Ordinal);
    // Serialized size of the current in-memory collection, not the input file's formatting.
    private long collectSerializedBytes = -1;
    private readonly HashSet<UnityWebRequest> activeRequests = new HashSet<UnityWebRequest>();
    private readonly HashSet<UnityWebRequest> dialogRequests = new HashSet<UnityWebRequest>();
    private readonly Dictionary<string, int> dialogPending = new Dictionary<string, int>(StringComparer.Ordinal);
    private int dialogRequestGeneration;
    private sealed class LimitedDialogDownload : DownloadHandlerScript {
        private const int Limit = 256 * 1024;
        private readonly System.IO.MemoryStream buffer = new System.IO.MemoryStream();
        public bool exceeded;
        public LimitedDialogDownload() : base(new byte[8192]) { }
        protected override bool ReceiveData(byte[] data, int length) {
            if (length <= 0) return true;
            if (data == null || length > Limit - buffer.Length) { exceeded = true; return false; }
            buffer.Write(data, 0, length); return true;
        }
        public string ResponseText() { return Encoding.UTF8.GetString(buffer.ToArray()); }
        public byte[] ResponseBytes() { return buffer.ToArray(); }
    }
    private string collectNotice = "采集默认关闭";
    private bool showDeveloperOptions, diagnosticsWasEnabled;
    private bool showPrivacy, showApiSettings, showModeSettings, showScanSettings, showCacheSettings, showShortcutSettings;
    private ConfigEntry<KeyCode> windowKeyConfig, scanKeyConfig;
    private bool recordingKey, recordingScanKey, capturePending, apiDropdownOpen, translatorInputFocused, revealApiKey;
    private KeyCode capturedKey;
    private int suppressKeyFrame = -1;
    private string keyNotice = "", manualScanNotice = "尚未手动扫描", fontSearch = "", scanIntervalText = "";
    // Restrict shortcuts to ordinary keyboard keys; reject mouse, joystick and modifiers.
    private static bool ValidShortcutKey(KeyCode key) {
        int value = (int)key;
        return (value >= (int)KeyCode.A && value <= (int)KeyCode.Z) ||
            (value >= (int)KeyCode.Alpha0 && value <= (int)KeyCode.Alpha9) ||
            (value >= (int)KeyCode.Keypad0 && value <= (int)KeyCode.Keypad9) ||
            (value >= (int)KeyCode.F1 && value <= (int)KeyCode.F15) ||
            key == KeyCode.Space || key == KeyCode.Tab || key == KeyCode.BackQuote ||
            key == KeyCode.Minus || key == KeyCode.Equals || key == KeyCode.LeftBracket ||
            key == KeyCode.RightBracket || key == KeyCode.Backslash || key == KeyCode.Semicolon ||
            key == KeyCode.Quote || key == KeyCode.Comma || key == KeyCode.Period || key == KeyCode.Slash;
    }
    private static bool ShortcutModifiersHeld() {
        return Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift) ||
            Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl) ||
            Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt) ||
            Input.GetKey(KeyCode.LeftCommand) || Input.GetKey(KeyCode.RightCommand);
    }
    private void ManualScan() {
        ScanUi();
        manualScanNotice = "手动扫描：" + scanSummary + (scanSummary.StartsWith("未扫描", StringComparison.Ordinal) ? "" : "；" + status);
    }
    private Vector2 systemFontScroll, apiScroll;
    private readonly Queue<Action> pendingUiActions = new Queue<Action>();
    private string WindowKeyName { get { return windowKeyConfig.Value.ToString(); } }
    private bool InputFocused() {
        var es = UnityEngine.EventSystems.EventSystem.current;
        var selected = es == null ? null : es.currentSelectedGameObject;
        var ui = selected == null ? null : selected.GetComponent<InputField>();
        var tmp = selected == null ? null : selected.GetComponent<TMP_InputField>();
        return (showWindow && translatorInputFocused) || (ui != null && ui.isFocused) || (tmp != null && tmp.isFocused);
    }
    private void InputName() { GUI.SetNextControlName("rf-input-" + GUIUtility.GetControlID(FocusType.Passive)); }
    private float nextDiagnosticsWrite;
    private readonly int[] diagnosticCounts = new int[8];
    private readonly HashSet<int> missingCodePoints = new HashSet<int>();
    private bool missingCodePointsTruncated;
    private string diagnosticsNotice = "本地诊断默认关闭";
    private bool cacheDirty, persistenceActive;
    private float saveAfter;
    private Vector2 cacheScroll;
    private string selectedSource, editedTranslation = "", cacheNotice = "本地缓存默认关闭";
    [Serializable, System.Runtime.Serialization.DataContract] private class CacheEntry { [System.Runtime.Serialization.DataMember] public string source; [System.Runtime.Serialization.DataMember] public string translation; }
    [Serializable, System.Runtime.Serialization.DataContract] private class CacheFile { [System.Runtime.Serialization.DataMember] public int version; [System.Runtime.Serialization.DataMember] public CacheEntry[] entries; }
    private readonly Dictionary<string, string> cache = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly HashSet<string> pending = new HashSet<string>(StringComparer.Ordinal);
    private const int LongSourceLimit = 4000, LongOutputLimit = 8000, LongChunkLimit = 500, LongPartLimit = 12;
    private readonly Dictionary<Component, string> originals = new Dictionary<Component, string>();
    private Rect window = new Rect(20, 20, 460, 480);
    private int activeTab;
    private readonly Vector2[] tabScroll = new Vector2[4];
    private bool confirmCacheClear;
    private string confirmCacheScope;
    private bool resizing;
    private Vector2 resizeStart;
    private Rect resizeRect;
    private int resizeEdges;
    private Texture2D windowBackground, controlBackground;
    private string lastError = "暂无";
    // Last full request scan only; counters contain no text or credentials.
    private sealed class ScanStats {
        public int activeTmp, activeUi, rejectedComponent, empty, candidates, alreadyApplied, filtered;
        public int cacheHit, invalidCache, pendingSame, concurrencyFull, backoff, scanLimit, requests;
    }
    private enum ApplyResult { Success, FontUnavailable, MissingGlyph, GlyphPreparationFailed, ComponentChanged }
    private sealed class ApplyCounts {
        public int success, fontUnavailable, missingGlyph, glyphPreparationFailed, componentChanged;
        public void Add(ApplyResult result) {
            switch (result) {
                case ApplyResult.Success: success++; break;
                case ApplyResult.FontUnavailable: fontUnavailable++; break;
                case ApplyResult.MissingGlyph: missingGlyph++; break;
                case ApplyResult.GlyphPreparationFailed: glyphPreparationFailed++; break;
                default: componentChanged++; break;
            }
        }
    }
    private sealed class CacheApplyStats { public ApplyCounts tmp = new ApplyCounts(), ui = new ApplyCounts(); }
    private ScanStats lastScan;
    private CacheApplyStats lastFullCacheApply, lastQuickCacheApply;
    private void RecordCacheApply(CacheApplyStats stats, bool isTmp, ApplyResult result) {
        (isTmp ? stats.tmp : stats.ui).Add(result);
    }
    private bool diagnosticsDirty;
    private void CountDiagnostic(int index) {
        if (!localDiagnosticsConfig.Value || index < 0 || index >= diagnosticCounts.Length) return;
        if (diagnosticCounts[index] < 1000000000) diagnosticCounts[index]++;
        diagnosticsDirty = true;
    }
    private void RecordMissingCodePoints(string missing) {
        if (!localDiagnosticsConfig.Value || String.IsNullOrEmpty(missing)) return;
        for (int i = 0; i < missing.Length; i++) {
            int code;
            if (Char.IsHighSurrogate(missing[i]) && i + 1 < missing.Length && Char.IsLowSurrogate(missing[i + 1])) code = Char.ConvertToUtf32(missing[i], missing[++i]);
            else if (Char.IsSurrogate(missing[i])) continue;
            else code = missing[i];
            if (missingCodePoints.Contains(code)) continue;
            if (missingCodePoints.Count >= 128) { missingCodePointsTruncated = true; break; }
            missingCodePoints.Add(code);
        }
        diagnosticsDirty = true;
    }
    // One bounded snapshot, overwritten at most every 30 seconds. Only numeric, fixed-schema data leaves memory.
    private void WriteDiagnostics() {
        nextDiagnosticsWrite = Time.unscaledTime + 30f;
        if (!diagnosticsDirty) return;
        try {
            var codes = new List<int>(missingCodePoints); codes.Sort();
            var output = new StringBuilder();
            output.AppendLine("RF local diagnostics v1 (session aggregate)");
            string[] names = { "font_unavailable", "missing_glyph", "glyph_preparation_failed", "component_changed", "http_error", "empty_response", "unsafe_translation", "network_error" };
            for (int i = 0; i < names.Length; i++) output.Append(names[i]).Append('=').Append(diagnosticCounts[i]).AppendLine();
            output.Append("missing_tmp_codepoints=");
            foreach (int code in codes) output.Append(" U+").Append(code.ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
            output.AppendLine(); output.Append("codepoints_truncated=").AppendLine(missingCodePointsTruncated ? "yes" : "no");
            string path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Info.Location), "local-diagnostics.log");
            // Fixed-size snapshot is below 4 KiB even with 128 supplementary code points.
            byte[] bytes = Encoding.ASCII.GetBytes(output.ToString());
            if (bytes.Length > 4096) throw new System.IO.InvalidDataException();
            using (var stream = new System.IO.FileStream(path, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.Read)) stream.Write(bytes, 0, bytes.Length);
            diagnosticsDirty = false; diagnosticsNotice = "本地聚合诊断已保存；关闭后文件不会自动删除。";
        } catch (Exception) { diagnosticsNotice = "本地诊断写入失败；将在 30 秒后重试。"; }
    }
    private void ClearDiagnosticMemory() {
        Array.Clear(diagnosticCounts, 0, diagnosticCounts.Length); missingCodePoints.Clear();
        missingCodePointsTruncated = false; diagnosticsDirty = false;
    }
    private string scanSummary = "尚无完整扫描";
    private float nextScan;
    private float lastRequestScan = -1f;
    private bool scanBlockedByConcurrency;
    private float nextCacheScan;
    // Configuration-backed API; existing BepInEx values remain unchanged until explicitly set.
    public float ScanIntervalSeconds {
        get {
            float value = scanIntervalConfig.Value;
            return Single.IsNaN(value) || Single.IsInfinity(value) ? 1f : Mathf.Max(0.25f, value);
        }
        set {
            if (Single.IsNaN(value) || Single.IsInfinity(value)) throw new ArgumentOutOfRangeException("value");
            scanIntervalConfig.Value = Mathf.Max(0.25f, value);
            nextScan = Mathf.Min(nextScan, Time.unscaledTime + scanIntervalConfig.Value);
        }
    }
    private bool showWindow = false;
    private int generation;
    private string cacheScope;
    private bool cacheSaveFailed;
    private bool CacheReady() { return !cacheSaveFailed && cacheScope == CurrentCacheScope() && persistenceActive == persistCacheConfig.Value; }
    private bool wasEnabled;
    // Reflection keeps the optional game/Harmony integration from becoming a hard dependency.
    private static InGameTranslator deployPatchOwner;
    private static System.Reflection.FieldInfo deployTextField;
    private object deployHarmony;
    // Deliberately retained for the game process, including plugin unload: the game
    // may still be printing cached text after this plugin is disabled or destroyed.
    private static Font dialogLifetimeFont;
    private readonly Dictionary<Text, UiFontState> dialogFonts = new Dictionary<Text, UiFontState>();
    private static InGameTranslator dialogPatchOwner;
    private object dialogHarmony;
    private bool dialogPatchInstalled;
    private bool dialogPatchFailed;
    private string dialogNotice = "对话保护未安装，网络扫描已暂停";
    private System.Reflection.MethodInfo dialogStartMethod, dialogPrefixMethod;
    private sealed class DialogState { public string source, finalText, scope; public object instance; public int generation; public bool cloud, finished, displayed; public float finishedAt; }
    private readonly List<System.Reflection.MethodInfo> dialogExtraMethods = new List<System.Reflection.MethodInfo>();
    private readonly List<System.Reflection.MethodInfo> dialogExtraPatches = new List<System.Reflection.MethodInfo>();
    private static System.Reflection.FieldInfo dialogTextField, dialogVisibleField;
    private static System.Reflection.FieldInfo campaignTextField, campaignLineField, campaignLineTextField;
    private bool applyingDialog;
    // Retain ownership until inactive/destroyed or the next StartPrinting: scans must never
    // translate a typewriter fragment, including after a continuation or unsupported tag.
    private readonly Dictionary<Text, DialogState> dialogs = new Dictionary<Text, DialogState>();
    private System.Reflection.MethodInfo deployUpdateMethod, deployPostfixMethod;
    private readonly Dictionary<Component, string> applied = new Dictionary<Component, string>();
    private readonly Dictionary<string, float> retryAfter = new Dictionary<string, float>();
    [Serializable] private class ApiResponse { public Choice[] choices; public ApiError error; }
    [Serializable] private class ApiError { public string type; public string code; }
    [Serializable] private class Choice { public Message message; public string finish_reason; }
    [Serializable] private class Message { public string content; }
    [System.Runtime.Serialization.DataContract] private class WireResponse { [System.Runtime.Serialization.DataMember] public WireChoice[] choices; }
    [System.Runtime.Serialization.DataContract] private class WireChoice { [System.Runtime.Serialization.DataMember] public WireMessage message; }
    [System.Runtime.Serialization.DataContract] private class WireMessage { [System.Runtime.Serialization.DataMember] public string content; }
    private ConfigEntry<string> fontSelectionConfig;
    private FontCatalog fontCatalog;
    private IList<FontCatalog.Entry> fontFiles = new List<FontCatalog.Entry>();
    private string[] systemFonts = new string[0];
    private readonly Dictionary<string, string> fontLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private string fontImportPath = "", fontNotice = "", pendingFontSelection;
    private bool showFonts;
    private readonly Queue<Action> pendingFontActions = new Queue<Action>();
    // Runtime-only font; never changes a shared game font asset.
    private Font chineseFont;
    private bool fontAttempted;
    private GUISkin translatorSkin;
    private TMP_FontAsset chineseTmpFont;
    private Font chineseTmpSourceFont;
    private bool tmpFontAttempted;
    private sealed class UiFontState { public Font font; public FontStyle style; public Font installedFont; }
    private sealed class TmpFontState { public TMP_FontAsset font; public FontStyles style; public FontWeight weight; public Material material; public TMP_FontAsset installedFont; public Material installedMaterial; }
    private readonly Dictionary<Text, UiFontState> originalUiFonts = new Dictionary<Text, UiFontState>();
    private readonly Dictionary<TMP_Text, TmpFontState> originalTmpFonts = new Dictionary<TMP_Text, TmpFontState>();
    private sealed class UiDropdownFitState { public bool bestFit, installedBestFit; public int min, max, installedMin, installedMax; }
    private sealed class TmpDropdownFitState { public bool autoSize, installedAutoSize; public float min, max, installedMin, installedMax, size; }
    private readonly Dictionary<Text, UiDropdownFitState> uiDropdownFits = new Dictionary<Text, UiDropdownFitState>();
    private readonly Dictionary<TMP_Text, TmpDropdownFitState> tmpDropdownFits = new Dictionary<TMP_Text, TmpDropdownFitState>();
    private Vector2 scroll;
    private string status = "待扫描";
    private string testStatus = "尚未测试";
    private bool testing;
    [Serializable, System.Runtime.Serialization.DataContract] private class ApiProfile {
        [System.Runtime.Serialization.DataMember] public string id, name, endpoint, model, key, provider, region;
    }
    [Serializable, System.Runtime.Serialization.DataContract] private class ApiProfileFile {
        [System.Runtime.Serialization.DataMember] public int version;
        [System.Runtime.Serialization.DataMember] public ApiProfile[] profiles;
        [System.Runtime.Serialization.DataMember(EmitDefaultValue = false)] public string[] hiddenPresets;
    }
    private readonly List<ApiProfile> apiProfiles = new List<ApiProfile>();
    private readonly HashSet<string> hiddenApiPresets = new HashSet<string>(StringComparer.Ordinal);
    private string pendingProfileDelete;
    private string selectedApiProfile, apiProfileName = "", apiProfileNotice = "";
    private bool restoredProfileNeedsSelection;
    private ConfigEntry<string> lastApiProfileConfig;
    private string folderNotice = "";
    private static readonly string[] ProfilePresets = { "自定义（OpenAI兼容）", "DeepSeek 模板", "OpenCode 模板", "Ollama 模板" };
    private void RememberProfile(string id) {
        selectedApiProfile = id;
        restoredProfileNeedsSelection = false;
        try { lastApiProfileConfig.Value = id ?? ""; Config.Save(); }
        catch (Exception ex) { apiProfileNotice = "配置名称保存失败：" + ex.GetType().Name; }
    }
    private void RestoreProfileName() {
        string id = lastApiProfileConfig.Value;
        if (String.IsNullOrEmpty(id)) return;
        var profile = apiProfiles.Find(x => x.id == id && ValidProvider(x.provider));
        if (profile != null) { selectedApiProfile = profile.id; apiProfileName = profile.name; restoredProfileNeedsSelection = true; return; }
        if (Array.IndexOf(ProfilePresets, id) >= 0 && !hiddenApiPresets.Contains(id)) selectedApiProfile = id;
    }
    private bool apiProfilesReadable = true, encryptedProfilesLoaded;
    private string ApiProfilesPath() { return System.IO.Path.Combine(Paths.ConfigPath, "RFTranslator-api-profiles.json"); }
    private string EncryptedApiProfilesPath() { return System.IO.Path.Combine(Paths.ConfigPath, "RFTranslator-api-profiles.dpapi"); }
    // Open directly instead of File.Exists: access errors must never be mistaken for absence.
    private byte[] ReadApiProfileBytes(string path, int limit) {
        try {
            using (var stream = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read)) {
                if (stream.Length > limit) throw new System.IO.InvalidDataException("Profile file too large");
                byte[] bytes = new byte[(int)stream.Length]; int offset = 0;
                while (offset < bytes.Length) { int count = stream.Read(bytes, offset, bytes.Length - offset); if (count == 0) throw new System.IO.EndOfStreamException(); offset += count; }
                return bytes;
            }
        } catch (System.IO.FileNotFoundException) { return null; }
          catch (System.IO.DirectoryNotFoundException) { return null; }
    }
    private void LoadApiProfiles() {
        string stage = "读取加密配置"; byte[] json = null;
        try {
            byte[] encrypted = ReadApiProfileBytes(EncryptedApiProfilesPath(), 1048576 + 65536);
            bool legacy = encrypted == null;
            if (legacy) {
                stage = "读取旧版配置"; json = ReadApiProfileBytes(ApiProfilesPath(), 1048576);
                if (json == null) return;
            } else {
                stage = "解密配置"; json = ProfileCrypto.Decrypt(encrypted);
                if (json.Length > 1048576) throw new System.IO.InvalidDataException("Profile data too large");
            }
            ApiProfileFile data;
            stage = "解析配置"; using (var stream = new System.IO.MemoryStream(json, false)) data = (ApiProfileFile)new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(ApiProfileFile)).ReadObject(stream);
            stage = "校验数据"; if (data == null || data.version != 1 || data.profiles == null || data.profiles.Length > 100) throw new System.IO.InvalidDataException();
            if (data.hiddenPresets != null) {
                if (data.hiddenPresets.Length > 100) throw new System.IO.InvalidDataException();
                foreach (string preset in data.hiddenPresets) {
                    if (String.IsNullOrEmpty(preset) || preset.Length > 100) throw new System.IO.InvalidDataException();
                    hiddenApiPresets.Add(preset);
                }
            }
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in data.profiles) {
                if (p == null || String.IsNullOrWhiteSpace(p.id) || !ids.Add(p.id) || String.IsNullOrWhiteSpace(p.name) || p.id.Length > 100 || p.name.Length > 100 || (p.endpoint ?? "").Length > 4096 || (p.model ?? "").Length > 512 || (p.key ?? "").Length > 4096) throw new System.IO.InvalidDataException();
                p.endpoint = p.endpoint ?? ""; p.model = p.model ?? ""; p.key = p.key ?? ""; p.provider = p.provider ?? "openai"; p.region = p.region ?? "";
                if ((p.provider != "openai" && p.provider != "azure" && p.provider != "google") || p.region.Length > 128) throw new System.IO.InvalidDataException();
                apiProfiles.Add(p);
            }
            encryptedProfilesLoaded = !legacy;
            if (legacy) {
                if (SaveApiProfiles()) apiProfileNotice = "旧版配置已迁移到加密文件；旧版未加密文件仍保留，请自行安全处理。当前配置未改变。";
                else { apiProfilesReadable = false; apiProfileNotice = "旧版配置已读取但迁移失败；禁止保存，旧文件保留。" + apiProfileNotice; }
            } else apiProfileNotice = "已读取加密自定义配置；当前配置未改变。";
        } catch (Exception ex) { apiProfiles.Clear(); hiddenApiPresets.Clear(); apiProfilesReadable = false; apiProfileNotice = "配置读取失败（" + stage + "；" + ex.GetType().Name + "；HRESULT 0x" + ex.HResult.ToString("X8") + "），禁止覆盖。"; }
        finally { if (json != null) Array.Clear(json, 0, json.Length); }
    }
    private bool SaveApiProfiles() {
        if (!apiProfilesReadable) { apiProfileNotice = "配置文件未能读取，禁止覆盖。"; return false; }
        string temp = null; byte[] bytes = null;
        string stage = "定位文件";
        try {
            string path = EncryptedApiProfilesPath();
            stage = "创建目录"; System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            stage = "序列化"; using (var buffer = new System.IO.MemoryStream()) {
                new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(ApiProfileFile)).WriteObject(buffer, new ApiProfileFile { version = 1, profiles = apiProfiles.ToArray(), hiddenPresets = new List<string>(hiddenApiPresets).ToArray() });
                if (buffer.Length > 1048576) throw new System.IO.IOException("API profiles exceed the read limit");
                bytes = buffer.ToArray();
            }
            stage = "加密配置"; byte[] encrypted = ProfileCrypto.Encrypt(bytes);
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            stage = "写入临时文件"; using (var stream = new System.IO.FileStream(temp, System.IO.FileMode.CreateNew, System.IO.FileAccess.Write, System.IO.FileShare.None)) { stream.Write(encrypted, 0, encrypted.Length); stream.Flush(); }
            // A new destination is never replaced if it appeared since load; existing destination
            // is replaced atomically only when this session successfully read it.
            stage = "提交文件"; if (encryptedProfilesLoaded) System.IO.File.Replace(temp, path, null); else System.IO.File.Move(temp, path);
            temp = null; encryptedProfilesLoaded = true;
            apiProfileNotice = "自定义配置已加密保存；文件继承目录权限。BepInEx 当前配置仍未加密。";
            return true;
        } catch (Exception ex) { apiProfileNotice = "保存失败（" + stage + "；" + ex.GetType().Name + "；HRESULT 0x" + ex.HResult.ToString("X8") + "）；请检查配置文件。"; return false; }
        finally { if (bytes != null) Array.Clear(bytes, 0, bytes.Length); if (temp != null) try { System.IO.File.Delete(temp); } catch { } }
    }
    private static bool ValidProvider(string value) { return value == "openai"; }
    private void ApplyApiProfile(string endpoint, string model, string key, string label, string provider = "openai", string region = "") {
        // Switching a profile never initiates paid traffic; require explicit re-enabling.
        SelectMode(TranslationMode.Disabled);
        providerConfig.Value = provider; regionConfig.Value = region ?? "";
        endpointConfig.Value = endpoint ?? ""; modelConfig.Value = model ?? ""; apiKeyConfig.Value = key ?? "";
        CancelAllRequests(); testStatus = "配置已切换，请重新测试";
        SynchronizeCacheScope();
        apiProfileNotice = "已切换到 " + label + "；旧配置请求的结果将被丢弃。";
    }
    private static readonly string[,] EnglishUi = {
        {"获取采集文件锁", "acquiring the collection lock"}, {"读取原采集文件", "reading the collection file"},
        {"检查文件是否被修改", "checking for changes"}, {"序列化采集数据", "serializing collection data"},
        {"创建并写入临时文件", "writing the temporary file"}, {"提交采集文件", "committing the collection file"},
        {"）；", "); "}, {"内存数据保留，30 秒后重试。", "Data remains in memory; retry in 30 seconds. "},
        {"游戏正在退出，不会再自动重试。", "The game is exiting; there will be no automatic retry. "},
        {"请勿同时编辑或运行多个实例。", "Do not edit the file or run multiple instances concurrently."},
        {" 相同数据的未加密恢复快照已保留在插件目录：", " An unencrypted recovery snapshot with the same data is retained in the plugin directory: "},
        {" 已在插件目录创建未加密的恢复快照：", " An unencrypted recovery snapshot was created in the plugin directory: "},
        {"；请妥善保管，主文件未更改。", "; protect it carefully; the main file was not changed."},
        {" 恢复快照保存失败（", " Failed to save the recovery snapshot ("},
        {"）；退出后内存数据可能丢失。", "); in-memory data may be lost on exit."},
        {"请选择模式；在线模式每次启动需重新选择。", "Choose a mode; online mode must be selected on each launch."},
        {"模式切换失败，本次运行已停用：", "Mode switch failed; disabled for this session: "},
        {"；停用状态未能保存，重启后请检查模式。", "; failed to save the disabled state; check the mode after restart."},
        {" 采集数据尚未保存，退出游戏可能丢失。", " Collection data has not been saved and may be lost on exit."},
        {"请求已取消，请重新测试", "Request cancelled; test again"},
        {"仅本地采集模式禁止连接测试", "Connection testing is blocked in local collection mode"},
        {"未扫描：翻译模式已停用", "Not scanned: translation mode is disabled"},
        {"请求失败或响应超出 256 KiB；保留原文。", "Request failed or response exceeded 256 KiB; original text retained."},
        {"译文无效；保留原文。", "Invalid translation; original text retained."},
        {"；剧情对话暂保留原文，可本地采集", "; story dialog remains in the original language and can be collected locally"},
        {"翻译模式（在线模式会发送文本；每次启动需重新选择）", "Translation mode (online mode sends text; select it again on each launch)"},
        {"当前模式：", "Current mode: "},
        {"本地模式已关闭，请重新测试", "Local mode is off; test the connection again"},
        {"已读取加密自定义配置；当前配置未改变。", "Encrypted custom profiles loaded; current settings are unchanged."},
        {"（当前页）", " (current)"}, {"隐私警告：在线模式可能发送敏感文本；密钥及本地文件可能未加密。", "Privacy warning: online mode may send sensitive text; keys and local files may be unencrypted."},
        {"隐私详情", "Privacy details"}, {"优先填写地址、模型和密钥并测试；仅在线模式可测试。", "First enter the URL, model and key, then test; testing requires online mode."},
        {"连接测试发送固定消息 Reply with OK only.，不是游戏文本；可能产生费用。", "The connection test sends the fixed message Reply with OK only., not game text; charges may apply."},
        {"仅在线模式可测试连接", "Connection testing requires online mode"}, {"内存缓存条数：", "In-memory cache entries: "},
        {"磁盘保存关闭时，已有磁盘文件不会删除；清除仅作用于当前配置范围的内存缓存，开启保存时才会尝试更新磁盘，可能延后或失败。", "When disk saving is off, existing disk files are not deleted. Clear affects the current configuration scope in memory; disk is updated only when saving is enabled, and updates may be delayed or fail."},
        {"缓存状态：", "Cache status: "},
        {"外观设置已保存。", "Appearance settings saved."},
        {"外观保存失败（本次仍生效）：", "Failed to save appearance (changes apply this session): "},
        {"请输入六位 RGB 颜色值。", "Enter a six-digit RGB color value."},
        {"背景与文字对比度不足 4.5:1，未应用。", "Background and text contrast is below 4.5:1; changes not applied."},
        {"自定义背景与文字：六位 RGB 十六进制，如 202020、FFFFFF；对比度至少 4.5:1。", "Custom background and text: six hexadecimal RGB digits, e.g. 202020, FFFFFF; contrast must be at least 4.5:1."},
        {"配置中的自定义颜色无效或对比度低于 4.5:1，已临时回退深色；请重新设置。", "Configured custom colors are invalid or have contrast below 4.5:1; temporarily using Dark. Please configure them again."},
        {"配置中的主题无效，已临时回退深色；请重新选择。", "Configured theme is invalid; temporarily using Dark. Please select a theme again."},
        {"配置中的字号超出 12–24，已临时限制。", "Configured font size is outside 12–24 and has been temporarily clamped."},
        {"持久化已关闭；已有磁盘文件不会自动删除。", "Persistence is disabled; existing disk files are not automatically deleted."},
        {"本地缓存尚无文件", "No local cache file exists yet"},
        {"已读取本地缓存（未加密）", "Loaded local cache (unencrypted)"},
        {"本地缓存读取失败；保留现有内存缓存，未覆盖文件。", "Failed to read local cache; the existing in-memory cache was retained and the file was not overwritten."},
        {"本地缓存已保存（未加密）", "Local cache saved (unencrypted)"},
        {"本地缓存保存失败；更改保留在内存，将重试。", "Failed to save local cache; changes remain in memory and will be retried."},
        {"待采集；文件尚不存在", "Waiting to collect; the file does not exist yet"},
        {"已读取未加密的采集文件", "Loaded unencrypted collection file"},
        {"未加密的采集文件已保存", "Unencrypted collection file saved"},
        {"采集文件读取失败（", "Failed to read collection file ("},
        {"）；禁止覆盖，请检查文件后重启。", "); overwriting is disabled. Check the file and restart."},
        {"采集保存失败（", "Failed to save collection ("},
        {"）；保留内存数据，30 秒后重试。请勿同时编辑或运行多个实例。", "); data remains in memory; retry in 30 seconds. Do not edit the file or run multiple instances concurrently."},
        {"已达采集上限 ", "Collection limit reached: "},
        {"；新文本未保存。", "; new text was not saved."},
        {"已达采集文件 16 MiB 上限；新文本未采集，已保存条目保留。", "Collection file reached the 16 MiB limit; new text was not collected, and saved entries were retained."},
        {"采集长度校验失败（", "Collection length validation failed ("},
        {"）；新文本未采集。", "); new text was not collected."},
        {"离线译文文件不存在", "Offline translation file does not exist"},
        {"已读取离线译文 ", "Loaded offline translations: "},
        {" 条；文件未加密", " entries; the file is unencrypted"},
        {"离线译文读取失败（", "Failed to read offline translations ("},
        {"），未修改文件。", "); the file was not modified."},
        {"对话保护已安装；缓存可逐字显示，云翻译将在打印结束后尝试显示", "Dialog protection installed; cached translations can display character by character, and cloud translation will attempt to display after printing finishes"},
        {"；剧情原文采集钩子不可用", "; story-dialog source collection hook unavailable"},
        {"对话请求配置无效；保留原文。", "Invalid dialog request configuration; original text retained."},
        {"对话译文无效；保留原文。", "Invalid dialog translation; original text retained."},
        {"最近一次完整请求扫描（按组件计数；活动指层级活动，不代表组件启用）", "Latest full request scan (component counts; active means active in hierarchy, not necessarily enabled)"},
        {"未扫描：翻译或 UI 扫描已关闭", "Not scanned: translation or UI scanning is disabled"},
        {"未扫描：采集文件不可读取", "Not scanned: collection file is unreadable"},
        {"未扫描：缓存配置未同步", "Not scanned: cache configuration is not synchronized"},
        {"离线译文扫描", "Offline translation scan"},
        {"仅本地采集扫描", "Local-collection-only scan"},
        {"本地聚合诊断已保存；关闭后文件不会自动删除。", "Local aggregate diagnostics saved; disabling does not automatically delete the file."},
        {"本地诊断写入失败；将在 30 秒后重试。", "Failed to write local diagnostics; retry in 30 seconds."},
        {"诊断已关闭；已有文件不会自动删除。", "Diagnostics disabled; existing files are not automatically deleted."},
        {"最近完整扫描缓存应用", "Cache application in latest full scan"},
        {"最近快速扫描缓存应用", "Cache application in latest quick scan"},
        {"（按有效缓存命中组件计数）", " (components with valid cache hits)"},
        {"活动组件 TMP/UI：", "Active components TMP/UI: "},
        {"；组件排除（含非活动）：", "; components excluded (including inactive): "},
        {"；空白：", "; blank: "},
        {"候选（组件合规且非空）：", "Candidates (eligible, non-empty components): "},
        {"；已应用：", "; already applied: "},
        {"；文本过滤：", "; text filtered: "},
        {"；有效缓存命中：", "; valid cache hits: "},
        {"同文请求中：", "Same text pending: "},
        {"；并发已满：", "; concurrency full: "},
        {"；退避：", "; backoff: "},
        {"；本轮限额：", "; scan limit: "},
        {"；新增请求：", "; new requests: "},
        {"无效缓存移除：", "Invalid cache entries removed: "},
        {"（可与后续请求结果重叠）；按原判断顺序归类；缓存命中不代表成功应用。缓存快速扫描不计入。", " (may overlap with subsequent request outcomes); classified in original decision order. Cache hits do not imply successful application. Quick cache scans are excluded."},
        {"TMP 成功/字体不可用/缺字/字形准备异常/组件变化：", "TMP success/font unavailable/missing glyph/glyph preparation error/component changed: "},
        {"UI 成功/字体不可用/缺字/组件变化：", "UI success/font unavailable/missing glyph/component changed: "},
        {"扫描完成：", "Scan complete: "},
        {" 个新请求，缓存 ", " new requests, cached: "},
        {"本次新增 ", "Added this scan: "},
        {"手动扫描：", "Manual scan: "},
        {"已翻译一条文本", "Translated one text"},
        {"暂无（连接测试成功）", "None (connection test succeeded)"},
        {"暂无（最近一次请求成功）", "None (latest request succeeded)"},
        {"旧版配置已迁移到加密文件；旧版未加密文件仍保留，请自行安全处理。当前配置未改变。", "Old profiles migrated to an encrypted file; the old unencrypted file remains and should be handled securely. Current settings are unchanged."},
        {"自定义配置已加密保存；文件继承目录权限。BepInEx 当前配置仍未加密。", "Custom profiles saved encrypted and inherit directory permissions. Current BepInEx settings remain unencrypted."},

        {"URL 无效：请输入 HTTPS 地址（本机可使用 HTTP），且不要包含账号、密码、参数或片段。", "Invalid URL: use HTTPS (HTTP allowed for loopback), without credentials, query parameters or fragment."},
        {"请求配置无效；请检查服务类型、地址、密钥、区域及语言。", "Invalid request configuration; check provider, address, key, region and language."},
        {"测试失败：请检查服务类型、官方地址、密钥、区域及语言设置。", "Test failed: check provider, official address, key, region and language settings."},
        {"服务响应不含有效译文，请检查服务类型和设置。", "The response contains no valid translation; check provider and settings."},
        {"对话请求失败或响应超出 256 KiB；保留原文。", "Dialog request failed or response exceeded 256 KiB; original text retained."},
        {"译文含多余问号、占位符不匹配或过长；保留原文。", "Translation has extra question marks, mismatched placeholders or is too long; original text retained."},
        {"请求未正常完成；60 秒后重试，保留原文。", "Request did not complete; retry in 60 seconds, original text retained."},
        {"缓存保存失败，暂停扫描以防混用配置", "Cache save failed; scanning paused to prevent mixing configurations"},
        {"采集文件不可读取，已暂停采集以防覆盖", "Collection file unreadable; collection paused to prevent overwriting"},
        {"配置文件未能读取，禁止覆盖。", "Profile file could not be read; overwriting is disabled."},
        {"连接成功：接口返回内容。", "Connected: the API returned content."}, {"正在测试…", "Testing…"},
        {"本地模式禁止连接测试", "Connection tests are blocked in local mode"}, {"离线模式禁止连接测试", "Connection tests are blocked in offline mode"},
        {"配置已切换，请重新测试", "Profile changed; test again"}, {"请输入不小于 0.25 的有限数字。", "Enter a finite number of at least 0.25."},
        {"所选字体不可用或缺少中文字形；保留原文。", "Selected font unavailable or missing Chinese glyphs; original text retained."},
        {"所选字体无法创建 TMP 资源或缺少中文字形；保留原文。", "Cannot create a TMP asset from the selected font or Chinese glyphs are missing; original text retained."},
        {"在线翻译会向所配置服务发送界面文本；启用对话联网后也可能发送对话原文。连接测试发送固定消息 Reply with OK only.；过滤不能保证排除隐藏内容和个人信息，敏感界面请勿启用；已发送内容无法撤回。", "Online translation sends UI text to the configured service, and may send dialog when enabled. The connection test sends the fixed message Reply with OK only.. Filtering cannot guarantee exclusion of hidden or personal information; do not enable on sensitive screens. Sent content cannot be recalled."},
        {"仅本地采集和离线译文模式会阻断本插件网络（包括连接测试），同时启用时采集优先。采集文本和可选翻译缓存未加密保存在本机，可能含敏感信息，关闭功能不会删除已有文件。", "Local collection and offline modes block this plugin's network, including tests; collection takes priority. Collected text and optional cache are saved locally in plaintext and may be sensitive. Disabling does not delete existing files."},
        {"API 密钥在本机当前 BepInEx 配置中未加密保存；用户配置使用 Windows 当前用户 DPAPI 加密，同账户程序或管理员仍可能访问；旧版未加密文件不会自动删除。", "The current BepInEx configuration stores the API key in plaintext. User profiles use Windows current-user DPAPI encryption, but same-account programs and administrators may access them. Old plaintext files are not automatically deleted."},
        {"安全提示：自定义配置整体由 Windows 当前用户 DPAPI 加密，文件继承目录权限；旧版未加密文件不会自动删除。BepInEx 当前配置仍含未加密的密钥。请保护这些文件；同账户程序及管理员仍可能访问。", "Security: custom profiles use Windows current-user DPAPI and inherit directory permissions; old plaintext files are not deleted. Current BepInEx settings still contain a plaintext key. Protect these files; same-account programs and administrators may access them."},
        {"API 配置：选择将覆盖当前设置并关闭翻译；模板清空密钥。云服务和连接测试可能产生费用！请先核对计费及配额。", "Selecting an API profile replaces current settings and disables translation; templates clear the key. Cloud services and tests may incur charges; check billing and quotas first."},
        {"开启后对话原文将发送至所配置服务，可能含个人信息；过滤无法保证排除敏感内容。需同时启用翻译与 UI 扫描；未及时返回则保留原文。", "Dialog is sent to the configured service and may contain personal information; filtering cannot guarantee removal of sensitive content. Translation and UI scanning must both be enabled. The original remains if the response is late."},
        {"采集结果未加密保存到插件旁 RFTranslatorPending.json，过滤无法保证排除敏感内容，请勿随意分享。", "Collected text is saved in plaintext to RFTranslatorPending.json beside the plugin. Filtering cannot guarantee exclusion of sensitive content; share cautiously."},
        {"仅记录失败类别计数与去重缺失码点，不记录密钥、URL、原文或译文；码点仍可能推测或恢复部分文字，请谨慎分享。最多每 30 秒写入一次，文件上限 4 KiB，关闭后文件不会删除。", "Only failure counts and distinct missing code points are recorded, not keys, URLs or text. Code points may reveal or reconstruct some text; share cautiously. Written at most every 30 seconds, capped at 4 KiB; disabling does not delete the file."},
        {"启用翻译（在线时将发送界面文本）", "Enable translation (sends UI text when online)"}, {"仅本地采集（未加密保存；阻断本插件网络）", "Local collection only (plaintext; blocks plugin network)"}, {"应用离线译文（阻断本插件网络；采集优先）", "Apply offline translations (blocks network; collection takes priority)"}, {"允许首次完整纯文本对话云翻译（默认关闭）", "Allow complete plain-text dialog cloud translation (off by default)"},
        {"常规", "General"}, {"隐私/高级", "Privacy / Advanced"}, {"缓存", "Cache"}, {"深色", "Dark"}, {"浅色", "Light"}, {"蓝色", "Blue"}, {"自定义", "Custom"},
        {"立即扫描", "Scan now"}, {"采集与离线", "Collection and offline"}, {"重新读取离线译文", "Reload offline translations"}, {"快捷键", "Shortcuts"}, {"窗口快捷键：", "Window shortcut: "}, {"手动扫描快捷键：", "Manual scan shortcut: "}, {"（按单键，Esc 取消）", " (press a key; Esc cancels)"}, {"设置窗口快捷键", "Set window shortcut"}, {"设置扫描快捷键", "Set scan shortcut"}, {"禁用扫描快捷键", "Disable scan shortcut"}, {"已禁用", "Disabled"},
        {"窗口外观", "Window appearance"}, {"仅影响此设置窗口，不改变游戏翻译字体。配色：", "Only affects this window, not game translation fonts. Theme: "}, {"窗口字号：", "Window font size: "}, {"字号 −", "Font size −"}, {"字号 +", "Font size +"}, {"背景颜色", "Background color"}, {"文字颜色", "Text color"}, {"应用自定义颜色", "Apply custom colors"},
        {"字体设置", "Font settings"}, {"当前字体：", "Current font: "}, {"使用默认字体", "Use default font"}, {"刷新字体列表", "Refresh font list"}, {"输入本地字体文件路径（ttf / otf / ttc）：", "Local font file path (ttf / otf / ttc):"}, {"导入字体", "Import font"}, {"插件字体（仅导入项可删除）：", "Plugin fonts (only imports can be deleted):"}, {"删除导入", "Delete import"}, {"搜索系统字体：", "Search system fonts:"},
        {"配置名称", "Profile name"}, {"另存当前 API 配置", "Save current API as new profile"}, {"保存所选用户配置", "Save selected user profile"}, {"当前配置（未选择）", "Current settings (none selected)"}, {"隐藏预设：", "Hide preset: "}, {"删除用户配置：", "Delete user profile: "}, {"？当前 API 设置不会改变。", "? Current API settings will not change."}, {"确认", "Confirm"}, {"取消", "Cancel"}, {"（不支持，供删除）", " (unsupported; can be deleted)"},
        {"URL（自动补齐 chat/completions）", "URL (chat/completions added automatically)"}, {"服务：", "Provider: "}, {"；实际请求基础 URL：", "; actual request base URL: "}, {"模型", "Model"}, {"按住显示", "Hold to reveal"}, {"源语言（auto 为自动检测）", "Source language (auto detects)"}, {"目标语言", "Target language"}, {"测试连接", "Test connection"}, {"连接测试：", "Connection test: "},
        {"允许本地未加密保存翻译缓存（可能包含敏感文本）", "Allow local plaintext cache (may contain sensitive text)"}, {"清除当前缓存…", "Clear current cache…"}, {"确认清除当前缓存？不会恢复已替换文本；磁盘缓存的更新可能延后或失败。", "Clear current cache? Replaced text will not be restored; disk updates may be delayed or fail."}, {"确认清除", "Confirm clear"}, {"打开提示词文件", "Open prompt file"}, {"译文详情请使用外置窗口（需启用本地缓存）。", "Use the external viewer for translation details (local cache required)."},
        {"扫描设置", "Scan settings"}, {"扫描 Unity UI / TextMeshPro", "Scan Unity UI / TextMeshPro"}, {"扫描间隔（秒，最小 0.25）：", "Scan interval (seconds, minimum 0.25):"}, {"应用扫描间隔", "Apply scan interval"}, {"开发者选项（默认折叠）", "Developer options (collapsed by default)"}, {"开发者选项", "Developer options"}, {"允许将聚合诊断写入插件目录 local-diagnostics.log（默认关闭）", "Allow aggregate diagnostics in plugin directory local-diagnostics.log (off by default)"},
        {"状态：", "Status: "}, {"最近错误：", "Last error: "}, {"暂无", "None"}, {"待扫描", "Waiting for scan"}, {"尚未测试", "Not tested"}, {"尚未手动扫描", "No manual scan yet"}, {"尚无完整扫描", "No full scan yet"}, {"采集：", "Collection: "}, {"；累计 ", "; total "}, {"离线：", "Offline: "}, {"；采集的带标签对话当前不会替换。", "; collected tagged dialog is not currently replaced."}, {"仅支持 UI/TMP；", "Only UI/TMP supported; "}, {" 关闭窗口。", " closes the window."},
        {"采集默认关闭", "Collection off by default"}, {"尚未读取离线译文", "Offline translations not loaded"}, {"本地缓存默认关闭", "Local cache off by default"}, {"本地诊断默认关闭", "Local diagnostics off by default"}, {"对话保护未安装，网络扫描已暂停", "Dialog protection not installed; network scanning paused"}
    };
    private string UiText(string text) {
        if (text == null || uiLanguageConfig == null || uiLanguageConfig.Value != "English") return text;
        var result = new StringBuilder();
        for (int pos = 0; pos < text.Length;) {
            int best = -1, length = 0;
            for (int i = 0; i < EnglishUi.GetLength(0); i++) {
                string key = EnglishUi[i, 0];
                if (key.Length > length && pos + key.Length <= text.Length && String.CompareOrdinal(text, pos, key, 0, key.Length) == 0) { best = i; length = key.Length; }
            }
            if (best >= 0) { result.Append(EnglishUi[best, 1]); pos += length; }
            else result.Append(text[pos++]);
        }
        return result.ToString();
    }
    // User-supplied dynamic values are never passed through substring replacement.
    private string UiDynamicNotice(string text, string prefix, string suffix, string translatedPrefix, string translatedSuffix) {
        if (text == null || uiLanguageConfig == null || uiLanguageConfig.Value != "English") return text;
        if (text.StartsWith(prefix, StringComparison.Ordinal) && text.EndsWith(suffix, StringComparison.Ordinal) && text.Length >= prefix.Length + suffix.Length)
            return translatedPrefix + text.Substring(prefix.Length, text.Length - prefix.Length - suffix.Length) + translatedSuffix;
        return UiText(text);
    }
    private string DisplayPreset(string id) {
        if (uiLanguageConfig.Value != "English") return id;
        if (id == "自定义（OpenAI兼容）") return "Custom (OpenAI-compatible)";
        if (id == "DeepSeek 模板") return "DeepSeek template";
        if (id == "OpenCode 模板") return "OpenCode template";
        if (id == "Ollama 模板") return "Ollama template";
        return id;
    }
    private void UiLabel(string text, params GUILayoutOption[] options) { GUILayout.Label(UiText(text), options); }
    private bool UiButton(string text, params GUILayoutOption[] options) { return GUILayout.Button(UiText(text), options); }
    private bool UiToggle(bool value, string text, params GUILayoutOption[] options) { return GUILayout.Toggle(value, UiText(text), options); }
    private void DrawPresetRow(string id, string endpoint, string label = null) {
        if (hiddenApiPresets.Contains(id)) return;
        GUILayout.BeginHorizontal();
        if (GUILayout.Button(DisplayPreset(id))) pendingUiActions.Enqueue(() => { ApplyApiProfile(endpoint, "", "", label ?? id); RememberProfile(id); apiDropdownOpen = false; pendingProfileDelete = null; });
        if (UiButton("X", GUILayout.Width(30))) pendingUiActions.Enqueue(() => pendingProfileDelete = "preset:" + id);
        GUILayout.EndHorizontal();
        DrawProfileDeleteConfirmation("preset:" + id, id, true);
    }
    private void DrawProfileDeleteConfirmation(string token, string label, bool preset) {
        if (pendingProfileDelete != token) return;
        GUILayout.Label(UiText(preset ? "隐藏预设：" : "删除用户配置：") + (preset ? DisplayPreset(label) : label) + UiText("？当前 API 设置不会改变。"));
        GUILayout.BeginHorizontal();
        if (UiButton("确认")) pendingUiActions.Enqueue(() => {
            if (preset) {
                string id = token.Substring(7); hiddenApiPresets.Add(id);
                if (SaveApiProfiles()) { if (selectedApiProfile == id) RememberProfile(null); apiProfileNotice = "预设已隐藏，当前 API 设置未改变。"; pendingProfileDelete = null; }
                else hiddenApiPresets.Remove(id);
            } else {
                string id = token.Substring(5); var profile = apiProfiles.Find(x => x.id == id);
                if (profile == null) { pendingProfileDelete = null; apiProfileNotice = "配置不存在。"; return; }
                int index = apiProfiles.IndexOf(profile); apiProfiles.RemoveAt(index);
                if (SaveApiProfiles()) { if (selectedApiProfile == id) RememberProfile(null); apiProfileNotice = "配置已删除，当前 API 设置未改变。"; pendingProfileDelete = null; }
                else apiProfiles.Insert(index, profile);
            }
        });
        if (UiButton("取消")) pendingUiActions.Enqueue(() => pendingProfileDelete = null);
        GUILayout.EndHorizontal();
    }
    private void DrawApiProfiles() {
        UiLabel("API 配置：选择将覆盖当前设置并关闭翻译；模板清空密钥。云服务和连接测试可能产生费用！请先核对计费及配额。");
        string current = selectedApiProfile == null ? UiText("当前配置（未选择）") : DisplayPreset(selectedApiProfile);
        foreach (var item in apiProfiles) if (item.id == selectedApiProfile) current = item.name;
        if (selectedApiProfile != null) current += uiLanguageConfig.Value == "English" ? " (current settings may have changed)" : "（当前设置可能已修改）";
        if (GUILayout.Button((apiDropdownOpen ? "▼ " : "▶ ") + current)) pendingUiActions.Enqueue(() => apiDropdownOpen = !apiDropdownOpen);
        if (apiDropdownOpen) {
            apiScroll = GUILayout.BeginScrollView(apiScroll, GUILayout.Height(150));
            DrawPresetRow("自定义（OpenAI兼容）", "");
            DrawPresetRow("DeepSeek 模板", "https://api.deepseek.com");
            DrawPresetRow("OpenCode 模板", "", "OpenCode 模板（URL 待填写）");
            DrawPresetRow("Ollama 模板", "http://localhost:11434/v1");
            foreach (var item in apiProfiles) {
                var profile = item;
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(profile.name + (ValidProvider(profile.provider) ? "" : UiText("（不支持，供删除）")))) pendingUiActions.Enqueue(() => { if (!ValidProvider(profile.provider)) { apiProfileNotice = "此旧配置的服务类型已停用，可通过 X 删除。"; return; } apiProfileName = profile.name; ApplyApiProfile(profile.endpoint, profile.model, profile.key, profile.name, profile.provider, profile.region); RememberProfile(profile.id); apiDropdownOpen = false; pendingProfileDelete = null; });
                if (UiButton("X", GUILayout.Width(30))) pendingUiActions.Enqueue(() => pendingProfileDelete = "user:" + profile.id);
                GUILayout.EndHorizontal();
                DrawProfileDeleteConfirmation("user:" + profile.id, profile.name, false);
            }
            GUILayout.EndScrollView();
        }
        UiLabel("配置名称"); InputName(); apiProfileName = GUILayout.TextField(apiProfileName, 100);
        if (UiButton("另存当前 API 配置")) pendingUiActions.Enqueue(() => {
            string name = (apiProfileName ?? "").Trim();
            if (name.Length == 0 || apiProfiles.Count >= 100 || (endpointConfig.Value ?? "").Length > 4096 || (modelConfig.Value ?? "").Length > 512 || (apiKeyConfig.Value ?? "").Length > 4096) apiProfileNotice = "请输入名称，并确保配置数量和字段长度不超限。";
            else { var p = new ApiProfile { id = Guid.NewGuid().ToString("N"), name = name, endpoint = endpointConfig.Value, model = modelConfig.Value, key = apiKeyConfig.Value, provider = providerConfig.Value, region = regionConfig.Value }; apiProfiles.Add(p); if (SaveApiProfiles()) RememberProfile(p.id); else apiProfiles.Remove(p); }
        });
        if (restoredProfileNeedsSelection) GUILayout.Label(uiLanguageConfig.Value == "English" ? "Restored name only; select the profile before overwriting it." : "仅恢复了配置名称；请先主动选择该配置，再保存覆盖。 ");
        if (UiButton("保存所选用户配置")) pendingUiActions.Enqueue(() => {
            if (restoredProfileNeedsSelection) { apiProfileNotice = uiLanguageConfig.Value == "English" ? "Select the profile before overwriting it." : "请先主动选择该配置，再保存覆盖。"; return; }
            var p = apiProfiles.Find(x => x.id == selectedApiProfile); string name = (apiProfileName ?? "").Trim();
            if (p == null || name.Length == 0 || (endpointConfig.Value ?? "").Length > 4096 || (modelConfig.Value ?? "").Length > 512 || (apiKeyConfig.Value ?? "").Length > 4096) apiProfileNotice = "请先选中用户配置并填写有效名称。";
            else { string n = p.name, e = p.endpoint, m = p.model, k = p.key, v = p.provider, r = p.region; p.name = name; p.endpoint = endpointConfig.Value; p.model = modelConfig.Value; p.key = apiKeyConfig.Value; p.provider = providerConfig.Value; p.region = regionConfig.Value; if (!SaveApiProfiles()) { p.name = n; p.endpoint = e; p.model = m; p.key = k; p.provider = v; p.region = r; } }
        });
        UiLabel("安全提示：自定义配置整体由 Windows 当前用户 DPAPI 加密，文件继承目录权限；旧版未加密文件不会自动删除。BepInEx 当前配置仍含未加密的密钥。请保护这些文件；同账户程序及管理员仍可能访问。");
        GUILayout.Label(UiDynamicNotice(apiProfileNotice, "已切换到 ", "；旧配置请求的结果将被丢弃。", "Switched to ", "; results from the previous profile will be discarded."));
    }

    private void Awake()
    {
        try { PublishVersionBridge(); } catch (Exception ex) { Logger.LogWarning("Version API unavailable: " + ex.GetType().Name); }
        uiLanguageConfig = Config.Bind("Window Appearance", "Language", "中文", "Window language: 中文 or English; independent of translation target");
        uiThemeConfig = Config.Bind("Window Appearance", "Theme", "Dark", "Dark, Light, Blue or Custom; only affects translator window");
        uiFontSizeConfig = Config.Bind("Window Appearance", "FontSize", 16, "Translator window font size, 12 to 24");
        uiBackgroundConfig = Config.Bind("Window Appearance", "CustomBackground", "202020", "Custom window background RGB hex");
        uiTextConfig = Config.Bind("Window Appearance", "CustomText", "FFFFFF", "Custom window text RGB hex");
        uiBackgroundInput = uiBackgroundConfig.Value; uiTextInput = uiTextConfig.Value;
        windowKeyConfig = Config.Bind("General", "WindowKey", KeyCode.F6, "Shortcut to toggle translator window");
        if (windowKeyConfig.Value == KeyCode.None || windowKeyConfig.Value == KeyCode.Escape) windowKeyConfig.Value = KeyCode.F6;
        scanKeyConfig = Config.Bind("General", "ManualScanKey", KeyCode.None, "Single-key shortcut for manual scan; None disables it");
        if (scanKeyConfig.Value == windowKeyConfig.Value || scanKeyConfig.Value == KeyCode.Escape) scanKeyConfig.Value = KeyCode.None;
        enabledConfig = Config.Bind("General", "Enabled", false, "Opt in to sending eligible UI text to the configured endpoint");
        translateUiConfig = Config.Bind("General", "TranslateUnityUI", true, "Scan Unity UI Text and TextMeshPro");
        dialogCloudConfig = Config.Bind("General", "DialogCloudTranslation", false, "Opt in to sending eligible plain dialog lines to the configured translation service");
        dialogCloudConfig.SettingChanged += delegate { CancelDialogRequests(); };
        enabledConfig.SettingChanged += delegate { if (!enabledConfig.Value) CancelAllRequests(); else CancelDialogRequests(); };
        translateUiConfig.SettingChanged += delegate { if (!translateUiConfig.Value) CancelAllRequests(); else CancelDialogRequests(); };
        localCollectConfig = Config.Bind("General", "LocalCollectionOnly", false, "Opt in to collecting eligible UI text in plaintext locally; blocks plugin network requests");
        offlineConfig = Config.Bind("General", "OfflineTranslations", false, "Opt in to applying offline translations without network requests");
        modeConfig = Config.Bind("General", "TranslationMode", "", "Disabled, Online, Collect or Offline; online requires explicit selection each session");
        string savedMode = modeConfig.Value;
        TranslationMode startup = savedMode == "Collect" ? TranslationMode.Collect : savedMode == "Offline" ? TranslationMode.Offline :
            String.IsNullOrEmpty(savedMode) && localCollectConfig.Value ? TranslationMode.Collect :
            String.IsNullOrEmpty(savedMode) && offlineConfig.Value ? TranslationMode.Offline : TranslationMode.Disabled;
        localCollectConfig.SettingChanged += delegate { if (!changingMode) SelectMode(TranslationMode.Disabled); };
        offlineConfig.SettingChanged += delegate { if (!changingMode) SelectMode(TranslationMode.Disabled); };
        SelectMode(startup);
        scanIntervalConfig = Config.Bind("General", "ScanIntervalSeconds", 1.0f, "Dynamic UI scan interval in seconds (minimum 0.25; existing values are preserved)");
        maxPerScanConfig = Config.Bind("General", "MaxRequestsPerScan", 8, "Maximum new requests per scan");
        providerConfig = Config.Bind("Translation", "Provider", "openai", "openai, azure, or google");
        regionConfig = Config.Bind("Translation", "AzureRegion", "", "Azure resource region");
        endpointConfig = Config.Bind("OpenAI", "Endpoint", "", "Service endpoint; HTTPS required except loopback for OpenAI compatible");
        apiKeyConfig = Config.Bind("OpenAI", "ApiKey", "", "API key (keep local)");
        modelConfig = Config.Bind("OpenAI", "Model", "gpt-4o-mini", "Model name");
        sourceLangConfig = Config.Bind("Translation", "SourceLanguage", "auto", "Source language");
        targetLangConfig = Config.Bind("Translation", "TargetLanguage", "简体中文", "Target language");
        persistCacheConfig = Config.Bind("Translation", "PersistCache", false, "Opt in to storing UI source text and translations unencrypted on disk");
        localDiagnosticsConfig = Config.Bind("Diagnostics", "WriteLocalDiagnostics", false, "Opt in to bounded local aggregate diagnostics including distinct missing Unicode code points");
        fontSelectionConfig = Config.Bind("Font", "Selection", "default", "default, os:<family>, or file:<catalog path>");
        try { fontCatalog = new FontCatalog(System.IO.Path.GetDirectoryName(Info.Location)); RefreshFonts(); }
        catch (Exception e) { fontNotice = "字体目录初始化失败：" + e.GetType().Name; }
        lastApiProfileConfig = Config.Bind("Translation", "LastProfileId", "", "Last selected profile identifier, for display only; never applied at startup");
        LoadApiProfiles();
        RestoreProfileName();
        InstallDeployPostfix();
        InstallDialogPrefix();
        scanIntervalText = ScanIntervalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Logger.LogInfo("RF In-Game Translator loaded. " + WindowKeyName + " toggles window.");
    }

    private void Update()
    {
        while (pendingUiActions.Count > 0) pendingUiActions.Dequeue()();
        if (dialogPatchFailed) { enabledConfig.Value = false; translateUiConfig.Value = false; }
        if (!showWindow && recordingKey) { recordingKey = false; capturePending = false; keyNotice = "窗口隐藏，快捷键录制已取消。"; }
        if (capturePending) {
            capturePending = false; recordingKey = false; suppressKeyFrame = Time.frameCount;
            if (capturedKey == KeyCode.Escape) keyNotice = "已取消，快捷键未改变。";
            else if (capturedKey == (recordingScanKey ? windowKeyConfig.Value : scanKeyConfig.Value)) keyNotice = "快捷键冲突，请选择不同的按键。";
            else { if (recordingScanKey) scanKeyConfig.Value = capturedKey; else windowKeyConfig.Value = capturedKey; try { Config.Save(); keyNotice = "快捷键已保存。"; } catch (Exception e) { keyNotice = "快捷键保存失败：" + e.GetType().Name; } }
        }
        while (pendingFontActions.Count > 0) pendingFontActions.Dequeue()();
        if (pendingFontSelection != null) { string selection = pendingFontSelection; pendingFontSelection = null; SwitchFont(selection); }
        SynchronizeCacheScope();
        if (cacheDirty && Time.unscaledTime >= saveAfter) SaveCache();
        if (diagnosticsWasEnabled && !localDiagnosticsConfig.Value) { ClearDiagnosticMemory(); diagnosticsNotice = "诊断已关闭；已有文件不会自动删除。"; }
        diagnosticsWasEnabled = localDiagnosticsConfig.Value;
        if (localDiagnosticsConfig.Value && Time.unscaledTime >= nextDiagnosticsWrite) WriteDiagnostics();
        if (!Input.GetMouseButton(0) || !Application.isFocused || !showWindow) revealApiKey = false;
        if (Application.isFocused && !recordingKey && Time.frameCount != suppressKeyFrame && !InputFocused() && !ShortcutModifiersHeld()) {
            if (Input.GetKeyDown(windowKeyConfig.Value)) { showWindow = !showWindow; revealApiKey = false; }
            else if (ValidShortcutKey(scanKeyConfig.Value) && scanKeyConfig.Value != windowKeyConfig.Value && Input.GetKeyDown(scanKeyConfig.Value)) ManualScan();
        }
        if (wasEnabled && !enabledConfig.Value) { CancelAllRequests(); Restore(); }
        UpdateDialogs();
        wasEnabled = enabledConfig.Value;
        if (collectDirty && Time.unscaledTime >= collectSaveAfter) SaveCollection();
        if (!NetworkBlocked() && (!enabledConfig.Value || !translateUiConfig.Value)) { lastScan = null; scanSummary = "未扫描：翻译或 UI 扫描已关闭"; }
        if (mode == TranslationMode.Collect || mode == TranslationMode.Offline || (mode == TranslationMode.Online && enabledConfig.Value && translateUiConfig.Value))
        {
            if (Time.unscaledTime >= nextScan) {
                ScanUi();
            } else if (!NetworkBlocked() && Time.unscaledTime >= nextCacheScan) {
                nextCacheScan = Time.unscaledTime + 0.25f;
                ScanCachedUi();
            }
        }
    }

    private static Type FindLoadedType(string name)
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()) {
            Type type = assembly.GetType(name, false);
            if (type != null) return type;
        }
        return null;
    }

    private void InstallDeployPostfix()
    {
        try {
            Type target = FindLoadedType("LoadoutUi");
            Type harmonyType = FindLoadedType("HarmonyLib.Harmony");
            Type harmonyMethodType = FindLoadedType("HarmonyLib.HarmonyMethod");
            if (target == null || harmonyType == null || harmonyMethodType == null || deployPatchOwner != null) return;
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var field = target.GetField("deployText", flags);
            var update = target.GetMethod("Update", flags, null, Type.EmptyTypes, null);
            var postfix = typeof(InGameTranslator).GetMethod("DeployUpdatePostfix", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var patch = harmonyType.GetMethod("Patch", new Type[] { typeof(System.Reflection.MethodBase), harmonyMethodType, harmonyMethodType, harmonyMethodType, harmonyMethodType });
            if (field == null || !typeof(Text).IsAssignableFrom(field.FieldType) || update == null || update.ReturnType != typeof(void) || postfix == null || patch == null) return;
            object harmony = Activator.CreateInstance(harmonyType, new object[] { "dym.autisn.rf-ingame-translator.deploy" });
            object postfixDescriptor = Activator.CreateInstance(harmonyMethodType, new object[] { postfix });
            deployTextField = field; deployPatchOwner = this;
            // Keep the handle even if patching throws after partially installing the postfix.
            deployHarmony = harmony; deployUpdateMethod = update; deployPostfixMethod = postfix;
            patch.Invoke(harmony, new object[] { update, null, postfixDescriptor, null, null });
        } catch (Exception e) {
            RemoveDeployPostfix();
            Logger.LogWarning("Deploy text postfix unavailable: " + e.GetType().Name);
        }
    }

    private void RemoveDeployPostfix()
    {
        if (deployPatchOwner == this) { deployPatchOwner = null; deployTextField = null; }
        try {
            if (deployHarmony != null && deployUpdateMethod != null && deployPostfixMethod != null) {
                var unpatch = deployHarmony.GetType().GetMethod("Unpatch", new Type[] { typeof(System.Reflection.MethodBase), typeof(System.Reflection.MethodInfo) });
                if (unpatch != null) unpatch.Invoke(deployHarmony, new object[] { deployUpdateMethod, deployPostfixMethod });
            }
        } catch (Exception e) { Logger.LogWarning("Deploy text postfix cleanup failed: " + e.GetType().Name); }
        deployHarmony = null; deployUpdateMethod = null; deployPostfixMethod = null;
    }

    private static void DeployUpdatePostfix(object __instance)
    {
        try {
            var owner = deployPatchOwner;
            var unityInstance = __instance as UnityEngine.Object;
            if (owner == null || !owner.isActiveAndEnabled || unityInstance == null || deployTextField == null ||
                owner.enabledConfig == null || owner.NetworkBlocked() || !owner.enabledConfig.Value || !owner.translateUiConfig.Value ||
                owner.cache.Count == 0 || !owner.CacheReady()) return;
            var text = deployTextField.GetValue(__instance) as Text;
            if (text == null || !owner.IsCandidate(text)) return;
            string source = text.text, translated;
            // Do not use applied as a short circuit: Update may write the same value as the previous translation.
            if (!String.IsNullOrWhiteSpace(source) && owner.cache.TryGetValue(source, out translated) && owner.SafeTokens(source, translated)) {
                string previous, original = null;
                bool preserveOriginal = owner.applied.TryGetValue(text, out previous) && source == previous && owner.originals.TryGetValue(text, out original);
                if (!preserveOriginal) original = null;
                if (owner.Apply(text, source, translated) == ApplyResult.Success && preserveOriginal) owner.originals[text] = original;
            }
        } catch (Exception) { /* A destroyed object or changed game implementation must not break Update. */ }
    }

    private void InstallDialogPrefix()
    {
        try {
            Type target = FindLoadedType("DialogPlayerBase"), harmonyType = FindLoadedType("HarmonyLib.Harmony"), hm = FindLoadedType("HarmonyLib.HarmonyMethod");
            if (target == null || harmonyType == null || hm == null || dialogPatchOwner != null) { dialogPatchFailed = true; enabledConfig.Value = false; translateUiConfig.Value = false; Logger.LogWarning(dialogNotice); return; }
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var start = target.GetMethod("StartPrinting", flags, null, new Type[] { typeof(Text), typeof(string), typeof(int), typeof(bool) }, null);
            var prefix = typeof(InGameTranslator).GetMethod("DialogStartPrefix", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var patch = harmonyType.GetMethod("Patch", new Type[] { typeof(System.Reflection.MethodBase), hm, hm, hm, hm });
            if (start == null || start.ReturnType != typeof(void) || start.IsStatic || prefix == null || patch == null) throw new InvalidOperationException("Dialog signature unavailable");
            dialogHarmony = Activator.CreateInstance(harmonyType, new object[] { "dym.autisn.rf-ingame-translator.dialog" });
            dialogStartMethod = start; dialogPrefixMethod = prefix; dialogPatchOwner = this;
            patch.Invoke(dialogHarmony, new object[] { start, Activator.CreateInstance(hm, new object[] { prefix }), null, null, null });
            Type ingame = FindLoadedType("IngameDialog");
            if (ingame == null) throw new InvalidOperationException("IngameDialog unavailable");
            dialogTextField = ingame.GetField("text", flags); dialogVisibleField = ingame.GetField("isVisible", flags);
            if (dialogTextField == null || dialogVisibleField == null) throw new InvalidOperationException("Dialog fields unavailable");
            InstallDialogHook(ingame.GetMethod("OnPrintDone", flags), "DialogDonePostfix", false, patch, hm);
            const System.Reflection.BindingFlags staticFlags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            InstallDialogHook(ingame.GetMethod("Hide", staticFlags), "DialogInvalidatePrefix", true, patch, hm);
            InstallDialogHook(ingame.GetMethod("HideInstant", staticFlags), "DialogInvalidatePrefix", true, patch, hm);
            InstallDialogHook(ingame.GetMethod("PrintActorText", staticFlags, null, new Type[] { typeof(string), typeof(string), typeof(string), typeof(float), typeof(AudioClip), typeof(bool) }, null), "DialogInvalidatePrefix", true, patch, hm);
            InstallDialogHook(ingame.GetMethod("SetText", staticFlags, null, new Type[] { typeof(string) }, null), "DialogSetTextPrefix", true, patch, hm);
            dialogPatchInstalled = true; dialogNotice = "对话保护已安装；缓存可逐字显示，云翻译将在打印结束后尝试显示";
            try {
                Type campaign = FindLoadedType("Ravenfield.Dialog.DialogCanvas");
                if (campaign == null) throw new InvalidOperationException("Campaign dialog unavailable");
                campaignTextField = campaign.GetField("dialogText", flags);
                campaignLineField = campaign.GetField("currentLine", flags);
                campaignLineTextField = campaignLineField == null ? null : campaignLineField.FieldType.GetField("text", flags);
                if (campaignTextField == null || campaignLineField == null || campaignLineTextField == null) throw new InvalidOperationException("Campaign dialog fields unavailable");
                var campaignPrint = campaign.GetMethod("PrintCurrentLineText", flags, null, Type.EmptyTypes, null);
                InstallDialogHook(campaignPrint, "CampaignLinePrefix", true, patch, hm);
                dialogNotice += "；剧情对话暂保留原文，可本地采集";
            } catch (Exception e) {
                dialogNotice += "；剧情原文采集钩子不可用";
                Logger.LogWarning("Campaign collection hook unavailable: " + e.GetType().Name);
            }
        } catch (Exception e) { RemoveDialogPrefix(); dialogPatchFailed = true; enabledConfig.Value = false; translateUiConfig.Value = false; Logger.LogWarning("Dialog prefix unavailable: " + e.GetType().Name); }
    }
    private void InstallDialogHook(System.Reflection.MethodInfo target, string name, bool prefix, System.Reflection.MethodInfo patch, Type hm)
    {
        var hook = typeof(InGameTranslator).GetMethod(name, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        if (target == null || hook == null || target.ReturnType != typeof(void)) throw new InvalidOperationException("Dialog lifecycle signature unavailable");
        dialogExtraMethods.Add(target); dialogExtraPatches.Add(hook);
        object descriptor = Activator.CreateInstance(hm, new object[] { hook });
        patch.Invoke(dialogHarmony, new object[] { target, prefix ? descriptor : null, prefix ? null : descriptor, null, null });
    }
    // Campaign lines are original authored segments, before layout inserts newlines or
    // continuation printing adds prior text. Never collect the typewriter display.
    private static void CampaignLinePrefix(object __instance)
    {
        try {
            var owner = dialogPatchOwner;
            if (owner == null || !owner.isActiveAndEnabled || __instance == null) return;
            var target = campaignTextField.GetValue(__instance) as Text;
            var line = campaignLineField.GetValue(__instance);
            if (target == null || line == null) return;
            // Always protect the typewriter target from generic fragment scans. The
            // authored line remains untouched, including its font and canvas state.
            owner.dialogs[target] = new DialogState();
            if (owner.mode == TranslationMode.Collect && owner.localCollectConfig.Value && owner.IsCandidate(target, true)) {
                if (!owner.collectLoaded) owner.LoadCollection();
                if (owner.collectReadable) owner.CollectDialogText(target, campaignLineTextField.GetValue(line) as string);
            }
        } catch (Exception) { /* Never interfere with game dialog. */ }
    }
    private static void DialogInvalidatePrefix()
    {
        try { var owner = dialogPatchOwner; if (owner != null) owner.CancelDialogRequests(); } catch (Exception) { }
    }
    private static void DialogSetTextPrefix()
    {
        try { var owner = dialogPatchOwner; if (owner != null) owner.CancelDialogRequests(); } catch (Exception) { }
    }
    private void CancelDialogRequests()
    {
        dialogRequestGeneration++;
        InvalidateDialogSessions();
        foreach (var request in new List<UnityWebRequest>(dialogRequests)) { try { request.Abort(); } catch { } }
        dialogRequests.Clear();
        dialogPending.Clear();
    }
    private void InvalidateDialogSessions()
    {
        // Keep entries to prevent the generic scanner from touching partial typewriter output.
        foreach (var state in dialogs.Values) { state.cloud = false; state.finished = false; }
    }
    private static void DialogDonePostfix(object __instance)
    {
        try {
            var owner = dialogPatchOwner;
            if (owner == null || !owner.isActiveAndEnabled || dialogTextField == null) return;
            var target = dialogTextField.GetValue(__instance) as Text; DialogState state;
            if (target == null || !owner.dialogs.TryGetValue(target, out state) || !state.cloud || !System.Object.ReferenceEquals(state.instance, __instance)) return;
            state.finalText = target.text; state.finished = true; state.finishedAt = Time.unscaledTime;
            owner.TryApplyDialog(target, state);
        } catch (Exception) { }
    }
    private void RemoveDialogPrefix()
    {
        if (dialogPatchOwner == this) dialogPatchOwner = null;
        try {
            if (dialogHarmony != null && dialogStartMethod != null && dialogPrefixMethod != null) {
                var unpatch = dialogHarmony.GetType().GetMethod("Unpatch", new Type[] { typeof(System.Reflection.MethodBase), typeof(System.Reflection.MethodInfo) });
                if (unpatch != null) {
                    unpatch.Invoke(dialogHarmony, new object[] { dialogStartMethod, dialogPrefixMethod });
                    for (int i = 0; i < dialogExtraMethods.Count; i++) unpatch.Invoke(dialogHarmony, new object[] { dialogExtraMethods[i], dialogExtraPatches[i] });
                }
            }
        } catch (Exception e) { Logger.LogWarning("Dialog prefix cleanup failed: " + e.GetType().Name); }
        dialogHarmony = null; dialogStartMethod = null; dialogPrefixMethod = null; dialogs.Clear();
        // Do not restore dialog fonts here: an orphaned game coroutine may still
        // be using the translated string after this plugin is destroyed.
        dialogFonts.Clear();
    }
    // Replace only the complete argument; the original game coroutine remains responsible
    // for timing, fast-forward and all writes. Cloud requests require separate opt-in.
    private static void DialogStartPrefix(object __instance, Text __0, ref string __1, int __2, bool __3)
    {
        try { var owner = dialogPatchOwner; if (owner != null && owner.isActiveAndEnabled) owner.TrackDialog(__instance, __0, ref __1, __2); }
        catch (Exception) { /* Preserve original game execution. */ }
    }
    private static bool PlainDialog(string value, int limit)
    {
        if (String.IsNullOrWhiteSpace(value) || value.Length > limit ||
            value.IndexOfAny(new char[] { '<', '>', '[', ']', '{', '}', '\\', '%', '$', '\r', '\n' }) >= 0) return false;
        foreach (char c in value) if (Char.IsControl(c) || Char.IsSurrogate(c)) return false;
        return true;
    }
    private void RestoreDialogFont(Text target)
    {
        UiFontState state;
        if (target != null && dialogFonts.TryGetValue(target, out state)) {
            if (target.font == state.installedFont) {
                FontStyle installed = state.style == FontStyle.Bold ? FontStyle.Normal : state.style == FontStyle.BoldAndItalic ? FontStyle.Italic : state.style;
                if (target.fontStyle == installed) target.fontStyle = state.style;
                target.font = state.font;
            }
            dialogFonts.Remove(target);
        }
        if (target != null && originalUiFonts.TryGetValue(target, out state)) {
            if (target.font == state.installedFont) {
                FontStyle installed = state.style == FontStyle.Bold ? FontStyle.Normal : state.style == FontStyle.BoldAndItalic ? FontStyle.Italic : state.style;
                if (target.fontStyle == installed) target.fontStyle = state.style;
                target.font = state.font;
            }
            originalUiFonts.Remove(target);
        }
    }
    private void TrackDialog(object instance, Text target, ref string source, int startIndex)
    {
        if (target == null) return;
        if (instance != null && instance.GetType().FullName == "IngameDialog") CancelDialogRequests();
        if (instance != null && instance.GetType().FullName == "Ravenfield.Dialog.DialogCanvas") {
            DialogState old; if (dialogs.TryGetValue(target, out old)) old.cloud = false; else dialogs[target] = new DialogState();
            return;
        }
        if (startIndex != 0) { DialogState old; if (dialogs.TryGetValue(target, out old)) old.cloud = false; else dialogs[target] = new DialogState(); return; }
        dialogs.Remove(target);
        RestoreDialogFont(target);
        bool candidate = IsCandidate(target, true);
        dialogs[target] = new DialogState { source = source };
        if (!candidate || startIndex != 0) return;
        if (mode == TranslationMode.Collect && localCollectConfig.Value) {
            if (!collectLoaded) LoadCollection();
            if (collectReadable && instance != null && instance.GetType().FullName == "IngameDialog") CollectDialogText(target, source);
            return;
        }
        // Only replace complete IngameDialog lines from an already validated local cache.
        // DialogCanvas continuation calls are deliberately excluded: it tracks the
        // formatted source length, so translating a partial segment would desync its
        // cumulative string and startIndex. The game's coroutine still owns timing,
        // fast-forward, tags, and all text writes.
        if (instance == null || instance.GetType().FullName != "IngameDialog" || !PlainDialog(source, 1000)) return;
        string translated;
        bool offlineDialog = mode == TranslationMode.Offline && offlineConfig.Value && !localCollectConfig.Value;
        if (offlineDialog) {
            if (!offlineCache.TryGetValue(source, out translated) || !SafeTokens(source, translated) || !PlainDialog(translated, 1000)) return;
        } else {
        if (!enabledConfig.Value || !translateUiConfig.Value || NetworkBlocked() || !CacheReady()) return;
        if (!cache.TryGetValue(source, out translated) || !SafeTokens(source, translated) || !PlainDialog(translated, 1000)) {
            if (dialogCloudConfig.Value && !NetworkBlocked() && ValidRequestEndpoint() && !LooksNonTranslatable(source, 1000) && !IsProtectedBinding(source)) {
                var state = dialogs[target]; state.cloud = true; state.instance = instance; state.generation = generation; state.scope = CurrentCacheScope();
                float retry;
                if (!pending.Contains(source) && !dialogPending.ContainsKey(source) && pending.Count + dialogPending.Count < 4 && (!retryAfter.TryGetValue(source, out retry) || Time.unscaledTime >= retry)) {
                    int token = dialogRequestGeneration; dialogPending[source] = token; StartCoroutine(RequestDialogTranslation(source, token));
                }
            }
            return;
        }
        }
        // Keep the independent runtime font alive for the whole dialog lifetime;
        // Restore/SwitchFont may replace this component only on a later call.
        try {
            if (dialogLifetimeFont == null) dialogLifetimeFont = CreateSelectedFont();
            if (dialogLifetimeFont == null) return;
            foreach (char ch in translated) if (!Char.IsWhiteSpace(ch) && !dialogLifetimeFont.HasCharacter(ch)) return;
            var prior = new UiFontState { font = target.font, style = target.fontStyle, installedFont = dialogLifetimeFont };
            dialogFonts[target] = prior;
            target.font = dialogLifetimeFont;
            source = translated;
        } catch (Exception e) { Logger.LogWarning("Dialog cached replacement skipped: " + e.GetType().Name); }
    }
    private void UpdateDialogs()
    {
        var dead = new List<Text>();
        foreach (var pair in dialogs) {
            var text = pair.Key; var state = pair.Value;
            if (text == null || text.gameObject == null) { dead.Add(text); continue; }
            if (!text.gameObject.activeInHierarchy) { state.cloud = false; continue; }
            if (state.cloud && state.finished) TryApplyDialog(text, state);
        }
        foreach (var text in dead) dialogs.Remove(text);
    }

    private void TryApplyDialog(Text text, DialogState state)
    {
        if (!state.cloud || !state.finished || state.displayed) return;
        if (!dialogCloudConfig.Value || !enabledConfig.Value || !translateUiConfig.Value || NetworkBlocked() || state.generation != generation || state.scope != CurrentCacheScope() || !CacheReady() || Time.unscaledTime - state.finishedAt > 3f || text == null || text.text != state.source || state.finalText != state.source) { state.cloud = false; return; }
        try { if (state.instance == null || !(bool)dialogVisibleField.GetValue(state.instance)) { state.cloud = false; return; } } catch { state.cloud = false; return; }
        string translated;
        if (!cache.TryGetValue(state.source, out translated)) return;
        state.cloud = false;
        if (!SafeTokens(state.source, translated) || !PlainDialog(translated, 1000)) return;
        applyingDialog = true;
        try { state.displayed = Apply(text, state.source, translated) == ApplyResult.Success; } finally { applyingDialog = false; }
    }

    private void CancelAllRequests()
    {
        generation++;
        CancelDialogRequests();
        foreach (var request in new List<UnityWebRequest>(activeRequests)) { try { request.Abort(); } catch { } }
        activeRequests.Clear();
        pending.Clear();
        if (testing) { testing = false; testStatus = "请求已取消，请重新测试"; }
    }
    private void CollectionModeChanged()
    {
        CancelAllRequests();
        collectWasEnabled = localCollectConfig.Value;
        if (collectWasEnabled) {
            Restore();
            if (!collectLoaded) LoadCollection();
            testStatus = "仅本地采集模式禁止连接测试";
            nextScan = 0f;
        } else {
            if (collectDirty) SaveCollection();
            Restore();
            if (offlineConfig.Value) { LoadOffline(); nextScan = 0f; testStatus = "离线模式禁止连接测试"; }
            else testStatus = "本地模式已关闭，请重新测试";
        }
    }
    private void LoadOffline()
    {
        offlineCache.Clear(); offlineReadable = false;
        try {
            string directory = OfflineDirectory();
            System.IO.Directory.CreateDirectory(directory);
            string path = System.IO.Path.Combine(directory, "offline.json");
            CreateExampleIfMissing(path, "{\"version\":1,\"entries\":[]}");
            byte[] bytes = ReadApiProfileBytes(path, CollectByteLimit);
            if (bytes == null) { offlineNotice = "离线译文文件不存在"; return; }
            CacheFile file;
            using (var stream = new System.IO.MemoryStream(bytes, false)) file = (CacheFile)new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(CacheFile)).ReadObject(stream);
            if (file == null || file.version != 1 || file.entries == null || file.entries.Length > CollectLimit) throw new System.IO.InvalidDataException();
            foreach (var entry in file.entries) {
                if (entry == null || String.IsNullOrWhiteSpace(entry.source) || entry.source.Length > OfflineSourceLimit || String.IsNullOrWhiteSpace(entry.translation) || !SafeTokens(entry.source, entry.translation, OfflineTranslationLimit) || offlineCache.ContainsKey(entry.source)) throw new System.IO.InvalidDataException();
                offlineCache.Add(entry.source, entry.translation);
            }
            offlineReadable = true; offlineNotice = "已读取离线译文 " + offlineCache.Count + " 条；文件未加密";
        } catch (Exception ex) { offlineCache.Clear(); offlineNotice = "离线译文读取失败（" + ex.GetType().Name + "），未修改文件。"; }
    }
    private void ApplyOffline(Component component, string source)
    {
        string previous, translated;
        if (applied.TryGetValue(component, out previous) && source == previous) return;
        if (IsProtectedBinding(source)) return;
        if (offlineCache.TryGetValue(source, out translated) && SafeTokens(source, translated, OfflineTranslationLimit)) Apply(component, source, translated);
    }
    private void ScanOffline()
    {
        foreach (var t in Resources.FindObjectsOfTypeAll<TMP_Text>()) if (IsCandidate(t) && !String.IsNullOrWhiteSpace(t.text)) ApplyOffline(t, t.text);
        foreach (var t in Resources.FindObjectsOfTypeAll<Text>()) if (IsCandidate(t) && !String.IsNullOrWhiteSpace(t.text)) ApplyOffline(t, t.text);
        lastScan = null; scanSummary = "离线译文扫描"; status = offlineNotice;
    }
    private string CollectionDirectory() { return System.IO.Path.GetFullPath(System.IO.Path.GetDirectoryName(Info.Location)); }
    private string OfflineDirectory() { return System.IO.Path.Combine(CollectionDirectory(), "RFTranslatorCache"); }
    private string CollectionPath() { return System.IO.Path.Combine(CollectionDirectory(), "RFTranslatorPending.json"); }
    private static void CreateExampleIfMissing(string path, string contents) {
        if (System.IO.File.Exists(path)) return;
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            byte[] bytes = new System.Text.UTF8Encoding(false).GetBytes(contents);
            using (var stream = new System.IO.FileStream(temp, System.IO.FileMode.CreateNew, System.IO.FileAccess.Write, System.IO.FileShare.None)) {
                stream.Write(bytes, 0, bytes.Length); stream.Flush();
            }
            try { System.IO.File.Move(temp, path); temp = null; }
            catch (System.IO.IOException ex) {
                // Another creator may have won; never replace its file.
                int code = ex.HResult & 0xFFFF;
                if (code != 80 && code != 183) throw;
            }
        } finally { if (temp != null) try { System.IO.File.Delete(temp); } catch { } }
    }
    private void ValidateInitializedJson(string path) {
        byte[] bytes = ReadApiProfileBytes(path, CollectByteLimit);
        if (bytes == null) throw new System.IO.InvalidDataException("Initialized JSON missing");
        CacheFile file;
        using (var stream = new System.IO.MemoryStream(bytes, false)) file = (CacheFile)new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(CacheFile)).ReadObject(stream);
        if (file == null || file.version != 1 || file.entries == null || file.entries.Length > CollectLimit) throw new System.IO.InvalidDataException("Initialized JSON invalid");
    }
    private static void RejectReparseAncestors(string path) {
        for (string p = path; !String.IsNullOrEmpty(p); p = System.IO.Path.GetDirectoryName(p)) {
            if ((System.IO.File.GetAttributes(p) & System.IO.FileAttributes.ReparsePoint) != 0) throw new System.IO.IOException("Reparse point not permitted");
            string next = System.IO.Path.GetDirectoryName(p); if (next == p) break;
        }
    }
    private void OpenLocalFolder(bool offline) {
        try {
            string parent = CollectionDirectory();
            string directory = offline ? OfflineDirectory() : parent;
            if (offline) {
                System.IO.Directory.CreateDirectory(directory);
                CreateExampleIfMissing(System.IO.Path.Combine(directory, "offline.json"), "{\"version\":1,\"entries\":[]}");
                CreateExampleIfMissing(System.IO.Path.Combine(directory, "离线译文格式示例.json"), "{\n  \"version\": 1,\n  \"entries\": [\n    { \"source\": \"Capture the objective!\", \"translation\": \"占领目标！\" },\n    { \"source\": \"Player {0} joined\", \"translation\": \"玩家 {0} 已加入\" }\n  ]\n}\n");
                CreateExampleIfMissing(System.IO.Path.Combine(directory, "离线译文格式说明.txt"), "离线译文格式说明\r\n\r\n仅本地采集生成的 RFTranslatorPending.json 是原文采集文件，请勿在其中填写译文。将原文复制到本目录 offline.json，参考示例文件；示例不会自动生效。使用 UTF-8 合法 JSON，source 与原文完全一致，translation 不可为空；保留占位符和标签，不要重复 source，正确转义引号、反斜杠和换行。\r\n每份最多 10000 条、16 MiB，原文最多 12000、译文最多 24000 个 UTF-16 代码单元。编辑前退出游戏并备份；完成后开启离线译文并重新读取。部分带标签剧情对话不会替换。查看器网页 AI 导出是中间格式，不能直接改名为 offline.json。\r\n");
            }
            if (!offline) CreateExampleIfMissing(CollectionPath(), "{\"version\":1,\"entries\":[]}");
            ValidateInitializedJson(offline ? System.IO.Path.Combine(directory, "offline.json") : CollectionPath());
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + directory + "\"") { UseShellExecute = false });
            folderNotice = uiLanguageConfig.Value == "English" ? "Local folder opened; existing files were preserved." : "已打开本地目录；已有文件未覆盖。";
        } catch (Exception ex) { folderNotice = (uiLanguageConfig.Value == "English" ? "Unable to open local folder: " : "无法打开本地目录：") + ex.GetType().Name; }
    }
    private static byte[] HashBytes(byte[] bytes) { using (var sha = System.Security.Cryptography.SHA256.Create()) return sha.ComputeHash(bytes); }
    private static bool SameHash(byte[] a, byte[] b) { if (a == null || b == null || a.Length != b.Length) return false; for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false; return true; }
    private void LoadCollection()
    {
        collectLoaded = true;
        try {
            CreateExampleIfMissing(CollectionPath(), "{\"version\":1,\"entries\":[]}");
            byte[] bytes = ReadApiProfileBytes(CollectionPath(), CollectByteLimit);
            if (bytes == null) { collectNotice = "待采集；文件尚不存在"; return; }
            CacheFile file;
            using (var stream = new System.IO.MemoryStream(bytes, false)) file = (CacheFile)new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(CacheFile)).ReadObject(stream);
            if (file == null || file.version != 1 || file.entries == null || file.entries.Length > CollectLimit) throw new System.IO.InvalidDataException();
            var loaded = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in file.entries) {
                if (entry == null || String.IsNullOrWhiteSpace(entry.source) || entry.source.Length > OfflineSourceLimit || entry.translation != "" || !loaded.Add(entry.source)) throw new System.IO.InvalidDataException();
            }
            foreach (string source in loaded) collected.Add(source);
            collectFileExists = true; collectFileHash = HashBytes(bytes);
            collectNotice = "已读取未加密的采集文件";
        } catch (Exception ex) { collectReadable = false; collectNotice = "采集文件读取失败（" + ex.GetType().Name + "）；禁止覆盖，请检查文件后重启。"; }
    }
    private void SaveCollection()
    {
        if (!collectDirty || !collectReadable || !collectLoaded) return;
        string temp = null, stage = "获取采集文件锁";
        System.IO.FileStream collectionLock = null;
        try {
            string path = CollectionPath();
            // Coordinate current plugin instances. Editors and older versions do not
            // honor this lock; the game must still be closed before editing.
            collectionLock = new System.IO.FileStream(path + ".lock", System.IO.FileMode.OpenOrCreate, System.IO.FileAccess.ReadWrite, System.IO.FileShare.None);
            stage = "读取原采集文件";
            byte[] old = ReadApiProfileBytes(path, CollectByteLimit);
            stage = "检查文件是否被修改";
            if (collectFileExists ? old == null || !SameHash(HashBytes(old), collectFileHash) : old != null) throw new System.IO.IOException("Collection file changed");
            stage = "序列化采集数据";
            var sources = new List<string>(collected); sources.Sort(StringComparer.Ordinal);
            var entries = new List<CacheEntry>(); foreach (string source in sources) entries.Add(new CacheEntry { source = source, translation = "" });
            byte[] bytes;
            using (var buffer = new System.IO.MemoryStream()) { new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(CacheFile)).WriteObject(buffer, new CacheFile { version = 1, entries = entries.ToArray() }); if (buffer.Length > CollectByteLimit) throw new System.IO.InvalidDataException(); bytes = buffer.ToArray(); }
            stage = "创建并写入临时文件";
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = new System.IO.FileStream(temp, System.IO.FileMode.CreateNew, System.IO.FileAccess.Write, System.IO.FileShare.None)) { stream.Write(bytes, 0, bytes.Length); stream.Flush(); }
            stage = "提交采集文件";
            if (collectFileExists) System.IO.File.Replace(temp, path, null); else System.IO.File.Move(temp, path);
            temp = null; collectFileExists = true; collectFileHash = HashBytes(bytes); collectDirty = false; collectNotice = "未加密的采集文件已保存";
        } catch (Exception ex) {
            collectNotice = "采集保存失败（" + stage + "，" + ex.GetType().Name + "）；" +
                (shuttingDown ? "游戏正在退出，不会再自动重试。" : "内存数据保留，30 秒后重试。") + "请勿同时编辑或运行多个实例。";
            collectSaveAfter = Time.unscaledTime + 30f;
            SaveCollectionRecovery();
            try { Logger.LogWarning(collectNotice); } catch { }
        }
        finally {
            if (temp != null) try { System.IO.File.Delete(temp); } catch { }
            if (collectionLock != null) try { collectionLock.Dispose(); } catch { }
        }
    }
    private void SaveCollectionRecovery()
    {
        string temp = null;
        try {
            var sources = new List<string>(collected); sources.Sort(StringComparer.Ordinal);
            byte[] bytes = SerializeCollection(sources);
            if (bytes.Length > CollectByteLimit) throw new System.IO.InvalidDataException();
            byte[] hash = HashBytes(bytes);
            if (SameHash(hash, collectRecoveryHash) && collectRecoveryPath != null) {
                byte[] existing = ReadApiProfileBytes(collectRecoveryPath, CollectByteLimit);
                if (existing != null && SameHash(HashBytes(existing), hash)) {
                    collectNotice += " 相同数据的未加密恢复快照已保留在插件目录：" + System.IO.Path.GetFileName(collectRecoveryPath);
                    return;
                }
            }
            string path = CollectionPath() + ".recovery." + Guid.NewGuid().ToString("N") + ".json";
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = new System.IO.FileStream(temp, System.IO.FileMode.CreateNew, System.IO.FileAccess.Write, System.IO.FileShare.None)) {
                stream.Write(bytes, 0, bytes.Length); stream.Flush();
            }
            System.IO.File.Move(temp, path); temp = null;
            collectRecoveryHash = hash; collectRecoveryPath = path;
            collectNotice += " 已在插件目录创建未加密的恢复快照：" + System.IO.Path.GetFileName(path) + "；请妥善保管，主文件未更改。";
        } catch (Exception ex) {
            collectNotice += " 恢复快照保存失败（" + ex.GetType().Name + "）；退出后内存数据可能丢失。";
        } finally { if (temp != null) try { System.IO.File.Delete(temp); } catch { } }
    }
    private static byte[] SerializeCollection(IEnumerable<string> sources)
    {
        var entries = new List<CacheEntry>();
        foreach (string source in sources) entries.Add(new CacheEntry { source = source, translation = "" });
        using (var buffer = new System.IO.MemoryStream()) {
            new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(CacheFile)).WriteObject(buffer, new CacheFile { version = 1, entries = entries.ToArray() });
            return buffer.ToArray();
        }
    }
    private void CollectDialogText(Component component, string text)
    {
        if (mode != TranslationMode.Collect || !localCollectConfig.Value || String.IsNullOrWhiteSpace(text) || text.Length > OfflineSourceLimit) return;
        // Conservative rejection, not anonymization: source can contain mod/user data.
        // Placeholder tags such as <player> are retained literally, never expanded.
        if (Regex.IsMatch(text, @"(?i)(?:https?://|www\.|\b[\w.+-]+@[\w.-]+\.[a-z]{2,}\b|\b(?:password|passwd|api[_ -]?key|access[_ -]?token|secret|authorization|bearer)\b|密码|口令|密钥|令牌|身份证|手机号|邮箱|(?:[a-z]:\\|\\\\)[^\s]+|\b(?:\d[ -]?){7,}\d\b)", RegexOptions.CultureInvariant)) return;
        foreach (char ch in text) if (Char.IsControl(ch) && ch != '\r' && ch != '\n' && ch != '\t') return;
        CollectText(component, text);
    }
    private void CollectText(Component component, string text)
    {
        string previous, original;
        if (applied.TryGetValue(component, out previous) && text == previous && originals.TryGetValue(component, out original)) text = original;
        if (String.IsNullOrWhiteSpace(text) || text.Length < 2 || LooksNonTranslatable(text, OfflineSourceLimit) || IsProtectedBinding(text) || collected.Contains(text)) return;
        if (collected.Count >= CollectLimit) { collectNotice = "已达采集上限 " + CollectLimit + "；新文本未保存。"; return; }
        try {
            if (collectSerializedBytes < 0) collectSerializedBytes = SerializeCollection(collected).LongLength;
            // Compute the exact incremental JSON size using the same serializer as SaveCollection.
            long emptySize = SerializeCollection(new string[0]).LongLength;
            long singleSize = SerializeCollection(new string[] { text }).LongLength;
            long delta = singleSize - emptySize + (collected.Count == 0 ? 0 : 1);
            if (collectSerializedBytes + delta > CollectByteLimit) {
                collectNotice = "已达采集文件 16 MiB 上限；新文本未采集，已保存条目保留。";
                return;
            }
            collected.Add(text); collectSerializedBytes += delta;
            if (!collectDirty) collectSaveAfter = Time.unscaledTime + 2f; collectDirty = true;
        } catch (Exception ex) { collectNotice = "采集长度校验失败（" + ex.GetType().Name + "）；新文本未采集。"; }
    }
    private void ScanCollection()
    {
        if (!collectLoaded) LoadCollection();
        if (!collectReadable) { status = "采集文件不可读取，已暂停采集以防覆盖"; scanSummary = "未扫描：采集文件不可读取"; lastScan = null; return; }
        int before = collected.Count;
        foreach (var t in Resources.FindObjectsOfTypeAll<TMP_Text>()) if (IsCandidate(t)) CollectText(t, t.text);
        foreach (var t in Resources.FindObjectsOfTypeAll<Text>()) if (IsCandidate(t)) CollectText(t, t.text);
        scanSummary = "仅本地采集扫描"; lastScan = null;
        status = "本次新增 " + (collected.Count - before) + "；累计 " + collected.Count + "/" + CollectLimit;
    }

    private void ScanUi()
    {
        lastRequestScan = Time.unscaledTime;
        nextScan = lastRequestScan + ScanIntervalSeconds;
        nextCacheScan = lastRequestScan + 0.25f;
        scanBlockedByConcurrency = false;
        if (mode == TranslationMode.Disabled) { scanSummary = "未扫描：翻译模式已停用"; return; }
        if (mode == TranslationMode.Collect && localCollectConfig.Value) { ScanCollection(); return; }
        if (mode == TranslationMode.Offline && offlineConfig.Value) { ScanOffline(); return; }
        if (!enabledConfig.Value || !translateUiConfig.Value) { scanSummary = "未扫描：翻译或 UI 扫描已关闭"; lastScan = null; return; }
        Uri endpoint;
        bool endpointValid = ValidRequestEndpoint();
        if (!endpointValid) lastError = "URL 无效：请输入 HTTPS 地址（本机可使用 HTTP），且不要包含账号、密码、参数或片段。";
        var dead = new List<Component>(); foreach (var kv in originals) if (kv.Key == null) dead.Add(kv.Key); foreach (var c in dead) { originals.Remove(c); applied.Remove(c); }
        var deadUiFits = new List<Text>(); foreach (var kv in uiDropdownFits) if (kv.Key == null) deadUiFits.Add(kv.Key); foreach (var c in deadUiFits) uiDropdownFits.Remove(c);
        var deadTmpFits = new List<TMP_Text>(); foreach (var kv in tmpDropdownFits) if (kv.Key == null) deadTmpFits.Add(kv.Key); foreach (var c in deadTmpFits) tmpDropdownFits.Remove(c);
        SynchronizeCacheScope();
        if (!CacheReady()) { status = "缓存保存失败，暂停扫描以防混用配置"; scanSummary = "未扫描：缓存配置未同步"; lastScan = null; return; }
        var stats = new ScanStats();
        var cacheApply = new CacheApplyStats();
        int requests = 0;
        foreach (var t in Resources.FindObjectsOfTypeAll<TMP_Text>())
        {
            if (t.gameObject != null && t.gameObject.activeInHierarchy) stats.activeTmp++;
            if (!IsCandidate(t)) { stats.rejectedComponent++; continue; }
            if (string.IsNullOrWhiteSpace(t.text)) { stats.empty++; continue; }
            stats.candidates++;
            requests += Queue(t, t.text, requests, stats, cacheApply, endpointValid);
        }
        foreach (var t in Resources.FindObjectsOfTypeAll<Text>())
        {
            if (t.gameObject != null && t.gameObject.activeInHierarchy) stats.activeUi++;
            if (!IsCandidate(t)) { stats.rejectedComponent++; continue; }
            if (string.IsNullOrWhiteSpace(t.text)) { stats.empty++; continue; }
            stats.candidates++;
            requests += Queue(t, t.text, requests, stats, cacheApply, endpointValid);
        }
        scanBlockedByConcurrency = stats.concurrencyFull > 0;
        lastScan = stats;
        lastFullCacheApply = cacheApply;
        scanSummary = "最近一次完整请求扫描（按组件计数；活动指层级活动，不代表组件启用）";
        status = "扫描完成：" + requests + " 个新请求，缓存 " + cache.Count;
    }

    private void ScanCachedUi()
    {
        if (!CacheReady()) { lastQuickCacheApply = null; return; }
        var cacheApply = new CacheApplyStats();
        foreach (var t in Resources.FindObjectsOfTypeAll<TMP_Text>())
            if (IsCandidate(t) && !String.IsNullOrWhiteSpace(t.text)) ApplyCached(t, t.text, cacheApply, true);
        foreach (var t in Resources.FindObjectsOfTypeAll<Text>())
            if (IsCandidate(t) && !String.IsNullOrWhiteSpace(t.text)) ApplyCached(t, t.text, cacheApply, false);
        lastQuickCacheApply = cacheApply;
    }

    private void ApplyCached(Component component, string text, CacheApplyStats stats, bool isTmp)
    {
        string previous;
        if (applied.TryGetValue(component, out previous) && text == previous) return;
        string translated;
        if (IsProtectedBinding(text)) return;
        if ((TryLocalTerm(text, out translated) || cache.TryGetValue(text, out translated)) && SafeTokens(text, translated)) RecordCacheApply(stats, isTmp, Apply(component, text, translated));
    }

    private int Queue(Component component, string text, int count, ScanStats stats, CacheApplyStats cacheApply, bool endpointValid)
    {
        string previous;
        if (applied.TryGetValue(component, out previous)) {
            if (text == previous) { stats.alreadyApplied++; return 0; }
            applied.Remove(component); originals.Remove(component);
        }
        if (text.Length < 2 || LooksNonTranslatable(text, LongSourceLimit) || IsProtectedBinding(text)) { stats.filtered++; return 0; }
        string translated;
        if (TryLocalTerm(text, out translated)) { if (SafeTokens(text, translated)) { stats.cacheHit++; RecordCacheApply(cacheApply, component is TMP_Text, Apply(component, text, translated)); } return 0; }
        if (cache.TryGetValue(text, out translated)) { if (SafeTokens(text, translated)) { stats.cacheHit++; RecordCacheApply(cacheApply, component is TMP_Text, Apply(component, text, translated)); return 0; } stats.invalidCache++; cache.Remove(text); MarkCacheDirty(); }
        // Splitter restrictions apply only to new network requests, not validated cache hits.
        if (text.Length > LongChunkLimit) {
            string[] chunks;
            if (!LongTextSplitter.TrySplit(text, LongChunkLimit, LongPartLimit, out chunks)) { stats.filtered++; return 0; }
        }
        if (!endpointValid) return 0;
        float retry;
        if (pending.Contains(text)) { stats.pendingSame++; return 0; }
        if (pending.Count + dialogPending.Count >= 4) { stats.concurrencyFull++; return 0; }
        if (retryAfter.TryGetValue(text, out retry) && Time.unscaledTime < retry) { stats.backoff++; return 0; }
        if (count >= maxPerScanConfig.Value) { stats.scanLimit++; return 0; }
        pending.Add(text);
        StartCoroutine(RequestTranslation(component, text));
        stats.requests++;
        return 1;
    }

    private bool IsCandidate(Component c, bool allowTrackedDialog = false)
    {
        var dialogText = c as Text;
        if (!allowTrackedDialog && !applyingDialog && dialogText != null && dialogs.ContainsKey(dialogText)) return false;
        var go = c.gameObject;
        var graphic = c as UnityEngine.UI.Graphic;
        if (go == null || !go.activeInHierarchy || graphic == null || !graphic.isActiveAndEnabled || graphic.canvasRenderer == null || (!allowTrackedDialog && graphic.canvasRenderer.cull) || graphic.color.a <= 0f || go.GetComponentInParent<InputField>() != null || go.GetComponentInParent<TMP_InputField>() != null) return false;
        foreach (var group in go.GetComponentsInParent<CanvasGroup>()) if (group.isActiveAndEnabled && group.alpha <= 0f) return false;
        var canvas = go.GetComponentInParent<Canvas>();
        if (canvas == null || !canvas.isActiveAndEnabled) return false;
        bool inputNamed = false;
        for (Transform p = go.transform; p != null; p = p.parent) {
            string n = p.name.ToLowerInvariant();
            if (n.Contains("chat") || n.Contains("message") || n.Contains("playername") || n.Contains("username")) return false;
            if (n.Contains("input")) inputNamed = true;
        }
        if (go.name.StartsWith("[RF Translator]", StringComparison.Ordinal)) return false;
        if (inputNamed) {
            // A game menu may itself be named INPUT. Only exact local terms may pass;
            // real input fields and all other sensitive ancestors remain excluded.
            var tmp = c as TMP_Text; var ui = c as Text;
            string source = tmp != null ? tmp.text : ui != null ? ui.text : null;
            string ignored;
            if (source == null || (!TryLocalTerm(source, out ignored) &&
                !(applied.TryGetValue(c, out ignored) && source == ignored && originals.ContainsKey(c) && TryLocalTerm(originals[c], out ignored)))) return false;
        }
        return true;
    }

    // Exact UI labels only. Do not infer terms from substrings or modify the source casing.
    private static readonly Dictionary<string, string> localTerms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
        { "INPUT", "输入" }, { "Use", "使用" }, { "Slow Motion", "慢动作" },
        { "ALPHA", "透明度" }, { "DUCK", "鸭队" }, { "SPARROW", "雀队" },
        { "ASSAULT", "突击" }, { "MARKSMAN", "精确射手" }, { "CLOSE QUARTERS", "近距离作战" }, { "STEALTH", "潜行" },
        { "Open Loadout", "打开装备配置" }, { "View Map", "查看地图" }, { "View Scoreboard", "查看计分板" },
        { "Weapon 1", "武器 1" }, { "Weapon 2", "武器 2" }, { "Weapon 3", "武器 3" }, { "Weapon 4", "武器 4" }, { "Weapon 5", "武器 5" },
        { "Next Weapon", "下一武器" }, { "Previous Weapon", "上一武器" }, { "Fire Mode", "射击模式" },
        { "Next Scope / Zero Up", "下一瞄具 / 调高归零" }, { "Previous Scope / Zero Down", "上一瞄具 / 调低归零" },
        { "Scope Scroll Modifier", "瞄具滚轮组合键" }, { "Hold Button + Scroll to change sight", "按住按键并滚动以切换瞄具" },
        { "Vehicle Camera", "载具视角" }, { "Vehicle Countermeasures", "载具对抗措施" },
        { "Vehicle Seat 1", "载具座位 1" }, { "Vehicle Seat 2", "载具座位 2" }, { "Vehicle Seat 3", "载具座位 3" },
        { "Vehicle Seat 4", "载具座位 4" }, { "Vehicle Seat 5", "载具座位 5" }, { "Vehicle Seat 6", "载具座位 6" }, { "Vehicle Seat 7", "载具座位 7" },
        { "Car+Boat Forward/Reverse", "汽车和船前进/后退" }, { "Car+Boat Left/Right", "汽车和船左转/右转" },
        { "Heli Sensitivity", "直升机灵敏度" }, { "Heli Throttle Up/Down", "直升机油门增大/减小" },
        { "Heli Pitch Forward/Back", "直升机前仰/后仰" }, { "Heli Turn Left/Right", "直升机左转/右转" },
        { "Heli Roll Left/Right", "直升机左滚/右滚" }, { "Heli Auto Hover", "直升机自动悬停" },
        { "Plane Throttle Up/Down", "飞机油门增大/减小" }, { "Plane Pitch Forward/Back", "飞机俯仰向前/向后" },
        { "Plane Turn Left/Right", "飞机左转/右转" }, { "Plane Roll Left/Right", "飞机左滚/右滚" }, { "Plane Sensitivity", "飞机灵敏度" },
        { "Ravenscript Development", "RavenScript 开发" }, { "Toggle Console", "切换控制台" }, { "Reload Scripts (Test Mode only)", "重新加载脚本（仅测试模式）" },
        { "AIRCRAFT BASE SENSITIVITY", "飞机基础灵敏度" },
        { "AIRCRAFT AIMING SENSITIVITY", "飞机瞄准灵敏度" },
        { "AIRCRAFT CAM UP OFFSET", "飞机镜头向上偏移" },
        { "AIRCRAFT CAM AWAY OFFSET", "飞机镜头距离偏移" },
        { "Load Preset", "加载预设" }, { "Allow Joystick Binds", "允许绑定摇杆" },
        { "Joystick Deadzone", "摇杆死区" }, { "Move Front/Back", "前后移动" },
        { "Move Left/Right", "左右移动" }, { "Lean Left/Right", "左右侧身" },
        { "Jump", "跳跃" }, { "Crouch", "蹲下" }, { "Prone", "匍匐" },
        { "Sprint", "冲刺" }, { "Kick", "踢击" }, { "Squad Orders", "小队命令" },
        { "Open Squad Leader Kit", "打开小队长装备" }, { "Toggle Night Vision", "切换夜视仪" },
        { "Mouse Sensitivity", "鼠标灵敏度" }, { "Aim Up/Down", "上下瞄准" },
        { "Aim Left/Right", "左右瞄准" }, { "Fire", "开火" },
        { "Aim Down Sights", "瞄准射击" }, { "Raload", "重新装填" }, { "Reload", "重新装填" }
    };
    private bool TryLocalTerm(string source, out string translated) {
        translated = null;
        // Built-ins are Simplified Chinese only; other target languages retain normal API/cache behavior.
        string target = (targetLangConfig.Value ?? "").Trim();
        if (!String.Equals(target, "简体中文", StringComparison.OrdinalIgnoreCase) &&
            !String.Equals(target, "zh-CN", StringComparison.OrdinalIgnoreCase) &&
            !String.Equals(target, "Chinese (Simplified)", StringComparison.OrdinalIgnoreCase)) return false;
        string key = source.Trim();
        string value;
        if (!localTerms.TryGetValue(key, out value)) return false;
        int start = source.IndexOf(key, StringComparison.Ordinal);
        translated = source.Substring(0, start) + value + source.Substring(start + key.Length);
        return true;
    }
    private static bool IsProtectedBinding(string source) {
        string s = source.Trim();
        // Whole values only: never treat an action label containing a key name as a binding.
        return Regex.IsMatch(s, @"^(?:mouse\s*(?:\d+|[xyz][+-]|wheel(?:\s*(?:up|down))?)|(?:joystick|joy|gamepad)\s*(?:button\s*)?\d+|(?:left|right)\s*(?:shift|ctrl|control|alt)|(?:tab|space|enter|return|escape|esc|backspace|delete|insert|home|end|page\s*(?:up|down)|shift|ctrl|control|alt|caps\s*lock|up|down|left|right|f(?:[1-9]|1[0-9]|2[0-4])|[a-z0-9]))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private bool LooksNonTranslatable(string s, int maxLength = 500)
    {
        return s.Length > maxLength || Regex.IsMatch(s, @"^[\s\d\W_]+$");
    }

    private string RequestEndpoint() { return providerConfig.Value == "openai" ? NormalizeEndpoint(endpointConfig.Value) : (endpointConfig.Value ?? "").Trim(); }
    private bool ValidRequestEndpoint() {
        Uri uri; string provider = providerConfig.Value;
        if (!ValidProvider(provider) || !TryEndpoint(RequestEndpoint(), out uri)) return false;
        if (provider == "openai") return true;
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort) return false;
        return provider == "azure" ? uri.Host.Equals("api.cognitive.microsofttranslator.com", StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath == "/translate" : uri.Host.Equals("translation.googleapis.com", StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath == "/language/translate/v2";
    }
    private UnityWebRequest BuildRequest(string text, bool test, bool boundedDialog = false) {
        if (NetworkBlocked()) throw new InvalidOperationException("Local mode blocks network requests");
        string provider = providerConfig.Value, url = RequestEndpoint(), key = apiKeyConfig.Value;
        if (!ValidRequestEndpoint()) throw new ArgumentException("Invalid endpoint");
        string instruction = LoadTranslationPrompt() + "\nSource language: " + sourceLangConfig.Value + "; target language: " + targetLangConfig.Value + ".";
        string json = test ? "{\"model\":\"" + Escape(modelConfig.Value) + "\",\"stream\":false,\"temperature\":0,\"messages\":[{\"role\":\"user\",\"content\":\"Reply with OK only.\"}]}" : "{\"model\":\"" + Escape(modelConfig.Value) + "\",\"stream\":false,\"temperature\":0.1,\"messages\":[{\"role\":\"system\",\"content\":\"" + Escape(instruction) + "\"},{\"role\":\"user\",\"content\":\"" + Escape(text) + "\"}]}";
        var req = new UnityWebRequest(url, "POST");
        try { req.redirectLimit = 0; req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json)); req.downloadHandler = boundedDialog ? (DownloadHandler)new LimitedDialogDownload() : new DownloadHandlerBuffer(); req.SetRequestHeader("Content-Type", "application/json"); if (!String.IsNullOrEmpty(key)) req.SetRequestHeader("Authorization", "Bearer " + key); return req; }
        catch { req.Dispose(); throw; }
    }
    private string ParseTranslation(string provider, byte[] bytes, string contentType) {
        if (provider != "openai" || bytes == null) return null;
        string value, error;
        bool sse = !String.IsNullOrEmpty(contentType) && contentType.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase);
        bool ok = sse ? OpenAiResponseParser.TryParseSse(bytes, 256 * 1024, 32 * 1024, out value, out error) :
            OpenAiResponseParser.TryParseJson(bytes, 256 * 1024, 32 * 1024, out value, out error);
        return ok ? value : null;
    }
    private IEnumerator TestConnection()
    {
        if (NetworkBlocked()) { testStatus = "本地模式禁止连接测试"; yield break; }
        if (testing) yield break;
        testing = true;
        testStatus = "正在测试…";
        string scope = CurrentCacheScope(), provider = providerConfig.Value;
        int testGeneration = generation;
        UnityWebRequest request;
        try { request = BuildRequest("Hello", true, true); }
        catch (Exception) { testStatus = "测试失败：请检查服务类型、官方地址、密钥、区域及语言设置。"; testing = false; yield break; }
        using (var req = request)
        {
            activeRequests.Add(req);
            try {
            if (NetworkBlocked() || testGeneration != generation) yield break;
            req.timeout = 20;
            yield return req.SendWebRequest();
            if (testGeneration != generation || NetworkBlocked() || scope != CurrentCacheScope()) yield break;
            if (req.isNetworkError || req.isHttpError) { testStatus = ResponseError(req); }
            else if (!(req.downloadHandler is LimitedDialogDownload) || ((LimitedDialogDownload)req.downloadHandler).exceeded || String.IsNullOrWhiteSpace(ParseTranslation(provider, ((LimitedDialogDownload)req.downloadHandler).ResponseBytes(), req.GetResponseHeader("Content-Type")))) { testStatus = "服务响应不含有效译文，请检查服务类型和设置。"; }
            else { testStatus = "连接成功：接口返回内容。"; lastError = "暂无（连接测试成功）"; }
            } finally { activeRequests.Remove(req); if (testGeneration == generation) testing = false; }
        }
        if (testGeneration == generation) testing = false;
    }

    private bool DialogRequestValid(int token, int requestGeneration, string scope)
    {
        return isActiveAndEnabled && token == dialogRequestGeneration && requestGeneration == generation && dialogCloudConfig.Value && enabledConfig.Value && translateUiConfig.Value && !NetworkBlocked() && CacheReady() && scope == CurrentCacheScope();
    }
    private IEnumerator RequestDialogTranslation(string source, int token)
    {
        int requestGeneration = generation; string scope = CurrentCacheScope(), provider = providerConfig.Value;
        UnityWebRequest request = null;
        try {
            if (!DialogRequestValid(token, requestGeneration, scope)) yield break;
            try { request = BuildRequest(source, false, true); }
            catch (Exception) { lastError = "对话请求配置无效；保留原文。"; yield break; }
            using (request) {
                dialogRequests.Add(request); activeRequests.Add(request);
                if (!DialogRequestValid(token, requestGeneration, scope)) yield break;
                request.timeout = 20;
                yield return request.SendWebRequest();
                if (!DialogRequestValid(token, requestGeneration, scope)) yield break;
                var download = request.downloadHandler as LimitedDialogDownload;
                if (download == null || download.exceeded || request.isNetworkError || request.isHttpError) {
                    retryAfter[source] = Time.unscaledTime + 60; lastError = "对话请求失败或响应超出 256 KiB；保留原文。"; yield break;
                }
                string translated = ParseTranslation(provider, download.ResponseBytes(), request.GetResponseHeader("Content-Type"));
                if (!DialogRequestValid(token, requestGeneration, scope)) yield break;
                if (!String.IsNullOrWhiteSpace(translated) && SafeTokens(source, translated) && PlainDialog(translated, 1000)) { cache[source] = translated; MarkCacheDirty(); }
                else { retryAfter[source] = Time.unscaledTime + 60; lastError = "对话译文无效；保留原文。"; }
            }
        } finally {
            if (request != null) { activeRequests.Remove(request); dialogRequests.Remove(request); }
            int current; if (dialogPending.TryGetValue(source, out current) && current == token) dialogPending.Remove(source);
            if (scanBlockedByConcurrency) { nextScan = Mathf.Min(nextScan, Mathf.Max(Time.unscaledTime, lastRequestScan + 0.25f)); scanBlockedByConcurrency = false; }
        }
    }

    private bool UiRequestValid(Component component, string source, int requestGeneration, string scope)
    {
        if (!isActiveAndEnabled || NetworkBlocked() || !translateUiConfig.Value || generation != requestGeneration || !CacheReady() || scope != CurrentCacheScope() || component == null || !IsCandidate(component)) return false;
        var tmp = component as TMP_Text; var ui = component as Text;
        return tmp != null ? tmp.text == source : ui != null && ui.text == source;
    }

    private IEnumerator RequestTranslation(Component component, string source)
    {
        int requestGeneration = generation;
        string requestScope = CurrentCacheScope(), provider = providerConfig.Value;
        bool completed = false;
        try {
            string[] parts;
            if (source.Length <= LongChunkLimit) parts = new string[] { source };
            else if (!LongTextSplitter.TrySplit(source, LongChunkLimit, LongPartLimit, out parts)) yield break;
            var output = new StringBuilder();
            foreach (string part in parts) {
                if (!UiRequestValid(component, source, requestGeneration, requestScope)) yield break;
                // Keep boundary whitespace locally; models often trim it or alter line breaks.
                int first = 0, end = part.Length;
                while (first < end && Char.IsWhiteSpace(part[first])) first++;
                while (end > first && Char.IsWhiteSpace(part[end - 1])) end--;
                string prefix = part.Substring(0, first), suffix = part.Substring(end);
                if (first == end) { if (part.Length > LongOutputLimit - output.Length) yield break; output.Append(part); continue; }
                string body = part.Substring(first, end - first);
                UnityWebRequest request;
                try { request = BuildRequest(body, false, true); }
                catch (Exception) { lastError = "请求配置无效；请检查服务类型、地址、密钥、区域及语言。"; yield break; }
                using (request) {
                    activeRequests.Add(request);
                    try {
                        if (!UiRequestValid(component, source, requestGeneration, requestScope)) yield break;
                        request.timeout = 20;
                        yield return request.SendWebRequest();
                        if (!UiRequestValid(component, source, requestGeneration, requestScope)) yield break;
                        var download = request.downloadHandler as LimitedDialogDownload;
                        if (download == null || download.exceeded || request.isNetworkError || request.isHttpError) { CountDiagnostic(request.responseCode > 0 ? 4 : 7); lastError = "请求失败或响应超出 256 KiB；保留原文。"; yield break; }
                        string translated = ParseTranslation(provider, download.ResponseBytes(), request.GetResponseHeader("Content-Type"));
                        if (String.IsNullOrWhiteSpace(translated) || !SafeTokens(body, translated, 1000)) { CountDiagnostic(String.IsNullOrWhiteSpace(translated) ? 5 : 6); lastError = "译文无效；保留原文。"; yield break; }
                        translated = translated.Trim();
                        if (prefix.Length + translated.Length + suffix.Length > LongOutputLimit - output.Length) yield break;
                        output.Append(prefix).Append(translated).Append(suffix);
                    } finally { activeRequests.Remove(request); }
                }
            }
            string full = output.ToString();
            if (!UiRequestValid(component, source, requestGeneration, requestScope) || !SafeTokens(source, full, LongOutputLimit)) yield break;
            cache[source] = full; MarkCacheDirty(); Apply(component, source, full); status = "已翻译一条文本"; lastError = "暂无（最近一次请求成功）"; completed = true;
        } finally {
            if (requestGeneration == generation && pending.Remove(source) && !completed && UiRequestValid(component, source, requestGeneration, requestScope)) retryAfter[source] = Time.unscaledTime + 60;
            if (scanBlockedByConcurrency) { nextScan = Mathf.Min(nextScan, Mathf.Max(Time.unscaledTime, lastRequestScan + 0.25f)); scanBlockedByConcurrency = false; }
        }
    }

    private static string NormalizeEndpoint(string raw)
    {
        string value = (raw ?? "").Trim();
        Uri uri;
        if (!Uri.TryCreate(value, UriKind.Absolute, out uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            !String.IsNullOrEmpty(uri.UserInfo) || !String.IsNullOrEmpty(uri.Query) || !String.IsNullOrEmpty(uri.Fragment)) return value;
        string path = Regex.Replace(uri.AbsolutePath, "/+", "/").TrimEnd('/');
        if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) { }
        else if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) path += "/chat/completions";
        else if (path.Length == 0) path = String.Equals(uri.Host, "api.deepseek.com", StringComparison.OrdinalIgnoreCase) ? "/chat/completions" : "/v1/chat/completions";
        else path += "/chat/completions";
        return uri.GetLeftPart(UriPartial.Authority) + path;
    }

    private bool TryEndpoint(string raw, out Uri endpoint)
    {
        endpoint = null;
        if (!Uri.TryCreate((raw ?? "").Trim(), UriKind.Absolute, out endpoint)) return false;
        if (endpoint.UserInfo.Length > 0 || !String.IsNullOrEmpty(endpoint.Fragment) || !String.IsNullOrEmpty(endpoint.Query)) return false;
        return endpoint.Scheme == Uri.UriSchemeHttps || (endpoint.Scheme == Uri.UriSchemeHttp && endpoint.IsLoopback);
    }

    private string DescribeResponse(UnityWebRequest req)
    {
        string body = req.downloadHandler == null ? "" : req.downloadHandler.text ?? "";
        string rawType = req.GetResponseHeader("Content-Type") ?? "";
        string contentType = rawType.IndexOf("json", StringComparison.OrdinalIgnoreCase) >= 0 ? "JSON" : rawType.IndexOf("html", StringComparison.OrdinalIgnoreCase) >= 0 ? "HTML" : "其他/未知";
        string prefix = "HTTP " + req.responseCode + "；类型 " + contentType + "；字符数 " + body.Length + "；";
        if (String.IsNullOrWhiteSpace(body)) return prefix + "响应为空。";
        string trimmed = body.TrimStart();
        if (trimmed.StartsWith("<", StringComparison.Ordinal)) return prefix + "返回了 HTML 页面而非 API JSON；请核对服务商的 API 地址。";
        try
        {
            var data = JsonUtility.FromJson<ApiResponse>(body);
            if (Regex.IsMatch(body, @"""error""\s*:") && data != null && data.error != null) return prefix + "接口返回 error 对象；请检查模型、密钥和服务端配置。";
            if (data != null && data.choices != null && data.choices.Length > 0)
            {
                var choice = data.choices[0];
                string reason = choice == null ? "" : choice.finish_reason;
                if (reason != "stop" && reason != "length" && reason != "content_filter" && reason != "tool_calls") reason = "未知";
                return prefix + "choices 存在但 message.content 为空或不是字符串；finish_reason=" + reason + "。";
            }
            string[] fields = { "choices", "error", "object", "id", "message", "code", "data", "usage" };
            var found = new List<string>();
            foreach (string field in fields) if (Regex.IsMatch(body, "\\\"" + field + "\\\"\\s*:")) found.Add(field);
            return prefix + "无可用 choices；识别到的字段：" + (found.Count == 0 ? "无" : String.Join(", ", found.ToArray())) + "。";
        }
        catch { return prefix + "响应无法解析为 Chat Completions JSON。"; }
    }

    private string ResponseError(UnityWebRequest req)
    {
        long code = req.responseCode;
        if (code == 401 || code == 403) return "HTTP " + code + "：认证失败或无访问权限；请检查 apikey 和模型权限。";
        if (code == 404) return "HTTP 404：接口路径不存在；请检查 URL 是否为完整 chat/completions 地址。";
        if (code == 429) return "HTTP 429：请求过于频繁或服务端限制，请检查服务商状态并稍后重试。";
        if (code >= 500) return "HTTP " + code + "：服务端发生错误，请稍后重试。";
        if (code > 0) return "HTTP " + code + "：服务端拒绝请求；请检查 URL、模型和接口兼容性。";
        string error = req.error ?? "未知网络错误";
        if (!String.IsNullOrEmpty(apiKeyConfig.Value)) error = error.Replace(apiKeyConfig.Value, "[已隐藏]");
        error = Regex.Replace(error, @"https?://\S+", "[地址已隐藏]");
        if (error.Length > 200) error = error.Substring(0, 200);
        return "连接失败：" + error + "。请检查网络、证书和服务地址。";
    }

    private Font CreateSelectedFont()
    {
        string selected = fontSelectionConfig.Value ?? "default";
        if (selected == "default") return Font.CreateDynamicFontFromOSFont("Microsoft YaHei", 18);
        if (selected.StartsWith("os:", StringComparison.Ordinal)) {
            string family = selected.Substring(3);
            foreach (string name in systemFonts) if (String.Equals(name, family, StringComparison.OrdinalIgnoreCase)) return Font.CreateDynamicFontFromOSFont(name, 18);
        } else if (selected.StartsWith("file:", StringComparison.Ordinal)) {
            string path = selected.Substring(5);
            foreach (var entry in fontFiles) if (String.Equals(entry.FullPath, path, StringComparison.OrdinalIgnoreCase)) return new Font(entry.FullPath);
        }
        throw new InvalidOperationException("Selected font no longer available");
    }
    private void RefreshFonts()
    {
        try {
            string[] names = Font.GetOSInstalledFontNames() ?? new string[0];
            Array.Sort(names, StringComparer.OrdinalIgnoreCase);
            IList<FontCatalog.Entry> files = fontCatalog.List();
            systemFonts = names; fontFiles = files; fontLabels.Clear();
            foreach (var entry in files) {
                if (!entry.IsImported) continue;
                Font probe = null;
                try {
                    probe = new Font(entry.FullPath);
                    string[] families = probe == null ? null : probe.fontNames;
                    fontLabels[entry.FullPath] = families != null && families.Length > 0 && !String.IsNullOrEmpty(families[0]) ? families[0] : entry.Name;
                } catch (Exception) { fontLabels[entry.FullPath] = entry.Name; }
                finally { if (probe != null) Destroy(probe); }
            }
            fontNotice = "字体列表已刷新。";
        } catch (Exception e) { fontNotice = "刷新字体列表失败：" + e.GetType().Name; }
    }
    private void SwitchFont(string selection)
    {
        Restore();
        if (translatorSkin != null) { Destroy(translatorSkin); translatorSkin = null; }
        if (windowBackground != null) { Destroy(windowBackground); windowBackground = null; }
        ReleaseTmpFont(chineseTmpFont, chineseTmpSourceFont); chineseTmpFont = null; chineseTmpSourceFont = null;
        if (chineseFont != null) Destroy(chineseFont);
        chineseFont = null; fontAttempted = false; tmpFontAttempted = false;
        fontSelectionConfig.Value = selection;
        // Previously installed dialog fonts must stay alive for active game coroutines.
        // Forget the old font without destroying it; future dialog lines create the new selection.
        dialogLifetimeFont = null;
        try { Config.Save(); fontNotice = "字体选择已保存；正在重新加载。"; }
        catch (Exception e) { fontNotice = "字体配置保存失败：" + e.GetType().Name; }
        GetChineseFont(); GetChineseTmpFont();
        nextScan = 0; nextCacheScan = 0;
    }
    private void DrawFontSettings()
    {
        if (UiButton(showFonts ? "▼ 字体设置" : "▶ 字体设置")) pendingUiActions.Enqueue(() => showFonts = !showFonts);
        if (!showFonts) return;
        GUILayout.Label(UiText("当前字体：") + (fontSelectionConfig.Value ?? "default"));
        if (UiButton("使用默认字体")) pendingFontSelection = "default";
        if (UiButton("刷新字体列表")) pendingFontActions.Enqueue(() => { if (fontCatalog != null) RefreshFonts(); else fontNotice = "字体目录不可用。"; });
        UiLabel("输入本地字体文件路径（ttf / otf / ttc）：");
        InputName(); fontImportPath = GUILayout.TextField(fontImportPath, 4096);
        if (UiButton("导入字体")) {
            string importPath = fontImportPath.Trim().Trim('"');
            pendingFontActions.Enqueue(() => {
                try {
                    if (fontCatalog == null) throw new InvalidOperationException();
                    var imported = fontCatalog.Import(importPath);
                    RefreshFonts(); fontNotice = "已导入：" + (fontLabels.ContainsKey(imported.FullPath) ? fontLabels[imported.FullPath] : imported.Name);
                } catch (Exception e) { fontNotice = "导入失败：" + e.GetType().Name + "；请检查本地路径、格式和权限。"; }
            });
        }
        UiLabel("插件字体（仅导入项可删除）：");
        foreach (var entry in fontFiles) {
            GUILayout.BeginHorizontal();
            string label; if (!fontLabels.TryGetValue(entry.FullPath, out label)) label = entry.Name;
            if (entry.IsImported) label += " [导入 " + entry.ImportId.Substring(0, 8) + "]";
            if (GUILayout.Button(label)) pendingFontSelection = "file:" + entry.FullPath;
            if (entry.IsImported && UiButton("删除导入", GUILayout.Width(90))) {
                string importId = entry.ImportId, fullPath = entry.FullPath;
                pendingFontActions.Enqueue(() => {
                    try {
                        bool removed = fontCatalog.DeleteImport(importId);
                        if (removed && String.Equals(fontSelectionConfig.Value, "file:" + fullPath, StringComparison.OrdinalIgnoreCase)) pendingFontSelection = "default";
                        RefreshFonts(); fontNotice = removed ? "导入项已删除。" : "导入项不存在。";
                    } catch (Exception e) { fontNotice = "删除失败：" + e.GetType().Name; }
                });
            }
            GUILayout.EndHorizontal();
        }
        UiLabel("搜索系统字体：");
        InputName(); string search = GUILayout.TextField(fontSearch, 200);
        if (search != fontSearch) { string next = search; pendingUiActions.Enqueue(() => fontSearch = next); }
        // Reserve the vertical scrollbar even for short filtered lists, so button widths
        // and their centered labels do not jump when the result count changes.
        systemFontScroll = GUILayout.BeginScrollView(systemFontScroll, false, true, GUILayout.Height(180));
        foreach (string family in systemFonts) if (family.IndexOf(fontSearch, StringComparison.OrdinalIgnoreCase) >= 0 && GUILayout.Button(family)) pendingFontSelection = "os:" + family;
        GUILayout.EndScrollView();
        GUILayout.Label(UiDynamicNotice(fontNotice, "已导入：", "", "Imported: ", ""));
    }

    private Font GetChineseFont()
    {
        if (fontAttempted) return chineseFont;
        fontAttempted = true;
        try {
            chineseFont = CreateSelectedFont();
            if (chineseFont == null || !chineseFont.HasCharacter('中') || !chineseFont.HasCharacter('动') || !chineseFont.HasCharacter('突') || !chineseFont.HasCharacter('义')) {
                if (chineseFont != null) Destroy(chineseFont);
                chineseFont = null;
                fontNotice = "所选字体不可用或缺少中文字形；保留原文。";
                Logger.LogWarning("No usable local Chinese font found; original fonts retained.");
            }
        } catch (Exception e) {
            if (chineseFont != null) Destroy(chineseFont);
            chineseFont = null;
            fontNotice = "字体加载失败（" + e.GetType().Name + "）；保留原文。"; Logger.LogWarning("Local font initialization failed: " + e.GetType().Name);
        }
        return chineseFont;
    }

    // These objects are exclusively created for TMP and never belong to a game asset.
    private void ReleaseTmpFont(TMP_FontAsset asset, Font sourceFont)
    {
        if (asset != null) {
            try { if (asset.material != null) Destroy(asset.material); } catch (Exception) { Logger.LogWarning("TMP font cleanup failed at material."); }
            try {
                var atlases = asset.atlasTextures;
                if (atlases != null) {
                    var released = new HashSet<Texture2D>();
                    foreach (var atlas in atlases) if (atlas != null && released.Add(atlas)) Destroy(atlas);
                }
            } catch (Exception) { Logger.LogWarning("TMP font cleanup failed at atlas."); }
            try { Destroy(asset); } catch (Exception) { Logger.LogWarning("TMP font cleanup failed at asset."); }
        }
        try { if (sourceFont != null) Destroy(sourceFont); } catch (Exception) { Logger.LogWarning("TMP font cleanup failed at source font."); }
    }

    private TMP_FontAsset GetChineseTmpFont()
    {
        if (tmpFontAttempted) return chineseTmpFont;
        tmpFontAttempted = true;
        const string sample = "中文字体测试帜队岛屿时间单编辑鹰队认载枪动突义鸦";
        string[] candidates = fontSelectionConfig.Value == "default" ? new string[] { "msyh.ttc", "simhei.ttf", "simsun.ttc", "Microsoft YaHei", "SimHei", "SimSun" } : new string[] { fontSelectionConfig.Value };
        for (int i = 0; i < candidates.Length; i++) {
            bool fromFile = fontSelectionConfig.Value == "default" && i < 3;
            string name = (fromFile ? "file " : "OS ") + candidates[i];
            Font source = null;
            TMP_FontAsset asset = null;
            string stage = "source-font";
            int missingCount = -1; // Unknown until TMP completes the sample check.
            try {
                source = fontSelectionConfig.Value != "default" ? CreateSelectedFont() : fromFile
                    ? new Font(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), candidates[i]))
                    : Font.CreateDynamicFontFromOSFont(candidates[i], 18);
                if (source == null) { Logger.LogWarning("TMP font " + name + " failed at " + stage + "; missing glyphs=unknown."); continue; }
                stage = "asset-creation";
                asset = TMP_FontAsset.CreateFontAsset(source);
                if (asset == null) { Logger.LogWarning("TMP font " + name + " failed at " + stage + "; missing glyphs=unknown."); continue; }
                stage = "material";
                if (asset.material == null) { Logger.LogWarning("TMP font " + name + " failed at " + stage + "; missing glyphs=unknown."); continue; }
                // OS font fallback is not evidence that the TMP primary face has these glyphs.
                stage = "sample-validation";
                string missing;
                bool complete = asset.TryAddCharacters(sample, out missing, false);
                missingCount = String.IsNullOrEmpty(missing) ? 0 : missing.Length;
                if (!complete || missingCount != 0) {
                    Logger.LogWarning("TMP font " + name + " failed at " + stage + "; missing glyphs=" + missingCount + ".");
                    continue;
                }
                chineseTmpSourceFont = source;
                chineseTmpFont = asset;
                source = null;
                asset = null;
                return chineseTmpFont;
            } catch (Exception e) {
                Logger.LogWarning("TMP font " + name + " failed at " + stage + "; missing glyphs=" + (missingCount < 0 ? "unknown" : missingCount.ToString()) + "; exception=" + e.GetType().Name + ".");
            } finally {
                ReleaseTmpFont(asset, source);
            }
        }
        fontNotice = "所选字体无法创建 TMP 资源或缺少中文字形；保留原文。";
        Logger.LogWarning("TMP dynamic font unavailable or missing Chinese; original TMP fonts retained.");
        return null;
    }

    // Standard Unity/TMP dropdowns create a "Dropdown List" under the dropdown and
    // a Toggle for each item. Restrict fitting to this recognizable clone hierarchy;
    // custom implementations are deliberately left untouched.
    private static bool IsDropdownCloneItem(Component component) {
        bool item = false, list = false;
        for (Transform t = component.transform; t != null; t = t.parent) {
            if (t.GetComponent<Toggle>() != null) item = true;
            if (t.name == "Dropdown List" || t.name == "Dropdown List(Clone)") list = true;
            if (item && list && (t.GetComponent<Dropdown>() != null || t.GetComponent<TMP_Dropdown>() != null)) return true;
        }
        return false;
    }
    private static bool HasMaskAncestor(Component component) {
        for (Transform t = component.transform; t != null; t = t.parent)
            if (t.GetComponent<Mask>() != null || t.GetComponent<RectMask2D>() != null) return true;
        return false;
    }
    private void FitDropdownItem(Text text) {
        if (!IsDropdownCloneItem(text) || text.resizeTextForBestFit || text.fontSize <= 0 || uiDropdownFits.ContainsKey(text)) return;
        var s = new UiDropdownFitState { bestFit = text.resizeTextForBestFit, min = text.resizeTextMinSize, max = text.resizeTextMaxSize,
            installedBestFit = true, installedMin = Math.Max(1, (int)Math.Floor(text.fontSize * 0.75f)), installedMax = text.fontSize };
        uiDropdownFits[text] = s;
        text.resizeTextMinSize = s.installedMin; text.resizeTextMaxSize = s.installedMax; text.resizeTextForBestFit = true;
    }
    private void FitDropdownItem(TMP_Text text) {
        if (!IsDropdownCloneItem(text) || text.enableAutoSizing || text.fontSize <= 0 || tmpDropdownFits.ContainsKey(text)) return;
        var s = new TmpDropdownFitState { autoSize = text.enableAutoSizing, min = text.fontSizeMin, max = text.fontSizeMax,
            installedAutoSize = true, installedMin = Math.Max(1f, text.fontSize * 0.75f), installedMax = text.fontSize, size = text.fontSize };
        tmpDropdownFits[text] = s;
        text.fontSizeMin = s.installedMin; text.fontSizeMax = s.installedMax; text.enableAutoSizing = true;
    }

    private ApplyResult Apply(Component component, string source, string translated)
    {
        ApplyResult result = ApplyCore(component, source, translated);
        if (result != ApplyResult.Success) CountDiagnostic((int)result - 1);
        return result;
    }

    private ApplyResult ApplyCore(Component component, string source, string translated)
    {
        if (component == null || !IsCandidate(component)) return ApplyResult.ComponentChanged;
        var tmp = component as TMP_Text; var text = component as Text;
        if (tmp != null && tmp.text == source) {
            TMP_FontAsset font = GetChineseTmpFont();
            if (font == null) return ApplyResult.FontUnavailable;
            if (font != null) {
                // Validate actual printable text before replacing the component's font.
                // Rich-text tags and whitespace are handled by TMP rather than glyph lookup.
                string glyphs = tmp.richText ? Regex.Replace(translated, @"<[^>]*>", "") : translated;
                glyphs = Regex.Replace(glyphs, @"\s", "");
                try {
                    var required = new HashSet<uint>();
                    for (int i = 0; i < glyphs.Length; i++) {
                        if (Char.IsHighSurrogate(glyphs[i])) {
                            if (i + 1 >= glyphs.Length || !Char.IsLowSurrogate(glyphs[i + 1])) return ApplyResult.MissingGlyph;
                            required.Add((uint)Char.ConvertToUtf32(glyphs[i], glyphs[++i]));
                        } else if (Char.IsLowSurrogate(glyphs[i])) return ApplyResult.MissingGlyph;
                        else required.Add(glyphs[i]);
                    }
                    var missingBefore = new List<uint>();
                    foreach (uint code in required) if (!font.characterLookupTable.ContainsKey(code)) missingBefore.Add(code);
                    if (missingBefore.Count > 0) {
                        uint[] ignored;
                        font.TryAddCharacters(missingBefore.ToArray(), out ignored, false);
                    }
                    var missingAfter = new StringBuilder();
                    foreach (uint code in required) if (!font.characterLookupTable.ContainsKey(code)) missingAfter.Append(Char.ConvertFromUtf32((int)code));
                    if (missingAfter.Length > 0) { RecordMissingCodePoints(missingAfter.ToString()); return ApplyResult.MissingGlyph; }
                } catch (Exception e) {
                    // Counted in aggregate by Apply; avoid per-scan log spam.
                    return ApplyResult.GlyphPreparationFailed;
                }
                TmpFontState state;
                if (!originalTmpFonts.TryGetValue(tmp, out state) || tmp.font != state.installedFont) {
                    state = new TmpFontState { font = tmp.font, style = tmp.fontStyle, weight = tmp.fontWeight, material = tmp.fontSharedMaterial, installedFont = font };
                    originalTmpFonts[tmp] = state;
                }
                tmp.font = font;
                // TMP's font setter selects the new atlas material. For masked UI,
                // let TMP/MaskableGraphic derive the stencil material on rebuild;
                // never assign a shared material over a masked clone's rendering path.
                if (!HasMaskAncestor(tmp)) tmp.fontSharedMaterial = font.material;
                tmp.SetMaterialDirty();
                state.installedMaterial = tmp.fontSharedMaterial;
                tmp.fontStyle = tmp.fontStyle & ~FontStyles.Bold;
                tmp.fontWeight = FontWeight.Regular;
            }
            originals[component] = source; tmp.text = translated; FitDropdownItem(tmp); applied[component] = translated;
            return ApplyResult.Success;
        }
        else if (text != null && text.text == source) {
            Font font = GetChineseFont();
            if (font == null) return ApplyResult.FontUnavailable;
            string glyphs = text.supportRichText ? Regex.Replace(translated, @"<[^>]*>", "") : translated;
            try {
                foreach (char ch in glyphs) {
                    if (!Char.IsWhiteSpace(ch) && !font.HasCharacter(ch)) {
                        // Counted in aggregate by Apply; avoid per-scan log spam.
                        return ApplyResult.MissingGlyph;
                    }
                }
            } catch (Exception) { return ApplyResult.GlyphPreparationFailed; }
            if (font != null) {
                UiFontState state;
                if (!originalUiFonts.TryGetValue(text, out state) || text.font != state.installedFont) {
                    state = new UiFontState { font = text.font, style = text.fontStyle, installedFont = font };
                    originalUiFonts[text] = state;
                }
                text.font = font;
                if (text.fontStyle == FontStyle.Bold) text.fontStyle = FontStyle.Normal;
                else if (text.fontStyle == FontStyle.BoldAndItalic) text.fontStyle = FontStyle.Italic;
            }
            originals[component] = source; text.text = translated; FitDropdownItem(text); applied[component] = translated;
            return ApplyResult.Success;
        }
        return ApplyResult.ComponentChanged;
    }

    private string ExtractContent(string json)
    {
        try
        {
            var r = JsonUtility.FromJson<ApiResponse>(json);
            if (r != null && r.choices != null && r.choices.Length > 0 && r.choices[0] != null && r.choices[0].message != null && !String.IsNullOrWhiteSpace(r.choices[0].message.content)) return r.choices[0].message.content;
            var serializer = new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(WireResponse));
            using (var stream = new System.IO.MemoryStream(Encoding.UTF8.GetBytes(json)))
            {
                var parsed = serializer.ReadObject(stream) as WireResponse;
                return parsed != null && parsed.choices != null && parsed.choices.Length > 0 && parsed.choices[0] != null && parsed.choices[0].message != null ? parsed.choices[0].message.content : null;
            }
        }
        catch { return null; }
    }
    private string LoadTranslationPrompt()
    {
        string fallback = "Translate Ravenfield FPS game UI naturally. Conquest means 征服模式, not marketing. Return only translation; preserve placeholders, tags and numbers. Never add question marks unless present in source.";
        try {
            string path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Info.Location), "translation_prompt.txt");
            if (System.IO.File.Exists(path)) { string text = System.IO.File.ReadAllText(path, Encoding.UTF8); if (!String.IsNullOrWhiteSpace(text) && text.Length <= 16000) return text; }
        } catch (Exception e) { Logger.LogWarning("无法读取提示词文件: " + e.GetType().Name); }
        return fallback;
    }
    private bool SafeTokens(string source, string result, int maxLength = LongOutputLimit)
    {
        if (result.Length > maxLength) return false;
        if (result.IndexOf("<script", StringComparison.OrdinalIgnoreCase) >= 0) return false;
        string compact = Regex.Replace(result, @"\s+", "");
        string compactSource = Regex.Replace(source, @"\s+", "");
        string[] meta = { "不是Ravenfield游戏文本", "不是Ravenfield的游戏文本", "无法按照指定任务翻译", "无法按指定任务翻译", "请提供游戏内文本", "请提供游戏文本", "请提供需要翻译", "请提供要翻译", "无法翻译此文本", "无法进行翻译" };
        foreach (string phrase in meta) if (compact.IndexOf(phrase, StringComparison.OrdinalIgnoreCase) >= 0 && compactSource.IndexOf(phrase, StringComparison.OrdinalIgnoreCase) < 0) return false;
        if (source.IndexOf('?') < 0 && source.IndexOf('？') < 0 && (result.IndexOf('?') >= 0 || result.IndexOf('？') >= 0)) return false;
        string pattern = @"<[^>]*>|\{[^{}]+\}|%(?:\d+\$)?[-+0-9.]*[a-zA-Z]|%\w+%|\$\w+";
        var counts = new Dictionary<string, int>();
        foreach (Match m in Regex.Matches(source, pattern)) { int n; counts.TryGetValue(m.Value, out n); counts[m.Value] = n + 1; }
        foreach (Match m in Regex.Matches(result, pattern)) { int n; if (!counts.TryGetValue(m.Value, out n) || n == 0) return false; counts[m.Value] = n - 1; }
        foreach (int n in counts.Values) if (n != 0) return false;
        return true;
    }
    private void Restore()
    {
        foreach (var kv in originals) { if (kv.Key == null) continue; var tmp = kv.Key as TMP_Text; var text = kv.Key as Text; if (tmp != null && applied.ContainsKey(kv.Key) && tmp.text == applied[kv.Key]) tmp.text = kv.Value; else if (text != null && applied.ContainsKey(kv.Key) && text.text == applied[kv.Key]) text.text = kv.Value; }
        foreach (var kv in originalUiFonts) if (kv.Key != null && kv.Key.font == kv.Value.installedFont) {
            FontStyle installedStyle = kv.Value.style == FontStyle.Bold ? FontStyle.Normal : kv.Value.style == FontStyle.BoldAndItalic ? FontStyle.Italic : kv.Value.style;
            if (kv.Key.fontStyle == installedStyle) kv.Key.fontStyle = kv.Value.style;
            kv.Key.font = kv.Value.font;
        }
        foreach (var kv in originalTmpFonts) if (kv.Key != null && kv.Key.font == kv.Value.installedFont) {
            if (kv.Key.fontStyle == (kv.Value.style & ~FontStyles.Bold)) kv.Key.fontStyle = kv.Value.style;
            if (kv.Key.fontWeight == FontWeight.Regular) kv.Key.fontWeight = kv.Value.weight;
            bool restoreMaterial = kv.Key.fontSharedMaterial == kv.Value.installedMaterial;
            kv.Key.font = kv.Value.font;
            if (restoreMaterial && kv.Value.material != null && !HasMaskAncestor(kv.Key)) kv.Key.fontSharedMaterial = kv.Value.material;
            kv.Key.SetMaterialDirty();
        }
        foreach (var kv in uiDropdownFits) if (kv.Key != null) {
            if (kv.Key.resizeTextForBestFit == kv.Value.installedBestFit) kv.Key.resizeTextForBestFit = kv.Value.bestFit;
            if (kv.Key.resizeTextMinSize == kv.Value.installedMin) kv.Key.resizeTextMinSize = kv.Value.min;
            if (kv.Key.resizeTextMaxSize == kv.Value.installedMax) kv.Key.resizeTextMaxSize = kv.Value.max;
        }
        foreach (var kv in tmpDropdownFits) if (kv.Key != null) {
            if (kv.Key.enableAutoSizing == kv.Value.installedAutoSize) { kv.Key.enableAutoSizing = kv.Value.autoSize; if (kv.Key.fontSize >= kv.Value.installedMin && kv.Key.fontSize <= kv.Value.installedMax) kv.Key.fontSize = kv.Value.size; }
            if (kv.Key.fontSizeMin == kv.Value.installedMin) kv.Key.fontSizeMin = kv.Value.min;
            if (kv.Key.fontSizeMax == kv.Value.installedMax) kv.Key.fontSizeMax = kv.Value.max;
        }
        uiDropdownFits.Clear(); tmpDropdownFits.Clear();
        originalUiFonts.Clear();
        originalTmpFonts.Clear();
        applied.Clear();
        originals.Clear();
    }
    private static string Escape(string s) { var b = new StringBuilder(); foreach (char c in s ?? "") { if (c == '\\' || c == '"') { b.Append('\\'); b.Append(c); } else if (c < 32) b.Append("\\u" + ((int)c).ToString("x4")); else b.Append(c); } return b.ToString(); }

    // Only hashes configuration into filenames; cache contents are intentionally opt-in plaintext.
    private string CurrentCacheScope()
    {
        string[] values = providerConfig.Value == "openai" ? new string[] { RequestEndpoint(), modelConfig.Value, sourceLangConfig.Value, targetLangConfig.Value, apiKeyConfig.Value } : new string[] { providerConfig.Value, RequestEndpoint(), regionConfig.Value, modelConfig.Value, sourceLangConfig.Value, targetLangConfig.Value, apiKeyConfig.Value };
        var input = new StringBuilder();
        foreach (string value in values) { string v = value ?? ""; input.Append(v.Length).Append(':').Append(v); }
        using (var sha = System.Security.Cryptography.SHA256.Create())
        {
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(input.ToString()));
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }
    }
    private string CachePath(string scope)
    {
        return System.IO.Path.Combine(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Info.Location), "RFTranslatorCache"), scope + ".json");
    }
    private void SynchronizeCacheScope()
    {
        string scope = CurrentCacheScope();
        bool persist = persistCacheConfig.Value;
        if (scope != cacheScope)
        {
            if (cacheDirty && persistenceActive && (!cacheSaveFailed || Time.unscaledTime >= saveAfter)) SaveCache();
            // Do not silently discard unsaved changes on a failed write.
            if (cacheDirty && persistenceActive) return;
            CancelAllRequests(); Restore(); cache.Clear(); retryAfter.Clear(); selectedSource = null; cacheScope = scope;
            persistenceActive = persist;
            if (persist) LoadCache();
        }
        else if (persist != persistenceActive)
        {
            if (!persist && cacheDirty && (!cacheSaveFailed || Time.unscaledTime >= saveAfter)) SaveCache();
            if (!persist && cacheDirty) return;
            persistenceActive = persist;
            if (persist) { LoadCache(); MarkCacheDirty(); }
            else cacheNotice = "持久化已关闭；已有磁盘文件不会自动删除。";
        }
    }
    private void MarkCacheDirty()
    {
        if (!persistenceActive) return;
        cacheDirty = true; saveAfter = Time.unscaledTime + 2f;
    }
    private void LoadCache()
    {
        try
        {
            string path = CachePath(cacheScope);
            const int limit = 16 * 1024 * 1024;
            System.IO.FileStream input;
            bool legacyInput = false;
            try { input = System.IO.File.OpenRead(path); }
            catch (System.IO.FileNotFoundException) { input = null; }
            catch (System.IO.DirectoryNotFoundException) { input = null; }
            if (input == null) {
                string legacy = System.IO.Path.Combine(System.IO.Path.Combine(Paths.ConfigPath, "RFTranslatorCache"), cacheScope + ".json");
                try { input = System.IO.File.OpenRead(legacy); legacyInput = true; }
                catch (System.IO.FileNotFoundException) { cacheNotice = "本地缓存尚无文件"; return; }
                catch (System.IO.DirectoryNotFoundException) { cacheNotice = "本地缓存尚无文件"; return; }
            }
            CacheFile data;
            using (input)
            using (var buffer = new System.IO.MemoryStream()) {
                byte[] chunk = new byte[8192];
                int n;
                while ((n = input.Read(chunk, 0, Math.Min(chunk.Length, limit + 1 - (int)buffer.Length))) > 0) {
                    buffer.Write(chunk, 0, n);
                    if (buffer.Length > limit) throw new System.IO.InvalidDataException();
                }
                buffer.Position = 0;
                data = (CacheFile)new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(CacheFile)).ReadObject(buffer);
                if (data == null || data.version != 1 || data.entries == null) throw new System.IO.InvalidDataException();
                if (legacyInput) {
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                    buffer.Position = 0;
                    using (var destination = new System.IO.FileStream(path, System.IO.FileMode.CreateNew, System.IO.FileAccess.Write)) buffer.CopyTo(destination);
                    Logger.LogInfo("Existing translation cache copied to plugin directory; original preserved.");
                }
            }
            if (data == null || data.version != 1 || data.entries == null) throw new System.IO.InvalidDataException();
            foreach (var entry in data.entries)
                if (entry != null && !String.IsNullOrWhiteSpace(entry.source) && entry.source.Length <= LongSourceLimit &&
                    !String.IsNullOrWhiteSpace(entry.translation) && SafeTokens(entry.source, entry.translation) && !cache.ContainsKey(entry.source))
                    cache[entry.source] = entry.translation;
            cacheNotice = "已读取本地缓存（未加密）";
        }
        catch (Exception) { cacheNotice = "本地缓存读取失败；保留现有内存缓存，未覆盖文件。"; persistenceActive = false; }
    }
    private void SaveCache()
    {
        if (!cacheDirty || !persistenceActive || cacheScope == null) return;
        string temp = null;
        try
        {
            string path = CachePath(cacheScope);
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            var entries = new List<CacheEntry>();
            foreach (var pair in cache) entries.Add(new CacheEntry { source = pair.Key, translation = pair.Value });
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            const int limit = 16 * 1024 * 1024;
            using (var stream = new System.IO.FileStream(temp, System.IO.FileMode.CreateNew, System.IO.FileAccess.Write)) {
                new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(CacheFile)).WriteObject(stream, new CacheFile { version = 1, entries = entries.ToArray() });
                if (stream.Length > limit) throw new System.IO.InvalidDataException();
            }
            if (System.IO.File.Exists(path)) System.IO.File.Replace(temp, path, null);
            else System.IO.File.Move(temp, path);
            cacheDirty = false; cacheSaveFailed = false; cacheNotice = "本地缓存已保存（未加密）";
        }
        catch (Exception) { cacheSaveFailed = true; cacheNotice = "本地缓存保存失败；更改保留在内存，将重试。"; saveAfter = Time.unscaledTime + 30f; }
        finally { if (temp != null) try { if (System.IO.File.Exists(temp)) System.IO.File.Delete(temp); } catch { } }
    }
    private void OnDestroy() {
        if (versionBridge != null) { Destroy(versionBridge); versionBridge = null; }
        shuttingDown = true;
        // An abort failure must not prevent the final collection save or cleanup.
        try { CancelAllRequests(); } catch { }
        try { SaveCollection(); } catch { }
        try { RemoveDialogPrefix(); } catch { }
        try { RemoveDeployPostfix(); } catch { }
        try { SaveCache(); } catch { }
        try { Restore(); } catch { }
        if (translatorSkin != null) Destroy(translatorSkin);
        if (windowBackground != null) Destroy(windowBackground);
        if (controlBackground != null) Destroy(controlBackground);
        ReleaseTmpFont(chineseTmpFont, chineseTmpSourceFont); chineseTmpFont = null; chineseTmpSourceFont = null;
        if (chineseFont != null) Destroy(chineseFont);
    }

    private void OpenPromptFile()
    {
        try {
            string path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Info.Location), "translation_prompt.txt");
            if (!System.IO.File.Exists(path)) { lastError = "提示词文件不存在，请检查插件目录。"; return; }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = path, UseShellExecute = true });
        } catch (Exception ex) { lastError = "无法打开提示词文件：" + ex.GetType().Name; }
    }

    private void OnApplicationFocus(bool focused) { if (!focused) revealApiKey = false; }
    private void OnDisable() { CancelDialogRequests(); revealApiKey = false; recordingKey = false; capturePending = false; }

    private static bool TryUiColor(string value, out Color color) {
        color = Color.white;
        if (value == null) return false;
        string s = value.Trim().TrimStart('#'); int rgb;
        if (s.Length != 6 || !Int32.TryParse(s, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out rgb)) return false;
        color = new Color(((rgb >> 16) & 255) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, 1f); return true;
    }
    private static float UiLinear(float value) { return value <= .04045f ? value / 12.92f : Mathf.Pow((value + .055f) / 1.055f, 2.4f); }
    private static float UiLuminance(Color color) { return .2126f * UiLinear(color.r) + .7152f * UiLinear(color.g) + .0722f * UiLinear(color.b); }
    private static float UiContrast(Color a, Color b) { float x = UiLuminance(a), y = UiLuminance(b); return (Mathf.Max(x, y) + .05f) / (Mathf.Min(x, y) + .05f); }
    private static Color UiControlColor(Color bg, Color text) {
        Color candidate = Color.Lerp(bg, text, .18f); candidate.a = 1f;
        return UiContrast(candidate, text) >= 4.5f ? candidate : bg;
    }
    private static void UiTextColor(GUIStyle style, Color color) {
        style.normal.textColor = color; style.hover.textColor = color; style.active.textColor = color; style.focused.textColor = color;
        style.onNormal.textColor = color; style.onHover.textColor = color; style.onActive.textColor = color; style.onFocused.textColor = color;
    }
    private void UpdateAppearance() {
        int size = Mathf.Clamp(uiFontSizeConfig.Value, 12, 24);
        string theme = uiThemeConfig.Value ?? "Dark", bgValue = uiBackgroundConfig.Value ?? "", textValue = uiTextConfig.Value ?? "";
        if (appliedUiSize == size && appliedUiTheme == theme && appliedUiBackground == bgValue && appliedUiText == textValue) return;
        Color bg = new Color(.12f, .12f, .12f), text = Color.white;
        if (theme == "Light") { bg = new Color(.92f, .92f, .92f); text = Color.black; }
        else if (theme == "Blue") { bg = new Color(.08f, .15f, .25f); text = Color.white; }
        uiAppearanceWarning = "";
        if (theme == "Custom") {
            Color customBg, customText;
            if (TryUiColor(bgValue, out customBg) && TryUiColor(textValue, out customText) && UiContrast(customBg, customText) >= 4.5f) { bg = customBg; text = customText; }
            else uiAppearanceWarning = "配置中的自定义颜色无效或对比度低于 4.5:1，已临时回退深色；请重新设置。";
        } else if (theme != "Dark" && theme != "Light" && theme != "Blue") uiAppearanceWarning = "配置中的主题无效，已临时回退深色；请重新选择。";
        if (uiFontSizeConfig.Value != size) uiAppearanceWarning += " 配置中的字号超出 12–24，已临时限制。";
        Color control = UiControlColor(bg, text);
        windowBackground.SetPixel(0, 0, bg); windowBackground.Apply();
        controlBackground.SetPixel(0, 0, control); controlBackground.Apply();
        GUIStyle[] styles = { translatorSkin.window, translatorSkin.label, translatorSkin.button, translatorSkin.toggle, translatorSkin.textField, translatorSkin.textArea, translatorSkin.box };
        foreach (GUIStyle style in styles) { style.fontSize = size; UiTextColor(style, text); }
        // Dynamic fonts can have a line height larger than their nominal point size.
        // Preserve the skin's horizontal insets (notably the toggle checkmark), but
        // give all text rows enough vertical breathing room at every UI font size.
        GUIStyle[] flowing = { translatorSkin.label, translatorSkin.button, translatorSkin.toggle };
        foreach (GUIStyle style in flowing) {
            style.wordWrap = true;
            style.fixedHeight = 0;
            style.padding = new RectOffset(style.padding.left, style.padding.right, 6, 8);
        }
        translatorSkin.textField.fixedHeight = 0; translatorSkin.textArea.fixedHeight = 0;
        translatorSkin.textField.padding = new RectOffset(translatorSkin.textField.padding.left, translatorSkin.textField.padding.right, 6, 8);
        translatorSkin.textArea.padding = new RectOffset(translatorSkin.textArea.padding.left, translatorSkin.textArea.padding.right, 6, 8);
        translatorSkin.window.normal.background = windowBackground; translatorSkin.window.onNormal.background = windowBackground;
        GUIStyle[] controls = { translatorSkin.button, translatorSkin.textField, translatorSkin.textArea };
        foreach (GUIStyle style in controls) { style.normal.background = controlBackground; style.hover.background = controlBackground; style.active.background = controlBackground; style.focused.background = controlBackground; }
        appliedUiSize = size; appliedUiTheme = theme; appliedUiBackground = bgValue; appliedUiText = textValue;
    }
    private void SaveAppearance() {
        try { Config.Save(); uiAppearanceNotice = "外观设置已保存。"; }
        catch (Exception ex) { uiAppearanceNotice = "外观保存失败（本次仍生效）：" + ex.GetType().Name; }
    }
    private void DrawAppearance() {
        if (UiButton(showAppearance ? "▼ 窗口外观" : "▶ 窗口外观")) pendingUiActions.Enqueue(() => showAppearance = !showAppearance);
        if (!showAppearance) return;
        GUILayout.Label(UiText("仅影响此设置窗口，不改变游戏翻译字体。配色：") + (uiThemeConfig.Value == "Dark" ? UiText("深色") : uiThemeConfig.Value == "Light" ? UiText("浅色") : uiThemeConfig.Value == "Blue" ? UiText("蓝色") : uiThemeConfig.Value == "Custom" ? UiText("自定义") : uiThemeConfig.Value));
        string[] names = { "Dark", "Light", "Blue", "Custom" }, labels = { "深色", "浅色", "蓝色", "自定义" };
        for (int i = 0; i < names.Length; i++) { string name = names[i]; if (UiButton((uiThemeConfig.Value == name ? "● " : "") + UiText(labels[i]))) pendingUiActions.Enqueue(() => { uiThemeConfig.Value = name; SaveAppearance(); }); }
        UiLabel("窗口字号：" + Mathf.Clamp(uiFontSizeConfig.Value, 12, 24) + "（12–24）");
        GUILayout.BeginHorizontal();
        if (UiButton("字号 −")) pendingUiActions.Enqueue(() => { uiFontSizeConfig.Value = Mathf.Max(12, Mathf.Clamp(uiFontSizeConfig.Value, 12, 24) - 1); SaveAppearance(); });
        if (UiButton("字号 +")) pendingUiActions.Enqueue(() => { uiFontSizeConfig.Value = Mathf.Min(24, Mathf.Clamp(uiFontSizeConfig.Value, 12, 24) + 1); SaveAppearance(); });
        GUILayout.EndHorizontal();
        UiLabel("自定义背景与文字：六位 RGB 十六进制，如 202020、FFFFFF；对比度至少 4.5:1。");
        UiLabel("背景颜色"); InputName(); uiBackgroundInput = GUILayout.TextField(uiBackgroundInput, 7);
        UiLabel("文字颜色"); InputName(); uiTextInput = GUILayout.TextField(uiTextInput, 7);
        if (UiButton("应用自定义颜色")) pendingUiActions.Enqueue(() => { Color a, b; if (!TryUiColor(uiBackgroundInput, out a) || !TryUiColor(uiTextInput, out b)) { uiAppearanceNotice = "请输入六位 RGB 颜色值。"; return; } if (UiContrast(a, b) < 4.5f) { uiAppearanceNotice = "背景与文字对比度不足 4.5:1，未应用。"; return; } uiBackgroundConfig.Value = uiBackgroundInput.Trim().TrimStart('#').ToUpperInvariant(); uiTextConfig.Value = uiTextInput.Trim().TrimStart('#').ToUpperInvariant(); uiThemeConfig.Value = "Custom"; SaveAppearance(); });
        UiLabel(uiAppearanceNotice);
    }

    private void OnGUI()
    {
        if (!showWindow) { resizing = false; translatorInputFocused = false; revealApiKey = false; confirmCacheClear = false; return; }
        if (Event.current.type == EventType.MouseUp && Event.current.button == 0) revealApiKey = false;
        Event keyEvent = Event.current;
        if (recordingKey && !capturePending && keyEvent.type == EventType.KeyDown && keyEvent.keyCode != KeyCode.None) {
            KeyCode key = keyEvent.keyCode;
            if (Application.isFocused && (key == KeyCode.Escape || (!keyEvent.alt && !keyEvent.control && !keyEvent.shift && !keyEvent.command && ValidShortcutKey(key)))) { capturedKey = key; capturePending = true; }
            keyEvent.Use();
        }
        GUISkin oldSkin = GUI.skin;
        Color oldColor = GUI.color, oldBackgroundColor = GUI.backgroundColor, oldContentColor = GUI.contentColor;
        try {
            Font font = GetChineseFont();
            if (translatorSkin == null) { translatorSkin = Instantiate(oldSkin); if (font != null) translatorSkin.font = font; translatorSkin.label.wordWrap = true; translatorSkin.label.padding = new RectOffset(translatorSkin.label.padding.left, translatorSkin.label.padding.right, 4, 6); translatorSkin.toggle.padding = new RectOffset(translatorSkin.toggle.padding.left, translatorSkin.toggle.padding.right, 4, 6); if (windowBackground == null) windowBackground = new Texture2D(1, 1); if (controlBackground == null) controlBackground = new Texture2D(1, 1); appliedUiSize = -1; }
            UpdateAppearance();
            GUI.skin = translatorSkin; GUI.color = Color.white; GUI.backgroundColor = Color.white; GUI.contentColor = Color.white;
            window = GUI.Window(918273, window, DrawWindow, "RF In-Game Translator (" + WindowKeyName + ")");
            translatorInputFocused = !String.IsNullOrEmpty(GUI.GetNameOfFocusedControl());
        } finally { GUI.skin = oldSkin; GUI.color = oldColor; GUI.backgroundColor = oldBackgroundColor; GUI.contentColor = oldContentColor; }
        Event e = Event.current;
        if (resizing && e.type == EventType.MouseDrag)
        {
            Vector2 delta = e.mousePosition - resizeStart;
            float left = resizeRect.xMin, right = resizeRect.xMax, top = resizeRect.yMin, bottom = resizeRect.yMax;
            if ((resizeEdges & 1) != 0) left = Mathf.Clamp(left + delta.x, 0, right - 320);
            if ((resizeEdges & 2) != 0) right = Mathf.Clamp(right + delta.x, left + 320, Mathf.Max(left + 320, Screen.width));
            if ((resizeEdges & 4) != 0) top = Mathf.Clamp(top + delta.y, 0, bottom - 280);
            if ((resizeEdges & 8) != 0) bottom = Mathf.Clamp(bottom + delta.y, top + 280, Mathf.Max(top + 280, Screen.height));
            window = Rect.MinMaxRect(left, top, right, bottom);
            e.Use();
        }
        else if (resizing && e.type == EventType.MouseUp) { resizing = false; e.Use(); }
    }
    private void DrawCacheApplyCounts(string title, CacheApplyStats stats)
    {
        if (stats == null) { UiLabel(title + "：暂无"); return; }
        UiLabel(title + "（按有效缓存命中组件计数）");
        UiLabel("TMP 成功/字体不可用/缺字/字形准备异常/组件变化：" + stats.tmp.success + "/" + stats.tmp.fontUnavailable + "/" + stats.tmp.missingGlyph + "/" + stats.tmp.glyphPreparationFailed + "/" + stats.tmp.componentChanged);
        UiLabel("UI 成功/字体不可用/缺字/组件变化：" + stats.ui.success + "/" + stats.ui.fontUnavailable + "/" + stats.ui.missingGlyph + "/" + stats.ui.componentChanged);
    }
    private void DrawWindow(int id)
    {
        GUILayout.BeginVertical();
        if (GUILayout.Button("界面语言 / Language: " + (uiLanguageConfig.Value == "English" ? "English" : "中文"))) pendingUiActions.Enqueue(() => { uiLanguageConfig.Value = uiLanguageConfig.Value == "English" ? "中文" : "English"; try { Config.Save(); uiLanguageNotice = ""; } catch (Exception ex) { uiLanguageNotice = "Language save failed: " + ex.GetType().Name; } });
        if (!String.IsNullOrEmpty(uiLanguageNotice)) UiLabel(uiLanguageNotice);
        if (!String.IsNullOrEmpty(uiAppearanceWarning)) UiLabel(uiAppearanceWarning);
        string[] tabs = { "常规", "API", "缓存", "隐私/高级" };
        GUILayout.BeginHorizontal();
        for (int i = 0; i < tabs.Length; i++) {
            int tab = i;
            if (GUILayout.Button(UiText(tabs[i]) + (activeTab == i ? UiText("（当前页）") : ""))) {
                GUI.FocusControl(null);
                pendingUiActions.Enqueue(() => {
                    if (activeTab != tab) { activeTab = tab; confirmCacheClear = false; revealApiKey = false; recordingKey = false; capturePending = false; }
                });
            }
        }
        GUILayout.EndHorizontal();
        tabScroll[activeTab] = GUILayout.BeginScrollView(tabScroll[activeTab], GUILayout.ExpandHeight(true));
        if (activeTab == 0) {
        UiLabel("状态：" + status);
        GUILayout.Label(UiText("最近错误：") + (lastError.StartsWith("连接失败：", StringComparison.Ordinal) ? UiDynamicNotice(lastError, "连接失败：", "。请检查网络、证书和服务地址。；60 秒后重试，保留原文。", "Connection failed: ", ". Check the network, certificate and service address; retry in 60 seconds, original text retained.") : UiText(lastError)));
        UiLabel("翻译模式（在线模式会发送文本；每次启动需重新选择）");
        foreach (TranslationMode option in new[] { TranslationMode.Disabled, TranslationMode.Online, TranslationMode.Collect, TranslationMode.Offline }) {
            TranslationMode chosen = option;
            string label = option == TranslationMode.Disabled ? "停用" : option == TranslationMode.Online ? "在线翻译" : option == TranslationMode.Collect ? "仅本地采集" : "应用离线译文";
            if (uiLanguageConfig.Value == "English") label = option.ToString();
            if (GUILayout.Button((mode == option ? "● " : "○ ") + label)) pendingUiActions.Enqueue(() => SelectMode(chosen));
        }
        UiLabel(modeNotice);
        GUILayout.BeginHorizontal();
        UiLabel("仅本地采集（未加密保存；阻断本插件网络）");
        if (UiButton(uiLanguageConfig.Value == "English" ? "Open" : "打开", GUILayout.Width(70))) pendingUiActions.Enqueue(() => OpenLocalFolder(false));
        GUILayout.EndHorizontal();
        GUILayout.BeginHorizontal();
        UiLabel("应用离线译文（阻断本插件网络；采集优先）");
        if (UiButton(uiLanguageConfig.Value == "English" ? "Open" : "打开", GUILayout.Width(70))) pendingUiActions.Enqueue(() => OpenLocalFolder(true));
        GUILayout.EndHorizontal();
        if (!String.IsNullOrEmpty(folderNotice)) GUILayout.Label(folderNotice);
        dialogCloudConfig.Value = UiToggle(dialogCloudConfig.Value, "允许首次完整纯文本对话云翻译（默认关闭）");
        UiLabel("开启后对话原文将发送至所配置服务，可能含个人信息；过滤无法保证排除敏感内容。需同时启用翻译与 UI 扫描；未及时返回则保留原文。");
        if (UiButton("立即扫描")) pendingUiActions.Enqueue(() => ManualScan());
        UiLabel(manualScanNotice);
        if (UiButton(showModeSettings ? "▼ 采集与离线" : "▶ 采集与离线")) pendingUiActions.Enqueue(() => showModeSettings = !showModeSettings);
        if (showModeSettings) {
        UiLabel("采集结果未加密保存到插件旁 RFTranslatorPending.json，过滤无法保证排除敏感内容，请勿随意分享。");
        UiLabel("采集：" + collectNotice + "；累计 " + collected.Count + "/" + CollectLimit);
        UiLabel(dialogNotice + "；采集的带标签对话当前不会替换。");
        UiLabel("离线：" + offlineNotice);
        if (UiButton("重新读取离线译文")) pendingUiActions.Enqueue(() => { Restore(); LoadOffline(); nextScan = 0f; });
        }
        if (UiButton(showShortcutSettings ? "▼ 快捷键" : "▶ 快捷键")) pendingUiActions.Enqueue(() => showShortcutSettings = !showShortcutSettings);
        if (showShortcutSettings) {
        UiLabel("窗口快捷键：" + WindowKeyName + (recordingKey && !recordingScanKey ? "（按单键，Esc 取消）" : ""));
        if (UiButton("设置窗口快捷键")) { GUI.FocusControl(null); pendingUiActions.Enqueue(() => { recordingScanKey = false; recordingKey = true; keyNotice = "按单个按键；Esc 取消。"; }); }
        UiLabel("手动扫描快捷键：" + (scanKeyConfig.Value == KeyCode.None ? "已禁用" : scanKeyConfig.Value.ToString()) + (recordingKey && recordingScanKey ? "（按单键，Esc 取消）" : ""));
        if (UiButton("设置扫描快捷键")) { GUI.FocusControl(null); pendingUiActions.Enqueue(() => { recordingScanKey = true; recordingKey = true; keyNotice = "按单个按键；Esc 取消。"; }); }
        if (UiButton("禁用扫描快捷键")) pendingUiActions.Enqueue(() => { recordingKey = false; capturePending = false; scanKeyConfig.Value = KeyCode.None; try { Config.Save(); keyNotice = "扫描快捷键已禁用并保存。"; } catch (Exception ex) { keyNotice = "快捷键保存失败：" + ex.GetType().Name; } });
        UiLabel(keyNotice);
        }
        DrawAppearance();
        DrawFontSettings();
        } else if (activeTab == 1) {
        UiLabel("优先填写地址、模型和密钥并测试；仅在线模式可测试。");
        UiLabel("URL（自动补齐 chat/completions）"); InputName(); endpointConfig.Value = GUILayout.TextField(endpointConfig.Value);
        GUILayout.Label(UiText("服务：") + providerConfig.Value + UiText("；实际请求基础 URL：") + RequestEndpoint());
        if (providerConfig.Value != "openai") UiLabel("旧服务类型已不受支持，请选择 OpenAI 兼容配置；旧数据保留。");
        UiLabel("模型"); InputName(); modelConfig.Value = GUILayout.TextField(modelConfig.Value);
        UiLabel("apikey");
        GUILayout.BeginHorizontal();
        InputName(); apiKeyConfig.Value = revealApiKey && Application.isFocused ? GUILayout.TextField(apiKeyConfig.Value) : GUILayout.PasswordField(apiKeyConfig.Value, '*');
        Rect revealRect = GUILayoutUtility.GetRect(new GUIContent(UiText("按住显示")), GUI.skin.button, GUILayout.Width(90));
        Event revealEvent = Event.current;
        if (revealEvent.type == EventType.MouseDown && revealEvent.button == 0 && revealRect.Contains(revealEvent.mousePosition)) { revealApiKey = true; GUI.FocusControl(null); revealEvent.Use(); }
        GUI.Box(revealRect, UiText("按住显示"), GUI.skin.button);
        GUILayout.EndHorizontal();
        UiLabel("源语言（auto 为自动检测）"); InputName(); sourceLangConfig.Value = GUILayout.TextField(sourceLangConfig.Value);
        UiLabel("目标语言"); InputName(); targetLangConfig.Value = GUILayout.TextField(targetLangConfig.Value);
        UiLabel("连接测试发送固定消息 Reply with OK only.，不是游戏文本；可能产生费用。");
        if (UiButton("测试连接")) pendingUiActions.Enqueue(() => { if (NetworkBlocked()) testStatus = "仅在线模式可测试连接"; else StartCoroutine(TestConnection()); });
        GUILayout.Label(UiText("连接测试：") + (testStatus.StartsWith("连接失败：", StringComparison.Ordinal) ? UiDynamicNotice(testStatus, "连接失败：", "。请检查网络、证书和服务地址。", "Connection failed: ", ". Check the network, certificate and service address.") : UiText(testStatus)));
        DrawApiProfiles();
        } else if (activeTab == 2) {
        UiLabel("内存缓存条数：" + cache.Count);
        UiLabel("磁盘保存关闭时，已有磁盘文件不会删除；清除仅作用于当前配置范围的内存缓存，开启保存时才会尝试更新磁盘，可能延后或失败。");
        persistCacheConfig.Value = UiToggle(persistCacheConfig.Value, "允许本地未加密保存翻译缓存（可能包含敏感文本）");
        if (!confirmCacheClear) {
            if (UiButton("清除当前缓存…")) pendingUiActions.Enqueue(() => { confirmCacheClear = true; confirmCacheScope = CurrentCacheScope(); });
        } else {
            UiLabel("确认清除当前缓存？不会恢复已替换文本；磁盘缓存的更新可能延后或失败。");
            GUILayout.BeginHorizontal();
            if (UiButton("确认清除")) pendingUiActions.Enqueue(() => { if (confirmCacheClear && confirmCacheScope == CurrentCacheScope()) { CancelAllRequests(); cache.Clear(); selectedSource = null; MarkCacheDirty(); } confirmCacheClear = false; });
            if (UiButton("取消")) pendingUiActions.Enqueue(() => confirmCacheClear = false);
            GUILayout.EndHorizontal();
        }
        UiLabel("缓存状态：" + cacheNotice);
        if (UiButton("打开提示词文件")) OpenPromptFile();
        UiLabel("译文详情请使用外置窗口（需启用本地缓存）。");
        } else {
        UiLabel("隐私警告：在线模式可能发送敏感文本；密钥及本地文件可能未加密。");
        if (UiButton((showPrivacy ? "▼ " : "▶ ") + UiText("隐私详情"))) pendingUiActions.Enqueue(() => showPrivacy = !showPrivacy);
        if (showPrivacy) {
        UiLabel("在线翻译会向所配置服务发送界面文本；启用对话联网后也可能发送对话原文。连接测试发送固定消息 Reply with OK only.；过滤不能保证排除隐藏内容和个人信息，敏感界面请勿启用；已发送内容无法撤回。");
        UiLabel("仅本地采集和离线译文模式会阻断本插件网络（包括连接测试），同时启用时采集优先。采集文本和可选翻译缓存未加密保存在本机，可能含敏感信息，关闭功能不会删除已有文件。");
        UiLabel("API 密钥在本机当前 BepInEx 配置中未加密保存；用户配置使用 Windows 当前用户 DPAPI 加密，同账户程序或管理员仍可能访问；旧版未加密文件不会自动删除。");
        }
        if (UiButton(showScanSettings ? "▼ 扫描设置" : "▶ 扫描设置")) pendingUiActions.Enqueue(() => showScanSettings = !showScanSettings);
        if (showScanSettings) {
        translateUiConfig.Value = UiToggle(translateUiConfig.Value, "扫描 Unity UI / TextMeshPro");
        UiLabel("扫描间隔（秒，最小 0.25）：");
        InputName(); scanIntervalText = GUILayout.TextField(scanIntervalText, 32);
        if (UiButton("应用扫描间隔")) pendingUiActions.Enqueue(() => { float value; if (Single.TryParse(scanIntervalText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value) && !Single.IsNaN(value) && !Single.IsInfinity(value) && value >= 0.25f) { ScanIntervalSeconds = value; try { Config.Save(); } catch (Exception ex) { lastError = "扫描间隔保存失败：" + ex.GetType().Name; } scanIntervalText = ScanIntervalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture); } else lastError = "请输入不小于 0.25 的有限数字。"; });
        }
        if (UiButton(showDeveloperOptions ? "▼ 开发者选项" : "▶ 开发者选项（默认折叠）")) pendingUiActions.Enqueue(() => showDeveloperOptions = !showDeveloperOptions);
        if (showDeveloperOptions) {
        localDiagnosticsConfig.Value = UiToggle(localDiagnosticsConfig.Value, "允许将聚合诊断写入插件目录 local-diagnostics.log（默认关闭）");
        UiLabel("仅记录失败类别计数与去重缺失码点，不记录密钥、URL、原文或译文；码点仍可能推测或恢复部分文字，请谨慎分享。最多每 30 秒写入一次，文件上限 4 KiB，关闭后文件不会删除。");
        UiLabel(diagnosticsNotice);
        UiLabel(scanSummary);
        if (lastScan != null) {
            UiLabel("活动组件 TMP/UI：" + lastScan.activeTmp + " / " + lastScan.activeUi + "；组件排除（含非活动）：" + lastScan.rejectedComponent + "；空白：" + lastScan.empty);
            UiLabel("候选（组件合规且非空）：" + lastScan.candidates + "；已应用：" + lastScan.alreadyApplied + "；文本过滤：" + lastScan.filtered + "；有效缓存命中：" + lastScan.cacheHit);
            UiLabel("同文请求中：" + lastScan.pendingSame + "；并发已满：" + lastScan.concurrencyFull + "；退避：" + lastScan.backoff + "；本轮限额：" + lastScan.scanLimit + "；新增请求：" + lastScan.requests);
            UiLabel("无效缓存移除：" + lastScan.invalidCache + "（可与后续请求结果重叠）；按原判断顺序归类；缓存命中不代表成功应用。缓存快速扫描不计入。");
        }
        DrawCacheApplyCounts("最近完整扫描缓存应用", lastFullCacheApply);
        DrawCacheApplyCounts("最近快速扫描缓存应用", lastQuickCacheApply);
        }
        }
        GUILayout.EndScrollView();
        GUILayout.BeginHorizontal();
        UiLabel("仅支持 UI/TMP；" + WindowKeyName + " 关闭窗口。", GUILayout.ExpandWidth(true));
        GUIStyle versionStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.LowerRight, wordWrap = false };
        GUILayout.Label("beta 0.5", versionStyle, GUILayout.Width(versionStyle.CalcSize(new GUIContent("beta 0.5")).x));
        GUILayout.Space(22); // Keep the bottom-right resize hit area clear.
        GUILayout.EndHorizontal();
        GUILayout.EndVertical();
        Event e = Event.current;
        if (e.type == EventType.MouseDown && e.button == 0)
        {
            const float border = 9f;
            int edges = 0;
            if (e.mousePosition.x <= border) edges |= 1;
            if (e.mousePosition.x >= window.width - border || (e.mousePosition.x >= window.width - 22 && e.mousePosition.y >= window.height - 22)) edges |= 2;
            if (e.mousePosition.y <= border) edges |= 4;
            if (e.mousePosition.y >= window.height - border || (e.mousePosition.x >= window.width - 22 && e.mousePosition.y >= window.height - 22)) edges |= 8;
            if (edges != 0) { resizing = true; resizeEdges = edges; resizeStart = GUIUtility.GUIToScreenPoint(e.mousePosition); resizeRect = window; e.Use(); }
        }
        GUI.DragWindow(new Rect(10, 10, Mathf.Max(0, window.width - 20), 18));
    }
}
