# VibeVoidge · Vibe 声桥

在手机上听写或编辑文字，再通过 Wi-Fi 写入 Windows、macOS 或 Linux 上的输入框。安卓和鸿蒙配合支持任务通道的电脑接收端，还可以在手机上选择已有 AI 对话，或新建对话并发出第一条消息。

## 下载

**鸿蒙版需在华为应用市场（AppGallery）下载。** 在鸿蒙设备上打开应用市场，搜索「Vibe 声桥」并安装。

GitHub 提供以下预览包。点击版本号查看更新说明、适用条件和文件校验值。

**macOS 0.2.14 未使用 Apple Developer ID 签名、未经 Apple 公证。** 首次打开可能被 macOS 安全检查拦截，详情见 [Mac 版发布说明](https://github.com/Dexter6946/voicebridge/releases/tag/macos-v0.2.14)。

| 平台 | 预览版本 | 用途 | 下载 |
| --- | --- | --- | --- |
| Android 8.0 及以上 | [0.2.21](https://github.com/Dexter6946/voicebridge/releases/tag/android-v0.2.21) | 手机发送端 | [调试签名 APK](https://github.com/Dexter6946/voicebridge/releases/download/android-v0.2.21/VoiceBridge-0.2.21-android-debug.apk) |
| Windows x64 | [0.2.36](https://github.com/Dexter6946/voicebridge/releases/tag/windows-v0.2.36) | 电脑接收端 | [完整 ZIP](https://github.com/Dexter6946/voicebridge/releases/download/windows-v0.2.36/VoiceBridge-0.2.36-windows.zip) |
| macOS 13 及以上 | [0.2.14](https://github.com/Dexter6946/voicebridge/releases/tag/macos-v0.2.14) | 电脑接收端 | [Apple 芯片 ZIP](https://github.com/Dexter6946/voicebridge/releases/download/macos-v0.2.14/VoiceBridge-0.2.14-macos-arm64.zip) · [Intel ZIP](https://github.com/Dexter6946/voicebridge/releases/download/macos-v0.2.14/VoiceBridge-0.2.14-macos-amd64.zip) |
| Linux | [0.1.1](https://github.com/Dexter6946/voicebridge/releases/tag/v2026.12.07) | 电脑接收端 | [x86-64](https://github.com/Dexter6946/voicebridge/releases/download/v2026.12.07/VoiceBridge-0.1.1-linux-amd64.tar.gz) · [ARM64](https://github.com/Dexter6946/voicebridge/releases/download/v2026.12.07/VoiceBridge-0.1.1-linux-arm64.tar.gz) |

安卓 0.2.21 沿用 0.2.14 的调试签名，可直接覆盖安装。鸿蒙可安装版本以华为应用市场实际显示为准。

## 连接电脑并开始听写

1. 在 Windows 完整解压接收端 ZIP，将 `VoiceBridge.exe` 与 `VoiceBridgeAgent.exe` 保留在同一目录，再打开 `VoiceBridge.exe`。在 macOS 解压对应芯片的 ZIP，把 `VibeVoidge.app` 拖到当前用户可写的「应用程序」目录，再打开应用。在 Linux 解压对应架构的包后运行 `./VoiceBridge`。接收端会显示连接地址和配对码。
2. 手机与电脑连接同一可互访的可信 Wi-Fi。在手机的电脑连接页填写接收端显示的完整地址（含端口）和六位配对码。如果接收端显示了新配对码，请更新手机保存的配对。
3. 在手机上开始听写，结束后校对草稿。使用「电脑当前输入框」时，在电脑聚焦目标输入框，再从手机发送。macOS 需要在「系统设置 → 隐私与安全性 → 辅助功能」中为接收端授权，才能直接写入输入框。

Android 可使用系统语音识别和悬浮麦克风。鸿蒙支持点击听写和按住听写，也可通过智慧多窗或支持闪控球的设备打开听写页。手机上可保存和插入常用语。

### 接收端更新

**Windows** 从 0.2.31 起支持后台检查更新。看到更新就绪的提示后，正常退出接收端即可安装。手动更新时，请先退出原接收端，再将新 ZIP 完整解压到当前用户可写的专用目录。从 0.2.30 或更早版本升级时，需要重新配对一次。

**macOS** 请先在控制页退出旧接收端，再解压并替换应用。0.2.14 目前只提供预览包下载。经过 Developer ID 签名和公证的版本使用独立的自动更新通道，本次预览包不会经此通道推送。

### Linux 草稿写入

在 Linux 上点击支持 AT-SPI 的编辑框，在手机点「写入电脑」。写入后在电脑上核对并发送。无法确认当前输入框时，可以在本机控制页复制草稿。下载归档内附有完整说明。

## 手机端的 AI 对话功能

下列功能适用于配合 Windows 0.2.36 使用的安卓 0.2.21 和鸿蒙 0.2.62。在电脑打开对应的桌面客户端，在手机「听写设置 → Agent」中开启它，再点「发送到」刷新。可选当前聊天、指定历史聊天，或点「新建聊天」发送第一条消息。收到创建回执后可直接续发。

Windows 共支持 10 款 AI Agent，包括 Codex、WorkBuddy、DeepSeek Harness、ZCode 和下表中的六款。macOS 0.2.14 继续支持前四款。Linux 0.1.1 支持写入草稿。

| Windows 新增支持 | 使用条件 |
| --- | --- |
| Claude Code | 验证范围为英文界面下的 Claude 桌面版第三方接入模式。打开本地 Code 项目中已保存的聊天，保持侧栏展开。 |
| OpenCode | 只打开一个应用窗口，选中已保存的本机聊天。 |
| Kimi Code | 使用 2.10.0 或更新版本的配套本机服务，打开已保存的本机聊天。 |
| Qwen Code | 打开本地工作区。选择当前聊天时，先点击前台窗口的空白输入框。 |
| TRAE CN | 打开 Agent 窗口，展开任务侧栏。若手机找不到应用，请完全退出后加上 `--mode agent --force-renderer-accessibility` 参数启动。 |
| 豆包工作 | 选择「本地运行」，展开侧栏。向当前聊天发送前请打开一条已有任务。 |

请先处理电脑端未发出的草稿。切换账号、重启客户端或更换项目后，请在手机上刷新并重选。未收到确认时，先在电脑核对聊天记录，避免重复发送。

- Windows 上的 DeepSeek Harness 需要接收端附带的桌面插件。可在解压目录运行 `desktop/install-dsh-bridge.ps1` 后打开 DeepSeek Harness。
- 连接支持补全的 Windows 接收端时，安卓和鸿蒙可在「电脑当前输入框」预览前台 Codex 的可用补全。点「Tab」将建议填入草稿，编辑后可发回原输入框。
- 电脑确认接收后，鸿蒙端会显示发送成功的对勾。提交失败时保留草稿，方便校对和重试。

## 隐私

手机与接收端通过局域网 HTTP 通信，请在可信网络中使用。选择「电脑识别」时，手机会将本次录音发送到已配对的 Windows 电脑，由电脑上的简体中文语音识别组件本地转写。[Vibe 声桥隐私政策](https://dexter6946.github.io/voicebridge/privacy/)

## 公开源码与构建

本次同步 Android 0.2.21、Windows 0.2.36 和 macOS 0.2.14 的源码。GitHub 自动生成的 Source code 归档对应发布标签，发布说明中的源码链接指向对应版本的提交。

- **Android** 需要 JDK 17 和 Android SDK API 36。在 `android` 下运行 `./gradlew :app:assembleDebug`，Windows 使用 `gradlew.bat :app:assembleDebug`。APK 输出到 `android/app/build/outputs/apk/debug/`。
- **Windows x64** 需要 Go 1.25、.NET Framework 4.8 和 PowerShell。在仓库根目录运行 `.\windows\build.ps1 -TestAgents` 检查 Agent，再运行 `.\windows\build.ps1 -AgentTasks -OutputPath (Join-Path $PWD "dist\windows-x64\VoiceBridge.exe")` 生成带助手程序的接收端。首次构建会下载并验证离线文字识别组件。
- **macOS** 需要 Go 1.25 或更新版本。在 `macos` 下运行 `go test ./...`，再运行 `go run ./cmd/package`。Apple 芯片和 Intel 的未签名开发 ZIP 输出到 `dist/`。
- **macOS 签名发布** 需要在 GitHub Actions 手动启动「macOS release packages」，使用 Developer ID 签名和 App Store Connect 团队密钥提交公证。通过签名、公证票据、Gatekeeper 和启动检查后，从工作流下载两个发行 ZIP。
- **macOS 更新清单** 请先发布并核对两个发行 ZIP，再在 Windows 运行 `windows/publish-update.ps1` 生成各架构的签名清单，将 `macos-arm64-signed-update.json` 和 `macos-amd64-signed-update.json` 放到 `macos-updates` 分支根目录。

鸿蒙的早期构建方式见原版说明，当前可安装版本请从应用市场获取。 [原版构建与调试说明](https://github.com/Dexter6946/voicebridge/blob/512403159cbbdae0f3f6711aa9d3d659a0c73138/README.md#构建和安装)

## 许可证

项目自有代码和文档采用 MIT 许可证。第三方组件和固件按各自的许可分发。[MIT 许可证](LICENSE) · [第三方许可说明](THIRD_PARTY_NOTICES.md)
