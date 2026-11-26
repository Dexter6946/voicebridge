import { abilityAccessCtrl, bundleManager, common } from '@kit.AbilityKit';
import { util } from '@kit.ArkTS';
import { preferences } from '@kit.ArkData';
import { deviceInfo } from '@kit.BasicServicesKit';
import { curves, KeyboardAvoidMode, window } from '@kit.ArkUI';
import { Pairing, ReceiverError, bluetoothPairing, checkReceiver, nearLinkPairing, pairingFromInput, sendDictation, transcribeOnComputer } from '../services/Receiver';
import { isPairingCode, normalizePairingCode } from '../services/PairingCode';
import { BluetoothPeer, listPairedComputers } from '../services/BluetoothReceiver';
import { NearLinkPeer, getNearLinkState, scanNearLinkReceivers } from '../services/NearLinkReceiver';
import { SpeechInput } from '../services/SpeechInput';
import { PcDictation } from '../service/PcDictation';
import { DictationBall } from '../services/DictationBall';
import { EditableTranscript } from '../services/EditableTranscript';
import { VoiceBackdrop } from '../components/VoiceVisuals';
import { DEFAULT_VOICE_HUE, VoicePalette, createVoicePalette, normalizeVoiceHue } from '../components/VoicePalette';
import { HueWheel } from '../components/HueWheel';
import { LibrarySection, LocalLibraryPanel } from '../components/LocalLibraryPanel';
import { DictationInsets, DictationWindowInsets } from '../services/WindowInsets';
import { HistoryItem, LibrarySnapshot, LocalLibrary, PhraseItem } from '../services/LocalLibrary';

enum Mode { Idle, Preparing, Listening, Finishing, Sending }
enum Transport { WiFi, Bluetooth, NearLink }
const MAX_DRAFT_LENGTH: number = 8000;

interface Outbox {
  text: string;
  id: string;
  attemptedAddress: string;
  attemptedCode: string;
  submit?: boolean;
  previousDraft?: string;
  ballDraft?: boolean;
}

@Extend(Column) function glassCard(palette: VoicePalette) {
  .backgroundColor(palette.card)
  .linearGradient({ angle: 138, colors: [['#70FFFFFF', 0], ['#26FFFFFF', 0.55], [palette.cardGlaze, 1]] })
  .border({ width: 1, color: {
    top: palette.edgeTop, left: palette.edgeLeft,
    right: palette.edge, bottom: palette.edge
  } })
  .borderRadius(24)
  .shadow({ radius: 16, color: palette.shadow, offsetY: 8 })
}

@Styles function glassPress() {
  .clickEffect({ level: ClickEffectLevel.LIGHT, scale: 0.97 })
}

@Styles function glassButton() {
  .border({ width: 1, color: '#E8FFFFFF' })
  .clickEffect({ level: ClickEffectLevel.LIGHT, scale: 0.97 })
}

@Styles function titleControl() {
  .width(44).height(44)
  .clickEffect({ level: ClickEffectLevel.LIGHT, scale: 0.97 })
}

@Entry
@Component
struct Index {
  @State private address: string = '';
  @State private code: string = '';
  @State private transport: Transport = Transport.WiFi;
  @State private peerId: string = '';
  @State private peerName: string = '';
  @State private nearLinkPeerId: string = '';
  @State private nearLinkPeerName: string = '';
  private verifiedBluetoothPeer: string = '';
  @State private peers: BluetoothPeer[] = [];
  @State private loadingPeers: boolean = false;
  @State private deviceHint: string = '';
  private listingGeneration: number = 0;
  @State private connected: boolean = false;
  private receiverSupportsSubmit?: boolean;
  @State private pairing: boolean = true;
  @State private connectionError: string = '';
  @State private checking: boolean = false;
  @State private mode: Mode = Mode.Idle;
  @State private draft: string = '';
  @State private review: boolean = false;
  @State private locked: boolean = false;
  @State private submitDraft: boolean = false;
  private previousDraft: string = '';
  @State private status: string = '';
  @State private lastText: string = '';
  @State private shortViewport: boolean = false;
  @State private safeInsets: DictationInsets = { top: 0, right: 0, bottom: 0, left: 0 };
  @State private floating: boolean = false;
  @StorageProp('dictationForeground') @Watch('consumeBallTap') private abilityForeground: boolean = false;
  @State private ballEnabled: boolean = false;
  @State private hasBall: boolean = false;
  @State private ballChanging: boolean = false;
  private ball: DictationBall = new DictationBall();
  @State private ballEditor: boolean = false;
  private hasBallDraft: boolean = false;
  private editorTranscript: EditableTranscript = new EditableTranscript();
  private submitAfterFinish: boolean = false;
  private pendingTap: number = 0;
  private restoreReady: boolean = false;
  private tapTimer: number = -1;
  private ballBackgrounding: boolean = false;
  @State private showSettings: boolean = false;
  @State private showWindowHelp: boolean = false;
  @State private showHueWheel: boolean = false;
  @State private themeHue: number = DEFAULT_VOICE_HUE;
  @State private palette: VoicePalette = createVoicePalette(DEFAULT_VOICE_HUE);
  @State private themeError: string = '';
  @State private librarySection: LibrarySection | undefined = undefined;
  @State private history: HistoryItem[] = [];
  @State private phrases: PhraseItem[] = [];
  @State private libraryLoading: boolean = false;
  @State private librarySaving: boolean = false;
  @State private libraryError: string = '';
  private localLibrary?: LocalLibrary;
  private isEmulator: boolean = deviceInfo.productModel.trim().toLowerCase() === 'emulator';
  private mainWindow?: window.Window;
  private readonly windowInsets: DictationWindowInsets = new DictationWindowInsets();
  private windowChanged = (value: window.WindowStatusType): void => {
    this.floating = value === window.WindowStatusType.FLOATING;
  };
  private store?: preferences.Preferences;
  private speech: SpeechInput = new SpeechInput();
  private capture?: PcDictation;
  private capturePrefix: string = '';
  @State private useComputer: boolean = false;
  @State private computerOnly: boolean = false;
  private requestId: string = '';
  private attemptedAddress: string = '';
  private attemptedCode: string = '';
  private recordingEpoch: number = 0;
  private visible: boolean = true;
  private saveTimer: number = -1;

  aboutToAppear(): void {
    this.getUIContext().setKeyboardAvoidMode(KeyboardAvoidMode.RESIZE);
    this.observeMainWindow();
    // The emulator advertises Core Speech Kit and may call onStart without returning recognition results.
    this.computerOnly = this.isEmulator ||
      !canIUse('SystemCapability.AI.SpeechRecognizer');
    this.useComputer = this.computerOnly;
    try {
      const ctx = this.getUIContext().getHostContext() as common.UIAbilityContext;
      this.localLibrary = new LocalLibrary(ctx);
      if (deviceInfo.sdkApiVersion >= 20) {
        const info = bundleManager.getBundleInfoForSelfSync(bundleManager.BundleFlag.GET_BUNDLE_INFO_WITH_REQUESTED_PERMISSION);
        this.hasBall = info.reqPermissionDetails.some(permission => permission.name === 'ohos.permission.USE_FLOAT_BALL');
      }
      this.store = preferences.getPreferencesSync(ctx, { name: 'voice_input' });
      this.previewTheme(this.store.getSync('themeHue', DEFAULT_VOICE_HUE) as number);
      this.ball.setIdleTint('#' + this.palette.card.slice(-6));
      this.address = this.store.getSync('address', '') as string;
      this.code = this.store.getSync('code', '') as string;
      const oldBluetooth = this.store.getSync('viaBluetooth', false) as boolean;
      const savedTransport = this.store.getSync('transport', oldBluetooth ? Transport.Bluetooth : Transport.WiFi) as number;
      this.transport = savedTransport === Transport.NearLink ? Transport.NearLink :
        (savedTransport === Transport.Bluetooth ? Transport.Bluetooth : Transport.WiFi);
      this.peerId = this.store.getSync('bluetoothPeer', '') as string;
      this.peerName = this.store.getSync('bluetoothName', '') as string;
      this.nearLinkPeerId = this.store.getSync('nearLinkPeer', '') as string;
      this.nearLinkPeerName = this.store.getSync('nearLinkName', '') as string;
      // Earlier versions saved the active transport only after a successful receiver handshake.
      this.verifiedBluetoothPeer = this.store.getSync('verifiedBluetoothPeer', oldBluetooth ? this.peerId : '') as string;
      this.review = this.store.getSync('review', false) as boolean;
      this.useComputer = this.computerOnly || (this.store.getSync('computerRecognition', false) as boolean);
      const saved = this.store.getSync('outbox', '') as string;
      if (saved) {
        const box = JSON.parse(saved) as Outbox;
        this.draft = box.text;
        this.requestId = box.id;
        this.attemptedAddress = box.attemptedAddress;
        this.attemptedCode = box.attemptedCode;
        this.locked = !!this.attemptedCode;
        this.submitDraft = box.submit === true;
        this.previousDraft = box.previousDraft || '';
        this.hasBallDraft = box.ballDraft === true || this.submitDraft || !!this.previousDraft;
        if (!this.draft) { this.restorePreviousDraft(); }
      }
      if ((this.transport === Transport.WiFi ? this.address : this.activePeerId()) && this.code) {
        this.connect();
      }
    } catch (_) {
      this.status = '本地设置暂时无法读取。';
      this.connectionError = this.status;
    }
  }

