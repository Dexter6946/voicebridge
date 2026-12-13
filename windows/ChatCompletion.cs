using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;
namespace VoiceBridge
{
    internal sealed class CompletionHint
    {
        public string Text;
        public string Token;
        public bool Scoped;
    }

    internal static class ChatCompletion
    {
        const int MaxSuggestionLength = 8000;
        const string Changed = "电脑上的补全已变化，请刷新后再试。";
        internal const string TargetChangedCode = "completion_target_changed";
        const string NoOcr = "电脑上的声桥补全识别组件无法加载。请完整解压接收端。";
        static readonly object Gate = new object();
        static readonly Regex TabHint = new Regex(
            @"(?:(?:press\s+)?tab\s+to\s+accept|(?:按下?|点击)\s*tab\s*(?:键\s*)?(?:即可\s*|以\s*|来\s*)?(?:接受|采纳|采用|使用)|(?:使用\s*)?tab\s*(?:键\s*)?(?:即可\s*|以\s*|来\s*)?(?:接受|采纳|采用|使用))[.!。！]?$",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        static readonly Condition Editors = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
        static readonly Condition ConversationLabels = new AndCondition(
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
            new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Header),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem)));
        static readonly string[] DefaultPrompts = new[] {
            "和 Codex 一起工作", "与 Codex 一起工作", "Work with Codex", "Ask Codex anything", "Ask Codex", "给 Codex 发消息"
        }.Select(Comparable).ToArray();
        static Pending latest;
        static Surface consumed;
        static long consumedUntil;

        sealed class Surface
        {
            internal IntPtr Window;
            internal string EditorId;
            internal AutomationElement Editor;
            internal Rectangle Bounds;
            internal byte[] Pixels;
            internal string Fingerprint;
            internal string Conversation;
            internal string AccessibleName;
            internal bool ShowsPlaceholder;

            internal bool SameAs(Surface other)
            {
                return SameComposer(other) &&
                    Bounds == other.Bounds && Fingerprint == other.Fingerprint &&
                    ShowsPlaceholder == other.ShowsPlaceholder && AccessibleName == other.AccessibleName;
            }

            internal bool SameComposer(Surface other)
            {
                return other != null && Window == other.Window && EditorId == other.EditorId;
            }

            internal bool SameConversation(Surface other)
            {
                return SameComposer(other) && Conversation != null && Conversation == other.Conversation;
            }
        }

        sealed class Pending
        {
            internal CompletionHint Hint;
            internal Surface Surface;
            internal long Until;
            internal long SubmitUntil;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct NativePoint
        {
            internal int X, Y;
            internal NativePoint(int x, int y) { X = x; Y = y; }
        }
        [StructLayout(LayoutKind.Sequential)]
        struct NativeRect { internal int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(NativePoint point);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr value);

        static long Now() { return Stopwatch.GetTimestamp(); }

        static bool IsCodexWindow(IntPtr window)
        {
            uint processId;
            if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out processId) == 0 || processId == 0) return false;
            using (var process = Process.GetProcessById((int)processId))
                return process.ProcessName.Equals("Codex", StringComparison.OrdinalIgnoreCase) ||
                    process.ProcessName.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase);
        }

        static bool SameEditor(Surface surface, bool empty)
        {
            if (GetForegroundWindow() != surface.Window) return false;
            var focus = AutomationElement.FocusedElement;
            return focus != null && Automation.Compare(surface.Editor, focus) && TextInsertion.CanEdit(focus) &&
                (!empty || ChatSubmission.IsEmptyCodexComposer(focus));
        }

        static bool IsEmptyVisibleComposer(AutomationElement editor)
        {
            if (editor == null || editor.Current.IsOffscreen || !TextInsertion.CanEdit(editor, false) ||
                !IsProseMirror(editor)) return false;
            try { return ChatSubmission.IsEmptyCodexComposer(editor); }
            catch (DeliveryException) { return false; }
        }

        static bool IsProseMirror(AutomationElement editor)
        {
            return editor != null && (editor.Current.ClassName ?? "").IndexOf("ProseMirror", StringComparison.Ordinal) >= 0;
        }

        static AutomationElement FindEditor(IntPtr window, bool allowUnfocused)
        {
            var focus = AutomationElement.FocusedElement;
            if (IsEmptyVisibleComposer(focus)) return focus;
            // A focused editor with real draft text must not fall back to another composer.
            if (!allowUnfocused || IsProseMirror(focus))
                return null;
            AutomationElement match = null;
            foreach (AutomationElement editor in AutomationElement.FromHandle(window).FindAll(TreeScope.Descendants, Editors))
            {
                if (!IsEmptyVisibleComposer(editor)) continue;
                if (match != null) return null;
                match = editor;
            }
            return match;
        }

        static bool StillVisible(Surface surface, bool allowUnfocused)
        {
            if (GetForegroundWindow() != surface.Window) return false;
            var editor = FindEditor(surface.Window, allowUnfocused);
            return editor != null && Automation.Compare(surface.Editor, editor);
        }

        static bool Uncovered(IntPtr window, Rectangle bounds)
        {
            foreach (int y in new[] { bounds.Top, bounds.Top + bounds.Height / 2, bounds.Bottom - 1 })
                foreach (int x in new[] { bounds.Left, bounds.Left + bounds.Width / 2, bounds.Right - 1 })
                    if (GetAncestor(WindowFromPoint(new NativePoint(x, y)), 2) != window) return false;
            return true;
        }

        static string ConversationFingerprint(Surface surface)
        {
            return ConversationFingerprint(surface.Editor, surface.Bounds.Left, surface.Bounds.Top, surface.Bounds.Right);
        }

        internal static string ConversationFingerprint(AutomationElement editor, double left, double top, double right)
        {
            try
            {
                var document = editor;
                while (document != null && document.Current.ControlType != ControlType.Document)
                    document = TreeWalker.RawViewWalker.GetParent(document);
                if (document == null) return null;

                // The same composer can be reused after navigation. Include the visible chat
                // above it and the accessibility nodes' identities, leaving out the draft area.
                var cache = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
                cache.Add(AutomationElement.RuntimeIdProperty);
                cache.Add(AutomationElement.BoundingRectangleProperty);
                cache.Add(AutomationElement.NameProperty);
                var identity = new StringBuilder(String.Join(".", document.GetRuntimeId())).Append('|').Append(document.Current.Name);
                object source;
                if (document.TryGetCurrentPattern(ValuePattern.Pattern, out source))
                    identity.Append('|').Append(((ValuePattern)source).Current.Value);
                AutomationElementCollection labels;
                using (cache.Activate()) labels = document.FindAll(TreeScope.Descendants, ConversationLabels);
                var count = 0;
                foreach (AutomationElement label in labels)
                {
                    var bounds = label.Cached.BoundingRectangle;
                    var name = label.Cached.Name;
                    if (bounds.IsEmpty || bounds.Bottom > top - 24 || bounds.Right <= left ||
                        bounds.Left >= right || String.IsNullOrWhiteSpace(name)) continue;
                    var runtimeId = (int[])label.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty);
                    identity.Append('|').Append(String.Join(".", runtimeId)).Append(':').Append(name.Length).Append(':').Append(name);
                    if (++count == 96) break;
                }
                if (count == 0) return null;
                using (var sha = SHA256.Create())
                    return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(identity.ToString())));
            }
            catch (Exception) { return null; }
        }

        static Surface Capture(bool keepPixels, bool allowUnfocused = true, bool observeConversation = false)
        {
            try
            {
                var window = GetForegroundWindow();
                if (!IsCodexWindow(window)) return null;
                var editor = FindEditor(window, allowUnfocused);
                if (editor == null) return null;
                var rect = editor.Current.BoundingRectangle;
                if (rect.IsEmpty || rect.Width < 12 || rect.Height < 10 || rect.Width > 2000 || rect.Height > 560) return null;
                var bounds = Rectangle.FromLTRB((int)Math.Ceiling(rect.Left), (int)Math.Ceiling(rect.Top),
                    (int)Math.Floor(rect.Right), (int)Math.Floor(rect.Bottom));
                var surface = new Surface {
                    Window = window, Editor = editor, EditorId = String.Join(".", editor.GetRuntimeId()), Bounds = bounds,
                    AccessibleName = editor.Current.Name, ShowsPlaceholder = ChatSubmission.ShowsCodexPlaceholder(editor)
                };
                if (observeConversation) surface.Conversation = ConversationFingerprint(surface);
                var oldDpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
                if (oldDpi == IntPtr.Zero) return null;
                var pixels = new byte[bounds.Width * bounds.Height * 4];
                try
                {
                    NativeRect outer;
                    if (!GetWindowRect(window, out outer) ||
                        !Rectangle.FromLTRB(outer.Left, outer.Top, outer.Right, outer.Bottom).Contains(bounds) ||
                        !Uncovered(window, bounds)) return null;
                    using (var image = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb))
                    {
                        using (var graphics = Graphics.FromImage(image))
                            graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
                        var data = image.LockBits(new Rectangle(Point.Empty, bounds.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                        try
                        {
                            for (int y = 0; y < bounds.Height; y++)
                                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), pixels, y * bounds.Width * 4, bounds.Width * 4);
                        }
                        finally { image.UnlockBits(data); }
                    }
                    if (!Uncovered(window, bounds)) return null;
                }
                finally { SetThreadDpiAwarenessContext(oldDpi); }
                if (!StillVisible(surface, allowUnfocused)) return null;
                if (keepPixels) surface.Pixels = (byte[])pixels.Clone();
                for (int y = 0; y < bounds.Height; y++)
                {
                    int start = y * bounds.Width * 4;
                    // The blinking caret at the start of an empty composer is not part of the suggestion.
                    Array.Clear(pixels, start, 16);
                    for (int i = start + 3; i < start + bounds.Width * 4; i += 4) pixels[i] = 0;
                }
                using (var sha = SHA256.Create()) surface.Fingerprint = Convert.ToBase64String(sha.ComputeHash(pixels));
                return surface;
            }
            catch (Exception) { return null; }
        }

        // The cue is in the same aria-hidden decoration as the suggestion. Its presence,
        // plus the empty editor, keeps ordinary draft text out of the response.
        internal static string ExtractSuggestion(string recognized, string accessibleName = null)
        {
            var text = Regex.Replace(recognized ?? "", @"\s+", " ").Trim();
            var cue = TabHint.Match(text);
            if (!cue.Success || cue.Index == 0) return null;
            var hint = FormatText(text.Substring(0, cue.Index));
            return MatchesPlaceholder(Comparable(hint), accessibleName) ? null : hint;
        }

        static string FormatText(string text)
        {
            string hint = Regex.Replace(text ?? "", @"\s+", " ").Trim();
            hint = Regex.Replace(hint, @"(?<=[\p{IsCJKUnifiedIdeographs}、。，：；！？])\s+(?=[\p{IsCJKUnifiedIdeographs}、。，：；！？])", "");
            return hint.Length > 0 && hint.Length <= MaxSuggestionLength ? hint : null;
        }

        static string Comparable(string text)
        {
            return Regex.Replace((text ?? "").Normalize(NormalizationForm.FormKC).ToLowerInvariant(), @"[^\p{L}\p{N}]", "");
        }

        static bool LooksLikePrompt(string recognized, string prompt)
        {
            // An OCR engine lacking a script's recognizer may emit only "Codex".
            if (recognized.Length >= 3 && prompt.IndexOf(recognized, StringComparison.Ordinal) >= 0) return true;
            if (prompt.Length < 3 || Math.Abs(prompt.Length - recognized.Length) > 2) return false;
            if (recognized == prompt) return true;
            if (Math.Min(prompt.Length, recognized.Length) < 4) return false;
            var distances = new int[prompt.Length + 1];
            for (int j = 1; j <= prompt.Length; j++) distances[j] = j;
            for (int i = 0; i < recognized.Length; i++)
            {
                int diagonal = distances[0];
                distances[0] = i + 1;
                for (int j = 1; j <= prompt.Length; j++)
                {
                    int previous = distances[j];
                    distances[j] = Math.Min(Math.Min(distances[j - 1] + 1, previous + 1),
                        diagonal + (recognized[i] == prompt[j - 1] ? 0 : 1));
                    diagonal = previous;
                }
            }
            return distances[prompt.Length] <= (prompt.Length < 10 ? 1 : 2);
        }

        internal static string ExtractUnlabeledSuggestion(string recognized, string accessibleName)
        {
            var text = FormatText(recognized);
            var comparable = Comparable(text);
            if (comparable.Length < 2 || TabHint.IsMatch(text ?? "") || MatchesPlaceholder(comparable, accessibleName)) return null;
            return text;
        }

        static bool MatchesPlaceholder(string comparable, string accessibleName)
        {
            return LooksLikePrompt(comparable, Comparable(accessibleName)) ||
                DefaultPrompts.Any(prompt => LooksLikePrompt(comparable, prompt));
        }

        static int Luminance(byte[] pixels, int index)
        {
            return (pixels[index + 2] * 21 + pixels[index + 1] * 72 + pixels[index] * 7) / 100;
        }

        internal static bool TryEnhanceMutedPreview(byte[] pixels, Size size, out byte[] enhanced)
        {
            enhanced = null;
            if (size.Width < 12 || size.Height < 10 || pixels.Length != size.Width * size.Height * 4) return false;
            var colors = new int[256];
            for (int i = 0; i < pixels.Length; i += 4) colors[Luminance(pixels, i)]++;
            int background = Array.IndexOf(colors, colors.Max());
            int neutral = 0, muted = 0, vivid = 0;
            int limit = Math.Max(70, (int)(Math.Max(background, 255 - background) * 0.54) + 10);
            for (int i = 0; i < pixels.Length; i += 4)
            {
                if (i / 4 % size.Width < 4) continue;
                int difference = Math.Abs(Luminance(pixels, i) - background);
                if (difference < 9) neutral++;
                else if (difference <= limit) muted++;
                else vivid++;
            }
            if (neutral < pixels.Length / 8 || muted < 32 || vivid * 6 > muted) return false;

            enhanced = new byte[pixels.Length];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                int contrast = Math.Max(0, Math.Abs(Luminance(pixels, i) - background) - 6) * 10;
                byte shade = (byte)(255 - Math.Min(255, contrast));
                enhanced[i] = enhanced[i + 1] = enhanced[i + 2] = shade;
                enhanced[i + 3] = 255;
            }
            return true;
        }

        static string Recognize(Surface surface)
        {
            return RecognizePreview(surface.Pixels, surface.Bounds.Size, surface.AccessibleName, surface.ShowsPlaceholder);
        }

        internal static string RecognizePreview(byte[] pixels, Size size, string accessibleName, bool showsPlaceholder)
        {
            if (showsPlaceholder) return null;
            byte[] enhanced;
            if (!TryEnhanceMutedPreview(pixels, size, out enhanced)) return null;
            try
            {
                string recognized = CompletionOcr.Read(enhanced, size);
                return ExtractSuggestion(recognized, accessibleName) ??
                    ExtractUnlabeledSuggestion(recognized, accessibleName);
            }
            catch (Exception problem) when (problem is System.IO.IOException ||
                problem is DllNotFoundException || problem is BadImageFormatException ||
                problem is TypeInitializationException || problem is Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
            {
                throw new DeliveryException(NoOcr);
            }
        }

        internal static CompletionHint Read()
        {
            var surface = Capture(true, observeConversation: true);
            if (surface == null) return null;
            lock (Gate)
            {
                if (surface.SameAs(consumed) && Now() < consumedUntil) return null;
                if (ReuseHint(surface)) return latest.Hint;
            }
            string text = Recognize(surface);
            if (text == null) return null;
            var verified = Capture(false, observeConversation: true);
            if (!surface.SameAs(verified) || surface.Conversation != verified.Conversation) return null;
            surface.Pixels = null;
            lock (Gate)
            {
                if (surface.SameAs(consumed) && Now() < consumedUntil) return null;
                if (ReuseHint(surface)) return latest.Hint;
                var hint = new CompletionHint { Text = text, Token = Guid.NewGuid().ToString("N"), Scoped = surface.Conversation != null };
                long now = Now();
                latest = new Pending { Hint = hint, Surface = surface, Until = now + 25 * Stopwatch.Frequency,
                    SubmitUntil = now + 180 * Stopwatch.Frequency };
                return hint;
            }
        }

        // Called under Gate. Keep the scoped token stable while a phone is editing
        // its draft, but allow a fresh lookup to renew the shorter physical Tab lease.
        static bool ReuseHint(Surface surface)
        {
            long now = Now();
            if (latest == null || !surface.SameAs(latest.Surface) || surface.Conversation != latest.Surface.Conversation ||
                now >= (surface.Conversation == null ? latest.Until : latest.SubmitUntil)) return false;
            latest.Until = Math.Max(latest.Until, now + 25 * Stopwatch.Frequency);
            return true;
        }

        static long Deadline(Pending pending, bool scoped)
        {
            return scoped ? pending.SubmitUntil : pending.Until;
        }

        static DeliveryException CompletionChanged(bool scoped)
        {
            return scoped ? new DeliveryException("电脑上的原补全已失效。请核对 Codex 聊天后重新获取补全。", false, TargetChangedCode)
                : new DeliveryException(Changed);
        }

        static Pending FindPending(string token, bool scoped)
        {
            lock (Gate)
            {
                var pending = latest;
                if (pending == null || Now() >= Deadline(pending, scoped) ||
                    !String.Equals(pending.Hint.Token, token, StringComparison.Ordinal) ||
                    (scoped && pending.Surface.Conversation == null)) throw CompletionChanged(scoped);
                return pending;
            }
        }

        static Surface FocusPending(Pending pending, bool scoped)
        {
            var current = Capture(false, observeConversation: scoped);
            if (!pending.Surface.SameAs(current) || (scoped && !pending.Surface.SameConversation(current)))
                throw CompletionChanged(scoped);
            if (!SameEditor(current, true))
            {
                // Only a tap on the phone changes focus, and only to the same visible
                // composer whose pixels and identity were checked above.
                try { current.Editor.SetFocus(); }
                catch (Exception) { throw scoped ? CompletionChanged(true) : new DeliveryException("请先点击电脑上的 Codex 输入框。"); }
                var deadline = Now() + Stopwatch.Frequency / 3;
                while (!SameEditor(current, true) && Now() < deadline) Thread.Sleep(15);
                var focused = Capture(true, false, scoped);
                if (!current.SameComposer(focused) || (scoped && !current.SameConversation(focused)))
                    throw CompletionChanged(scoped);
                if (!current.SameAs(focused) &&
                    (!String.Equals(Recognize(focused), pending.Hint.Text, StringComparison.Ordinal) ||
                    !focused.SameAs(Capture(false, false)))) throw CompletionChanged(scoped);
                focused.Pixels = null;
                current = focused;
            }
            return current;
        }

        static void Consume(Pending pending, Surface current, bool scoped)
        {
            lock (Gate)
            {
                if (latest != pending || Now() >= Deadline(pending, scoped)) throw CompletionChanged(scoped);
                latest = null;
                consumed = current;
                consumedUntil = Now() + 2 * Stopwatch.Frequency;
            }
        }

        internal static void Accept(string token)
        {
            var pending = FindPending(token, false);
            var current = FocusPending(pending, false);
            Consume(pending, current, false);
            TextInsertion.AcceptSuggestion(() => SameEditor(current, true));
            var until = Now() + Stopwatch.Frequency;
            do
            {
                if (!SameEditor(current, false)) break;
                if (ChatSubmission.HasCodexDraft(current.Editor)) return;
                Thread.Sleep(30);
            } while (Now() < until);
            throw new DeliveryException("Tab 已触发，未能确认补全是否写入。请核对电脑输入框。", true);
        }

        internal static void Submit(string token, string text)
        {
            var pending = FindPending(token, true);
            Surface current;
            AutomationElement container;
            try
            {
                current = FocusPending(pending, true);
                container = ChatSubmission.Prepare(current.Editor);
            }
            catch (Exception) { throw CompletionChanged(true); }

            TextInsertion.InsertVerified(text, () =>
            {
                var verified = Capture(false, false, true);
                if (!current.SameAs(verified) || !current.SameConversation(verified)) throw CompletionChanged(true);
                Consume(pending, current, true);
                return true;
            });
            ChatSubmission.Submit(current.Editor, container, text, () =>
            {
                if (!SameEditor(current, false) || current.Conversation != ConversationFingerprint(current))
                    throw new DeliveryException("文字可能已写入，电脑上的原聊天已变化。请核对电脑草稿。", true, TargetChangedCode);
                return true;
            });
        }
    }
}
