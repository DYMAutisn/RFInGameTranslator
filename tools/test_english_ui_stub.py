"""Run the production EnglishUi table and UiText method in an isolated fake harness.

No plugin or network dependencies are loaded. Compilation output lives in the OS
 temporary directory; the production source is only read, never modified.
"""
from pathlib import Path
import hashlib
import subprocess
import tempfile

source = (Path(__file__).parent / 'InGameTranslator.cs').read_text(encoding='utf-8-sig')
start = source.index('    private static readonly string[,] EnglishUi = {')
end = source.index('    // User-supplied dynamic values', start)
production = source[start:end]
print('EnglishUi + UiText SHA256:', hashlib.sha256(production.encode('utf-8')).hexdigest(), flush=True)

harness = r'''
using System;
using System.Text;
class Entry { public string Value; }
class Harness {
    Entry uiLanguageConfig;
''' + production + r'''
    static int count;
    static void Equal(string expected, string actual, string name) {
        count++;
        if (expected != actual) throw new Exception(name + ": expected [" + expected + "] actual [" + actual + "]");
        Console.WriteLine("PASS " + name);
    }
    static void Main() {
        var h = new Harness();
        Equal(null, h.UiText(null), "null text");
        Equal("状态：", h.UiText("状态："), "null config");
        h.uiLanguageConfig = new Entry { Value = "中文" };
        Equal("状态：", h.UiText("状态："), "non-English unchanged");
        h.uiLanguageConfig.Value = "English";
        Equal("Translation mode (online mode sends text; select it again on each launch)", h.UiText("翻译模式（在线模式会发送文本；每次启动需重新选择）"), "translation mode label");
        Equal("Current mode: Disabled", h.UiText("当前模式：Disabled"), "current disabled mode");
        Equal("Local mode is off; test the connection again", h.UiText("本地模式已关闭，请重新测试"), "local mode disabled notice");
        Equal("Encrypted custom profiles loaded; current settings are unchanged.", h.UiText("已读取加密自定义配置；当前配置未改变。"), "encrypted profiles loaded notice");
        Equal("Status: ", h.UiText("状态："), "status");
        Equal("Last error: None", h.UiText("最近错误：暂无"), "last error and no error");
        Equal("Dialog protection installed; cached translations can display character by character, and cloud translation will attempt to display after printing finishes; story-dialog source collection hook unavailable", h.UiText("对话保护已安装；缓存可逐字显示，云翻译将在打印结束后尝试显示；剧情原文采集钩子不可用"), "story hook suffix");
        Equal("Only UI/TMP supported; ; story dialog remains in the original language and can be collected locally", h.UiText("仅支持 UI/TMP；；剧情对话暂保留原文，可本地采集"), "story original suffix");
        Equal("; collected tagged dialog is not currently replaced.", h.UiText("；采集的带标签对话当前不会替换。"), "tagged story suffix");
        Equal("None (connection test succeeded)", h.UiText("暂无（连接测试成功）"), "longest match beats shorter prefix 暂无");
        Equal("No full scan yet", h.UiText("尚无完整扫描"), "complete scan status");
        Equal("Dialog request failed or response exceeded 256 KiB; original text retained.", h.UiText("对话请求失败或响应超出 256 KiB；保留原文。"), "longest match against request failure substring");
        Equal("x🦅unknown", h.UiText("x🦅unknown"), "unmatched characters preserved");
        Console.WriteLine("PASS total " + count);
    }
}
'''
with tempfile.TemporaryDirectory(prefix='english_ui_test_') as tmp:
    p = Path(tmp)
    (p / 'test.cs').write_text(harness, encoding='utf-8-sig')
    compiler = r'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    build = subprocess.run([compiler, '/nologo', '/out:' + str(p / 'test.exe'), str(p / 'test.cs')], capture_output=True, text=True)
    if build.returncode:
        print(build.stdout, build.stderr)
        raise SystemExit(build.returncode)
    result = subprocess.run([str(p / 'test.exe')], capture_output=True, text=True, encoding='utf-8', errors='replace')
    print(result.stdout, end='')
    if result.stderr:
        print(result.stderr)
    raise SystemExit(result.returncode)
