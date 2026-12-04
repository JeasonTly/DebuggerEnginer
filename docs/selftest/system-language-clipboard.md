# 系统语言与投屏剪贴板复核

2026-12-02。沿用现有 WPF 设计与 antislop during 模式，ENERGY 1 / RHYTHM 1 / MOTION 1。

## 实现

- 语言首选项支持 `system`、`zh-CN`、`en-US`。默认及无效值使用 `system`；按 Windows 显示语言解析，中文使用简体中文，其他语言使用英文。手动设置优先；重启应用后生效。
- 关于页保留同一语言控件，增加“跟随系统 / System”，不改变主题或其他页面布局。
- scrcpy 显式使用 SDK 键盘，保留 Unicode 剪贴板自动同步；不启用 legacy paste。
- 投屏工具栏增加“复制设备文字”按钮，发送 Android 原生 COPY 键；停止投屏或设备离线时禁用。发送失败时提示连接检查与重试，成功发送仅表示已请求复制，不冒充剪贴板确认。
- 嵌入 HWND 支持键盘焦点进入；点击子窗口时把 WPF 逻辑焦点与原生焦点交给投屏。WPF 与 SDL 输入线程在嵌入会话期间连接，在释放子窗口时解除。避免点击投屏后键盘仍落到之前的 Windows 输入框。

## 实机证据

设备为已连接的 Android 16 测试机，使用随包 scrcpy 3.3.3。

1. 基线：Windows 输入框复制测试文本，点击 Android 设置搜索框后 Ctrl+V，Windows 输入框重新接收按键；复现焦点交接问题。
2. 修复后：Windows 复制 `TE-剪贴板-English-20261202`，点击嵌入的 Android 输入框并 Ctrl+V。通过设备端 UI XML 读回，完整匹配，包含中文。
3. 设备端追加 `_Android_CtrlCopy` 后执行 Android 原生 COPY 键（通过 adb 注入 Android KeyEvent 278）。Windows 系统剪贴板读回完整匹配 40 个字符，证明是新复制内容而非旧缓存。
4. 返回 Windows 控制台输入框 Ctrl+V，UI Automation 的 InputBox 值完整匹配上述 40 个字符；仅输入测试文本，没有执行命令。
5. 设备端 Ctrl+A/C 与 Alt+C 的尝试未确认触发复制，不作为通过证据。应在 Android 控件中使用其原生复制操作，应用或设备策略仍可限制复制。
6. 最终界面新增复制按钮：设备追加 `_Button` 并选中后，点击该按钮，Windows 剪贴板完整匹配 47 字符；随后停止投屏，UI Automation 明确返回 `(disabled) Copy device text`。
7. 240 DIP 投屏栏下，复制按钮换行显示。发现并修复了英文全屏按钮和占位文字裁切：顶部操作允许换行、状态独立显示，空状态文字可换行。最终窄栏截图中全屏操作、状态和复制入口均可见；重新启动会话后复制按钮恢复可用。

截图与结果位于 `output/system-language-clipboard/`。这是文本剪贴板验证，不包含文件、图片或受保护密码输入框。

## 检查边界与 Delivery Gate

- PASS：Core 131/131 测试，包括 20 个语言相关案例；系统语言解析、手动覆盖、无效值回退、旧设置、资源键与占位符均已验证。
- PASS：运行时在当前 Windows 英文显示语言上，`system` 显示英文；中文显示语言由显式文化参数测试覆盖，未修改操作系统显示语言。
- PASS：本次仍使用现有颜色、字体、控件与布局；增加一条语言选项和一个原生复制操作，沿用描边图标与按钮样式，无新增装饰或动效。
- 已验证：普通 Windows 输入框到 Android 再回 Windows 的中英文文本路径、焦点离开与返回。
- 未验证：125%、150%、200% 缩放、完整屏幕阅读器、所有 Android 应用及其 Ctrl+C 实现、受保护输入框、全部异常与模态状态。
- 原有 ADB 包分类断言失败见 `docs/localization-review.md`，本次未改变分类逻辑。

十项 UI 检查沿用 `docs/localization-review.md`；本次新增选项复用同一 ComboBox，复制按钮复用现有 Button.Icon，所在工具行允许换行。原生键盘、UX 和设备复制验证以上述实际证据为准，不把未验证项标为通过。

依据：[scrcpy 3.3.3 文本控制与剪贴板](https://github.com/Genymobile/scrcpy/blob/v3.3.3/doc/control.md)、[Microsoft WPF Win32 托管与键盘互操作](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/hosting-win32-content-in-wpf)。这些资料支持实现路径，实机结果以上述证据为准。