  onPageShow(): void {
    this.visible = true;
    this.observeMainWindow();
    this.windowInsets.refresh();
    this.consumeBallTap();
  }

  private previewTheme(hue: number): void {
    const next = normalizeVoiceHue(hue);
    if (next === this.themeHue) { return; }
    this.themeHue = next;
    this.palette = createVoicePalette(next);
  }

  private saveTheme(hue: number): void {
    this.previewTheme(hue);
    this.ball.setIdleTint('#' + this.palette.card.slice(-6));
    this.themeError = '';
    try {
      if (!this.store) { throw new Error('preferences unavailable'); }
      this.store.putSync('themeHue', this.themeHue);
      this.store.flush().catch(() => { this.themeError = '界面颜色暂时无法保存。'; });
    } catch (_) {
      this.themeError = '界面颜色暂时无法保存。';
    }
  }

  private backToDictation(): void {
    this.getUIContext().animateTo({ curve: curves.springMotion(0.28, 0.92) }, () => {
      this.pairing = false;
      this.showSettings = false;
      this.showWindowHelp = false;
      this.showHueWheel = false;
      this.librarySection = undefined;
    });
  }

  onBackPress(): boolean {
    if (this.librarySection !== undefined) {
      this.librarySection = undefined;
      return true;
    }
    if (this.ballEditor && !this.pairing) {
      this.dismissBallEditor();
      return true;
    }
    if (!this.floating && (this.pairing || this.showSettings)) {
      if (!this.checking) { this.backToDictation(); }
      return true;
    }
    return false;
  }

  private observeMainWindow(): void {
    try {
      if (!this.mainWindow) {
        const ctx = this.getUIContext().getHostContext() as common.UIAbilityContext;
        const main = ctx.windowStage.getMainWindowSync();
        main.on('windowStatusChange', this.windowChanged);
        this.mainWindow = main;
        this.windowInsets.bind(main, (insets: DictationInsets): void => {
          this.safeInsets = insets;
        });
      }
      this.windowChanged(this.mainWindow.getWindowStatus());
    } catch (_) {
      // The stage can be unavailable during its creation; onPageShow retries the subscription.
    }
  }

  onPageHide(): void {
    this.visible = false;
    if (this.ballEditor && this.mode === Mode.Listening) {
      this.finish();
    } else if (!this.ballEditor || this.mode === Mode.Preparing) {
      this.interruptListening();
    }
    this.saveSoon(0);
  }

  aboutToDisappear(): void {
    this.visible = false;
    this.clearBallTap();
    this.ball.stop().catch(() => {});
    this.listingGeneration++;
    try { this.mainWindow?.off('windowStatusChange', this.windowChanged); } catch (_) {}
    this.mainWindow = undefined;
    this.windowInsets.unbind();
    this.interruptListening();
    clearTimeout(this.saveTimer);
    this.saveOutbox().catch(() => {});
  }

  private interruptListening(): void {
    this.recordingEpoch++;
    this.speech.cancel();
    const capture = this.capture;
    this.capture = undefined;
    capture?.cancel().catch(() => {});
    this.submitAfterFinish = false;
    this.ball.setRecording(false);
    if (this.mode === Mode.Preparing || this.mode === Mode.Listening || this.mode === Mode.Finishing) {
      this.mode = Mode.Idle;
      this.status = '听写已停止。';
    }
  }

  private abilityContext(): common.UIAbilityContext {
    return this.getUIContext().getHostContext() as common.UIAbilityContext;
  }

  private clearBallTap(): void {
    clearTimeout(this.tapTimer);
    this.pendingTap = 0;
    this.restoreReady = false;
  }

  private onBallStopped = (): void => {
    this.ballEnabled = false;
    this.clearBallTap();
    if (this.ballEditor && (this.mode === Mode.Listening || this.mode === Mode.Preparing)) {
      this.interruptListening();
      this.saveSoon(0);
    }
  };

  private async changeBall(on: boolean): Promise<void> {
    if (this.ballChanging || on === this.ballEnabled) { return; }
    this.ballChanging = true;
    this.ballEnabled = on;
    try {
      if (on) {
        await this.ball.start(this.abilityContext(), this.onBallTap, this.onBallStopped);
      } else {
        await this.ball.stop();
        this.onBallStopped();
      }
    } catch (error) {
      this.ballEnabled = !on;
      this.status = (error as Error).message || '无法切换悬浮听写。';
    } finally {
      this.ballChanging = false;
    }
  }

  private onBallTap = async (): Promise<void> => {
    if (!this.ballEnabled || this.ballChanging || this.ballBackgrounding) { return; }
    if (this.visible && this.abilityForeground) {
      this.clearBallTap();
      await this.moveDictationToBackground();
      return;
    }
    if (this.pendingTap) { return; }
    const tap = Date.now();
    this.pendingTap = tap;
    this.tapTimer = setTimeout(() => {
      this.clearBallTap();
      this.status = '听写未启动，请再点一次悬浮按钮。';
    }, 8000);
    try {
      await this.ball.restore(this.abilityContext());
      if (this.pendingTap === tap) {
        this.restoreReady = true;
        this.consumeBallTap();
      }
    } catch (error) {
      if (this.pendingTap === tap) {
        this.clearBallTap();
        this.status = (error as Error).message || '无法返回听写，请再点一次。';
      }
    }
  };

  private consumeBallTap(): void {
    if (!this.restoreReady || !this.pendingTap || !this.visible || !this.abilityForeground || this.checking) { return; }
    this.clearBallTap();
    if (this.ballEnabled && !this.ballEditor && this.mode === Mode.Idle) { this.beginBallDictation(); }
  }

  private beginBallDictation(): void {
    this.backToDictation();
    if (this.locked && !this.hasBallDraft) {
      this.status = '请先核对上次草稿的写入结果。';
      return;
    }
    this.ballEditor = true;
    this.editorTranscript = new EditableTranscript();
    this.submitAfterFinish = false;
    if (this.hasBallDraft && this.draft) {
      if (!this.locked) { this.status = ''; }
      return;
    }
    this.previousDraft = this.draft;
    this.draft = '';
    this.hasBallDraft = true;
    this.saveSoon(0);
    if (this.useComputer && !this.connected) {
      this.status = '连接电脑后即可识别语音。';
      return;
    }
    this.listen();
  }

  private ballEditorTextChanged(value: string): void {
    if (!this.ballEditor || this.locked || value === this.draft ||
      (this.mode !== Mode.Listening && this.mode !== Mode.Idle)) { return; }
    this.editorTranscript.edit(value);
    this.draft = value;
    this.resetAttempt();
    this.saveSoon();
  }

  private homeDraftTextChanged(value: string): void {
    if (this.mode !== Mode.Idle || this.locked || value === this.draft) { return; }
    if (this.lastText) {
      this.lastText = '';
      this.status = '';
    }
    this.draft = value;
    this.submitDraft = false;
    if (!value) { this.restorePreviousDraft(); }
    this.resetAttempt();
    this.saveSoon();
  }

  private applyLibrary(snapshot: LibrarySnapshot): void {
    this.history = snapshot.history;
    this.phrases = snapshot.phrases;
  }

