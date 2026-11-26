import { HistoryItem, PhraseItem, MAX_PHRASES, MAX_PHRASE_LENGTH } from '../services/LocalLibrary';
import { VoiceColors, VoicePalette } from './VoicePalette';

export enum LibrarySection { History, Phrases }

function sentTime(timestamp: number): string {
  const date = new Date(timestamp);
  return date.getFullYear() + '/' + (date.getMonth() + 1) + '/' + date.getDate() + '  ' +
    String(date.getHours()).padStart(2, '0') + ':' + String(date.getMinutes()).padStart(2, '0');
}

@Component
export struct LocalLibraryPanel {
  @Prop @Watch('resetPanel') section: LibrarySection = LibrarySection.History;
  @Prop history: HistoryItem[] = [];
  @Prop phrases: PhraseItem[] = [];
  @Prop palette: VoicePalette = VoiceColors;
  @Prop loading: boolean = false;
  @Prop saving: boolean = false;
  @Prop error: string = '';
  @Prop canInsert: boolean = true;
  onInsert: (text: string) => void = () => {};
  onSavePhrase: (id: string, text: string) => Promise<boolean> = async () => false;
  onRemovePhrase: (id: string) => Promise<boolean> = async () => false;
  onRemoveHistory: (id: string) => Promise<boolean> = async () => false;

  @State private editing: boolean = false;
  @State private editId: string = '';
  @State private editText: string = '';
  @State private expandedId: string = '';
  @State private removingId: string = '';
  @State private working: boolean = false;
  @State private actionError: string = '';

  private resetPanel(): void {
    this.endEditor();
    this.removingId = '';
    this.expandedId = '';
    this.actionError = '';
  }

  private beginEditor(id: string, text: string): void {
    this.removingId = '';
    this.actionError = '';
    this.editId = id;
    this.editText = text;
    this.editing = true;
  }

  private endEditor(): void {
    this.editing = false;
    this.editId = '';
    this.editText = '';
  }

  private async save(): Promise<void> {
    const text = this.editText.trim();
    if (!this.editing || this.saving || this.working || !text) { return; }
    this.working = true;
    this.actionError = '';
    try {
      if (await this.onSavePhrase(this.editId, text)) { this.endEditor(); }
      else { this.actionError = '未能保存常用语，请重试。'; }
    } catch (_) {
      this.actionError = '未能保存常用语，请重试。';
    } finally {
      this.working = false;
    }
  }

  private async remove(id: string): Promise<void> {
    if (this.removingId !== id || this.saving || this.working) { return; }
    this.working = true;
    this.actionError = '';
    try {
      const removed = this.section === LibrarySection.History ?
        await this.onRemoveHistory(id) : await this.onRemovePhrase(id);
      if (removed) {
        this.removingId = '';
        if (this.expandedId === id) { this.expandedId = ''; }
      } else { this.actionError = '未能删除，请重试。'; }
    } catch (_) {
      this.actionError = '未能删除，请重试。';
    } finally {
      this.working = false;
    }
  }

  private isLong(text: string): boolean {
    return text.length > 95 || text.split('\n', 4).length > 3;
  }

  @Builder
  action(label: string, id: string, enabled: () => boolean, tint: ResourceColor, ink: string, tap: () => void) {
    Button(label).id(id).layoutWeight(1).height(44)
      .padding({ left: 4, right: 4 }).fontSize(14).fontWeight(FontWeight.Medium)
      .backgroundColor(tint).fontColor(ink).enabled(enabled() && !this.saving && !this.working)
      .clickEffect({ level: ClickEffectLevel.LIGHT, scale: 0.97 }).onClick(() => tap())
  }

  @Builder
  itemText(id: string, text: string, prefix: string) {
    Text(text).id(prefix + 'Text_' + id).width('100%')
      .fontSize(16).lineHeight(24).fontColor(this.palette.ink).copyOption(CopyOptions.LocalDevice)
      .maxLines(this.expandedId !== id && this.isLong(text) ? 3 : 10000)
      .textOverflow({ overflow: TextOverflow.Ellipsis })
    if (this.isLong(text)) {
      Button(this.expandedId === id ? '收起全文' : '展开全文').id(prefix + 'Expand_' + id)
        .height(40).padding({ left: 4, right: 8 }).fontSize(14)
        .backgroundColor(Color.Transparent).fontColor(this.palette.primary)
        .onClick(() => { this.expandedId = this.expandedId === id ? '' : id; })
    }
  }

  @Builder
  entryActions(id: string, text: string, prefix: string) {
    Row({ space: 6 }) {
      if (this.removingId === id) {
        this.action('取消', prefix + 'CancelRemove_' + id, () => true, Color.Transparent, this.palette.ink,
          () => { this.removingId = ''; this.actionError = ''; })
        this.action('确认删除', prefix + 'ConfirmRemove_' + id, () => true, this.palette.warning, this.palette.onWarning,
          () => { this.remove(id); })
      } else {
        this.action('插入草稿', prefix + 'Insert_' + id, () => this.canInsert && !this.editing, this.palette.secondary,
          this.palette.onSecondary, () => { this.onInsert(text); })
        if (this.section === LibrarySection.Phrases) {
          this.action('编辑', 'phraseEdit_' + id, () => !this.editing, Color.Transparent, this.palette.primary,
            () => { this.beginEditor(id, text); })
        }
        this.action('删除', prefix + 'Remove_' + id, () => !this.editing, Color.Transparent, this.palette.warning,
          () => { this.removingId = id; this.actionError = ''; })
      }
    }.width('100%')
  }

