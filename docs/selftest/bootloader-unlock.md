# Bootloader 解锁与上锁验收记录

实现范围：调试指令增加展讯/MTK/高通解锁与上锁、自动 fastboot 流程、展讯 PEM 历史选择及完整路径显示。

## 行为

- 展讯使用随包 sprd-fastboot/fastboot.exe（29.0.6），自动读取设备 token、以所选机型 RSA4096 PEM 签名、生成临时 certificate.bin，再执行 flashing unlock_bootloader；按音量－确认、音量＋取消。
- MTK 使用随包 Android SDK platform-tools/fastboot.exe，执行 flashing unlock；按音量＋确认，具体以设备屏幕为准。
- 高通使用同一 SDK fastboot，解锁为 flashing unlock，上锁为 flashing lock；音量＋/－选择是否确认，电源键确认。确认后设备自行重启，程序不额外执行 reboot。高通无需 PEM。
- 两平台上锁均执行 flashing lock；提示启动验证及数据擦除后果。
- 两平台解锁与上锁命令成功后自动对同一序列号执行 fastboot reboot。操作失败、超时或取消时不重启；重启失败时明确记录解锁或上锁已完成，并提示只重试重启。
- 当前 ADB 设备在线时自动重启到 Bootloader，并最多等待 30 秒枚举；已在 fastboot 时自动绑定唯一设备。多台设备且无明确目标时停止，所有操作使用 -s 绑定目标。
- ADB 切换前读取 ro.boot.serialno / ro.serialno，修复 ADB 将序列号列为 `?` 时与 fastboot 真实序列号不匹配的问题。无法解析真实序列号时保留设备当前状态，并提示手动进入 Bootloader。
- 每次上锁/解锁将命令和输出写入应用 Logs 目录的 bootloader-*.log；结果窗口显示具体日志路径。不记录 PEM 私钥内容。
- PEM 历史仅持久化文件路径，最近使用优先、去重、最多 20 项；文件丢失或非有效私钥会要求重新选择。PEM 和设备证书不打包。
- 使用原厂脚本等效的 Windows 本机 RSA/SHA256 签名，不运行 .sh、不依赖 Bash/OpenSSL。

## 验证

- 桌面项目构建通过，0 警告、0 错误。
- BootloaderServiceTests：32 项通过，覆盖分段 token、签名、命令分流、序列号绑定、唯一设备保护、临时凭证清理、工具定位、两平台上锁/解锁成功后重启、失败/取消不重启及重启失败恢复提示。
- BootloaderSerialTests：4 项通过；实机只读调用已将 ADB `?` 正确解析为 `94969721950349`。排查时设备属性为 flash.locked=1、vbmeta.device_state=locked、verifiedbootstate=green。尚未取得用户报告失败的原始结果，不能据此认定序列号失配是当次失败的唯一原因。
- QualcommBootloaderTests：8 项通过；覆盖高通解锁/上锁成功、失败、超时、取消，确认命令绑定目标序列号、不使用 PEM、不额外发送重启命令。Bootloader 相关合计 44 项通过。未进行高通实机测试。
- SettingsRoundtripTests：7 项通过，包括 PEM 历史的保存与重新加载。
- ADB 全量测试早期运行：130 通过、1 失败。失败为 PackageList_RealDevice_SplitsPathAndName 的预装应用分类断言，涉及已有改动，本任务未修改该逻辑。
- 已确认构建输出包含展讯与 SDK 两套 fastboot；展讯工具 SHA256 与用户提供的原文件一致。构建目录无 PEM 私钥。
- 已通过实际配套工具识别当前展讯实机并成功读取 identifier token；产品变量返回全 0，等待用户确认机型 PEM 后继续实际解锁。未执行实机上锁。

## UI 十项复核

1. 设计系统：沿用项目字体、语义色和按钮资源；未变更主题。
2. 布局：WPF 离屏渲染覆盖 460/580 DIP 窗口宽度；滚动区域禁用横向展开，长提示换行。实际 Windows 125%/150%/200% DPI 未验证。
3. 一致性：继续复用调试列表；仅展讯解锁显示 PEM 历史下拉与浏览按钮。
4. UX：已静态核对空历史、失效路径、无效 PEM、无目标、多目标、失败、取消和禁止重复运行路径。最终版完整运行交互尚未验证。
5. 可访问性：原生 Label/ComboBox/Button，设置可理解名称，取消支持 Escape；最终历史下拉的键盘交互尚未实测。
6. 视觉回归：原始对话框证据位于 output/bootloader-render/evidence。完整路径修复保存了修改前后各 24 张渲染；最新含高通的中英文、明暗主题、五种动作、两个宽度共 40 张 WPF 离屏渲染图位于 output/qualcomm-render/evidence，抽查了高通解锁/上锁及长 PEM 路径。它们不是原生 DPI/屏幕阅读器运行验证的替代品。没有覆盖现有项目截图基线。
7. 避免模板化：没有新增无关卡片、图标或动画。
8. 专业产品：工具自动分流、自动签名、历史选择减少手动步骤；保留可诊断错误与重试说明。
9. 视觉一致性：抽查中英文、明暗主题渲染，修复初版提示横向裁切；最终两个极端宽度可读。
10. 参考落实：依据用户手册、现有 DESIGN.md 与项目调试列表；未替换既有视觉方向。

移动端布局、网页 ARIA、制造与硬件认证：不适用。