  private async openLibrary(section: LibrarySection): Promise<void> {
    if (this.mode !== Mode.Idle || this.checking) { return; }
    this.librarySection = section;
    if (this.libraryLoading) { return; }
    this.libraryLoading = true;
    this.libraryError = '';
    try {
      if (!this.localLibrary) { throw new Error('本地记录暂时无法读取。'); }
      this.applyLibrary(await this.localLibrary.load());
    } catch (error) {
      this.libraryError = (error as Error).message || '本地记录暂时无法读取。';
    } finally {
      this.libraryLoading = false;
    }
  }

  private async changeLibrary(change: (library: LocalLibrary) => Promise<LibrarySnapshot>): Promise<boolean> {
    if (!this.localLibrary || this.libraryLoading || this.librarySaving) { return false; }
    this.librarySaving = true;
    this.libraryError = '';
    try {
      this.applyLibrary(await change(this.localLibrary));
      return true;
    } catch (error) {
      this.libraryError = (error as Error).message || '本地记录暂时无法修改。';
      return false;
    } finally {
      this.librarySaving = false;
    }
  }

  private insertFromLibrary(text: string): void {
    if (this.mode !== Mode.Idle || this.locked || this.checking || !text.trim()) { return; }
    const combined = this.draft ? this.draft + (this.draft.endsWith('\n') ? '' : '\n') + text : text;
    if (combined.length > MAX_DRAFT_LENGTH) {
      this.libraryError = '插入后超过 8000 字符，请先缩短草稿。';
      return;
    }
    if (this.ballEditor) {
      this.ballEditorTextChanged(combined);
    } else {
      this.homeDraftTextChanged(combined);
    }
    this.librarySection = undefined;
  }

  private stopBallEditorRecording(): void {
    if (this.ballEditor && this.mode === Mode.Listening) { this.finish(); }
  }

  private submitBallEditor(): void {
    if (!this.ballEditor || !this.connected || this.checking) { return; }
    if (this.receiverSupportsSubmit === false) {
      this.status = '请在电脑上打开 0.1.4 或更新版接收端，再重新配对。';
      return;
    }
    if (this.mode === Mode.Listening) {
      this.submitAfterFinish = true;
      this.finish();
    } else if (this.mode === Mode.Idle && this.draft.trim()) {
      this.submitDraft = true;
      this.deliver();
    }
  }

  private dismissBallEditor(): void {
    if (!this.ballEditor || this.mode === Mode.Sending) { return; }
    this.interruptListening();
    if (!this.draft.trim() && !this.locked) {
      this.restorePreviousDraft();
      this.submitDraft = false;
    }
    this.closeBallEditor();
    this.saveSoon(0);
  }

  private closeBallEditor(): void {
    this.ballEditor = false;
    this.submitAfterFinish = false;
    if (this.visible && this.abilityForeground) { this.moveDictationToBackground(); }
  }

  private async moveDictationToBackground(): Promise<void> {
    if (this.ballBackgrounding) { return; }
    this.ballBackgrounding = true;
    try {
      await this.abilityContext().moveAbilityToBackground();
    } catch (_) {
      if (this.visible && this.abilityForeground) { this.status = '未能收起语音投递，请再试一次。'; }
    } finally {
      this.ballBackgrounding = false;
    }
  }

  private showRecognition(prefix: string, text: string, confirmedLength: number): void {
    this.draft = this.ballEditor ? this.editorTranscript.recognize(text, confirmedLength) : prefix + text;
    if (this.ballEditor) { this.saveSoon(); }
  }

  private restorePreviousDraft(): void {
    this.draft = this.previousDraft;
    this.previousDraft = '';
    this.hasBallDraft = false;
  }

  private async saveOutbox(): Promise<void> {
    if (!this.store) {
      throw new Error('无法保存这次发送，请重新打开应用后重试。');
    }
    const box: Outbox = {
      text: this.draft, id: this.requestId,
      attemptedAddress: this.attemptedAddress, attemptedCode: this.attemptedCode,
      submit: this.submitDraft, previousDraft: this.previousDraft, ballDraft: this.hasBallDraft
    };
    this.store.putSync('outbox', JSON.stringify(box));
    await this.store.flush();
  }

  private saveSoon(delay: number = 400): void {
    clearTimeout(this.saveTimer);
    this.saveTimer = setTimeout(() => {
      this.saveOutbox().catch(() => {
        this.status = '草稿暂时无法保存到手机。';
      });
    }, delay);
  }

  private selectedPair(): Pairing {
    switch (this.transport) {
      case Transport.Bluetooth: return bluetoothPairing(this.peerId, this.code);
      case Transport.NearLink: return nearLinkPairing(this.nearLinkPeerId, this.code);
      default: return pairingFromInput(this.address, this.code);
    }
  }

  private activePeerId(): string {
    return this.transport === Transport.NearLink ? this.nearLinkPeerId : this.peerId;
  }

  private activeTarget(): string {
    switch (this.transport) {
      case Transport.NearLink: return this.nearLinkPeerName || this.nearLinkPeerId;
      case Transport.Bluetooth: return this.peerName || this.peerId;
      default: return this.address;
    }
  }

  private transportLabel(): string {
    switch (this.transport) {
      case Transport.NearLink: return '星闪';
      case Transport.Bluetooth: return '蓝牙';
      default: return 'Wi-Fi';
    }
  }

  private selectPeer(id: string, name: string): void {
    if (id !== this.activePeerId()) { this.connected = false; }
    if (this.transport === Transport.NearLink) {
      this.nearLinkPeerId = id;
      this.nearLinkPeerName = name;
    } else {
      this.peerId = id;
      this.peerName = name;
    }
  }

  private async allowNearLink(): Promise<void> {
    if (this.isEmulator || deviceInfo.sdkApiVersion < 18) {
      throw new Error('当前设备不支持星闪连接。');
    }
    const ctx = this.abilityContext();
    const grant = await abilityAccessCtrl.createAtManager().requestPermissionsFromUser(ctx, ['ohos.permission.ACCESS_NEARLINK']);
    if (grant.authResults[0] !== 0) {
      throw new Error('请在应用权限中允许访问星闪设备，再搜索。');
    }
    await getNearLinkState();
  }

  private async allowBluetooth(): Promise<void> {
    if (this.isEmulator) {
      throw new Error('模拟器不支持蓝牙，请切换到 Wi-Fi。');
    }
    const ctx = this.getUIContext().getHostContext() as common.UIAbilityContext;
    const grant = await abilityAccessCtrl.createAtManager().requestPermissionsFromUser(ctx, ['ohos.permission.ACCESS_BLUETOOTH']);
    if (grant.authResults[0] !== 0) {
      throw new Error('请在应用权限中允许访问蓝牙设备，再点「刷新设备」。');
    }
  }

  private async openBluetoothSettings(): Promise<void> {
    try {
      const ctx = this.getUIContext().getHostContext() as common.UIAbilityContext;
      await ctx.startAbility({
        bundleName: 'com.huawei.hmos.settings',
        abilityName: 'com.huawei.hmos.settings.MainAbility',
        uri: 'bluetooth_entry'
      });
    } catch (_) {
      this.deviceHint = '请手动打开系统「设置 › 蓝牙」，配对电脑后返回刷新。';
    }
  }

  private chooseTransport(transport: Transport): void {
    if (this.transport === transport) { return; }
    this.listingGeneration++;
    this.loadingPeers = false;
    this.transport = transport;
    this.peers = [];
    this.deviceHint = '';
    this.connected = false;
    this.connectionError = '';
    this.status = '';
    if (transport === Transport.Bluetooth) {
      this.refreshPeers();
    }
  }

  private selectedComputer(): BluetoothPeer | undefined {
    return this.peers.find((peer: BluetoothPeer) => peer.id.toUpperCase() === this.activePeerId().toUpperCase());
  }

  private updateComputerList(devices: BluetoothPeer[]): void {
    this.peers = devices;
    const selected = this.selectedComputer();
    if (selected) { this.selectPeer(selected.id, selected.name); }
    else { this.selectPeer('', ''); }
  }

