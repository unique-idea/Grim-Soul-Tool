using Engine.Helpers;
using Engine.Services.Interfaces;
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Engine.Services.Implements
{
    /// <summary>
    /// Captures a dedicated text region (R7) and extracts in-game text (e.g. location names like Stronghold, Pine Thicket).
    /// </summary>
    public class TextScanner : ITextScanner, IDisposable
    {
        private readonly TesseractOcrDetector _ocr;
        private readonly bool _ownsOcr;

        public TextScanner(TesseractOcrDetector? ocr = null)
        {
            if (ocr != null)
            {
                _ocr = ocr;
                _ownsOcr = false;
            }
            else
            {
                _ocr = new TesseractOcrDetector();
                _ownsOcr = true;
            }
        }

        public async Task<string> ScanTextFromScreenAsync(int x, int y, int width, int height)
        {
            if (width <= 4 || height <= 4)
                return string.Empty;

            return await Task.Run(() =>
            {
                try
                {
                    using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.CopyFromScreen(x, y, 0, 0, new Size(width, height), CopyPixelOperation.SourceCopy);
                    }

                    return ScanTextFromBitmap(bmp);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[TextScanner Capture Error]: {ex.Message}");
                    return string.Empty;
                }
            });
        }

        public string ScanTextFromBitmap(Bitmap bitmap)
        {
            if (bitmap == null || !_ocr.IsAvailable)
                return string.Empty;

            try
            {
                // Attempt 1: Upscale 3x & binarize bright/cream game text to crisp black-on-white
                using (var binarized = PreprocessBrightTextForOcr(bitmap, scale: 3))
                {
                    string text = NormalizeText(_ocr.RecognizeText(binarized));
                    if (!string.IsNullOrWhiteSpace(text))
                        return text;
                }

                // Attempt 2: Fallback to 3x upscaled raw bitmap (for non-bright or colored text)
                using (var scaled = ScaleBitmap(bitmap, scale: 3))
                {
                    return NormalizeText(_ocr.RecognizeText(scaled));
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TextScanner OCR Error]: {ex.Message}");
                return string.Empty;
            }
        }

        private static string NormalizeText(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;

            return Regex.Replace(raw, @"\s+", " ").Trim();
        }

        public double GetTextSimilarity(string? scannedText, string? expectedText)
        {
            return TextMatcher.CalculateSimilarity(scannedText, expectedText);
        }

        public bool IsTextSimilar(string? scannedText, string? expectedText, double minSimilarity = 0.70)
        {
            return TextMatcher.IsSimilar(scannedText, expectedText, minSimilarity);
        }

        private static Bitmap ScaleBitmap(Bitmap src, int scale)
        {
            int w = Math.Max(1, src.Width * scale);
            int h = Math.Max(1, src.Height * scale);
            var dst = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.DrawImage(src, 0, 0, w, h);
            }
            return dst;
        }

        private static Bitmap PreprocessBrightTextForOcr(Bitmap src, int scale)
        {
            const int pad = 16;
            int innerW = Math.Max(1, src.Width * scale);
            int innerH = Math.Max(1, src.Height * scale);
            int w = innerW + pad * 2;
            int h = innerH + pad * 2;

            var dst = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(dst))
            {
                g.Clear(Color.Black);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.DrawImage(src, pad, pad, innerW, innerH);
            }

            var rect = new Rectangle(0, 0, w, h);
            BitmapData data = dst.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format24bppRgb);
            int stride = Math.Abs(data.Stride);
            byte[] bytes = new byte[stride * h];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);

            for (int y = 0; y < h; y++)
            {
                int rowOffset = y * data.Stride;
                for (int x = 0; x < w; x++)
                {
                    int px = rowOffset + (x * 3);
                    byte b = bytes[px];
                    byte g = bytes[px + 1];
                    byte r = bytes[px + 2];

                    // Perceived luminance: Grim Soul location labels & buttons are bright cream/white on dark wood/shadow
                    double luminance = 0.299 * r + 0.587 * g + 0.114 * b;
                    bool isBrightText = luminance >= 148 && r >= 135 && g >= 125;

                    byte outVal = isBrightText ? (byte)0 : (byte)255;
                    bytes[px] = outVal;
                    bytes[px + 1] = outVal;
                    bytes[px + 2] = outVal;
                }
            }

            Marshal.Copy(bytes, 0, data.Scan0, bytes.Length);
            dst.UnlockBits(data);
            return dst;
        }

        public void Dispose()
        {
            if (_ownsOcr)
            {
                _ocr.Dispose();
            }
        }
    }
}
