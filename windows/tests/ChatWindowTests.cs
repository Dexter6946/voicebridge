using System;
using System.Drawing;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

namespace VoiceBridge
{
    // This window stays in the background. All text changes address its
    // private controls directly; no desktop keystrokes or real chat are used.
    internal static class ChatWindowTests
    {
        sealed class Fixture : Form
        {
            internal readonly TextBox Editor = new TextBox { AccessibleName = "Agent input", Multiline = true };
            internal readonly TabControl Modes = new TabControl { Dock = DockStyle.Fill };
            internal readonly Button Send = new Button { Text = "Send [Alt] Send to New Chat (Ctrl+Shift+Enter)" };
            internal readonly ManualResetEvent Clicked = new ManualResetEvent(false);
            internal int OtherClicks;
            internal bool HoldDraft;
            internal string SentText;
            protected override bool ShowWithoutActivation { get { return true; } }
            internal Fixture()
            {
                Text = "VoiceBridge local UI automation test";
                ShowInTaskbar = false;
                Size = new Size(320, 220);
                Modes.TabPages.Add("Chat");
                Modes.TabPages.Add("Code");
                Controls.Add(Modes);
                var group = new GroupBox { Name = "chat-composer", Text = "Agent chat composer", Dock = DockStyle.Top, Height = 85 };
                Editor.SetBounds(10, 20, 280, 25);
                Send.SetBounds(10, 47, 280, 29);
                group.Controls.Add(Editor);
                group.Controls.Add(Send);
                var other = new Button { Text = "Send", Dock = DockStyle.Bottom };
                Controls.Add(other);
                Controls.Add(group);
                Send.Click += (s, e) => { SentText = Editor.Text; if (!HoldDraft) Editor.Clear(); Clicked.Set(); };
                other.Click += (s, e) => { System.Threading.Interlocked.Increment(ref OtherClicks); };
            }
        }