  private async refreshPeers(): Promise<void> {
    if (this.loadingPeers || this.checking) {
      return;
    }
    const generation = ++this.listingGeneration;
    this.loadingPeers = true;
    this.deviceHint = '';
    this.connectionError = '';
    const nearLink = this.transport === Transport.NearLink;
    try {
      let devices: BluetoothPeer[];
      if (nearLink) {
        await this.allowNearLink();
        if (generation !== this.listingGeneration) { return; }
        const receivers = await scanNearLinkReceivers();
        devices = receivers.map((peer: NearLinkPeer): BluetoothPeer => ({ id: peer.id, name: peer.name }));
      } else {
        await this.allowBluetooth();
        if (generation !== this.listingGeneration) { return; }
        devices = await listPairedComputers(this.verifiedBluetoothPeer);
      }
      if (generation !== this.listingGeneration) {
        return;
      }
      this.updateComputerList(devices);
      if (devices.length === 0) {
        this.deviceHint = nearLink ? '未找到星闪接收端。请检查电脑端的星闪串口和开发板是否已开启。' :
          '未找到已配对的电脑。请在系统蓝牙设置中配对电脑后刷新。';
      }
    } catch (error) {
      if (generation === this.listingGeneration) {
        this.peers = [];
        this.connected = false;
        this.deviceHint = (error as Error).message || '无法读取附近设备。';
      }
    } finally {
      if (generation === this.listingGeneration) {
        this.loadingPeers = false;
      }
    }
  }

  private async connect(): Promise<void> {
    if (this.checking || this.mode !== Mode.Idle) {
      return;
    }
    const startEditor = this.ballEditor && !this.draft && !this.locked;
    this.checking = true;
    this.connectionError = '';
    try {
      if (this.transport === Transport.Bluetooth) {
        await this.allowBluetooth();
        this.updateComputerList(await listPairedComputers(this.verifiedBluetoothPeer));
        if (!this.peerId) {
          throw new Error('请选择已配对的电脑。');
        }
      } else if (this.transport === Transport.NearLink) { await this.allowNearLink(); }
      const pair = this.selectedPair();
      this.receiverSupportsSubmit = await checkReceiver(pair);
      if (this.transport === Transport.WiFi) {
        this.address = pair.address;
      } else if (this.transport === Transport.Bluetooth) {
        this.verifiedBluetoothPeer = this.peerId;
      }
      this.code = pair.code;
      this.connected = true;
      this.pairing = false;
      this.status = this.locked ? '上次写入结果待确认。' : '';
      this.store?.putSync('address', this.address);
      this.store?.putSync('transport', this.transport);
      this.store?.putSync('viaBluetooth', this.transport === Transport.Bluetooth);
      this.store?.putSync('bluetoothPeer', this.peerId);
      this.store?.putSync('bluetoothName', this.peerName);
      this.store?.putSync('verifiedBluetoothPeer', this.verifiedBluetoothPeer);
      this.store?.putSync('nearLinkPeer', this.nearLinkPeerId);
      this.store?.putSync('nearLinkName', this.nearLinkPeerName);
      this.store?.putSync('code', this.code);
      await this.store?.flush();
    } catch (error) {
      this.connected = false;
      this.pairing = true;
      this.status = (error as Error).message;
      this.connectionError = this.status;
    } finally {
      this.checking = false;
      this.consumeBallTap();
      if (startEditor && this.ballEditor && this.connected && this.mode === Mode.Idle &&
        this.visible && this.abilityForeground) {
        this.listen();
      }
    }
  }

  private async listen(): Promise<void> {
    if (this.mode !== Mode.Idle || this.locked || this.checking) {
      return;
    }
    const epoch = ++this.recordingEpoch;
    const manual = this.ballEditor;
    this.mode = Mode.Preparing;
    this.status = '';
    try {
      const ctx = this.getUIContext().getHostContext() as common.UIAbilityContext;
      const grant = await abilityAccessCtrl.createAtManager().requestPermissionsFromUser(ctx, ['ohos.permission.MICROPHONE']);
      if (epoch !== this.recordingEpoch || !this.visible) {
        return;
      }
      if (grant.authResults[0] !== 0) {
        throw new Error('请在系统设置的应用权限中允许使用麦克风。');
      }
      const prefix = this.draft;
      this.lastText = '';
      if (this.useComputer) {
        await this.recordForComputer(epoch, prefix);
        return;
      }
      await this.speech.start({
        started: () => {
          if (epoch === this.recordingEpoch) { this.recordingStarted(); }
        },
        draft: (text: string, confirmedLength: number) => {
          if (epoch === this.recordingEpoch) { this.showRecognition(prefix, text, confirmedLength); }
        },
        done: (text: string) => {
          if (epoch === this.recordingEpoch) { this.finalizeDraft(prefix, text); }
        },
        failed: (message: string) => {
          if (epoch !== this.recordingEpoch) { return; }
          this.ball.setRecording(false);
          this.submitAfterFinish = false;
          this.mode = Mode.Idle;
          this.status = message + ' 可在听写设置中启用电脑识别。';
          this.saveSoon();
        },
        unavailable: (_message: string) => {
          this.recordForComputer(epoch, prefix);
        },
        held: () => { this.recordingHeld(epoch); }
      }, manual);
    } catch (error) {
      if (epoch === this.recordingEpoch) {
        this.mode = Mode.Idle;
        this.status = (error as Error).message || '无法启动麦克风，请检查应用权限。';
      }
    }
  }

  private recordingStarted(): void {
    this.status = this.ballEditor ? '' :
      (this.useComputer ? '停顿后由电脑识别录音。' : '停顿两秒自动结束。');
    this.mode = Mode.Listening;
    if (this.ballEditor) { this.ball.setRecording(true); }
  }

  private recordingHeld(epoch: number): void {
    if (epoch === this.recordingEpoch && this.ballEditor && this.mode === Mode.Listening) { this.finish(); }
  }

  private async recordForComputer(epoch: number, prefix: string): Promise<void> {
    if (epoch !== this.recordingEpoch || !this.visible) {
      return;
    }
    this.useComputer = true;
    if (!this.connected) {
      this.mode = Mode.Idle;
      this.status = '请先连接电脑，再开始录音。';
      return;
    }
    this.status = '录音将发往已配对的电脑识别。';
    this.capturePrefix = prefix;
    const capture = new PcDictation();
    this.capture = capture;
    try {
      const pair = this.selectedPair();
      await capture.start(() => {
        if (!this.ballEditor && this.capture === capture && this.mode === Mode.Listening) {
          this.finish();
        }
      }, this.ballEditor, () => { this.recordingHeld(epoch); }, this.ballEditor ? {
        transcribe: (pcm: ArrayBuffer): Promise<string> => transcribeOnComputer(pair, pcm),
        onText: (text: string): void => {
          if (this.capture === capture && epoch === this.recordingEpoch) { this.showRecognition(prefix, text, text.length); }
        },
        onError: (message: string): void => {
          if (this.capture === capture && epoch === this.recordingEpoch) {
            this.status = message;
          }
        }
      } : undefined);
      if (this.capture !== capture || epoch !== this.recordingEpoch || !this.visible) {
        await capture.cancel();
        return;
      }
      this.recordingStarted();
    } catch (error) {
      if (this.capture === capture) {
        this.capture = undefined;
        this.mode = Mode.Idle;
        this.status = '麦克风未能启动。' + ((error as Error).message || '请检查录音权限。');
      }
      await capture.cancel().catch(() => {});
    }
  }

  private finalizeDraft(prefix: string, text: string): void {
    if (this.mode !== Mode.Listening && this.mode !== Mode.Finishing) { return; }
    const fromBall = this.ballEditor;
    const submit = fromBall && this.submitAfterFinish;
    this.submitAfterFinish = false;
    this.ball.setRecording(false);
    this.showRecognition(prefix, text, text.length);
    this.mode = Mode.Idle;
    this.saveSoon();
    if (fromBall ? !this.draft.trim() : !text.trim()) {
      this.status = this.useComputer ? '没有听到语音，请再试一次。' : '没有识别出文字，可重试或在听写设置中启用电脑识别。';
    } else if (this.draft.length > MAX_DRAFT_LENGTH) {
      this.status = '草稿超过 8000 字符，请缩短后发送。';
    } else if (!this.connected || (!submit && (this.review || fromBall))) {
      this.status = this.connected ? '' : '草稿已保留，连接电脑后可发送。';
    } else {
      this.submitDraft = submit;
      this.deliver();
    }
  }

