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
            internal readonly TextBox Editor = new TextBox { AccessibleName = "Agent input" };
            internal readonly Button Send = new Button { Text = "Send [Alt] Send to New Chat (Ctrl+Shift+Enter)" };
            internal readonly ManualResetEvent Clicked = new ManualResetEvent(false);
            internal int OtherClicks;
            internal string SentText;
            protected override bool ShowWithoutActivation { get { return true; } }
            internal Fixture()
            {
                Text = "VoiceBridge local UI automation test";
                ShowInTaskbar = false;
                Size = new Size(320, 180);
                var group = new GroupBox { Name = "chat-composer", Text = "Agent chat composer", Dock = DockStyle.Top, Height = 85 };
                Editor.SetBounds(10, 20, 280, 25);
                Send.SetBounds(10, 47, 280, 29);
                group.Controls.Add(Editor);
                group.Controls.Add(Send);
                var other = new Button { Text = "Send", Dock = DockStyle.Bottom };
                Controls.Add(other);
                Controls.Add(group);
                Send.Click += (s, e) => { SentText = Editor.Text; Editor.Clear(); Clicked.Set(); };
                other.Click += (s, e) => { System.Threading.Interlocked.Increment(ref OtherClicks); };
            }
        }

        internal static void Run()
        {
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
                const string sample = "仅在本地测试提交";
                fixture.Invoke((Action)(() => { fixture.Editor.Text = sample; }));
                bool refused = false;
                try { ChatSubmission.Prepare(editor); }
                catch (DeliveryException ex) { refused = !ex.MayHaveInserted; }
                ReceiverTests.Check(refused && fixture.SentText == null, "existing draft refused before dispatch");
                refused = false;
                try { ChatSubmission.Submit(editor, container, sample, () => false); }
                catch (DeliveryException ex) { refused = ex.MayHaveInserted; }
                ReceiverTests.Check(refused && fixture.SentText == null, "focus change never activates a send button");
                bool mismatch = false;
                try { ChatSubmission.Submit(editor, container, "不同的文字", () => true); }
                catch (DeliveryException ex) { mismatch = ex.MayHaveInserted; }
                ReceiverTests.Check(mismatch && fixture.SentText == null, "unexpected text stays in composer");
                ChatSubmission.Submit(editor, container, sample, () => true);
                ReceiverTests.Check(fixture.Clicked.WaitOne(1500) && fixture.SentText == sample && fixture.OtherClicks == 0,
                    "verified identical text and invoked only the original composer's real UIA Send button");
            }
            finally
            {
                fixture.BeginInvoke((Action)fixture.Close);
                ui.Join(3000);
            }
        }
    }
}
