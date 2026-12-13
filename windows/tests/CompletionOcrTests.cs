using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace VoiceBridge
{
    internal static class CompletionOcrTests
    {
        static readonly Size Composer = new Size(640, 84);

        static byte[] Render(string fontFamily, Color background, Color foreground, params string[] lines)
        {
            using (var bitmap = new Bitmap(Composer.Width, Composer.Height, PixelFormat.Format32bppArgb))
            {
                using (var graphics = Graphics.FromImage(bitmap))
                using (var font = new Font(fontFamily, 18, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var ink = new SolidBrush(foreground))
                {
                    graphics.Clear(background);
                    graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    for (int index = 0; index < lines.Length; index++)
                        graphics.DrawString(lines[index], font, ink, 1, 7 + index * 25, StringFormat.GenericTypographic);
                }

                var pixels = new byte[Composer.Width * Composer.Height * 4];
                var data = bitmap.LockBits(new Rectangle(Point.Empty, Composer), ImageLockMode.ReadOnly, bitmap.PixelFormat);
                try
                {
                    int rowBytes = Composer.Width * 4;
                    for (int row = 0; row < Composer.Height; row++)
                        Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride), pixels, row * rowBytes, rowBytes);
                }
                finally { bitmap.UnlockBits(data); }
                return pixels;
            }
        }

        static void CheckText(byte[] pixels, string expected, string description)
        {
            string actual = ChatCompletion.RecognizePreview(pixels, Composer, "", false);
            ReceiverTests.Check(String.Equals(actual, expected, StringComparison.Ordinal),
                description + " (recognized: " + (actual ?? "<none>") + ")");
        }

        internal static void Run()
        {
            const string chinese = "帮我把0.2.55装到手机上，别覆盖旧草稿。";
            const string chineseFont = "Microsoft YaHei UI";
            const string englishFont = "Segoe UI";
            var lightBackground = Color.FromArgb(248, 248, 248);
            var lightInk = Color.FromArgb(194, 194, 194);
            var darkBackground = Color.FromArgb(30, 30, 30);
            var darkInk = Color.FromArgb(86, 86, 86);

            var chinesePreview = Render(chineseFont, lightBackground, lightInk, chinese);
            CheckText(chinesePreview, chinese, "muted light preview preserves leading Chinese and dotted version with Chinese punctuation");
            CheckText(Render(chineseFont, darkBackground, darkInk, chinese), chinese,
                "muted dark preview preserves the same mixed-script suggestion");
            CheckText(Render(englishFont, darkBackground, darkInk, "Review Release 0.2.55, then retry. Press Tab to accept"),
                "Review Release 0.2.55, then retry.", "English preview preserves case, spaces and punctuation and removes the Tab cue");
            CheckText(Render(chineseFont, lightBackground, lightInk, "帮我安装0.2.55。", "请保留旧草稿。"),
                "帮我安装0.2.55。请保留旧草稿。", "wrapped Chinese preview preserves both lines in order");
            const string longFirstLine = "先关闭设置窗口，然后重新打开聊天列表，检查是否保留之前选中的聊天。";
            const string longSecondLine = "最后核对版本0.2.55和发送状态。";
            CheckText(Render(chineseFont, darkBackground, darkInk, longFirstLine, longSecondLine),
                longFirstLine + longSecondLine, "long wrapped preview fits the OCR deadline");

            ReceiverTests.Check(ChatCompletion.RecognizePreview(chinesePreview, Composer, "", true) == null,
                "visible placeholder flag suppresses otherwise recognizable suggestion pixels");
            var genericPlaceholder = Render(englishFont, lightBackground, lightInk, "Ask Codex anything");
            byte[] enhanced;
            ReceiverTests.Check(ChatCompletion.TryEnhanceMutedPreview(genericPlaceholder, Composer, out enhanced) &&
                CompletionOcr.Read(enhanced, Composer) == "Ask Codex anything" &&
                ChatCompletion.RecognizePreview(genericPlaceholder, Composer, "", false) == null,
                "generic placeholder is suppressed after OCR without an accessibility name or flag");
        }
    }
}