  private async finishOnComputer(capture: PcDictation): Promise<void> {
    const epoch = this.recordingEpoch;
    const pair = this.selectedPair();
    try {
      if (this.ballEditor) {
        this.status = '正在整理听写…';
        const transcript = await capture.finishTranscript();
        if (this.capture === capture && epoch === this.recordingEpoch) {
          this.finalizeDraft(this.capturePrefix, transcript);
        }
        return;
      }
      const parts = await capture.finishSegments();
      if (this.capture !== capture || epoch !== this.recordingEpoch || !this.visible) {
        return;
      }
      if (!parts.length) {
        this.finalizeDraft(this.capturePrefix, '');
        return;
      }
      this.status = '电脑正在识别录音…';
      let text = '';
      for (const part of parts) {
        if (this.capture !== capture || epoch !== this.recordingEpoch) { return; }
        const phrase = await transcribeOnComputer(pair, part);
        if (this.capture !== capture || epoch !== this.recordingEpoch) { return; }
        text += phrase;
        this.draft = this.capturePrefix + text;
      }
      if (this.capture === capture && epoch === this.recordingEpoch && this.visible) {
        this.finalizeDraft(this.capturePrefix, text);
      }
    } catch (error) {
      if (this.capture === capture && epoch === this.recordingEpoch) {
        this.submitAfterFinish = false;
        this.mode = Mode.Idle;
        this.status = (error as Error).message || '电脑识别失败，请再说一次。';
        this.saveSoon(0);
      }
    } finally {
      if (this.capture === capture) {
        this.capture = undefined;
      }
    }
  }

  private finish(): void {
    if (this.mode === Mode.Listening) {
      if (this.ballEditor) { this.ball.setRecording(false); }
      this.mode = Mode.Finishing;
      this.status = '';
      if (this.capture) {
        this.finishOnComputer(this.capture);
      } else {
        this.speech.finish();
      }
    }
  }

  private resetAttempt(): void {
    this.locked = false;
    this.attemptedAddress = '';
    this.attemptedCode = '';
    this.requestId = '';
  }

  private async deliver(): Promise<void> {
    const text = this.draft.trim();
    if (!text || this.mode !== Mode.Idle || !this.connected || this.checking) {
      return;
    }
    if (text.length > MAX_DRAFT_LENGTH) {
      this.status = '每次最多发送 8000 字符，请缩短草稿。';
      return;
    }
    const pair = this.selectedPair();
    const previouslyUnconfirmed = this.locked;
    if (this.locked && (this.attemptedAddress.toLowerCase() !== pair.address.toLowerCase() || this.attemptedCode !== pair.code)) {
      this.status = '接收端已更换。请先核对原电脑的输入框，再解除重试锁定。';
      return;
    }
    this.mode = Mode.Sending;
    this.status = '';
    this.draft = text;
    this.requestId = this.requestId || util.generateRandomUUID();
    this.attemptedAddress = pair.address;
    this.attemptedCode = pair.code;
    this.locked = true;
    clearTimeout(this.saveTimer);
    try {
      await this.saveOutbox();
      await sendDictation(pair, this.requestId, text, this.submitDraft);
    } catch (error) {
      const failure = error as ReceiverError;
      const refusedBeforeLookup = failure.status === 401 || failure.status === 429;
      if (failure.status >= 400 && failure.status < 500 && !(previouslyUnconfirmed && refusedBeforeLookup)) {
        // The receiver explicitly rejected the request. Its response explains the action needed.
        this.resetAttempt();
      }
      if (failure.status === 401) {
        this.connected = false;
        this.pairing = !this.ballEditor;
        this.connectionError = failure.message;
      }
      this.mode = Mode.Idle;
      this.status = failure.message;
      this.saveSoon(0);
      return;
    }
    const submitted = this.submitDraft;
    const item: HistoryItem = { id: this.requestId, text, sentAt: Date.now(), submitted };
    let historySaved = false;
    try {
      if (this.localLibrary) {
        this.applyLibrary(await this.localLibrary.record(item));
        historySaved = true;
      }
    } catch (_) {
      // A local archive failure must not change the receiver's success or permit a resend.
    }
    this.lastText = text;
    this.submitDraft = false;
    this.restorePreviousDraft();
    this.resetAttempt();
    this.mode = Mode.Idle;
    this.status = (submitted ? '已提交给 AI' : '已写入电脑') + (historySaved ? '' : '，本机记录未保存。');
    if (this.ballEditor && submitted) { this.closeBallEditor(); }
    this.saveSoon(0);
  }

  private recordLabel(): string {
    switch (this.mode) {
      case Mode.Preparing: return '正在准备…';
      case Mode.Listening: return '结束听写';
      case Mode.Finishing: return '正在整理…';
      case Mode.Sending: return '正在发送…';
      default: return this.draft ? '继续听写' : '开始听写';
    }
  }

  private toggleRecording(): void {
    if (this.mode === Mode.Listening) {
      this.finish();
    } else if (this.mode === Mode.Idle) {
      this.submitDraft = false;
      this.listen();
    }
  }

  @Builder
  transportChoice(transport: Transport, label: string, id: string) {
    Button(label).id(id)
      .layoutWeight(1).height(44).fontSize(15).fontWeight(FontWeight.Medium)
      .backgroundColor(this.transport === transport ? this.palette.primary : Color.Transparent)
      .fontColor(this.transport === transport ? this.palette.onPrimary : this.palette.ink)
      .accessibilityText(label + (this.transport === transport ? '，已选择' : ''))
      .enabled(!this.checking && this.mode === Mode.Idle)
      .glassPress()
      .onClick(() => {
        this.getUIContext().animateTo({ curve: curves.springMotion(0.3, 0.92) }, () => {
          this.chooseTransport(transport);
        });
      })
  }

  @Builder
  nearbyReceivers() {
    if (this.transport === Transport.NearLink) {
      Button(this.loadingPeers ? '搜索中…' : '搜索星闪接收端').id('scanNearLink')
        .width('100%').height(44).fontSize(15)
        .glassButton().backgroundColor(this.palette.secondary).fontColor(this.palette.onSecondary).enabled(!this.loadingPeers && !this.checking)
        .onClick(() => { this.refreshPeers(); })
    } else if (!this.isEmulator) {
      Row({ space: 8 }) {
        Button('系统蓝牙设置').id('openBluetoothSettings').layoutWeight(1).height(44).fontSize(14)
          .glassButton().backgroundColor(this.palette.secondary).fontColor(this.palette.onSecondary).enabled(!this.checking)
          .onClick(() => { this.openBluetoothSettings(); })
        Button(this.loadingPeers ? '读取中…' : '刷新设备').id('refreshBluetooth').layoutWeight(1)
          .height(44).fontSize(14).glassButton().backgroundColor(this.palette.secondary).fontColor(this.palette.onSecondary)
          .enabled(!this.loadingPeers && !this.checking).onClick(() => { this.refreshPeers(); })
      }.width('100%')
    }
    if (this.deviceHint) {
      Text(this.deviceHint).id(this.transport === Transport.NearLink ? 'nearLinkHint' : 'bluetoothHint')
        .width('100%').fontSize(14).lineHeight(21).fontColor(this.palette.muted)
    }
    if (this.peers.length > 0) {
      Column({ space: 6 }) {
        ForEach(this.peers, (peer: BluetoothPeer) => {
          Button({ type: ButtonType.Normal }) {
            Row({ space: 10 }) {
              Text(peer.name).layoutWeight(1).fontSize(16).fontColor(this.palette.ink)
              Text(peer.id.slice(-5)).fontSize(13).fontColor(this.palette.muted)
              if (this.activePeerId() === peer.id) {
                SymbolGlyph($r('sys.symbol.checkmark')).fontSize(18).fontColor([this.palette.primary])
              }
            }.width('100%').padding({ left: 14, right: 14 })
          }.width('100%').constraintSize({ minHeight: 48 }).borderRadius(16)
            .accessibilityText(peer.name + ' ' + peer.id.slice(-5) + (this.activePeerId() === peer.id ? '，已选择' : ''))
            .backgroundColor(this.activePeerId() === peer.id ? this.palette.secondary : this.palette.field)
            .border({ width: 1, color: this.activePeerId() === peer.id ? this.palette.primary : this.palette.edgeTop })
            .glassPress()
            .enabled(!this.checking && !this.loadingPeers && this.mode === Mode.Idle)
            .onClick(() => { this.selectPeer(peer.id, peer.name); })
        }, (peer: BluetoothPeer) => peer.id)
      }.width('100%')
    }
  }

