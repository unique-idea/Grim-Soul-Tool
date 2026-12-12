using Engine.Models;
using Engine.Services.Interfaces;
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Engine.Services.Implements
{
    public class EnemyScanner : IEnemyScanner
    {
        private readonly TesseractOcrDetector _tesseractDetector;

        public EnemyScanner(TesseractOcrDetector? tesseractDetector = null)
        {
            _tesseractDetector = tesseractDetector ?? new TesseractOcrDetector();
        }

        public async Task<EnemyEnergyInfo> ScanEnemyAndEnergyFromScreenAsync(
            int enemyX, int enemyY, int enemyW, int enemyH,
            int energyX, int energyY, int energyW, int energyH,
            int maxEnergy = 100)
        {
            if (maxEnergy <= 0) maxEnergy = 100;
            var info = new EnemyEnergyInfo { MaxEnergy = maxEnergy };

            return await Task.Run(() =>
            {
                // 1. Scan Enemy Bar for red line
                if (enemyW > 4 && enemyH > 4)
                {
                    try
                    {
                        using var enemyBmp = new Bitmap(enemyW, enemyH, PixelFormat.Format32bppArgb);
                        using (var g = Graphics.FromImage(enemyBmp))
                        {
                            g.CopyFromScreen(enemyX, enemyY, 0, 0, new Size(enemyW, enemyH), CopyPixelOperation.SourceCopy);
                        }

                        double redPercent = HealthBarScanner.MeasureRedBarPercentageHSV(enemyBmp);
                        info.EnemyHpPercentage = Math.Round(redPercent, 1);
                        info.HasEnemy = redPercent >= 3.0;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[EnemyScanner Error]: {ex.Message}");
                    }
                }

                // 2. Scan Energy Text Region via HP-style multi-stage OCR
                if (energyW > 4 && energyH > 4)
                {
                    var (curEnergy, rawText) = ScanEnergySync(energyX, energyY, energyW, energyH, maxEnergy);
                    if (curEnergy >= 0)
                    {
                        info.CurrentEnergy = curEnergy;
                        info.EnergyPercentage = Math.Round((curEnergy / (double)maxEnergy) * 100.0, 1);
                    }
                    info.RawEnergyText = rawText;
                }

                return info;
            });
        }

        public async Task<(int CurrentEnergy, string RawText)> ScanEnergyFromScreenAsync(
            int energyX, int energyY, int energyW, int energyH,
            int maxEnergy = 100)
        {
            if (maxEnergy <= 0) maxEnergy = 100;
            if (energyW <= 4 || energyH <= 4)
                return (-1, string.Empty);

            return await Task.Run(() => ScanEnergySync(energyX, energyY, energyW, energyH, maxEnergy));
        }

        private (int CurrentEnergy, string RawText) ScanEnergySync(
            int energyX, int energyY, int energyW, int energyH, int maxEnergy)
        {
            if (_tesseractDetector == null || !_tesseractDetector.IsAvailable)
                return (-1, string.Empty);

            string lastRawText = string.Empty;
            try
            {
                using var energyBmp = new Bitmap(energyW, energyH, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(energyBmp))
                {
                    g.CopyFromScreen(energyX, energyY, 0, 0, new Size(energyW, energyH), CopyPixelOperation.SourceCopy);
                }

                // Attempt 1: Binarize bright / gold / white energy digits to crisp black-on-white (3x scale + padding)
                using (var bmp1 = PreprocessEnergyTextForOcr(energyBmp, 3, minLuminance: 140))
                {
                    var (val1, raw1) = _tesseractDetector.RecognizeCurrentHpOnly(bmp1, maxEnergy);
                    if (!string.IsNullOrWhiteSpace(raw1)) lastRawText = raw1;
                    if (val1.HasValue && val1.Value >= 0 && val1.Value <= maxEnergy)
                        return (val1.Value, raw1);
                }

                // Attempt 2: Binarize dimmed gold / cream energy digits (e.g. when travel popup dims top HUD)
                using (var bmpDim = PreprocessEnergyTextForOcr(energyBmp, 3, minLuminance: 98))
                {
                    var (valDim, rawDim) = _tesseractDetector.RecognizeCurrentHpOnly(bmpDim, maxEnergy);
                    if (!string.IsNullOrWhiteSpace(rawDim)) lastRawText = rawDim;
                    if (valDim.HasValue && valDim.Value >= 0 && valDim.Value <= maxEnergy)
                        return (valDim.Value, rawDim);
                }

                // Attempt 2: Direct 3x Bicubic upscale (same fallback strategy as HealthBarScanner)
                using (var bmp2 = ScaleBitmap(energyBmp, 3))
                {
                    var (val2, raw2) = _tesseractDetector.RecognizeCurrentHpOnly(bmp2, maxEnergy);
                    if (!string.IsNullOrWhiteSpace(raw2)) lastRawText = raw2;
                    if (val2.HasValue && val2.Value >= 0 && val2.Value <= maxEnergy)
                        return (val2.Value, raw2);
                }

                // Attempt 3: Contrast-enhanced 2x upscale
                using (var bmp3 = EnhanceContrastDirect(energyBmp))
                {
                    var (val3, raw3) = _tesseractDetector.RecognizeCurrentHpOnly(bmp3, maxEnergy);
                    if (!string.IsNullOrWhiteSpace(raw3)) lastRawText = raw3;
                    if (val3.HasValue && val3.Value >= 0 && val3.Value <= maxEnergy)
                        return (val3.Value, raw3);
                }

                // Attempt 4: Raw bitmap
                var (val4, raw4) = _tesseractDetector.RecognizeCurrentHpOnly(energyBmp, maxEnergy);
                if (!string.IsNullOrWhiteSpace(raw4)) lastRawText = raw4;
                if (val4.HasValue && val4.Value >= 0 && val4.Value <= maxEnergy)
                    return (val4.Value, raw4);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[EnergyScanner OCR Error]: {ex.Message}");
            }

            return (-1, lastRawText);
        }

        private static Bitmap PreprocessEnergyTextForOcr(Bitmap src, int factor, double minLuminance = 140)
        {
            const int pad = 12;
            int innerW = Math.Max(1, src.Width * factor);
            int innerH = Math.Max(1, src.Height * factor);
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
            byte[] bytes = new byte[Math.Abs(data.Stride) * h];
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

                    // Energy digits on HUD are bright or dimmed cream/white/gold on dark backdrop
                    double luminance = 0.299 * r + 0.587 * g + 0.114 * b;
                    bool isBrightDigit = luminance >= minLuminance || (r >= minLuminance + 15 && g >= minLuminance - 5 && b <= 135);

                    byte outVal = isBrightDigit ? (byte)0 : (byte)255;
                    bytes[px] = outVal;
                    bytes[px + 1] = outVal;
                    bytes[px + 2] = outVal;
                }
            }

            Marshal.Copy(bytes, 0, data.Scan0, bytes.Length);
            dst.UnlockBits(data);
            return dst;
        }

        private static Bitmap ScaleBitmap(Bitmap src, int factor)
        {
            var dst = new Bitmap(src.Width * factor, src.Height * factor, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.DrawImage(src, 0, 0, dst.Width, dst.Height);
            }
            return dst;
        }

        private static Bitmap EnhanceContrastDirect(Bitmap src)
        {
            int w = src.Width * 2;
            int h = src.Height * 2;
            var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(dst))
            {
                using var ia = new ImageAttributes();
                float c = 1.4f;
                float t = (1.0f - c) / 2.0f;
                ColorMatrix cm = new ColorMatrix(new float[][]
                {
                    new float[] {c, 0, 0, 0, 0},
                    new float[] {0, c, 0, 0, 0},
                    new float[] {0, 0, c, 0, 0},
                    new float[] {0, 0, 0, 1, 0},
                    new float[] {t, t, t, 0, 1}
                });
                ia.SetColorMatrix(cm);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(src, new Rectangle(0, 0, w, h), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
            }
            return dst;
        }

        public bool CheckEnemyRedBarFromScreen(int enemyX, int enemyY, int enemyW, int enemyH)
        {
            if (enemyW <= 4 || enemyH <= 4) return false;

            try
            {
                using var bmp = new Bitmap(enemyW, enemyH, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(enemyX, enemyY, 0, 0, new Size(enemyW, enemyH), CopyPixelOperation.SourceCopy);
                }

                double redPercent = HealthBarScanner.MeasureRedBarPercentageHSV(bmp);
                return redPercent >= 3.0;
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            _tesseractDetector?.Dispose();
        }
    }
}
