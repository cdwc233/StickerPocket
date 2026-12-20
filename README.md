# 表情口袋 · StickerPocket

<p align="center"><img src="StickerPocket.App/Assets/app.ico" width="128" alt="表情口袋图标" /></p>

StickerPocket 是一款 Windows 本地表情管理工具，可将 QQ、微信、抖音、Telegram收藏的表情集中浏览、整理和导出。

<img width="1483" height="990" alt="image" src="https://github.com/user-attachments/assets/a6d7f0cb-ba3b-4dc3-b0db-8b4331e8c807" />

## 功能

- 从电脑 QQ、手机 QQ（通过 ADB，ADB 已内置）、电脑微信、抖音和 Telegram Desktop 导入表情。
- 导入时可选择分组，添加后弹窗不关闭，已添加的自动从候选里移出，方便连着挑下一批。
- 搜索、筛选、标记、编辑标签与备注，复制或导出表情。
- 使用本地 OCR 识别文字，并通过本地模型辅助添加标签。
- 通过 MemeCub 在线搜索表情，预览、复制或保存到本地表情库。

## 使用

从 [Releases](https://github.com/cdwc233/StickerPocket/releases/latest) 下载 Windows x64 免安装压缩包，解压到可写目录后运行 `StickerPocket.App.exe`。

## 隐私

表情库、索引和本地识别均在本机处理，不会自动上传收藏。使用在线搜索时，搜索词和图片请求会发送给 MemeCub 及其图片服务；请自行核实图片授权。填入 MemeCub 的 API Key 只保存在本地 `settings.json`，仅用于向该站点发起请求。检查更新会请求 GitHub 的公开 Release 接口，不上报任何本地数据。

## 法律声明

- 本产品为独立开发的第三方本地工具，与腾讯、抖音等公司及基产品无康属、合作或授权关系。
- 不破解、不修改任何客户端，仅读取用户本机上自行产生的表情数据；便用需遵守各平台协议及当地法律
- 表情版权归原作者所有，导出内容仅供个人收藏，请勿商用或再分发；本产品按「现状提供，不承担便用风险

## 从源码构建

安装 .NET 10 SDK 和适用于 Windows 的构建工具后，在项目根目录执行：

```powershell
dotnet build StickerPocket.App/StickerPocket.App.csproj -c Release
```

项目使用 WinUI 3 和 Windows App SDK，仅面向 Windows x64。

## 第三方组件

应用使用 Windows App SDK、ONNX Runtime、PaddleOCR 和 MobileCLIP。MobileCLIP 模型的许可及声明位于 `StickerPocket.App/Models/tagging/`；内置的 Android Platform-Tools（adb.exe、AdbWinApi.dll、AdbWinUsbApi.dll）来自 Google 的 Android SDK Platform-Tools，遵循 Apache License 2.0，声明见 `StickerPocket.App/tools/platform-tools/NOTICE.txt`；其他组件适用其各自的许可条款。
