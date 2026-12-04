# 界面语言 / UI language

在 **关于 / About → 语言 / Language** 中选择 **跟随系统 / System**、**简体中文** 或 **English**。默认跟随 Windows 显示语言：中文系统使用简体中文，其他语言系统使用英文。手动选择优先于系统语言，选项自动保存，立即更新当前窗口及已创建页面，无需重启。语言切换不会自动重启程序或中断当前调试任务。缺少语言字段的旧配置和不支持的语言代码回退为跟随系统；已明确保存的中文或英文选择保留。

Select **About → Language → English**. The UI updates immediately and the preference is saved automatically. All translations are bundled; the app does not contact a translation service. Device output, package names, file paths, commands and user content retain their original text.

语言配置保存在现有 `settings.json` 的 `language` 字段，支持 `system`、`zh-CN` 和 `en-US`。便携模式和安装模式沿用各自的设置目录。

## 投屏与 Windows 复制粘贴

先点击投屏中的文本输入框，再使用 Ctrl+V 粘贴 Windows 剪贴板文本。在 Android 中选中文字，点击投屏工具栏的“复制设备文字”按钮，或使用 Android 原生复制菜单，再到 Windows 输入框 Ctrl+V。复制按钮仅在设备在线且投屏运行时可用。Ctrl+A、Ctrl+C 是否由 Android 控件处理取决于该控件，不能以 Windows 编辑框的行为代替设备端检查。支持中文和英文文本；文件拖放不属于文本剪贴板同步。

投屏使用 scrcpy 的 SDK 键盘和原生剪贴板同步。保留默认自动同步，不使用 `--no-clipboard-autosync` 或 `--legacy-paste`；后者通过按键注入文本，不能替代 Unicode 剪贴板传输。受保护输入框、应用自身禁止复制或设备策略限制仍可能阻止复制。

Click a text field in the mirrored device before pressing Ctrl+V to paste Windows clipboard text. Copy selected text on Android, then paste it into a Windows application. Text clipboard synchronization includes Chinese and English; file transfer is separate.

英文资源位于 `src/TestEngineer.Core/Localization/en.json`，以中文原文作为键。C# 使用 `Loc.T` 读取静态文案、`Loc.F` 格式化插值文案；插值参数不参与翻译。XAML 使用对应 `Loc.ResourceKey` 产生的资源键，启动时在创建窗口前加载；使用 DynamicResource，并在切换时通过 LocalizationService 更新资源及页面绑定。不得本地化命令、脚本、正则表达式、枚举值、路径或控件的稳定标识。

新增或修改翻译后运行 `LocalizationTests`，检查资源完整性、格式占位符和 XAML 引用；再实际检查英文长度和相关控件的键盘操作。语言只决定文案及 WPF 文本语言，不改变系统数字格式或 ADB 参数格式。

运行时更新只处理应用生成的本地化界面字符串。设备输出、用户输入及已有控制台日志保留原文；切换不会重建页面、重新运行命令或重启投屏。调试分类使用稳定的原始键，显示标签按当前语言读取。
