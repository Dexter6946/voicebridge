# VibeVoidge · Vibe 声桥

在手机上听写或编辑文字，再通过 Wi-Fi 写入 Windows、macOS 或 Linux 上的输入框。安卓和鸿蒙配合支持任务通道的电脑接收端，还可以在手机上选择已有 AI 对话，或新建对话并发出第一条消息。

## 下载

**鸿蒙版需在华为应用市场（AppGallery）下载。** 在鸿蒙设备上打开应用市场，搜索「Vibe 声桥」并安装。

按设备选择预览安装包。[Android 发布页](https://github.com/Dexter6946/voicebridge/releases/tag/android-v0.2.14) · [macOS 发布页](https://github.com/Dexter6946/voicebridge/releases/tag/macos-v0.2.12) · [历史跨平台预览](https://github.com/Dexter6946/voicebridge/releases/tag/v2026.12.06.1) · [Linux 预览](https://github.com/Dexter6946/voicebridge/releases/tag/v2026.12.06)

| 平台 | 预览版本 | 用途 | 下载 |
| --- | --- | --- | --- |
| Android 8.0 及以上 | 0.2.14 | 手机发送端 | [调试签名 APK](https://github.com/Dexter6946/voicebridge/releases/download/android-v0.2.14/VoiceBridge-0.2.14-android-debug.apk) |
| Windows | 0.2.27 | 电脑接收端 | [ZIP](https://github.com/Dexter6946/voicebridge/releases/download/v2026.12.06.1/VoiceBridge-0.2.27-windows.zip) |
| macOS 13 及以上 | 0.2.12 | 电脑接收端 | [Apple 芯片 ZIP](https://github.com/Dexter6946/voicebridge/releases/download/macos-v0.2.12/VoiceBridge-0.2.12-macos-arm64.zip) · [Intel ZIP](https://github.com/Dexter6946/voicebridge/releases/download/macos-v0.2.12/VoiceBridge-0.2.12-macos-amd64.zip) |
| Linux | 0.1.0 | 电脑接收端 | [x86-64](https://github.com/Dexter6946/voicebridge/releases/download/v2026.12.06/VoiceBridge-0.1.0-linux-amd64.tar.gz) · [ARM64](https://github.com/Dexter6946/voicebridge/releases/download/v2026.12.06/VoiceBridge-0.1.0-linux-arm64.tar.gz) |

鸿蒙端当前开发版本为 **0.2.55**，可安装版本以应用市场显示为准。

## 连接电脑并开始听写

1. 在 Windows 完整解压接收端 ZIP，将 `VoiceBridge.exe` 与 `VoiceBridgeAgent.exe` 保留在同一目录，再打开 `VoiceBridge.exe`。在 macOS 解压对应芯片的 ZIP，把 `VibeVoidge.app` 拖到当前用户可写的「应用程序」目录，再打开应用。macOS 0.2.12 ZIP 为未经 Apple 公证的预览包。在 Linux 解压对应架构的包后运行 `./VoiceBridge`。接收端会显示连接地址和配对码。
2. 手机与电脑连接同一可互访的可信 Wi-Fi。在手机的电脑连接页填写接收端显示的完整地址（含端口）和六位配对码。如果接收端显示了新配对码，请更新手机保存的配对。
3. 在手机上开始听写，结束后校对草稿。使用「电脑当前输入框」时，在电脑聚焦目标输入框，再从手机发送。macOS 需要在「系统设置 → 隐私与安全性 → 辅助功能」中为接收端授权，才能直接写入输入框。

Android 可使用系统语音识别和悬浮麦克风。鸿蒙支持点击听写和按住听写，也可通过智慧多窗或支持闪控球的设备打开听写页。手机上可保存和插入常用语。

### macOS 更新

从 0.2.12 或更早版本首次切换到 Developer ID 签名版时，先在控制页退出旧接收端，解压新版 ZIP 并替换旧应用。0.2.12 已保存的手机配对可以继续使用。签名版在后台下载并校验新版，控制页提示更新就绪后，点击「退出接收端」即可安装。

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

本仓库包含 Android 0.2.14 和 macOS 0.2.13 的源码。GitHub 自动生成的 Source code 归档对应发布标签，发布说明中的源码链接指向对应版本的提交。

- **Android**。安装 JDK 17 和 Android SDK API 36。在 `android` 下运行 `./gradlew :app:assembleDebug`，Windows 使用 `gradlew.bat :app:assembleDebug`。APK 输出到 `android/app/build/outputs/apk/debug/`。
- **macOS**。安装 Go 1.25 或更新版本。在 `macos` 下运行 `go test ./...`，再运行 `go run ./cmd/package`。Apple 芯片和 Intel 的未签名开发 ZIP 输出到 `dist/`。
- **macOS 签名发布**。在 GitHub Actions 手动启动「macOS release packages」，使用 Developer ID 签名和 App Store Connect 团队密钥提交公证。通过签名、公证票据、Gatekeeper 和启动检查后，从工作流下载两个发行 ZIP。
- **macOS 更新清单**。发布并核对两个发行 ZIP 后，在 Windows 运行 `windows/publish-update.ps1` 生成各架构的签名清单，将 `macos-arm64-signed-update.json` 和 `macos-amd64-signed-update.json` 放到 `macos-updates` 分支根目录。

Windows 和鸿蒙版本的构建方式见原版说明。 [原版构建与调试说明](https://github.com/Dexter6946/voicebridge/blob/512403159cbbdae0f3f6711aa9d3d659a0c73138/README.md#构建和安装)

## 许可证

项目自有代码和文档采用 MIT 许可证。第三方组件和固件按各自的许可分发。[MIT 许可证](LICENSE) · [第三方许可说明](THIRD_PARTY_NOTICES.md)