  @Builder
  pairingPanel() {
    Scroll() {
      Column({ space: 16 }) {
        Row({ space: 4 }) {
          this.transportChoice(Transport.WiFi, 'Wi-Fi', 'chooseWifi')
          this.transportChoice(Transport.Bluetooth, '蓝牙', 'chooseBluetooth')
          this.transportChoice(Transport.NearLink, '星闪', 'chooseNearLink')
        }.width('100%').padding(4).borderRadius(27).backgroundColor(this.palette.field)
          .border({ width: 1, color: this.palette.edgeTop })
        if (this.transport !== Transport.WiFi) {
          this.nearbyReceivers()
        } else {
          Text('让手机和电脑连接同一 Wi-Fi。')
            .width('100%').fontSize(14).lineHeight(20).fontColor(this.palette.muted)
          TextInput({ text: this.address, placeholder: '电脑地址' })
            .id('serverAddress').accessibilityText('电脑接收端地址').backgroundColor(this.palette.field)
            .borderRadius(16).fontSize(17).fontColor(this.palette.ink).placeholderColor(this.palette.muted).height(52)
            .border({ width: 1, color: this.palette.edgeTop })
            .enabled(!this.checking && this.mode === Mode.Idle)
            .onChange((value: string) => { this.address = value; this.connected = false; })
        }
        if (this.transport === Transport.WiFi || (!this.isEmulator && !!this.selectedComputer())) {
          TextInput({ text: this.code, placeholder: '6 位数字配对码' })
            .id('pairingCode').accessibilityText('电脑接收端的 6 位数字配对码').backgroundColor(this.palette.field)
            .borderRadius(16).fontSize(17).fontColor(this.palette.ink).placeholderColor(this.palette.muted).height(52)
            .border({ width: 1, color: this.palette.edgeTop })
            .type(InputType.NUMBER_PASSWORD).inputFilter('[\\s\\S]+').maxLength(32)
            .enabled(!this.checking && this.mode === Mode.Idle)
            .onPaste((value: string, event: PasteEvent) => {
              const token = normalizePairingCode(value);
              if (isPairingCode(token) && event.preventDefault) {
                event.preventDefault?.();
                this.code = token;
                this.connected = false;
                this.connectionError = '';
              }
            })
            .onChange((value: string) => { this.code = value; this.connected = false; })
          Button(this.checking ? '连接中…' : '连接电脑')
            .id('connectButton').width('100%').height(50).backgroundColor(this.palette.primary).fontColor(this.palette.onPrimary)
            .fontSize(16).fontWeight(FontWeight.Medium).glassPress()
            .enabled(!this.checking && !this.loadingPeers && this.mode === Mode.Idle)
            .onClick(() => { this.connect(); })
        }
        if (this.connectionError && this.connectionError !== this.deviceHint) {
          Text(this.connectionError).id('connectionError').width('100%').fontSize(14).lineHeight(21)
            .fontColor(this.palette.onWarning).padding(12).backgroundColor(this.palette.warning).borderRadius(14)
        }
      }.width('100%').padding(18).alignItems(HorizontalAlign.Start).glassCard(this.palette)
    }.width('100%').layoutWeight(1).align(Alignment.TopStart).scrollBar(BarState.Off)
  }

  @Builder
  settingsPanel() {
    Scroll() {
      Column() {
        Button({ type: ButtonType.Normal }) {
          Row({ space: 10 }) {
            Text('界面颜色').fontColor(this.palette.ink).fontSize(16).layoutWeight(1)
            Stack() {}
              .width(24).height(24).borderRadius(12).backgroundColor(this.palette.primary)
              .border({ width: 2, color: '#F2FFFFFF' }).hitTestBehavior(HitTestMode.None)
            SymbolGlyph($r('sys.symbol.chevron_right')).fontSize(16).fontColor([this.palette.muted])
              .rotate({ angle: this.showHueWheel ? 90 : 0 })
          }.width('100%')
        }.id('themePicker').accessibilityText(this.showHueWheel ? '收起界面颜色' : '展开界面颜色')
          .width('100%').height(56).padding(0).backgroundColor(Color.Transparent).glassPress()
          .onClick(() => {
            this.getUIContext().animateTo({ curve: curves.springMotion(0.32, 0.94) }, () => {
              this.showHueWheel = !this.showHueWheel;
            });
          })
        if (this.showHueWheel) {
          HueWheel({
            hue: this.themeHue,
            onPreview: (hue: number) => { this.previewTheme(hue); },
            onCommit: (hue: number) => { this.saveTheme(hue); }
          })
          if (this.themeError) {
            Text(this.themeError).fontSize(14).fontColor(this.palette.ink).width('100%').margin({ bottom: 12 })
          }
        }
        Divider().color(this.palette.divider)
        Column() {
          Row({ space: 12 }) {
            Text('页面听写先存草稿').layoutWeight(1).fontColor(this.palette.ink).fontSize(16)
            Toggle({ type: ToggleType.Switch, isOn: this.review }).id('reviewToggle')
              .accessibilityText('页面听写先存草稿').selectedColor(this.palette.primary)
              .enabled(this.mode === Mode.Idle).onChange((on: boolean) => {
                this.review = on;
                this.store?.putSync('review', on);
                this.store?.flush().catch(() => {});
              })
          }.width('100%').constraintSize({ minHeight: 56 })
          Divider().color(this.palette.divider)
          Row({ space: 12 }) {
            if (this.computerOnly) {
              Text('录音识别').layoutWeight(1).fontColor(this.palette.ink).fontSize(16)
              Text('配对电脑').fontColor(this.palette.muted).fontSize(15)
            } else {
              Text('使用电脑识别录音').layoutWeight(1).fontColor(this.palette.ink).fontSize(16)
              Toggle({ type: ToggleType.Switch, isOn: this.useComputer }).id('computerRecognitionToggle')
                .accessibilityText('使用电脑识别录音').selectedColor(this.palette.primary).enabled(this.mode === Mode.Idle)
                .onChange((on: boolean) => {
                  this.useComputer = on;
                  this.store?.putSync('computerRecognition', on);
                  this.store?.flush().catch(() => {});
                })
            }
          }.width('100%').constraintSize({ minHeight: 56 })
        }.width('100%')
        Divider().color(this.palette.divider)
        Column() {
          Button({ type: ButtonType.Normal }) {
            Row({ space: 10 }) {
              Text('悬浮听写手势').fontColor(this.palette.ink).fontSize(16).layoutWeight(1)
              SymbolGlyph($r('sys.symbol.chevron_right')).fontSize(16).fontColor([this.palette.muted])
                .rotate({ angle: this.showWindowHelp ? 90 : 0 })
            }.width('100%')
          }.id('floatingHelp').accessibilityText(this.showWindowHelp ? '收起悬浮听写手势' : '查看悬浮听写手势')
            .width('100%').height(56).padding(0).backgroundColor(Color.Transparent).glassPress()
            .onClick(() => {
              this.getUIContext().animateTo({ curve: curves.springMotion(0.32, 0.94) }, () => {
                this.showWindowHelp = !this.showWindowHelp;
              });
            })
          if (this.showWindowHelp) {
            Text('从屏幕底部向右上角滑动，到悬浮窗图标处松手。点开小窗即可听写。')
              .width('100%').fontSize(14).lineHeight(22).fontColor(this.palette.muted).margin({ bottom: 16 })
          }
        }.width('100%')
      }.width('100%').padding({ left: 18, right: 18 }).glassCard(this.palette)
    }.width('100%').layoutWeight(1).align(Alignment.TopStart).scrollBar(BarState.Off)
  }

  @Builder
  ballSwitchRow() {
    Row({ space: 12 }) {
      Text('悬浮听写').layoutWeight(1).fontColor(this.palette.ink).fontSize(16)
      Toggle({ type: ToggleType.Switch, isOn: this.ballEnabled }).id('dictationBallSwitch')
        .selectedColor(this.palette.primary).accessibilityText('悬浮听写')
        .accessibilityDescription('点闪控球打开或收起听写界面')
        .enabled(!this.ballChanging && !this.checking && (this.ballEnabled || this.mode === Mode.Idle))
        .onChange((on: boolean) => { this.changeBall(on); })
    }.width('100%').height(54).padding({ left: 16, right: 14 })
  }

