# 语音投递 · VoiceBridge

在手机上口述或编辑提示词，再投递到电脑上的 AI 聊天框。电脑显示六位配对码，手机连接后可写入草稿，也可以在接收端支持的输入框中显式提交。

| 平台 | 角色 | 连接方式 |
| --- | --- | --- |
| Android 8.0 或更新版 | 手机发送端 | Wi-Fi |
| HarmonyOS | 手机发送端 | Wi-Fi、经典蓝牙、星闪 |
| Windows | 电脑接收端 | Wi-Fi、经典蓝牙、WS53 星闪串口 |
| macOS 13 或更新版 | 电脑接收端 | Wi-Fi，支持 Apple 芯片和 Intel |

[下载 Android 和 macOS 测试包](https://github.com/Dexter6946/voicebridge/releases)

## Android 和 Mac 快速开始

1. 在 Mac 解压对应芯片的 `VoiceBridge.app` 并打开。浏览器会打开仅本机可访问的面板，显示局域网地址和六位配对码。也可在 Windows 打开 `VoiceBridge.exe` 接收。
2. 手机与电脑连接同一可信 Wi-Fi。在 Android 首页打开「连接电脑」，输入电脑地址和配对码。鸿蒙手机也可通过 Wi-Fi 连接 Mac。
3. 在电脑点到目标输入框，再在手机听写或输入文字。Android 有可用的系统语音识别时可直接听写。连 Windows 时还可使用电脑识别。Android 的草稿、发送历史和常用语存放在手机本地。
4. 在 Android 的听写设置里打开「悬浮麦克风」并授权后，可以在其他应用点圆形麦克风打开草稿，再点一次返回。
5. Mac 上如果需要直接写入输入框，请在「系统设置 → 隐私与安全性 → 辅助功能」为 VoiceBridge 授权。显式提交适用于能够核对同一输入框和发送按钮的 Codex 或 VS Code 对话。系统确定本次文字未写入时，刷新 Mac 控制面板可手动复制最近一条草稿，草稿在面板中保留五分钟。

Mac 压缩包用于测试，未经过 Apple 公证。可在 Mac 上从源码构建，或确认下载来源后按 Apple 的首次打开说明操作。 [Apple 首次打开说明](https://support.apple.com/zh-cn/102445)

## 鸿蒙手机连接 Windows

1. 在 Windows 电脑运行 `dist/VoiceBridge-0.2.1.exe`，保持接收端打开。
2. 手机打开「语音投递」。选择 **Wi-Fi** 时，让两端连接同一可信局域网，填写接收端显示的 IPv4 地址。选择 **蓝牙** 时，在手机系统蓝牙设置里与 Windows 电脑配对，返回应用点「刷新设备」，选择电脑。两种方式都填写接收端显示的 6 位数字，再点「连接电脑」。配对码以 0 开头时也照常输入。接收端每次重启都会生成新码。
3. 在电脑上点击 Agent 的提示词输入框，让光标停在要插入文字的位置。
4. 在手机首页点「开始听写」，首次使用允许麦克风权限。说完稍作停顿，或手动点「结束听写」。若想先改文字，点首页右上角的齿轮，打开「页面听写先存草稿」。有草稿时，编辑区下方会出现「发送到电脑」。

手机升级后可以继续用已保存的旧配对码。Windows 接收端更新后，在手机输入电脑新显示的 6 位数字。多次输错时，按提示等待后重试。

在首页点齿轮，打开「界面颜色」。沿色环拖动可实时预览整套界面，松手保存。点「恢复冰蓝」可恢复默认配色。

首页和闪控球编辑页都可打开「聊天记录」和「常用语」。手机本地保留最近 200 条经电脑确认收到的文字，并标明是写入电脑还是提交给 AI。常用语可新增、编辑和删除，最多保存 100 条。点「插入草稿」会把内容追加到草稿，之后仍可编辑。

手机优先用 Core Speech Kit 在本机识别普通话。使用「电脑识别」时，手机把本次录音发送到已配对的电脑，由 Windows 简体中文语音识别器离线转写。普通页面每段最长 60 秒。闪控球每轮最多录 10 分钟，电脑会在录音期间逐段识别，识别结果会持续出现在手机编辑页。电脑缺少该组件时，可在 Windows 中文语言选项中安装语音功能。Wi-Fi 方式通过局域网明文 HTTP 传输，请连接可信网络。蓝牙方式通过已配对设备之间的加密经典蓝牙串口（RFCOMM）直接传输，电脑识别所需的录音也可通过蓝牙发送；无需接入同一 Wi-Fi。

Windows 通过系统的 Unicode 输入接口把文字写到前台可编辑控件。普通页面听写会写入输入框。从闪控球听写时，先点电脑上空白的 AI 提示词输入框。接收端写入本次文字，核对内容后调用同一输入框的发送按钮。接收端遇到密码框、终端、焦点刚切换或无法确认可写的控件，会让手机保留草稿。需要重试时，先点回目标输入框，再在手机上重试。

## 在其他应用上方听写

先在全屏界面连接电脑。从手机屏幕底部上滑到右上方的悬浮窗区域，松手后打开鸿蒙智慧多窗。也可在「听写设置」里查看「悬浮听写手势」。切到其他应用时，小窗可能收在屏幕边缘，点击边缘入口即可展开。点小窗的 **开始听写** 即可口述，再点 **结束听写** 可手动停止。小窗会显示识别和写入状态；打开了「页面听写先存草稿」时，点 **发送草稿** 确认。需要编辑文字或更换电脑时，将小窗恢复全屏。具体手势取决于手机系统与多窗设置。[华为智慧多窗说明](https://developer.huawei.com/consumer/cn/doc/harmonyos-guides/multi-window-intro)

### 点屏幕边缘的「听」

闪控球版适用于支持该能力的 HarmonyOS API 20 及以上手机。连接电脑后，打开首页的 **悬浮听写** 开关。从桌面或其他应用点屏幕边缘的闪控球，即可打开听写编辑页。首次听写时允许麦克风访问。语音投递在前台时点球，会回到刚才的桌面或应用，并保留听写草稿。再次打开可继续编辑。关闭首页开关会移除浮球。[华为闪控球开发指南](https://developer.huawei.com/consumer/cn/doc/HarmonyOS-Guides/floatingball-guide/)

可以边听写边改字，也可以先点「结束听写」再校对。点编辑页的「提交」后，电脑会将文字发给 AI。电脑确认提交成功后，编辑页自动收起。提交失败时，编辑页会显示原因并保留文字。

连接真机开发调试时，DevEco 支持为指定设备和应用生成包含闪控球权限的调试签名。正式上架时，跨设备语音输入的用途须经 AppGallery Connect（AGC）审核。[华为自动调试签名](https://developer.huawei.com/consumer/cn/doc/doccenter-deveco-studio/ide-signing-auto) · [华为受限开放权限说明](https://developer.huawei.com/consumer/cn/doc/HarmonyOS-Guides/restricted-permissions/)

## 使用蓝牙

Windows 接收端会显示电脑的蓝牙名称。首次使用时，先在手机系统蓝牙设置里与这台电脑配对，再到「语音投递」选择「蓝牙」，允许附近设备访问，点「刷新设备」，选中电脑并输入接收端的配对码。接收端每次重启都会生成新码。

应用列表显示已配对且由系统归类为电脑的经典蓝牙设备。同一台电脑若没有类型信息，只要已通过「语音投递」的配对码握手验证，仍会保留在列表中。若列表中没有目标电脑，请检查系统配对状态、电脑的蓝牙名称和接收端状态，再刷新。电脑没有可用蓝牙适配器时，可改用 Wi-Fi。

蓝牙传输采用经典蓝牙 RFCOMM。手机和电脑均需支持经典蓝牙，鸿蒙模拟器只用于 Wi-Fi 和悬浮窗联调。[华为蓝牙串口开发指南](https://developer.huawei.com/consumer/cn/doc/HarmonyOS-guides/spp-development-guide/) · [华为模拟器支持范围](https://developer.huawei.com/consumer/cn/doc/harmonyOS-guides/fusion-connectivity-overview/)

## 使用星闪

0.1.6 支持用手机的星闪低功耗链路（SLE）连接 Windows。电脑通过一块运行本项目固件的 WS53 开发板收发数据，开发板的 UART1 通过 USB-TTL 接入电脑。手机需具备系统星闪、SSAP 客户端和链路加密状态查询能力。应用首次搜索时会请求附近星闪设备权限。[华为星闪 SSAP 开发指南](https://developer.huawei.com/consumer/cn/doc/harmonyos-guides/nearlink-ssap-connection-guide/)

1. 使用已配置好的 WS53 板。板载 USB 负责供电和下载。将独立的 **3.3 V 逻辑电平** USB-TTL 的 TXD 接开发板 MIO18（UART1 RX），RXD 接 MIO17（UART1 TX），GND 接 GND，VCC 悬空。板载调试口和 USB-TTL 数据口在 Windows 中对应两个 COM 号。海思参考板型号为 HH-D170。[海思串口透传接线图与参数](https://docs.hisilicon.com/projects/fbb_ws53/master/samples/connectivity/sle/data-comm/uart-bridge.html)
2. 运行 `dist/VoiceBridge-0.2.1.exe`，在「星闪」行打开串口设置，点「刷新」，选择 USB-TTL 数据 COM 口，点「开启」。接收端显示数据串口已打开后，在手机系统设置中打开星闪。
3. 手机打开「电脑连接」，选「星闪」，点「搜索星闪接收端」，选择 `VoiceBridge`，填写 Windows 显示的 6 位数字配对码，再点「连接电脑」。首次连接时按手机系统提示配对。手机在加密连接上核对服务、订阅回执，再发送配对码。Windows 接收端重启后需填写新的配对码。

### 为 WS53 开发板准备固件

海思 WS53 UART Server 已构建为 [VoiceBridge-0.1.6-WS53.fwpkg](dist/VoiceBridge-0.1.6-WS53.fwpkg)，适用于上述参考板和 UART1 接线。可用 FBB 1.3.0 从本项目根目录烧录。请先确认板载下载口，再把命令中的 `COM12` 改成实际编号。[固件许可证](dist/VoiceBridge-0.1.6-WS53-LICENSE.txt)

```powershell
fbb flash --chip ws53 --file .\dist\VoiceBridge-0.1.6-WS53.fwpkg --port COM12 --json-summary
```

使用海思 FBB CLI 1.1.0 及以上。以下 PowerShell 命令的起始目录为本项目根目录，示例将 SDK 克隆到新的短路径 `D:\ws53`，以免 Windows 链接命令超过长度限制。配置选项对应 UART **Server**，手机承担 Client 角色。[海思 Windows 环境安装和首个构建](https://docs.hisilicon.com/projects/fbb_ws53/master/get-started/cli/)

```powershell
$bridgePatch = (Resolve-Path .\tools\nearlink\ws53-voicebridge.patch).Path
git clone https://gitcode.com/HiSpark/fbb_ws53.git D:\ws53
Set-Location D:\ws53
git checkout --detach 0e2dbfd627bc55df7dfe479a08c88eb3620bd4d1
git lfs pull
git apply --check $bridgePatch
git apply $bridgePatch
Set-Location src
fbb setup --sdk-dir .
fbb doctor
fbb config set CONFIG_SAMPLE_ENABLE=y --target ws53_liteos_app
fbb config set CONFIG_ENABLE_BT_SAMPLE=y --target ws53_liteos_app
fbb config set CONFIG_SAMPLE_SUPPORT_SLE_SAMPLE=y --target ws53_liteos_app
fbb config set CONFIG_SAMPLE_SUPPORT_SLE_UART_SERVER_SAMPLE=y --target ws53_liteos_app
fbb build ws53_liteos_app --clean
Select-String -Path .\output\ws53\acore\ws53_liteos_app\mconfig.h -Pattern '^#define CONFIG_(SAMPLE_SUPPORT_SLE_SAMPLE|SAMPLE_SUPPORT_SLE_UART_SERVER_SAMPLE|SUPPORT_SLE_PERIPHERAL) 1$'
```

最后一条命令应显示三行，分别对应 SLE、UART Server 和外设角色。如果缺项，请从上到下重新启用各级配置，再构建、核对。

确认板型和**板载下载 COM 口**后，按海思下载说明烧录。示例中将 `COM12` 换成自己板载下载口的编号。安装完成后，Windows 接收端打开独立的 USB-TTL 数据串口，参数为 **115200、8N1、无硬件流控**。[海思构建和烧录说明](https://docs.hisilicon.com/projects/fbb_ws53/master/samples/connectivity/sle/data-comm/uart-bridge.html)

```powershell
fbb flash ws53_liteos_app --port COM12 --json-summary
```

补丁把广播名改为 `VoiceBridge`，注册服务 `7236C029-4133-48EE-ABAB-385EBD8C79E8` 和数据属性 `3B57783F-868E-4528-8C58-D0113C73BEE3`。手机对属性发起有响应写入，通过可写的客户端配置描述符（CPCD，类型 `0x02`）启用通知。属性写入和 CPCD 访问都要求链路加密。开发板按协商 MTU 分片，调试串口不打印数据内容。单条通知没有对端确认，手机以包含事务号和校验值的完整 Windows 响应判定操作结果。开发板在本次通电期间只为第一个发起加密数据写入的手机转发数据。如需换手机，先关闭 Windows 数据串口，再重启开发板并重新连接。[海思 WS53 固件源码](https://gitcode.com/HiSpark/fbb_ws53/tree/0e2dbfd627bc55df7dfe479a08c88eb3620bd4d1/src/application/samples/bt/sle/sle_uart)

## 构建和安装

### Android

安装 [Android SDK](https://developer.android.com/tools) API 36 和 JDK 17。在 `android` 目录用 Gradle Wrapper 构建。

```sh
./gradlew :app:assembleDebug
```

Windows 上使用 `gradlew.bat`。产物为 `android/app/build/outputs/apk/debug/app-debug.apk`。后续覆盖更新时需要沿用相同的签名密钥。

### macOS

安装 [Go](https://go.dev/dl/) 1.25 或更新版。在 `macos` 目录运行测试并生成两个 `.app` 压缩包。

```sh
go test ./...
go run ./cmd/package
```

`dist` 下的 `macos-arm64` 对应 Apple 芯片，`macos-amd64` 对应 Intel。默认接收端口为 `43821`。控制页只侦听回环地址，接收端口和控制页端口独立。

### Windows 和鸿蒙

在 Windows 的项目目录中运行以下 PowerShell 命令。本机使用 DevEco Studio 的 HarmonyOS API 26 SDK，工程兼容级别为 API 12。可以通过 `-DevEco` 指定安装目录。

```powershell
.\windows\build.ps1
.\windows\build.ps1 -Test -TestSpeech -TestBluetooth
.\harmony\build.ps1
```

四个平台的当前版本均为 **0.2.1**，手机端版本码为 210。默认鸿蒙工程生成未签名 HAP。可用以下开关选择手机包，输出均在 `dist` 目录。

| 手机包 | 构建开关 | 输出文件 |
| --- | --- | --- |
| 常规版 | 无 | `AgentDictation-0.2.1-unsigned.hap` |
| 闪控球版 | `-FloatingBall` | `AgentDictation-0.2.1-floating-ball-unsigned.hap` |
| 常规版预录音测试 | `-EmulatorFixture` | `AgentDictation-0.2.1-emulator-fixture-unsigned.hap` |
| 闪控球版预录音测试 | `-FloatingBall -EmulatorFixture` | `AgentDictation-0.2.1-floating-ball-emulator-fixture-unsigned.hap` |

例如，`.\harmony\build.ps1 -FloatingBall` 构建使用真实麦克风的闪控球版。脚本只在该变体的临时清单中加入闪控球和后台录音声明。常规版真机调试可在 DevEco Studio 打开 `harmony`，为包名 `com.yuyin.agentdictation` 配置自己的调试签名。

### 在真机上签名和调试闪控球版

用你自己的调试证书生成闪控球版后，可在已登记的手机上更新。用 USB 连接手机，打开并授权调试，确认 `hdc list targets -v` 中目标设备为 `Connected`。将下方路径替换为签名包路径，`-r` 会保留同包名、同签名的已安装应用数据。

```powershell
$device = '替换成目标手机的设备号'
hdc -t $device install -r .\dist\AgentDictation-0.2.1-floating-ball-debug-signed.hap
hdc -t $device shell bm dump -n com.yuyin.agentdictation
```

检查设备返回的 `versionName` 为 `0.2.1`、`versionCode` 为 `210`。为其他开发设备生成自己的签名时，按以下步骤配置。

1. 复制一份 `harmony` 工程用于真机签名。在副本的 `entry/src/main/module.json5` 中，向 `module.requestPermissions` 添加 `ohos.permission.USE_FLOAT_BALL` 和 `ohos.permission.KEEP_BACKGROUND_RUNNING`。为 `EntryAbility` 添加 `"backgroundModes": ["audioRecording"]`。[华为后台录音指南](https://developer.huawei.com/consumer/cn/doc/harmonyos-guides/background-recording/)
2. 连接并授权 USB 调试。在副本根目录执行 `devecocli auth login` 和 `devecocli signature generate --product default`，或在 DevEco Studio 的 **File → Project Structure → Signing Configs** 选择自动签名。调试 Profile 需要匹配包名 `com.yuyin.agentdictation`、这台设备和闪控球权限。[华为自动调试签名](https://developer.huawei.com/consumer/cn/doc/doccenter-deveco-studio/ide-signing-auto)
3. 用 DevEco Studio 的 **Run** 构建并安装签过名的副本。若准备上架，再在 AGC 按实际业务用途申请发布权限，并用相应的发布证书和 Profile 签名。[申请使用受限权限](https://developer.huawei.com/consumer/cn/doc/harmonyos-Guides/declare-permissions-in-acl/)

模拟器运行示例（将设备号替换为 `hdc list targets` 显示的在线目标）。

```powershell
hdc -t 127.0.0.1:5555 install -r .\dist\AgentDictation-0.2.1-unsigned.hap
hdc -t 127.0.0.1:5555 shell aa start -a EntryAbility -b com.yuyin.agentdictation
```

模拟器使用宿主电脑的麦克风，应用在模拟器内选择配对电脑的离线识别。鼠标点过模拟器后，记得在说完前把焦点切回 Agent 输入框。真实手机上操作不会改变电脑焦点。

DevEco Emulator 26.0.0.402 遇到 `cannot get audio device name` 时，可缩短 Windows 录音设备的显示名，或使用下方固定语音测试。

## 用固定语音复测

若要重复比较同一句话，可构建单独的模拟器测试包，并导入一段 16 kHz、单声道、16 位 PCM WAV。该包仅替换麦克风采集，继续使用应用原有的配对、联网识别和向 Agent 写入草稿的流程。

```powershell
.\harmony\build.ps1 -EmulatorFixture
hdc -t 127.0.0.1:5555 install -r .\dist\AgentDictation-0.2.1-emulator-fixture-unsigned.hap
.\tools\emulator-audio.ps1 -Wav .\dist\示例语音.wav
```

打开「语音投递 · 音频测试」后点「开始听写」。每段测试音频只使用一次。测试结束后装回上述常规 HAP，即可恢复麦克风采集。

## 验证情况

0.1.7 参考「片刻时光」的冰蓝弥散背景、玻璃卡片和圆形控件，统一鸿蒙首页、连接、设置、智慧多窗、闪控球编辑页和 Windows 接收端。模拟器已核对三种连接入口、设置展开与返回、预录听写、编辑页键盘避让、提交失败保留文字及成功退回原应用。Windows 真窗口已核对星闪串口设置的展开与收起，配对和提交协议回归通过。

0.1.6 用手机端实际编码器和 Windows 接收端验证了星闪消息格式、授权握手、中文提交、相同请求去重，以及把预录 PCM 交给 Windows 离线语音识别。鸿蒙模拟器可进入星闪页面，并会在搜索时显示设备不支持。实际 WS53 与手机之间的无线传输仍需连接硬件验证。

0.1.5 在 HarmonyOS API 26 模拟器上从系统「设置」点击闪控球，进入了前台听写编辑页。Windows 对预录语音的识别结果「请帮我写一个登录页面」在录音结束前出现在手机上。把「登录」改成「注册」后，测试接收端拒绝了第一次提交，编辑页保留了改过的文字。再把「页面」改成「表单」并提交，接收端只接受了一次「请帮我写一个注册表单」，手机随即回到系统「设置」。

Windows 端使用本地测试对话框验证了发送按钮确实响应点击，只有听写所在输入框的按钮收到动作。已有电脑草稿或焦点发生变化时不会触发提交。真实 Codex 和 VS Code Copilot 窗口仅用来核对控件结构。

智慧多窗模式也可悬浮在系统「设置」上方。缩略窗首次点击会由系统展开，展开后即可点击「开始听写」。Wi-Fi 联调用预录普通话和真实 VS Code Copilot Agent 草稿框验证。焦点离开可写控件时，手机会保留识别结果，点回输入框后可重试。

Windows 已在真实 Intel 蓝牙适配器上成功启动安全 RFCOMM 监听，并从本机 SDP 服务目录读回此应用的 UUID、服务名和通道。模拟器可验证蓝牙不可用提示及切回 Wi-Fi 的行为。手机与电脑之间的实际蓝牙数据传输、真机拾音和端侧识别仍待鸿蒙真机联调。

## 许可证

项目自有代码和文档采用 [MIT 许可证](LICENSE)。第三方组件和固件上游代码适用各自的许可证。 [第三方许可说明](THIRD_PARTY_NOTICES.md)
