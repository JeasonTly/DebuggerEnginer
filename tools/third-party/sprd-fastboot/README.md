# 展讯 Fastboot

`fastboot.exe` 来自用户提供的 `SPRD/UnlockDevice` 工具目录；原目录的 `fastbootsprd.exe` 与它内容一致。

- 版本：29.0.6-eng.wenqua.20200506.104827
- SHA256：FC07A6EB023946AD89769BD5DD114384904C870706796E551262AE790AF8F984
- 只用于展讯 Bootloader 流程；MTK 使用 `../platform-tools/fastboot.exe`。
- 程序在本机完成原厂签名脚本的十六进制解码、64 字节补零及 RSA4096/SHA256 PKCS#1 v1.5 签名，不依赖 Bash 或 OpenSSL。
- PEM 私钥和设备证书不打包；每次按当前设备 token 生成临时证书，任务结束后删除。

该工具来源于用户现有资料，未从第三方网站下载或替换。
