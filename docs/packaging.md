# 双击打包

在项目根目录双击 `打包.cmd`，无需管理员权限或预先打开终端。

脚本编译当前磁盘上已保存的代码，包括未提交的改动。完成后打开 `artifacts\publish`，窗口会保留结果，按任意键关闭。每次使用“版本号 + 本机日期时间”的新文件名，不覆盖旧发布包。

默认生成：

- `TestEngineer-版本号-时间-win-x64-portable.zip`：解压后运行 TestEngineer.exe，自带 .NET 运行时和随包工具。
- `TestEngineer-Setup-版本号-时间.exe`：安装程序。
- 同名程序目录、SHA256 校验文件及 `Build-版本号-时间.log` 日志。程序目录中的 BUILD-INFO.json 记录构建时间、Git 提交和工作区状态。

要求安装 .NET 10 SDK。首次恢复依赖需要网络；adb、scrcpy、展讯 fastboot 和 device-helper.jar 必须位于项目约定的 tools 目录，缺失时会停止并显示具体路径。安装程序依赖 Inno Setup 6；未安装时仍生成便携包，并提示安装包未生成。

失败时窗口显示错误和日志路径，不会把旧安装包当作本次结果。可先查看日志中的编译错误，修复后再次双击。打包不会执行安装程序，也不会自动提交代码。

终端调用：`powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\publish.ps1`；支持 `-SkipZip`、`-SkipInno`、`-OpenOutput`。自动化调用 `打包.cmd --no-pause` 可跳过暂停和打开目录，并通过退出码判断是否成功。
