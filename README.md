# RF In-Game Translator — beta1.0

Ravenfield 的 BepInEx 5 Mono 游戏内翻译插件，支持 Unity UI / TextMeshPro、OpenAI Chat Completions 兼容接口、本地采集和离线译文。

## 测试版状态

- 插件显示版本与 mutator 版本接口为 `beta1.0`；BepInEx 元数据使用可解析的数字版本 `1.0.0`。
- 默认非流式请求；可解析部分服务返回的完整 SSE，但尚未主动请求流式或逐字显示，Unity 内端到端测试未完成。
- DialogCanvas 剧情译文替换当前关闭，保留原文；剧情采集不等于已有译文。
- 在线模式会发送符合条件的界面文本；隐私过滤不保证安全，密钥和采集/缓存可能明文保存，请自行审查。不要上传真实配置、缓存、日志或采集文件。
- 本版本构建成功，尚未经完整游戏内验证。

## 安装

退出游戏，将 `release/RFInGameTranslator.dll` 和 `translation_prompt.txt` 放入 Ravenfield 目录下的 `BepInEx/plugins/RFInGameTranslator/`。已有提示词请自行合并，勿覆盖个人改动。启动游戏按 F6 配置。依赖 BepInEx 5 Mono 与兼容游戏版本。

## 源码构建

目标 .NET Framework 4.7.2，使用 .NET SDK；编辑 `InGameTranslator.csproj` 的 `GameDir` 指向自己的 Ravenfield 安装目录，再执行 `dotnet build InGameTranslator.csproj -c Release`。构建依赖游戏安装目录中的 Unity、游戏程序集与 BepInEx/Harmony DLL；这些第三方文件未随本仓库提供，使用和再分发须遵守各自许可。构建还需要还原项目声明的 .NET Framework 引用程序集包。

`translator_viewer.py` 使用 Python 3 和 tkinter，查看器处理的缓存可能包含敏感原文与译文；编辑数据前退出游戏并备份。请不要将真实数据上传。

## 许可证

项目许可证尚未指定；仓库权利人应在公开发布前选择并添加许可证。第三方依赖适用各自许可证，本包未包含它们。