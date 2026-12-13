using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using Microsoft.ML.OnnxRuntime;

namespace VoiceBridge
{
    // The composer is already isolated by ChatCompletion, so recognition only needs line images.
    internal static class CompletionOcr
    {
        const int InputHeight = 48;
        const int MaxInputWidth = 4096;
        const int InkThreshold = 216;
        const float MinMeanConfidence = .82f;
        static readonly string ModelPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
            "completion-ocr", "PP-OCRv6_rec_medium.onnx");
        static readonly Lazy<Recognizer> Engine = new Lazy<Recognizer>(() => new Recognizer(ModelPath));

        internal static bool IsInstalled { get { return File.Exists(ModelPath); } }

        internal static string Read(byte[] pixels, Size size)
        {
            var lines = new List<Rectangle>();
            int top = -1, bottom = -1, left = size.Width, right = -1;
            for (int y = 0; y <= size.Height; y++)
            {
                int start = size.Width, end = -1, count = 0;
                if (y < size.Height)
                {
                    for (int x = 0; x < size.Width; x++)
                    {
                        if (pixels[(y * size.Width + x) * 4] >= InkThreshold) continue;
                        if (start == size.Width) start = x;
                        end = x;
                        count++;
                    }
                }
                // Ignore nearly solid dividers and a one-pixel vertical caret in empty rows.
                if (count >= 2 && count < size.Width * .85)
                {
                    if (top < 0) top = y;
                    bottom = y + 1;
                    left = Math.Min(left, start);
                    right = Math.Max(right, end + 1);
                }
                else if (top >= 0 && (y == size.Height || y - bottom >= 2))
                {
                    if (bottom - top >= 5 && right - left >= 3)
                        lines.Add(Rectangle.FromLTRB(left, top, right, bottom));
                    top = -1;
                    left = size.Width;
                    right = -1;
                }
            }
            if (lines.Count == 0) return null;

            var engine = Engine.Value;
            using (var run = new RunOptions())
            using (var deadline = new CancellationTokenSource(5300))
            using (deadline.Token.Register(() => run.Terminate = true))
            {
                var text = new StringBuilder();
                try
                {
                    foreach (var line in lines)
                    {
                        var result = engine.ReadLine(pixels, size, line, run);
                        if (String.IsNullOrWhiteSpace(result)) return null;
                        if (text.Length > 0) text.Append(' ');
                        text.Append(result);
                    }
                }
                catch (OnnxRuntimeException) when (deadline.IsCancellationRequested) { return null; }
                return deadline.IsCancellationRequested ? null : text.ToString();
            }
        }

        sealed class Recognizer
        {
            readonly InferenceSession session;
            readonly string[] characters;

            internal Recognizer(string modelPath)
            {
                // Wrapped suggestions must fit the same response budget as short previews.
                using (var options = new SessionOptions {
                    IntraOpNumThreads = Math.Min(4, Environment.ProcessorCount), InterOpNumThreads = 1 })
                    session = new InferenceSession(modelPath, options);
                try
                {
                    var labels = session.ModelMetadata.CustomMetadataMap["character"].TrimEnd('\r', '\n');
                    characters = ("\n" + labels + "\n ").Split('\n');
                }
                catch
                {
                    session.Dispose();
                    throw;
                }
            }

            internal string ReadLine(byte[] pixels, Size size, Rectangle bounds, RunOptions run)
            {
                // Keep a margin around strokes, including the dots in version numbers.
                var crop = Rectangle.Intersect(Rectangle.Inflate(bounds, 4, 3), new Rectangle(Point.Empty, size));
                int proportionalWidth = (int)Math.Round(crop.Width * (double)InputHeight / crop.Height);
                // Keep wide lines within the preview's response budget while preserving short crops.
                int width = Math.Min(MaxInputWidth, Math.Max(24, proportionalWidth > 800
                    ? Math.Max(760, proportionalWidth * 2 / 3) : proportionalWidth));
                int plane = width * InputHeight;
                var channels = new float[3 * plane];
                for (int y = 0; y < InputHeight; y++)
                {
                    double sourceY = crop.Top + (y + .5) * crop.Height / InputHeight - .5;
                    int row0 = Math.Max(crop.Top, (int)Math.Floor(sourceY));
                    int row1 = Math.Min(crop.Bottom - 1, row0 + 1);
                    double mixY = Math.Max(0, sourceY - row0);
                    for (int x = 0; x < width; x++)
                    {
                        double sourceX = crop.Left + (x + .5) * crop.Width / width - .5;
                        int col0 = Math.Max(crop.Left, (int)Math.Floor(sourceX));
                        int col1 = Math.Min(crop.Right - 1, col0 + 1);
                        double mixX = Math.Max(0, sourceX - col0);
                        double a = Shade(pixels, size.Width, col0, row0) * (1 - mixX) +
                            Shade(pixels, size.Width, col1, row0) * mixX;
                        double b = Shade(pixels, size.Width, col0, row1) * (1 - mixX) +
                            Shade(pixels, size.Width, col1, row1) * mixX;
                        float value = (float)((a * (1 - mixY) + b * mixY) / 127.5 - 1);
                        int index = y * width + x;
                        channels[index] = channels[index + plane] = channels[index + 2 * plane] = value;
                    }
                }

                using (var input = OrtValue.CreateTensorValueFromMemory(channels, new long[] { 1, 3, InputHeight, width }))
                using (var output = session.Run(run, new Dictionary<string, OrtValue> { { session.InputNames[0], input } },
                    session.OutputNames))
                {
                    var result = output[0];
                    long[] shape = result.GetTensorTypeAndShape().Shape;
                    if (shape.Length != 3 || shape[0] != 1 || shape[2] != characters.Length) return null;
                    return Decode(result.GetTensorDataAsSpan<float>(), (int)shape[1]);
                }
            }

            static byte Shade(byte[] pixels, int width, int x, int y)
            {
                return pixels[(y * width + x) * 4];
            }

            string Decode(ReadOnlySpan<float> scores, int steps)
            {
                var text = new StringBuilder();
                int previous = 0, count = 0;
                float sum = 0, peak = 0;
                for (int step = 0; step < steps; step++)
                {
                    var row = scores.Slice(step * characters.Length, characters.Length);
                    int choice = 0;
                    for (int k = 1; k < row.Length; k++)
                        if (row[k] > row[choice]) choice = k;
                    if (choice != previous)
                    {
                        if (previous != 0)
                        {
                            text.Append(characters[previous]);
                            sum += peak;
                            count++;
                        }
                        previous = choice;
                        peak = 0;
                    }
                    peak = Math.Max(peak, row[choice]);
                }
                if (previous != 0)
                {
                    text.Append(characters[previous]);
                    sum += peak;
                    count++;
                }
                return count > 0 && sum / count >= MinMeanConfidence ? text.ToString() : null;
            }
        }
    }
}