        internal static void Run()
        {
            ReceiverTests.Check(ChatSubmission.IsClearedDraft("") && ChatSubmission.IsClearedDraft("\r\n\r\n") &&
                !ChatSubmission.IsClearedDraft(null) && !ChatSubmission.IsClearedDraft(" ") &&
                !ChatSubmission.IsClearedDraft("draft\r\n"), "only empty editor values and paragraph breaks count as cleared drafts");
            const string codexPrimary = "cursor-interaction size-token-button-composer bg-composer-primary";
            ReceiverTests.Check(ChatSubmission.IsSubmitButton("Queue", codexPrimary, true) &&
                ChatSubmission.IsSubmitButton("引导", codexPrimary, true) &&
                !ChatSubmission.IsSubmitButton("Steer", "queued-message-actions", true) &&
                !ChatSubmission.IsSubmitButton("Queue", codexPrimary, false) &&
                !ChatSubmission.IsSubmitButton("停止", codexPrimary, true),
                "Codex queue and steer are accepted only on the primary composer, never Stop or a queue card");
            ReceiverTests.Check(ChatCompletion.ExtractSuggestion("Continue with tests  Press Tab to accept") == "Continue with tests" &&
                ChatCompletion.ExtractSuggestion("继续验证 按 Tab 键接受") == "继续验证" &&
                ChatCompletion.ExtractSuggestion("plain draft text") == null &&
                ChatCompletion.ExtractSuggestion("Press Tab to accept") == null &&
                ChatCompletion.ExtractSuggestion("Press Tab to accept this example") == null,
                "completion lookup requires the visible Tab cue and returns only the suggested text");
            ReceiverTests.Check(ChatCompletion.ExtractSuggestion("和 Codex 一起工作  按 Tab 键接受") == null &&
                ChatCompletion.ExtractSuggestion("和　Ｃｏｄｅｘ 一起工…  Tab to accept") == null &&
                ChatCompletion.ExtractSuggestion("和 C0dex 一起工仵！ Press Tab to accept") == null &&
                ChatCompletion.ExtractSuggestion("查询当前工作区  Press Tab to accept", "查询当前工作区") == null &&
                ChatCompletion.ExtractSuggestion("和 Codex 一起工作，先核对测试报告 按 Tab 键接受") ==
                    "和 Codex 一起工作，先核对测试报告",
                "a visible Tab cue cannot turn an exact, clipped, or misread composer placeholder into a suggestion");
            var fullHint = new String('长', 520) + "补全结束。";
            var maxHint = new String('长', 7998) + Char.ConvertFromUtf32(0x1F9EA);
            ReceiverTests.Check(ChatCompletion.ExtractSuggestion(fullHint + " Press Tab to accept") == fullHint &&
                ChatCompletion.ExtractUnlabeledSuggestion(fullHint, "和 Codex 一起工作") == fullHint &&
                ChatCompletion.ExtractSuggestion(maxHint + " Press Tab to accept") == maxHint &&
                ChatCompletion.ExtractUnlabeledSuggestion(maxHint + "尾", "和 Codex 一起工作") == null,
                "completion lookup preserves whole suggestions through the draft limit");
            ReceiverTests.Check(ChatCompletion.ExtractUnlabeledSuggestion("继续检查上一个项目的测试", "和 Codex 一起工作") ==
                "继续检查上一个项目的测试" &&
                ChatCompletion.ExtractUnlabeledSuggestion("和 C0dex 一起工作", "和 Codex 一起工作") == null &&
                ChatCompletion.ExtractUnlabeledSuggestion("Codex", "和 Codex 一起工作") == null &&
                ChatCompletion.ExtractUnlabeledSuggestion("Write a prompt", "Write a prompt") == null,
                "cue-less previews omit exact, partial and slightly misrecognized native placeholders");
            bool staleSuggestion = false;
            try { ChatCompletion.Accept("not-issued"); }
            catch (DeliveryException ex) { staleSuggestion = !ex.MayHaveInserted; }
            ReceiverTests.Check(staleSuggestion, "accepting an unissued completion sends no key");
            Fixture fixture = null;
            IntPtr input = IntPtr.Zero;
            var ready = new ManualResetEvent(false);
            var ui = new Thread(() => {
                fixture = new Fixture();
                fixture.Shown += (s, e) => { input = fixture.Editor.Handle; ready.Set(); };
                Application.Run(fixture);
            });
            ui.SetApartmentState(ApartmentState.STA);
            ui.IsBackground = true;
            ui.Start();
            ReceiverTests.Check(ready.WaitOne(5000), "local isolated chat fixture created");
            try
            {
                var editor = AutomationElement.FromHandle(input);
                var container = ChatSubmission.Prepare(editor);
                var root = AutomationElement.FromHandle(fixture.Handle);
                ReceiverTests.Check(DesktopChat.OwnsWindow(editor, fixture.Handle) &&
                    !DesktopChat.OwnsWindow(editor, new IntPtr(-1)) &&
                    Automation.Compare(DesktopChat.Prepare(editor), container),
                    "foreground composer is bound to the intended window and its unique send action");
                ReceiverTests.Check(!DesktopChat.IsClaudeCode(root, editor), "an unselected Code tab is not Code mode");
                fixture.Invoke((Action)(() => { fixture.Modes.SelectedIndex = 1; }));
                ReceiverTests.Check(DesktopChat.IsClaudeCode(root, editor), "the active Code tab identifies Code mode");
                fixture.Invoke((Action)(() => { fixture.Send.Text = "Stop"; }));
                bool stopped = false;
                try { DesktopChat.Prepare(editor); } catch (DeliveryException ex) { stopped = !ex.MayHaveInserted; }
                ReceiverTests.Check(stopped, "a running agent's Stop button never qualifies as Send");
                fixture.Invoke((Action)(() => { fixture.Send.Text = "Send"; }));
                const string sample = "仅在本地测试提交";
                fixture.Invoke((Action)(() => { fixture.Editor.Text = sample; }));
                bool refused = false;
                try { ChatSubmission.Prepare(editor); }
                catch (DeliveryException ex) { refused = !ex.MayHaveInserted; }
                ReceiverTests.Check(refused && fixture.SentText == null, "existing draft refused before dispatch");
                refused = false;
                try { DesktopChat.Prepare(editor); } catch (DeliveryException ex) { refused = !ex.MayHaveInserted; }
                ReceiverTests.Check(refused && fixture.SentText == null, "a targeted send preserves an existing desktop draft");
                refused = false;
                try { ChatSubmission.Submit(editor, container, sample, () => false); }
                catch (DeliveryException ex) { refused = ex.MayHaveInserted && ex.ErrorCode == null; }
                ReceiverTests.Check(refused && fixture.SentText == null, "focus change never activates a send button");
                bool mismatch = false;
                try { ChatSubmission.Submit(editor, container, "不同的文字", () => true); }
                catch (DeliveryException ex) { mismatch = ex.MayHaveInserted && ex.ErrorCode == null; }
                ReceiverTests.Check(mismatch && fixture.SentText == null, "unexpected text stays in composer");
                ChatSubmission.Submit(editor, container, sample, () => true);
                ReceiverTests.Check(fixture.Clicked.WaitOne(1500) && fixture.SentText == sample && fixture.OtherClicks == 0,
                    "verified identical text and invoked only the original composer's real UIA Send button");
                fixture.Invoke((Action)(() => { fixture.HoldDraft = true; fixture.Editor.Text = sample; fixture.Clicked.Reset(); }));
                bool pending = false;
                try { ChatSubmission.Submit(editor, container, sample, () => true); }
                catch (DeliveryException ex) { pending = ex.MayHaveInserted && ex.ErrorCode == ChatSubmission.PendingCode; }
                ReceiverTests.Check(pending && fixture.Clicked.WaitOne(100) &&
                    (string)fixture.Invoke((Func<string>)(() => fixture.Editor.Text)) == sample,
                    "a completed Send invocation with unchanged draft returns the unconfirmed-send code");
                const string originalDraft = "保留第一行  \r\n保留第二行\r\n";
                const string extra = "手机追加";
                fixture.Invoke((Action)(() =>
                {
                    fixture.HoldDraft = false;
                    fixture.Editor.Text = originalDraft;
                    fixture.Editor.Select(1, 3);
                    fixture.Clicked.Reset();
                }));
                string original;
                var appendContainer = ChatSubmission.PrepareForAppend(editor, out original);
                var suffix = ChatSubmission.AppendSuffix(original, extra);
                ReceiverTests.Check(original.Replace("\r\n", "\n") == originalDraft.Replace("\r\n", "\n") && suffix == extra &&
                    ChatSubmission.AppendSuffix("abc", "def") == " def",
                    "submit snapshot preserves the original spacing and multiline draft");
                ChatSubmission.MoveCaretToDraftEnd(editor, original);
                ReceiverTests.Check(ChatSubmission.IsAppendPositionCurrent(editor, appendContainer, original),
                    "append places a single collapsed caret at the actual draft end");
                fixture.Invoke((Action)(() => fixture.Editor.SelectedText = suffix));
                ChatSubmission.Submit(editor, appendContainer, original + suffix, () => true);
                ReceiverTests.Check(fixture.Clicked.WaitOne(100) && fixture.OtherClicks == 0 &&
                    fixture.SentText.Replace("\r\n", "\n") == (originalDraft + extra).Replace("\r\n", "\n"),
                    "append delivery submits only the verified combined draft to its original composer");
            }
            finally
            {
                fixture.BeginInvoke((Action)fixture.Close);
                ui.Join(3000);
            }
        }
    }
}
