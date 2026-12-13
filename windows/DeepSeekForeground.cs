using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;
using Microsoft.Win32;

namespace VoiceBridge
{
    internal static class DeepSeekForeground
    {
        const string MissingEditor = "请在电脑的 DeepSeek Harness 聊天里点击消息输入框，再从手机重试。";
        const string BusyComposer = "DeepSeek Harness 正在处理消息，或草稿含有附件、引用，请在电脑上检查。";
        static readonly object Gate = new object();
        static readonly Regex Handler = new Regex(
            "\\A\\s*\"([A-Za-z]:\\\\[^\"\\r\\n]+\\\\DeepSeek Harness\\.exe)\"\\s+\"%1\"\\s*\\z", RegexOptions.IgnoreCase);
        static readonly Condition Buttons = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
        static readonly Condition WebDocument = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
            new PropertyCondition(AutomationElement.AutomationIdProperty, "RootWebArea"));

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        internal static void InsertInForeground(IntPtr window, uint processId, string text, bool submit)
        {
            if (!Monitor.TryEnter(Gate)) throw new DeliveryException("DeepSeek Harness 正在处理另一条手机消息，请稍后重试。");
            bool inserted = false;
            try
            {
                if (!OwnsForeground(window, processId) || !IsInstalledApp(processId)) throw new DeliveryException(MissingEditor);
                var editor = AutomationElement.FocusedElement;
                if (!TextInsertion.CanEdit(editor) || editor.Current.ControlType != ControlType.Edit ||
                    editor.Current.IsOffscreen || TextInsertion.IsTerminalElement(editor)) throw new DeliveryException(MissingEditor);

                string prefix;
                AutomationElement document;
                var composer = FindComposer(editor, out prefix, out document);
                if (composer == null || !IsDesktopDocument(window, document)) throw new DeliveryException(MissingEditor);
                string conversationTitle = document.Current.Name;
                Func<bool> sameConversation = () => OwnsForeground(window, processId) &&
                    String.Equals(document.Current.Name, conversationTitle, StringComparison.Ordinal);
                Func<bool> sameEditor = () => {
                    if (!sameConversation() || !TextInsertion.CanEdit(editor) || editor.Current.IsOffscreen) return false;
                    var focus = AutomationElement.FocusedElement;
                    return focus != null && Automation.Compare(focus, editor) && OwnsForeground(window, processId);
                };

                if (!submit)
                {
                    TextInsertion.InsertVerified(text, sameEditor);
                    return;
                }

                object pattern;
                if (!editor.TryGetCurrentPattern(ValuePattern.Pattern, out pattern))
                    throw new DeliveryException("无法读取 DeepSeek Harness 电脑草稿，请在电脑上核对后重试。");
                var draft = (ValuePattern)pattern;
                string original = draft.Current.Value;
                if (original == null) throw new DeliveryException("无法读取 DeepSeek Harness 电脑草稿，请在电脑上核对后重试。");
                if (NormalSend(composer, prefix, original.Length != 0) == null || HasContextDraft(composer))
                    throw new DeliveryException(BusyComposer);
                string suffix = ChatSubmission.AppendSuffix(original, text);
                if (original.Length + suffix.Length > 8000)
                    throw new DeliveryException("电脑原草稿加上本次文字超过 8000 个字符，请缩短后重试。");
                if (!sameEditor()) throw new DeliveryException(MissingEditor);
                if (original.Length != 0) ChatSubmission.MoveCaretToDraftEnd(editor, original);

                TextInsertion.InsertVerified(suffix, () => sameEditor() &&
                    NormalSend(composer, prefix, original.Length != 0) != null && !HasContextDraft(composer) &&
                    String.Equals(draft.Current.Value, original, StringComparison.Ordinal) &&
                    (original.Length == 0 || ChatSubmission.IsCaretAtDraftEnd(editor, original)) && sameEditor());
                inserted = true;
                InvokeSend(composer, prefix, draft, original + suffix, sameEditor);
                AwaitAcceptance(composer, prefix, draft, sameConversation);
            }
            catch (DeliveryException) { throw; }
            catch (Exception)
            {
                if (inserted) throw SubmissionPending();
                throw new DeliveryException(MissingEditor);
            }
            finally { Monitor.Exit(Gate); }
        }

        static bool IsInstalledApp(uint processId)
        {
            using (var process = Process.GetProcessById((int)processId))
                return IsInstalledDesktopProcess(process);
        }

