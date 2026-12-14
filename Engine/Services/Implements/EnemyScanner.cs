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

                        double redPercent = MeasureCenteredEnemyRedBarPercentage(enemyBmp);
                        info.EnemyHpPercentage = Math.Round(redPercent, 1);
                        info.HasEnemy = redPercent >= 4.5;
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

                // Require a genuinely contiguous horizontal + vertical red bar band (not scattered red dots/berries),
                // while staying sensitive enough to track the remaining sliver as enemy HP drains right-to-left.
                double redPercent = MeasureContiguousEnemyRedBar(bmp, requireCentered: false);
                return redPercent >= 2.5;
            }
            catch
            {
                return false;
            }
        }

        public double MeasureEnemyRedBarPercentageFromScreen(int enemyX, int enemyY, int enemyW, int enemyH)
        {
            if (enemyW <= 4 || enemyH <= 4) return 0.0;

            try
            {
                using var bmp = new Bitmap(enemyW, enemyH, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(enemyX, enemyY, 0, 0, new Size(enemyW, enemyH), CopyPixelOperation.SourceCopy);
                }

                return Math.Round(MeasureCenteredEnemyRedBarPercentage(bmp), 1);
            }
            catch
            {
                return 0.0;
            }
        }

        /// <summary>
        /// Sensitive red-pixel classifier tailored for Grim Soul enemy HP bars (both bright top and darker shaded bottom rows),
        /// strictly rejecting brown ground, orange wood, and yellow/tan UI borders.
        /// </summary>
        public static bool IsEnemyBarRedPixel(byte r, byte g, byte b)
        {
            if (r < 98) return false;
            int rg = r - g;
            int rb = r - b;
            if (rg < 30 || rb < 30) return false;

            // Reject orange/yellow/tan: green & blue channels must stay well below red
            if (g > (int)(r * 0.65) || b > (int)(r * 0.65)) return false;

            return true;
        }

        /// <summary>
        /// Measures the contiguous centered horizontal red HP bar length relative to the total width of the Enemy Bar frame.
        /// Requires a solid, continuous horizontal red strip spanning consecutive vertical rows with overlapping X-ranges,
        /// making detection both more sensitive to real enemy bars (even weak/damaged enemies) and immune to scattered red objects.
        /// </summary>
        public static double MeasureCenteredEnemyRedBarPercentage(Bitmap bitmap)
        {
            return MeasureContiguousEnemyRedBar(bitmap, requireCentered: true);
        }

        /// <summary>
        /// Detects a strictly contiguous red horizontal bar rectangle:
        /// - Horizontal runs allow at most 1px gap (solid continuous red line).
        /// - At least 3 consecutive vertical rows must have horizontally overlapping red runs.
        /// - Fill density inside the detected band must be >= 72% (solid HP bar, rejecting noisy berry bushes/leaves).
        /// - Horizontal aspect ratio must look like a bar (width >= height * 1.4, or width >= minBarWidthPx).
        /// </summary>
        private static double MeasureContiguousEnemyRedBar(Bitmap bitmap, bool requireCentered)
        {
            if (bitmap == null || bitmap.Width <= 8 || bitmap.Height <= 3)
                return 0.0;

            int width = bitmap.Width;
            int height = bitmap.Height;

            var rect = new Rectangle(0, 0, width, height);
            BitmapData data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            int stride = Math.Abs(data.Stride);
            byte[] bytes = new byte[stride * height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            bitmap.UnlockBits(data);

            int minBarWidthPx = requireCentered
                ? Math.Max(10, (int)(width * 0.045))
                : Math.Max(7, (int)(width * 0.025));

            int centerLeftBound = (int)(width * 0.22);
            int centerRightBound = (int)(width * 0.78);
            int minConsecutiveRows = Math.Max(3, Math.Min(4, height / 7));

            // For each row, find the longest strictly continuous horizontal red run (gap <= 1px)
            var rowStart = new int[height];
            var rowEnd = new int[height];
            var rowLen = new int[height];

            for (int y = 0; y < height; y++)
            {
                int rowOffset = y * stride;
                int bestS = -1, bestE = -1, bestL = 0;

                int x = 0;
                while (x < width)
                {
                    int px = rowOffset + (x * 4);
                    if (!IsEnemyBarRedPixel(bytes[px + 2], bytes[px + 1], bytes[px]))
                    {
                        x++;
                        continue;
                    }

                    int s = x;
                    int e = x;
                    int gap = 0;
                    x++;

                    // Strictly continuous horizontal red line (at most 1px anti-aliasing gap)
                    while (x < width)
                    {
                        int p = rowOffset + (x * 4);
                        if (IsEnemyBarRedPixel(bytes[p + 2], bytes[p + 1], bytes[p]))
                        {
                            e = x;
                            gap = 0;
                        }
                        else
                        {
                            gap++;
                            if (gap > 1) break;
                        }
                        x++;
                    }

                    int len = e - s + 1;
                    bool passesCenter = !requireCentered || (s <= centerRightBound && e >= centerLeftBound);
                    if (passesCenter && len >= minBarWidthPx && len > bestL)
                    {
                        bestS = s;
                        bestE = e;
                        bestL = len;
                    }
                }

                rowStart[y] = bestS;
                rowEnd[y] = bestE;
                rowLen[y] = bestL;
            }

            // Find the best vertically-contiguous band of overlapping horizontal red runs
            int bestBandWidth = 0;
            int yIdx = 0;
            while (yIdx < height)
            {
                if (rowLen[yIdx] < minBarWidthPx)
                {
                    yIdx++;
                    continue;
                }

                int bandTop = yIdx;
                int bandBottom = yIdx;
                int bandMinX = rowStart[yIdx];
                int bandMaxX = rowEnd[yIdx];
                int bandBestRowLen = rowLen[yIdx];
                yIdx++;

                while (yIdx < height && rowLen[yIdx] >= minBarWidthPx)
                {
                    // Adjacent row's red run must horizontally overlap the previous row by >= 55% of shorter run
                    int overlapStart = Math.Max(rowStart[yIdx], rowStart[yIdx - 1]);
                    int overlapEnd = Math.Min(rowEnd[yIdx], rowEnd[yIdx - 1]);
                    int overlapLen = overlapEnd - overlapStart + 1;
                    int minAdjLen = Math.Min(rowLen[yIdx], rowLen[yIdx - 1]);

                    if (overlapLen < (int)(minAdjLen * 0.55))
                        break;

                    bandBottom = yIdx;
                    if (rowStart[yIdx] < bandMinX) bandMinX = rowStart[yIdx];
                    if (rowEnd[yIdx] > bandMaxX) bandMaxX = rowEnd[yIdx];
                    if (rowLen[yIdx] > bandBestRowLen) bandBestRowLen = rowLen[yIdx];
                    yIdx++;
                }

                int bandHeight = bandBottom - bandTop + 1;
                if (bandHeight < minConsecutiveRows)
                    continue;

                // Reject tall square/round red blobs (e.g. berries/markers) when scanning initial bar
                if (requireCentered && bandBestRowLen < (int)(bandHeight * 1.4))
                    continue;

                // Verify solid fill density inside the core horizontal span of the band (>= 72% red)
                int coreLeft = bandMinX + 1;
                int coreRight = bandMaxX - 1;
                if (coreRight < coreLeft) { coreLeft = bandMinX; coreRight = bandMaxX; }

                int totalBoxPx = 0;
                int redBoxPx = 0;
                for (int by = bandTop; by <= bandBottom; by++)
                {
                    int off = by * stride;
                    int sX = Math.Max(coreLeft, rowStart[by]);
                    int eX = Math.Min(coreRight, rowEnd[by]);
                    for (int bx = sX; bx <= eX; bx++)
                    {
                        totalBoxPx++;
                        int p = off + (bx * 4);
                        if (IsEnemyBarRedPixel(bytes[p + 2], bytes[p + 1], bytes[p]))
                        {
                            redBoxPx++;
                        }
                    }
                }

                double fillDensity = totalBoxPx > 0 ? (double)redBoxPx / totalBoxPx : 0.0;
                if (fillDensity >= 0.72 && bandBestRowLen > bestBandWidth)
                {
                    bestBandWidth = bandBestRowLen;
                }
            }

            if (bestBandWidth < minBarWidthPx)
                return 0.0;

            double percentage = (bestBandWidth / (double)width) * 100.0;
            return Math.Clamp(percentage, 0.0, 100.0);
        }

        public void Dispose()
        {
            _tesseractDetector?.Dispose();
        }
    }
}