  @Builder
  connectionRow() {
    Button({ type: ButtonType.Normal }) {
      Row({ space: 10 }) {
        if (this.transport !== Transport.NearLink) {
          SymbolGlyph(this.transport === Transport.Bluetooth ? $r('sys.symbol.bluetooth') : $r('sys.symbol.wifi'))
            .fontSize(19).fontColor([this.connected ? this.palette.primary : this.palette.muted])
        }
        Text(this.connected ? this.transportLabel() + (this.transport === Transport.WiFi ? ' 已连接' : '已连接') : '连接电脑')
          .fontSize(15).fontColor(this.palette.ink)
        Text(this.connected ? this.activeTarget() : '')
          .layoutWeight(1).fontSize(14).fontColor(this.palette.muted).textAlign(TextAlign.End)
          .maxLines(1).textOverflow({ overflow: TextOverflow.Ellipsis })
        SymbolGlyph($r('sys.symbol.chevron_right')).fontSize(14).fontColor([this.palette.muted])
      }.padding({ left: 16, right: 14 }).width('100%')
    }.id('connectionSettings').width('100%').constraintSize({ minHeight: 50 }).padding(0)
      .borderRadius(21).backgroundColor(Color.Transparent).glassPress()
      .accessibilityText(this.connected ?
        this.transportLabel() + '已连接，' + this.activeTarget() + '，更换电脑' : '连接电脑')
      .enabled(this.mode === Mode.Idle && !this.checking).onClick(() => {
        this.getUIContext().animateTo({ curve: curves.springMotion(0.28, 0.92) }, () => {
          this.pairing = true;
        });
        if (this.transport === Transport.Bluetooth) { this.refreshPeers(); }
      })
  }

  @Builder
  draftPanel() {
    Column({ space: 8 }) {
      TextArea({ text: this.draft, placeholder: '写下或口述提示词…' })
        .id('draftText').accessibilityText('提示词草稿').width('100%').layoutWeight(1)
        .fontSize(19).lineHeight(29).fontColor(this.palette.ink).placeholderColor(this.palette.muted)
        .backgroundColor(Color.Transparent).padding(0)
        .enabled(this.mode === Mode.Idle && !this.locked).maxLength(MAX_DRAFT_LENGTH)
        .onChange((value: string) => { this.homeDraftTextChanged(value); })
      if (this.locked && this.mode === Mode.Idle) {
        Text('请先核对电脑是否已收到，原文重试可避免重复写入。')
          .fontColor(this.palette.muted).fontSize(13).lineHeight(19).width('100%')
      }
      if (this.draft && this.mode === Mode.Idle) {
        Row({ space: 8 }) {
          if (this.locked) {
            Button('已核对，解锁').id('unlockDraft').height(44).fontSize(14)
              .fontColor(this.palette.onSecondary).glassButton().backgroundColor(this.palette.secondary)
              .onClick(() => { this.resetAttempt(); this.saveSoon(0); this.status = '草稿已解锁。'; })
          } else {
            Button('清空').height(44).fontSize(14).fontColor(this.palette.onSecondary).glassButton().backgroundColor(this.palette.secondary)
              .onClick(() => {
                this.restorePreviousDraft();
                this.submitDraft = false;
                this.status = '';
                this.resetAttempt();
                this.saveSoon(0);
              })
          }
          Blank()
          Button(this.locked ? '原文重试' : (this.submitDraft ? '提交给 AI' : '发送到电脑')).id('sendButton').fontSize(15)
            .height(44).backgroundColor(this.palette.primary).fontColor(this.palette.onPrimary).glassPress()
            .enabled(this.connected && !!this.draft.trim() && !this.checking)
            .onClick(() => { this.deliver(); })
        }.width('100%')
      }
    }.width('100%').layoutWeight(1).padding({ left: 18, right: 18, top: 14, bottom: 8 })
      .alignItems(HorizontalAlign.Start)
  }

  @Builder
  libraryButtons() {
    Row({ space: 8 }) {
      Button('常用语').id('openPhrases').layoutWeight(1).height(44).fontSize(14)
        .fontColor(this.palette.onSecondary).backgroundColor(this.palette.secondary).glassButton()
        .enabled(!this.checking).onClick(() => { this.openLibrary(LibrarySection.Phrases); })
      Button('聊天记录').id('openChatHistory').layoutWeight(1).height(44).fontSize(14)
        .fontColor(this.palette.onSecondary).backgroundColor(this.palette.secondary).glassButton()
        .enabled(!this.checking).onClick(() => { this.openLibrary(LibrarySection.History); })
    }.width('100%')
  }

  @Builder
  libraryPanel(section: LibrarySection) {
    Column({ space: this.shortViewport ? 8 : 14 }) {
      Row({ space: 12 }) {
        Button({ type: ButtonType.Circle }) {
          SymbolGlyph($r('sys.symbol.chevron_left')).fontSize(20).fontColor([this.palette.onCanvas])
        }.id('closeLocalLibrary').titleControl().backgroundColor(this.palette.chrome)
          .border({ width: 1, color: this.palette.chromeEdge }).accessibilityText('返回草稿')
          .onClick(() => { this.librarySection = undefined; })
        Text(section === LibrarySection.History ? '聊天记录' : '常用语')
          .layoutWeight(1).fontSize(28).fontWeight(FontWeight.Medium).fontColor(this.palette.onCanvas)
      }.width('100%').constraintSize({ minHeight: 46 })
      LocalLibraryPanel({
        section,
        history: this.history,
        phrases: this.phrases,
        palette: this.palette,
        loading: this.libraryLoading,
        saving: this.librarySaving,
        error: this.libraryError,
        canInsert: this.mode === Mode.Idle && !this.locked && !this.checking,
        onInsert: (text: string) => { this.insertFromLibrary(text); },
        onSavePhrase: (id: string, text: string): Promise<boolean> => this.changeLibrary((library: LocalLibrary) =>
          library.savePhrase({ id: id || util.generateRandomUUID(), text })),
        onRemovePhrase: (id: string): Promise<boolean> => this.changeLibrary((library: LocalLibrary) =>
          library.removePhrase(id)),
        onRemoveHistory: (id: string): Promise<boolean> => this.changeLibrary((library: LocalLibrary) =>
          library.removeHistory(id))
      }).layoutWeight(1)
    }.width('100%').height('100%').constraintSize({ maxWidth: 640 })
      .padding({ left: 20, right: 20, top: this.shortViewport ? 6 : 14, bottom: this.shortViewport ? 8 : 18 })
  }

  @Builder
  recordButton(compact: boolean) {
    Button() {
      Row({ space: 10 }) {
        SymbolGlyph(this.mode === Mode.Listening ? $r('sys.symbol.stop_circle_fill') : $r('sys.symbol.mic_fill'))
          .fontSize(22).fontColor([this.palette.onPrimary])
        Text(this.recordLabel()).fontSize(18).fontWeight(FontWeight.Medium).fontColor(this.palette.onPrimary)
      }.justifyContent(FlexAlign.Center)
    }.id(compact ? 'floatingRecordButton' : 'recordButton').width('100%').height(compact ? 50 : 56)
      .backgroundColor(this.mode === Mode.Listening ? this.palette.warning : this.palette.primary)
      .linearGradient({ angle: 150,
        colors: [[this.palette.micGlaze, 0], ['#00FFFFFF', 0.65], [this.palette.micShade, 1]] })
      .border({ width: 1, color: this.palette.micEdge })
      .shadow({ radius: 12, color: this.palette.shadow, offsetY: 6 }).glassPress()
      .accessibilityText(this.recordLabel())
      .accessibilityDescription(this.mode === Mode.Idle && this.useComputer ? '录音将发往配对电脑识别' : '')
      .enabled((this.mode === Mode.Idle || this.mode === Mode.Listening) && !this.checking && !this.locked)
      .onClick(() => { this.toggleRecording(); })
  }

