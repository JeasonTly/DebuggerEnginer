# APK 签名

这里存放 TestEngineer Agent 的固定签名密钥，**随仓库提交**。这样任何一台电脑构建出来的 APK 签名都一样，可以直接覆盖安装，不用先卸载。

- `keystore.properties`：签名配置（密钥文件名、密码、别名）。
- 密钥文件本身（`storeFile` 指向的文件）。

当前使用的是 `terminalv3.jks`（PKCS12，别名 `20231126`，证书 SHA-256 `72:E1:B9:C9:D8:8D:54:73:1E:CF:F1:2E:38:0B:29:C8:DC:D0:E5:1B:04:73:D6:CF:50:FC:7C:6F:7B:68:A5:D5`，有效期到 2051-05-07）。格式：

```properties
storeFile=terminalv3.jks
storePassword=...
keyAlias=...
keyPassword=...
```

注意：

- 这把密钥只用于这个测试工具，不要用于任何上架的应用。
- 换了密钥后，手机上已经装好的旧版本无法覆盖，需要先卸载（`adb uninstall com.testengineer.agent`）。
- 没有这两个文件时，`build.ps1` 默认（release）会报错退出；`build.ps1 -Debug` 用 Android 调试签名构建，只适合本机临时验证。
