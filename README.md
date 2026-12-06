# VibeVoidge · Vibe 声桥

在手机上听写或编辑文字，再通过 Wi-Fi 写入 Windows、macOS 或 Linux 上的输入框。安卓和鸿蒙配合支持任务通道的电脑接收端，还可以在手机上选择已有 AI 对话，或新建对话并发出第一条消息。

## 下载

**鸿蒙版需在华为应用市场（AppGallery）下载。** 在鸿蒙设备上打开应用市场，搜索「Vibe 声桥」并安装。

按设备选择预览安装包。[安卓、Windows 和 macOS 预览](https://github.com/Dexter6946/voicebridge/releases/tag/v2026.12.06.1) · [Linux 预览](https://github.com/Dexter6946/voicebridge/releases/tag/v2026.12.06)

| 平台 | 预览版本 | 用途 | 下载 |
| --- | --- | --- | --- |
| Android 8.0 及以上 | 0.2.12 | 手机发送端 | [调试签名 APK](https://github.com/Dexter6946/voicebridge/releases/download/v2026.12.06.1/VoiceBridge-0.2.12-android-debug.apk) |
| Windows | 0.2.27 | 电脑接收端 | [ZIP](https://github.com/Dexter6946/voicebridge/releases/download/v2026.12.06.1/VoiceBridge-0.2.27-windows.zip) |
| macOS 13 及以上 | 0.2.10 | 电脑接收端 | [Apple 芯片 DMG](https://github.com/Dexter6946/voicebridge/releases/download/v2026.12.06.1/VoiceBridge-0.2.10-macos-arm64-adhoc.dmg) · [Intel DMG](https://github.com/Dexter6946/voicebridge/releases/download/v2026.12.06.1/VoiceBridge-0.2.10-macos-amd64-adhoc.dmg) |
| Linux | 0.1.0 | 电脑接收端 | [x86-64](https://github.com/Dexter6946/voicebridge/releases/download/v2026.12.06/VoiceBridge-0.1.0-linux-amd64.tar.gz) · [ARM64](https://github.com/Dexter6946/voicebridge/releases/download/v2026.12.06/VoiceBridge-0.1.0-linux-arm64.tar.gz) |

鸿蒙端当前开发版本为 **0.2.55**，可安装版本以应用市场显示为准。

## 连接电脑并开始听写

1. 在 Windows 完整解压接收端 ZIP，将 `VoiceBridge.exe` 与 `VoiceBridgeAgent.exe` 保留在同一目录，再打开 `VoiceBridge.exe`。在 macOS 双击对应芯片的临时签名 DMG，把 `VibeVoidge.app` 拖到「应用程序」，再双击应用。首次遇到 Apple 无法验证的提醒时，打开「系统设置 → 隐私与安全性」，找到 VibeVoidge，点「仍要打开」，再按系统提示确认并输入这台 Mac 的管理员密码。在 Linux 解压对应架构的包后运行 `./VoiceBridge`。接收端会显示连接地址和配对码。
2. 手机与电脑连接同一可互访的可信 Wi-Fi。在手机的电脑连接页填写接收端显示的完整地址（含端口）和六位配对码。接收端重启后使用新码。
3. 在手机上开始听写，结束后校对草稿。使用「电脑当前输入框」时，在电脑聚焦目标输入框，再从手机发送。macOS 需要在「系统设置 → 隐私与安全性 → 辅助功能」中为接收端授权，才能直接写入输入框。

Android 可使用系统语音识别和悬浮麦克风。鸿蒙支持点击听写和按住听写，也可通过智慧多窗或支持闪控球的设备打开听写页。手机上可保存和插入常用语。

### Linux 草稿写入

在 Linux 上点击支持 AT-SPI 的编辑框，在手机点「写入电脑」。写入后在电脑上核对并发送。无法确认当前输入框时，可以在本机控制页复制草稿。下载归档内附有完整说明。

## 手机端的 AI 对话功能

安卓 0.2.11 和鸿蒙 0.2.53 配合支持任务通道的电脑接收端时，可在「发送到」里浏览已打开的 Codex、WorkBuddy、DeepSeek Harness 和 ZCode 的可用对话。按「最近」或项目查找，选择已有对话后会回到草稿页。也可选「新建聊天」，发送首条文字来创建对话。实际显示的对话和可用操作取决于运行中的桌面应用及接收端能力。

- Windows 上的 DeepSeek Harness 需要接收端附带的桌面插件。可在解压目录运行 `desktop/install-dsh-bridge.ps1` 后打开 DeepSeek Harness。
- 连接支持补全的 Windows 接收端时，安卓和鸿蒙可在「电脑当前输入框」预览前台 Codex 的可用补全。点「Tab」将建议填入草稿，编辑后可发回原输入框。
- 电脑确认接收后，鸿蒙端会显示发送成功的对勾。提交失败时保留草稿，方便校对和重试。

## 隐私

手机与接收端通过局域网 HTTP 通信，请在可信网络中使用。选择「电脑识别」时，手机会将本次录音发送到已配对的 Windows 电脑，由电脑上的简体中文语音识别组件本地转写。[Vibe 声桥隐私政策](https://dexter6946.github.io/voicebridge/privacy/)

## 公开源码与构建

本仓库公开的程序源码基于 [`5124031`](https://github.com/Dexter6946/voicebridge/commit/512403159cbbdae0f3f6711aa9d3d659a0c73138)。各发布页的自动生成源码归档对应各自标签所指的公开提交。安卓 0.2.11 和 Linux 0.1.0 安装包来自开发工作区。按照公开源码构建 Android、Windows、macOS 或鸿蒙版，可查阅 [原版构建与调试说明](https://github.com/Dexter6946/voicebridge/blob/512403159cbbdae0f3f6711aa9d3d659a0c73138/README.md#构建和安装)。

## 许可证

项目自有代码和文档采用 MIT 许可证。第三方组件和固件按各自的许可分发。[MIT 许可证](LICENSE) · [第三方许可说明](THIRD_PARTY_NOTICES.md)
