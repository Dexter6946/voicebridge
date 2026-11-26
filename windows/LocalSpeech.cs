using System;
using System.IO;
using System.Speech.AudioFormat;
using System.Speech.Recognition;
using System.Text;
using System.Threading.Tasks;

namespace VoiceBridge
{
    internal static class LocalSpeech
    {
        public static string Transcribe(byte[] pcm)
        {
            if (pcm == null || pcm.Length < 2 || pcm.Length > 1920000 || pcm.Length % 2 != 0)
                throw new InvalidOperationException("录音数据无效，请重新听写。");

            RecognizerInfo chinese = null;
            foreach (var recognizer in SpeechRecognitionEngine.InstalledRecognizers())
            {
                if (recognizer.Culture.Name.Equals("zh-CN", StringComparison.OrdinalIgnoreCase))
                {
                    chinese = recognizer;
                    break;
                }
            }
            if (chinese == null)
                throw new InvalidOperationException("这台电脑缺少简体中文语音识别组件，请在 Windows 语言选项中安装中文语音，或使用手机输入法听写。");

            using (var engine = new SpeechRecognitionEngine(chinese))
            using (var samples = new MemoryStream(pcm, false))
            {
                var format = new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono);
                engine.LoadGrammar(new DictationGrammar());
                engine.InitialSilenceTimeout = TimeSpan.FromSeconds(12);
                engine.SetInputToAudioStream(samples, format);
                var transcript = new StringBuilder();
                var finished = new TaskCompletionSource<Exception>();
                engine.SpeechRecognized += (sender, args) =>
                {
                    if (String.IsNullOrWhiteSpace(args.Result.Text)) return;
                    if (transcript.Length > 0) transcript.Append('，');
                    transcript.Append(args.Result.Text);
                };
                EventHandler<RecognizeCompletedEventArgs> completed = (sender, args) =>
                {
                    finished.TrySetResult(args.Error);
                };
                engine.RecognizeCompleted += completed;
                try
                {
                    engine.RecognizeAsync(RecognizeMode.Multiple);
                    if (!finished.Task.Wait(TimeSpan.FromSeconds(55)))
                    {
                        engine.RecognizeAsyncCancel();
                        throw new InvalidOperationException("电脑语音识别超时，请尝试较短的语音。");
                    }
                }
                finally { engine.RecognizeCompleted -= completed; }
                if (finished.Task.Result != null)
                    throw new InvalidOperationException("电脑未能识别录音，请重试。", finished.Task.Result);
                if (transcript.Length == 0)
                    throw new InvalidOperationException("没有听清，请靠近手机麦克风再试一次。");
                return transcript.ToString();
            }
        }
    }
}