  @Builder
  ballEditorPanel() {
    Column({ space: this.shortViewport ? 8 : 14 }) {
      Row({ space: 12 }) {
        Text('听写').layoutWeight(1).fontSize(28).fontWeight(FontWeight.Medium).fontColor(this.palette.onCanvas)
        Button({ type: ButtonType.Circle }) {
          SymbolGlyph($r('sys.symbol.xmark')).fontSize(19).fontColor([this.palette.onCanvas])
        }.id('closeBallEditor').titleControl().backgroundColor(this.palette.chrome)
          .border({ width: 1, color: this.palette.chromeEdge }).accessibilityText('关闭听写编辑界面')
          .enabled(this.mode !== Mode.Sending).onClick(() => { this.dismissBallEditor(); })
      }.width('100%')
      Column({ space: 8 }) {
        if (!this.connected && this.mode === Mode.Idle) {
          this.connectionRow()
          Divider().color(this.palette.divider)
        }
        TextArea({ text: this.draft, placeholder: this.mode === Mode.Listening ? '正在听写…' : '听写内容' })
          .id('ballEditorText').accessibilityText('听写内容').width('100%').layoutWeight(1)
          .fontSize(20).lineHeight(30).fontColor(this.palette.ink).placeholderColor(this.palette.muted)
          .backgroundColor(Color.Transparent).padding(4).maxLength(MAX_DRAFT_LENGTH)
          .enabled(!this.locked && (this.mode === Mode.Listening || this.mode === Mode.Idle))
          .onChange((value: string) => { this.ballEditorTextChanged(value); })
        if (this.status) {
          Text(this.status).id('ballEditorStatus').width('100%').fontSize(14).lineHeight(20)
            .fontColor(this.palette.ink).padding({ left: 4, right: 4 })
        }
        if (this.mode === Mode.Idle) { this.libraryButtons() }
        Row({ space: 10 }) {
          if (this.mode === Mode.Listening) {
            Button('结束听写').id('stopBallEditorRecording').height(48).layoutWeight(1).fontSize(16)
              .fontColor(this.palette.onSecondary).glassButton().backgroundColor(this.palette.secondary)
              .onClick(() => { this.stopBallEditorRecording(); })
          }
          Button(this.mode === Mode.Sending ? '提交中…' : (this.locked ? '原文重试' : '提交'))
            .id('submitBallEditor').height(48).layoutWeight(1).fontSize(17)
            .fontColor(this.palette.onPrimary).backgroundColor(this.palette.primary).glassPress()
            .border({ width: 1, color: this.palette.micEdge })
            .enabled(this.connected && !this.checking &&
              (this.mode === Mode.Listening || (this.mode === Mode.Idle && !!this.draft.trim())))
            .onClick(() => { this.submitBallEditor(); })
        }.width('100%')
      }.width('100%').layoutWeight(1).padding(this.shortViewport ? 10 : 14).glassCard(this.palette)
    }.id('ballEditorPanel').width('100%').height('100%').constraintSize({ maxWidth: 640 })
      .padding({ left: 20, right: 20, top: this.shortViewport ? 6 : 14, bottom: this.shortViewport ? 8 : 18 })
      .transition(TransitionEffect.OPACITY.animation({ duration: 180 }))
  }

  @Builder
  floatingPanel() {
    Column({ space: 10 }) {
      this.recordButton(true)
      if (this.draft.trim() && this.mode === Mode.Idle) {
        Button(this.locked ? '原文重试' : (this.submitDraft ? '提交给 AI' : '发送草稿')).id('floatingSendButton')
          .height(44).width('100%').fontColor(this.palette.onSecondary).glassButton().backgroundColor(this.palette.secondary)
          .enabled(this.connected && !this.checking).onClick(() => { this.deliver(); })
      }
      if (this.status || !this.connected || this.draft || this.lastText) {
        Scroll() {
          Column({ space: 6 }) {
            if (this.status || !this.connected) {
              Text(this.status || '请在全屏中连接电脑。').id('floatingStatus')
                .width('100%').fontSize(14).lineHeight(20).fontColor(this.palette.onCanvasMuted)
            }
            if (this.draft || this.lastText) {
              Text(this.draft || this.lastText).id('floatingText').width('100%').fontSize(16).fontColor(this.palette.onCanvas)
            }
          }.width('100%').alignItems(HorizontalAlign.Start)
        }.width('100%').constraintSize({ maxHeight: '45%' }).scrollBar(BarState.Auto)
      }
    }.id('floatingPanel').width('100%').height('100%').padding(14)
      .justifyContent(FlexAlign.Center)
  }

  @Builder
  fullPanel() {
    Column({ space: this.shortViewport ? 8 : 14 }) {
      Row({ space: 12 }) {
        if (this.pairing || this.showSettings) {
          Button({ type: ButtonType.Circle }) {
            SymbolGlyph($r('sys.symbol.chevron_left')).fontSize(20).fontColor([this.palette.onCanvas])
          }.id('backToDictation').titleControl().backgroundColor(this.palette.chrome)
            .border({ width: 1, color: this.palette.chromeEdge }).accessibilityText('返回听写')
            .enabled(!this.checking).onClick(() => { this.backToDictation(); })
        }
        Text(this.pairing ? '电脑连接' : (this.showSettings ? '听写设置' : '语音投递'))
          .fontSize(this.pairing || this.showSettings ? 28 : 32).fontWeight(FontWeight.Medium)
          .fontColor(this.palette.onCanvas).letterSpacing(1.4).maxLines(1).layoutWeight(1)
        if (!this.pairing && !this.showSettings) {
          Button({ type: ButtonType.Circle }) {
            SymbolGlyph($r('sys.symbol.gearshape')).fontSize(21).fontColor([this.palette.onCanvas])
          }.id('dictationSettings').titleControl().backgroundColor(this.palette.chrome)
            .border({ width: 1, color: this.palette.chromeEdge }).accessibilityText('听写设置')
            .enabled(this.mode === Mode.Idle && !this.checking).onClick(() => {
              this.getUIContext().animateTo({ curve: curves.springMotion(0.28, 0.92) }, () => {
                this.showSettings = true;
              });
            })
        }
      }.width('100%').constraintSize({ minHeight: 46 })
      if (this.pairing) {
        this.pairingPanel()
      } else if (this.showSettings) {
        this.settingsPanel()
      } else {
        Column() {
          this.connectionRow()
          if (this.hasBall) {
            Divider().color(this.palette.divider).margin({ left: 16, right: 16 })
            this.ballSwitchRow()
          }
          Divider().color(this.palette.divider).margin({ left: 16, right: 16 })
          this.draftPanel()
          Column({ space: 8 }) {
            if (this.status) {
              Text(this.status).id('statusText').width('100%').fontSize(14).lineHeight(20).fontColor(this.palette.ink)
            }
            if (this.lastText && !this.draft) {
              Text(this.lastText).width('100%').fontSize(15).fontColor(this.palette.muted)
                .maxLines(2).textOverflow({ overflow: TextOverflow.Ellipsis })
            }
            if (this.mode === Mode.Idle) { this.libraryButtons() }
            this.recordButton(false)
          }.width('100%').padding({ left: 12, right: 12, bottom: 12 })
        }.width('100%').layoutWeight(1).glassCard(this.palette)
      }
    }.width('100%').height('100%').constraintSize({ maxWidth: 640 })
      .padding({ left: 20, right: 20, top: this.shortViewport ? 6 : 14, bottom: this.shortViewport ? 8 : 18 })
      .transition(TransitionEffect.OPACITY.animation({ duration: 180 }))
  }

  build() {
    Stack({ alignContent: Alignment.Top }) {
      VoiceBackdrop({ compact: this.floating, hue: this.themeHue })
        .expandSafeArea([SafeAreaType.SYSTEM], [SafeAreaEdge.TOP, SafeAreaEdge.BOTTOM, SafeAreaEdge.START, SafeAreaEdge.END])
      Stack({ alignContent: Alignment.Top }) {
        if (this.librarySection !== undefined) {
          this.libraryPanel(this.librarySection)
        } else if (this.ballEditor && !this.pairing) {
          this.ballEditorPanel()
        } else if (this.floating && !this.ballEditor) {
          this.floatingPanel()
        } else {
          this.fullPanel()
        }
      }.width('100%').height('100%').padding(this.safeInsets)
        .onSizeChange((_previous: SizeOptions, size: SizeOptions) => {
          const short = Number(size.height) - this.safeInsets.top - this.safeInsets.bottom < 390;
          if (this.shortViewport !== short) { this.shortViewport = short; }
        })
    }.width('100%').height('100%').backgroundColor(this.palette.canvas)
  }
}