  @Builder
  phraseEditor() {
    Column({ space: 8 }) {
      TextArea({ text: this.editText, placeholder: '输入常用语' }).id('phraseEditorText')
        .accessibilityText(this.editId ? '编辑常用语内容' : '新常用语内容').width('100%').height(90)
        .fontSize(16).fontColor(this.palette.ink).placeholderColor(this.palette.muted)
        .padding(12).borderRadius(14).backgroundColor(this.palette.field).caretColor(this.palette.primary)
        .maxLength(MAX_PHRASE_LENGTH).enabled(!this.working && !this.saving)
        .onChange((value: string) => { this.editText = value; })
      Row({ space: 8 }) {
        this.action('取消', 'phraseCancelEdit', () => true, this.palette.secondary, this.palette.onSecondary,
          () => { this.endEditor(); this.actionError = ''; })
        this.action('保存', 'phraseSave', () => !!this.editText.trim(), this.palette.primary, this.palette.onPrimary,
          () => { this.save(); })
      }.width('100%')
    }.width('100%')
  }

  @Builder
  empty(message: string, id: string) {
    Text(message).id(id).width('100%').textAlign(TextAlign.Center)
      .padding({ top: 32, bottom: 32 }).fontSize(15).fontColor(this.palette.muted)
  }

  build() {
    Column() {
      if (this.error || this.actionError) {
        Text(this.error || this.actionError).id('libraryError').width('100%')
          .padding({ top: 12, bottom: 8 }).fontSize(14).fontColor(this.palette.warning)
      }
      List() {
        if (this.loading) {
          ListItem() { this.empty('正在读取…', 'libraryLoading') }
        } else if (this.section === LibrarySection.History) {
          if (!this.history.length && !this.error) {
            ListItem() { this.empty('暂无历史记录', 'historyEmpty') }
          }
          ForEach(this.history, (item: HistoryItem) => {
            ListItem() {
              Column({ space: 8 }) {
                Text(sentTime(item.sentAt) + '  ·  ' + (item.submitted ? '已提交给 AI' : '已写入电脑'))
                  .id('historyMeta_' + item.id).fontSize(13).fontColor(this.palette.muted)
                this.itemText(item.id, item.text, 'history')
                this.entryActions(item.id, item.text, 'history')
              }.width('100%').alignItems(HorizontalAlign.Start).padding({ top: 14, bottom: 12 })
            }
          }, (item: HistoryItem): string => item.id)
        } else {
          ListItem() {
            Column() {
              if (this.editing && !this.editId) {
                this.phraseEditor()
              } else {
                Button(this.phrases.length >= MAX_PHRASES ? '已存满 ' + MAX_PHRASES + ' 条' : '添加常用语')
                  .id('phraseAdd').width('100%').height(44).fontSize(15).fontColor(this.palette.onPrimary)
                  .backgroundColor(this.palette.primary)
                  .enabled(!this.editing && !this.saving && !this.working && this.phrases.length < MAX_PHRASES)
                  .onClick(() => { this.beginEditor('', ''); })
              }
            }.width('100%').padding({ top: 12, bottom: 12 })
          }
          if (!this.phrases.length && !this.editing && !this.error) {
            ListItem() { this.empty('暂无常用语', 'phrasesEmpty') }
          }
          ForEach(this.phrases, (item: PhraseItem) => {
            ListItem() {
              Column({ space: 8 }) {
                if (this.editing && this.editId === item.id) {
                  this.phraseEditor()
                } else {
                  this.itemText(item.id, item.text, 'phrase')
                  this.entryActions(item.id, item.text, 'phrase')
                }
              }.width('100%').alignItems(HorizontalAlign.Start).padding({ top: 14, bottom: 12 })
            }
          }, (item: PhraseItem): string => item.id + ':' + item.text)
        }
      }.id(this.section === LibrarySection.History ? 'historyList' : 'phraseList')
        .width('100%').layoutWeight(1).scrollBar(BarState.Auto)
        .divider({ strokeWidth: 1, color: this.palette.divider })
    }.width('100%').height('100%').padding({ left: 16, right: 16, top: 4, bottom: 4 })
      .backgroundColor(this.palette.card)
      .linearGradient({ angle: 138, colors: [['#70FFFFFF', 0], ['#26FFFFFF', 0.55], [this.palette.cardGlaze, 1]] })
      .border({ width: 1, color: { top: this.palette.edgeTop, left: this.palette.edgeLeft,
        right: this.palette.edge, bottom: this.palette.edge } })
      .borderRadius(24).shadow({ radius: 16, color: this.palette.shadow, offsetY: 8 })
  }
}
