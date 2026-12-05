# VibeVoidge · Vibe 声桥

在手机上听写或编辑文字，再通过 Wi-Fi 把草稿发送到电脑的输入框。鸿蒙端还可以从手机选择电脑上的 AI 对话，或者新建对话并发送第一条消息。

## 下载

2026 年 12 月 5 日发布的跨平台预览提供以下安装包。[查看发布说明](https://github.com/Dexter6946/voicebridge/releases/tag/v2026.12.05)

| 平台 | 预览版本 | 用途 | 下载 |
| --- | --- | --- | --- |
| Android 8.0 及以上 | 0.2.10 | 手机发送端 | [调试签名 APK](https://github.com/Dexter6946/voicebridge/releases/download/v2026.12.05/VoiceBridge-0.2.10-android-debug.apk) |
| Windows | 0.2.26 | 电脑接收端 | [ZIP](https://github.com/Dexter6946/voicebridge/releases/download/v2026.12.05/VoiceBridge-0.2.26-windows.zip) |
| macOS 13 及以上 | 0.2.9 | 电脑接收端 | [Apple 芯片](https://github.com/Dexter6946/voicebridge/releases/download/v2026.12.05/VoiceBridge-0.2.9-macos-arm64.zip) · [Intel](https://github.com/Dexter6946/voicebridge/releases/download/v2026.12.05/VoiceBridge-0.2.9-macos-amd64.zip) |

鸿蒙端当前开发版本为 **0.2.53**。安装时以华为应用市场显示的可用版本为准。

## 连接电脑并开始听写

1. 在 Windows 完整解压接收端 ZIP，将 `VoiceBridge.exe` 与 `VoiceBridgeAgent.exe` 保留在同一目录，再打开 `VoiceBridge.exe`。在 macOS 解压并打开其中的 `.app`，在浏览器打开的本机控制面板查看地址和配对码。
2. 手机与电脑连接同一可互访的可信 Wi-Fi。在手机的电脑连接页填写接收端显示的完整地址（含端口）和六位配对码。接收端重启后使用新码。
3. 在手机上开始听写，结束后校对草稿。使用「电脑当前输入框」时，在电脑聚焦目标输入框，再从手机发送。macOS 需要在「系统设置 → 隐私与安全性 → 辅助功能」中为接收端授权，才能直接写入输入框。

Android 可使用系统语音识别和悬浮麦克风。鸿蒙支持点击听写和按住听写，也可通过智慧多窗或支持闪控球的设备打开听写页。手机上可保存和插入常用语。

## 鸿蒙端的 AI 对话功能

鸿蒙 0.2.53 配合上述电脑接收端时，可在「发送到」里浏览已打开的 Codex、WorkBuddy、DeepSeek Harness 和 ZCode 的可用对话。按「最近」或项目查找，选择已有对话后会回到草稿页。也可选「新建聊天」，发送首条文字来创建对话。实际显示的对话和可用操作取决于运行中的桌面应用及接收端能力。

- Windows 上的 DeepSeek Harness 需要接收端附带的桌面插件。可在解压目录运行 `desktop/install-dsh-bridge.ps1` 后打开 DeepSeek Harness。
- 连接 Windows 接收端时，鸿蒙端可在「电脑当前输入框」预览前台 Codex 的可用补全。点「Tab」将建议填入草稿，编辑后可发回原输入框。
- 电脑确认接收后，鸿蒙端会显示发送成功的对勾。提交失败时保留草稿，方便校对和重试。

## 隐私

手机与接收端通过局域网 HTTP 通信，请在可信网络中使用。选择「电脑识别」时，手机会将本次录音发送到已配对的 Windows 电脑，由电脑上的简体中文语音识别组件本地转写。[Vibe 声桥隐私政策](https://dexter6946.github.io/voicebridge/privacy/)

## 公开源码与构建

本仓库公开的程序源码基于 [`5124031`](https://github.com/Dexter6946/voicebridge/commit/512403159cbbdae0f3f6711aa9d3d659a0c73138)，发布页自动生成的源码归档也对应这个提交。按照该源码构建 Android、Windows、macOS 或鸿蒙版，可查阅 [原版构建与调试说明](https://github.com/Dexter6946/voicebridge/blob/512403159cbbdae0f3f6711aa9d3d659a0c73138/README.md#构建和安装)。

## 许可证

项目自有代码和文档采用 MIT 许可证。第三方组件和固件按各自的许可分发。[MIT 许可证](LICENSE) · [第三方许可说明](THIRD_PARTY_NOTICES.md)
