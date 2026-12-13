using System;
using System.Threading;

namespace VoiceBridge
{
    // Keep one receiver per interactive Windows session, even when a user
    // starts the EXE directly or opens another unpacked copy. A second
    // launch only signals the primary. It never starts the HTTP listener.
    internal sealed class ReceiverInstance : IDisposable
    {
        const string Name = @"Local\VibeVoidge.Receiver.Open";
        readonly EventWaitHandle signal;
        RegisteredWaitHandle listener;
        internal readonly bool Primary;

        internal ReceiverInstance() : this(Name) { }

        internal ReceiverInstance(string name)
        {
            signal = new EventWaitHandle(false, EventResetMode.AutoReset, name, out Primary);
            if (!Primary) signal.Set();
        }

        internal void OnOpen(Action show)
        {
            if (!Primary || listener != null) throw new InvalidOperationException();
            listener = ThreadPool.RegisterWaitForSingleObject(signal, (state, timeout) => show(),
                null, Timeout.Infinite, false);
        }

        public void Dispose()
        {
            if (listener != null)
            {
                using (var done = new ManualResetEvent(false))
                    if (listener.Unregister(done)) done.WaitOne();
                listener = null;
            }
            signal.Dispose();
        }
    }
}
