# RF In-Game Translator · beta1.0

Ravenfield 游戏内翻译插件 / An in-game translation plugin for Ravenfield

[简体中文](#简体中文) · [English](#english)

---

## 简体中文

RF In-Game Translator 是一个基于 **BepInEx 5 Mono** 的 Ravenfield 插件。它尝试识别活动的 Unity UI Text 和 TextMeshPro 文本，使用用户配置的 OpenAI Chat Completions 兼容服务翻译并替换界面文字，也提供本地采集与离线译文模式。

> **测试版提示：** beta1.0 尚未完成所有游戏内与服务兼容性测试。部分界面、模组、剧情对话、复杂文本和字体可能无法正常翻译或显示。

### 功能

- **在线翻译**：将符合条件的界面文本发送到用户配置的兼容接口；支持设置接口地址、模型、密钥和语言。
- **本地采集**：将符合条件的原文保存到本地，供后续整理和翻译；此模式阻断本插件的网络请求。
- **离线译文**：读取本地离线译文，不使用在线翻译请求。
- **翻译缓存**：复用已有译文；磁盘缓存需要自行启用。
- **游戏内设置**：默认按 `F6` 打开窗口，可调整模式、API、字体、缓存及快捷键。
- **可编辑提示词**：通过 `translation_prompt.txt` 调整翻译要求和术语；`TALON` 按提示词要求保留原文。
- **查看器**：附带 Python 查看器，用于查看、导出和导入相关文本。

### 重要限制

- 在线模式会把符合条件的游戏或模组文本发送给所配置的服务。过滤只是启发式处理，**不能保证排除聊天、玩家名或其他敏感信息**。
- 密钥可能以明文保存在当前 BepInEx 配置中；采集文件和可选缓存也未加密。分享日志或上传文件前请检查，**不要上传真实配置、密钥、缓存或采集数据**。
- 当前 `DialogCanvas` 剧情显示路径的实验性译文替换已关闭，相关对话可能保留原文；成功采集原文不代表已生成或应用译文。
- 长文本在线翻译会分块，受长度、格式、服务响应与字体限制；富文本、占位符及部分 Unicode 文本可能被保守拒绝。不能保证所有长文本均可翻译。
- 本包默认请求非流式响应；能解析部分完整 SSE 响应，但**不会主动请求流式或边接收边显示**。
- 字体缺字、界面更新、游戏版本、其他翻译插件以及模组实现均可能影响结果。首次联网翻译存在延迟。

### 环境要求

- Windows 版 Ravenfield。
- 与游戏兼容的 **BepInEx 5 Mono**。
- 使用在线模式时，需要自行配置兼容 OpenAI Chat Completions 的服务及模型；服务可能产生费用，请自行了解其条款。
- 使用查看器时，需要 Python 3 和 tkinter。

### 安装与使用

1. 退出 Ravenfield，并确认已安装 BepInEx 5 Mono。
2. 将 `release/RFInGameTranslator.dll` 与 `translation_prompt.txt` 放入游戏目录的 `BepInEx/plugins/RFInGameTranslator/` 文件夹；文件夹不存在时可自行创建。
3. 如目标目录已有经过修改的提示词，**请先备份并手动合并**，不要直接覆盖。
4. 启动游戏，按 `F6` 打开设置。根据需要选择停用、在线、本地采集或离线译文模式。
5. 使用在线模式前，配置服务地址、模型、密钥和语言，并确认允许发送界面文本。在线模式每次启动后需要重新选择。

编辑采集或离线文件前请退出游戏并备份。`RFTranslatorPending.json` 用于保存采集原文，不是已经翻译完成的离线译文；离线格式请参考仓库中的示例和说明。

### 从源码构建

项目目标框架为 **.NET Framework 4.7.2**。需要 .NET SDK、已安装的 Ravenfield 与 BepInEx 依赖。构建前修改 `InGameTranslator.csproj` 中的 `GameDir`，使其指向本机游戏目录：

```powershell
dotnet build InGameTranslator.csproj -c Release
```

构建还需要还原项目声明的 .NET Framework 引用程序集包。游戏、Unity、BepInEx 和 Harmony 的程序集不随本仓库提供；使用与再分发请遵循各自许可。

### 版本说明

插件展示给用户和版本接口的版本为 `beta1.0`；BepInEx 元数据使用数字版本 `1.0.0`。本仓库中的发布包应以实际 DLL 和源码为准。

### 隐私与反馈

提交问题前，请移除密钥、身份信息、完整私人路径以及不愿公开的游戏文本。可以提供游戏版本、插件版本、使用的模式、复现步骤及经过脱敏的错误信息。

### 许可证

**项目许可证尚未指定。** 仓库所有者应在公开发布前选择并添加 `LICENSE`。第三方依赖适用各自的许可。

---

## English

RF In-Game Translator is a **BepInEx 5 Mono** plugin for Ravenfield. It attempts to detect active Unity UI Text and TextMeshPro content, translate it through a user-configured OpenAI Chat Completions-compatible service, and replace the displayed text. Local collection and offline translation modes are also available.

> **Beta notice:** beta1.0 has not completed all in-game and service compatibility tests. Some interfaces, mods, story dialogue, complex text, or fonts may not translate or display correctly.

### Features

- **Online translation:** sends eligible UI text to a compatible service you configure, with settings for endpoint, model, key, and languages.
- **Local collection:** saves eligible source text locally for later processing; this mode blocks the plugin's network requests.
- **Offline translations:** loads local translations without online translation requests.
- **Translation cache:** reuses existing translations; disk persistence is opt-in.
- **In-game settings:** press `F6` by default to configure modes, API, fonts, caching, and shortcuts.
- **Editable prompt:** customize translation instructions and terminology in `translation_prompt.txt`; the prompt instructs the model to preserve `TALON` unchanged.
- **Viewer:** includes a Python viewer for inspecting, exporting, and importing relevant text.

### Important limitations

- Online mode sends eligible game or mod text to your configured service. Filtering is heuristic and **cannot guarantee that chat, player names, or other sensitive information is excluded**.
- API keys may be stored in plaintext in the current BepInEx configuration. Collected text and optional caches are also unencrypted. Review files before sharing; **do not upload real configuration, keys, caches, or collected data**.
- Experimental translation replacement for the `DialogCanvas` story-dialogue display path is currently disabled, so those lines may remain untranslated. Collecting a line does not mean a translation has been generated or applied.
- Long online text is split into chunks and remains subject to length, formatting, response, and font limits. Rich text, placeholders, and some Unicode content may be conservatively rejected. Not all long text is guaranteed to translate.
- This package requests non-streaming responses by default. It can parse some complete SSE responses, but **does not actively request streaming or display text as it arrives**.
- Missing font glyphs, UI updates, game versions, other translation plugins, and mod implementations may affect results. Initial online translation takes time.

### Requirements

- Ravenfield for Windows.
- **BepInEx 5 Mono** compatible with your game version.
- For online mode, a separately configured OpenAI Chat Completions-compatible service and model. Service charges may apply; review the provider's terms.
- For the viewer, Python 3 and tkinter.

### Installation and usage

1. Exit Ravenfield and ensure BepInEx 5 Mono is installed.
2. Place `release/RFInGameTranslator.dll` and `translation_prompt.txt` in `BepInEx/plugins/RFInGameTranslator/` under the game directory. Create the folder if needed.
3. If you already customized the prompt file, **back it up and merge changes manually** rather than overwriting it.
4. Start the game and press `F6`. Select disabled, online, local collection, or offline translation mode as appropriate.
5. Before enabling online mode, configure the endpoint, model, key, and languages, and confirm that you want UI text sent to the service. Online mode must be selected again after each launch.

Exit the game and back up data before editing collection or offline files. `RFTranslatorPending.json` contains collected source text; it is not a completed offline translation file. See the included example and format instructions for offline translations.

### Building from source

The project targets **.NET Framework 4.7.2**. You need the .NET SDK, an installed copy of Ravenfield, and BepInEx dependencies. Edit `GameDir` in `InGameTranslator.csproj` to point to your game directory, then run:

```powershell
dotnet build InGameTranslator.csproj -c Release
```

The build also needs to restore the .NET Framework reference assemblies package declared by the project. Game, Unity, BepInEx, and Harmony assemblies are not included in this repository; their use and redistribution are subject to their respective licenses.

### Version

The user-facing and version-interface value is `beta1.0`; BepInEx metadata uses numeric version `1.0.0`. The actual DLL and source included in a release are authoritative.

### Privacy and issue reports

Before reporting a problem, remove API keys, personal information, private paths, and game text you do not want to publish. Useful details include the game and plugin versions, mode, reproduction steps, and a sanitized error message.

### License

**No project license has been specified yet.** The repository owner should choose and add a `LICENSE` before publishing. Third-party dependencies remain subject to their own licenses.