        internal static bool IsInstalledDesktopProcess(Process process)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\dsh\shell\open\command"))
            {
                var command = Handler.Match(key == null ? "" : (key.GetValue(null) as string ?? ""));
                return command.Success && String.Equals(Path.GetFullPath(command.Groups[1].Value),
                    process.MainModule.FileName, StringComparison.OrdinalIgnoreCase) &&
                    String.Equals(process.MainModule.FileVersionInfo.ProductName, "DeepSeek Harness", StringComparison.Ordinal);
            }
        }

        static bool OwnsForeground(IntPtr window, uint processId)
        {
            uint foregroundProcess;
            return window != IntPtr.Zero && GetForegroundWindow() == window &&
                GetWindowThreadProcessId(window, out foregroundProcess) != 0 && foregroundProcess == processId;
        }

        static string PrefixFor(string classes, string suffix)
        {
            foreach (string token in (classes ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
                if (token.Length > suffix.Length && token.EndsWith(suffix, StringComparison.Ordinal))
                    return token.Substring(0, token.Length - suffix.Length);
            return null;
        }

        static bool HasClass(string classes, string token)
        {
            return Array.IndexOf((classes ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries), token) >= 0;
        }

        static AutomationElement FindComposer(AutomationElement editor, out string prefix, out AutomationElement document)
        {
            // The native CSS module supplies the same prefix to the editor, card and primary button.
            prefix = PrefixFor(editor.Current.ClassName, "_input");
            document = null;
            if (prefix == null) return null;
            var tree = TreeWalker.RawViewWalker;
            AutomationElement card = null;
            bool seat = false;
            var node = tree.GetParent(editor);
            for (int depth = 0; node != null && depth < 14; depth++, node = tree.GetParent(node))
            {
                var current = node.Current;
                if (current.ControlType == ControlType.Document)
                {
                    if (!seat || current.AutomationId != "RootWebArea") return null;
                    document = node;
                    return card;
                }
                if (current.ControlType == ControlType.Window) break;
                if (card == null && HasClass(current.ClassName, prefix + "_card")) card = node;
                if (card != null && PrefixFor(current.ClassName, "_composerSeat") != null) seat = true;
            }
            return null;
        }

        static bool IsDesktopDocument(IntPtr window, AutomationElement document)
        {
            object pattern;
            Uri address;
            if (!document.TryGetCurrentPattern(ValuePattern.Pattern, out pattern) ||
                !Uri.TryCreate(((ValuePattern)pattern).Current.Value, UriKind.Absolute, out address) ||
                !String.Equals(address.Scheme, "dsh-app", StringComparison.Ordinal)) return false;
            foreach (AutomationElement entry in AutomationElement.FromHandle(window).FindAll(TreeScope.Descendants, WebDocument))
                if (Automation.Compare(entry, document)) return true;
            return false;
        }

        static AutomationElement Primary(AutomationElement composer, string prefix)
        {
            AutomationElement primary = null;
            foreach (AutomationElement candidate in composer.FindAll(TreeScope.Descendants, Buttons))
            {
                var current = candidate.Current;
                if (current.IsOffscreen || !HasClass(current.ClassName, prefix + "_primary")) continue;
                if (primary != null) return null;
                primary = candidate;
            }
            return primary;
        }

        static bool IsSend(string name)
        {
            switch (name)
            {
                case "发送消息": case "Send message": case "Nachricht senden": case "Envoyer le message":
                case "Enviar mensaje": case "Enviar mensagem": case "Отправить сообщение": case "メッセージを送信":
                    return true;
                default: return false;
            }
        }

        static bool IsStop(string name)
        {
            switch (name)
            {
                case "停止生成": case "Stop generating": case "Generierung stoppen": case "Arrêter la génération":
                case "Detener generación": case "Parar geração": case "Остановить генерацию": case "生成を停止":
                    return true;
                default: return false;
            }
        }

        static AutomationElement NormalSend(AutomationElement composer, string prefix, bool enabled)
        {
            var primary = Primary(composer, prefix);
            return primary != null && IsSend(primary.Current.Name) && (!enabled || primary.Current.IsEnabled) ? primary : null;
        }

        static bool HasContextDraft(AutomationElement composer)
        {
            foreach (AutomationElement node in composer.FindAll(TreeScope.Descendants, Condition.TrueCondition))
            {
                var current = node.Current;
                if (current.IsOffscreen) continue;
                switch (current.Name)
                {
                    case "待发送附件": case "Pending attachments": case "Ausstehende Anhänge": case "Pièces jointes en attente":
                    case "Anexos pendientes": case "Anexos pendentes": case "Ожидающие вложения": case "保留中の添付ファイル":
                        return true;
                }
                if (PrefixFor(current.ClassName, "_chip") != null) return true;
            }
            return false;
        }

        static void InvokeSend(AutomationElement composer, string prefix, ValuePattern draft, string text, Func<bool> sameEditor)
        {
            var wait = Stopwatch.StartNew();
            do
            {
                if (!sameEditor()) throw SubmissionPending();
                if (String.Equals(draft.Current.Value, text, StringComparison.Ordinal))
                {
                    var send = NormalSend(composer, prefix, true);
                    object action;
                    if (send != null && send.TryGetCurrentPattern(InvokePattern.Pattern, out action) && !HasContextDraft(composer) &&
                        sameEditor() && String.Equals(draft.Current.Value, text, StringComparison.Ordinal) &&
                        send.Current.IsEnabled && !send.Current.IsOffscreen && IsSend(send.Current.Name))
                    {
                        ((InvokePattern)action).Invoke();
                        return;
                    }
                }
                Thread.Sleep(60);
            } while (wait.ElapsedMilliseconds < 1800);
            throw SubmissionPending();
        }

        static void AwaitAcceptance(AutomationElement composer, string prefix, ValuePattern draft, Func<bool> sameConversation)
        {
            var wait = Stopwatch.StartNew();
            var idleBlank = new Stopwatch();
            do
            {
                if (!sameConversation()) throw SubmissionPending();
                var primary = Primary(composer, prefix);
                if (primary != null && String.Equals(draft.Current.Value, "", StringComparison.Ordinal))
                {
                    var state = primary.Current;
                    if (IsStop(state.Name)) return;
                    if (IsSend(state.Name) && !state.IsEnabled)
                    {
                        if (!idleBlank.IsRunning) idleBlank.Start();
                        if (idleBlank.ElapsedMilliseconds >= 350) return;
                    }
                    else idleBlank.Reset();
                }
                else idleBlank.Reset();
                Thread.Sleep(80);
            } while (wait.ElapsedMilliseconds < 3500);
            throw SubmissionPending();
        }

        static DeliveryException SubmissionPending()
        {
            return new DeliveryException("请在电脑核对 DeepSeek Harness 聊天。接收端尚未确认本次草稿已提交。", true,
                ChatSubmission.PendingCode);
        }
    }
}
