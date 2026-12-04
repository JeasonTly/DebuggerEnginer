# 语言即时切换修复复核

日期：2026-12-03。版本：0.7.2。

依据：用户级 DESIGN.md、项目 DESIGN.md 及现有 WPF 界面。范围：语言切换、动态文本资源、缓存页面与列表显示。沿用 ENERGY 1 / RHYTHM 1 / MOTION 1，保留项目配色、字体、布局与操作方式。

原因为语言选项仅保存设置，XAML 静态资源及已创建的文本不重新求值。现在保存成功后更新语言资源和窗口文本语言，通知现有 ViewModel 刷新。只重新翻译带来源记录的应用字符串；用户输入、路径、设备原始内容及控制台历史保持原文。调试分类使用稳定键，翻译显示标签，不重新执行任务。

## 验证

- Desktop 构建通过，0 警告、0 错误；win-x64 自包含发布成功。
- Core 测试 133/133 通过。证据：output/live-language-review/live-language-final.trx。
- WPF 回归检查 27/27 通过：动态资源、缓存状态及命令描述、分类键、输入保留、语言保存失败回退、跟随系统。检查程序：output/live-language-check/；结果：output/live-language-review/wpf-check.txt。
- 实际程序英文切中文、中文返回英文立即更新。导航、关于页、投屏操作名称、状态栏同步更新；语言往返期间投屏子窗口身份保持一致。
- 已查看关于页中英文浅色及中文深色渲染，截图保存在 output/live-language-review/。同时查看英文调试分类及命令列表。
- 便携 ZIP 中 TestEngineer.dll 的 SHA256 与发布目录一致，含 portable.flag，不包含 Data 用户目录；adb、scrcpy、device-helper 均存在。Inno Setup 编译成功。

## 十项检查及边界

| 维度 | 结果 |
| --- | --- |
| 设计系统 | 已验证：继续使用现有 WPF 样式和主题资源，没有引入视觉 token。 |
| 布局约束 | 已验证：所留存窗口尺寸下关于页中英文文本无明显遮挡；100%、125%、150%、200% DPI 矩阵及最小窗口未逐项验证。 |
| UI 一致性 | 已验证：同一控件通过动态资源切换，按钮与可访问名称同步更新。 |
| UX | 已验证：即时切换、往返、跟随系统；模拟保存失败恢复设置与界面选择。现有页面对象保留，不重新发起设备操作。 |
| 可访问性 | 已验证：UI Automation 中语言控件有双语名称，操作按钮名称随语言更新；完整键盘遍历、屏幕阅读器及对比度测量未验证。 |
| 视觉回归 | 已验证：语言往返截图及深色截图已保存并查看；全部页面、全部状态未逐项截图。 |
| 避免模板化 | 已验证：没有新增装饰、卡片或动效。 |
| 专业产品评审 | 已验证：保留输入、路径和设备内容；保存失败提示含 settings.json 及恢复操作。 |
| 视觉一致性 | 已验证：所检查页面沿用现有排版及布局，英文展开导航宽度同步更新。 |
| 参考落实 | 已验证：以现有项目界面为依据，修复语言刷新行为。 |

## antislop Delivery Gate（适用范围）

- Hard Gate：PASS（已验证部分），构建、自动化断言与语言往返实测通过；未验证项见上表。网页专属项目不适用。
- Purpose Gate：PASS，改动用于语言即时更新与稳定状态，不增加视觉特效。
- Liveliness：PASS，沿用工程工作台的 ENERGY 1 / RHYTHM 1 / MOTION 1 和既有蓝色强调。
- Craftsmanship：PASS（已验证部分），动态资源与缓存文本同步，错误恢复有回归检查；不宣称完整 DPI 或可访问性认证。

发布目录：artifacts/publish/TestEngineer-win-x64/；便携包：TestEngineer-win-x64-portable.zip；安装包：TestEngineer-Setup-0.7.2.exe。

最终发布版实测：0.7.2 启动成功，在同一窗口从系统英文切到简体中文，导航、按钮、状态栏即时更新；版本号与投屏宿主保持一致。证据：output/live-language-review/published-0.7.2-zh.jpg 及同名 .txt。

提交前复核：解决方案构建 0 警告、0 错误；Core 133/133 通过，ADB 163/164 通过。唯一失败仍为已记录的 PackageList_RealDevice_SplitsPathAndName，断言将 /system/preload 下应用全部视为第三方，与既有系统 APK 分类规则不一致；本次提交不修改该断言或分类规则。TRX：output/commit-check/。
