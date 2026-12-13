# 表情口袋 · StickerPocket

<p align="center"><img src="StickerPocket.App/Assets/app.ico" width="128" alt="表情口袋图标" /></p>

StickerPocket 是一款 Windows 本地表情管理工具，可将 QQ、微信收藏的表情集中浏览、整理和导出。

<img width="1483" height="990" alt="image" src="https://github.com/user-attachments/assets/a6d7f0cb-ba3b-4dc3-b0db-8b4331e8c807" />

## 功能

- 从电脑 QQ、手机 QQ（通过 ADB）、电脑微信、抖音和 Telegram Desktop 导入表情。
- 导入时可选择分组，添加后弹窗不关闭，已添加的自动从候选里移出，方便连着挑下一批。
- 侧边栏可新建分组并在分组间切换；表情右键「移动到…」换组，空分组右键可删除。
- 搜索、筛选、标记、编辑标签与备注，复制或导出表情。
- 使用本地 OCR 识别文字，并通过本地模型辅助添加标签。
- 通过 MemeCub 在线搜索表情，预览、复制或保存到本地表情库。匿名访问每 IP 每天 20 次；在关于页填入 MemeCub 的 API Key 后按账号计费，每月 1000 次额度，弹窗内可查看剩余次数与套餐。
- 关于页可检查更新：直接读取 GitHub Releases 上的最新版本，有新版本时给出说明和下载入口。

## 使用

从 [Releases](https://github.com/cdwc233/StickerPocket/releases/latest) 下载 Windows x64 免安装压缩包，解压到可写目录后运行 `StickerPocket.App.exe`。界面目前为中文，Windows 组件资源保留中文和英文。

运行需要 Windows x64 和 .NET 10 运行时。导入手机 QQ 表情需要 Android ADB；微信动态表情的解码借助本机已安装的微信组件（`VoipEngine.dll`），无需额外安装 Python 等运行时；抖音导入使用应用内置浏览器（WebView2 运行时，Windows 11 已自带），首次需扫码登录。Telegram 导入只读本机 Telegram Desktop 的 tdata 缓存，需已在该客户端登录；只导入已缓存到本机的静态 WebP 原图，动画与视频贴纸暂不支持。首次使用请按应用中的提示配置。

## 隐私

表情库、索引和本地识别均在本机处理，不会自动上传收藏。使用在线搜索时，搜索词和图片请求会发送给 MemeCub 及其图片服务；请自行核实图片授权。填入 MemeCub 的 API Key 只保存在本地 `settings.json`，仅用于向该站点发起请求。检查更新会请求 GitHub 的公开 Release 接口，不上报任何本地数据。

## 法律声明

StickerPocket 是独立开发的第三方本地工具，与腾讯 QQ、微信、抖音等软件的运营方及其关联公司不存在任何隶属、合作、赞助或授权关系。"QQ""微信""抖音"等名称及商标归各自权利人所有，仅作数据兼容性说明。本产品不破解、不修改、不干扰上述客户端软件及其服务，仅在用户本人登录的前提下读取其本机上自行产生的表情数据文件。用户应遵守相关平台协议与法律法规；收录的表情版权归原作者所有，导出内容仅供个人使用。

## 从源码构建

安装 .NET 10 SDK 和适用于 Windows 的构建工具后，在项目根目录执行：

```powershell
dotnet build StickerPocket.App/StickerPocket.App.csproj -c Release
```

项目使用 WinUI 3 和 Windows App SDK，仅面向 Windows x64。

## 第三方组件

应用使用 Windows App SDK、ONNX Runtime、PaddleOCR 和 MobileCLIP。MobileCLIP 模型的许可及声明位于 `StickerPocket.App/Models/tagging/`；其他组件适用其各自的许可条款。
