using Engine.Enums;
using Engine.Models;
using Engine.References.Models;
using Engine.Services.Interfaces;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;

namespace Engine.Services.Implements
{
    public class ChestScanner : IChestScanner
    {
        private readonly IDetector _detector;
        private readonly TesseractOcrDetector? _tesseractDetector;

        public static readonly IReadOnlyList<Color> ChestSlotBackgroundColors = new List<Color>
        {
            ColorTranslator.FromHtml("#2B2B2B"),
            ColorTranslator.FromHtml("#2C2C2B"),
            ColorTranslator.FromHtml("#2B2C2C"),
            ColorTranslator.FromHtml("#2A2B2B"),
            ColorTranslator.FromHtml("#2B2B2A"),
            ColorTranslator.FromHtml("#2C2C2C"),
            ColorTranslator.FromHtml("#2C2B2B"),
            ColorTranslator.FromHtml("#2A2B2C"),

            ColorTranslator.FromHtml("#373939"),
            ColorTranslator.FromHtml("#36393A"),
            ColorTranslator.FromHtml("#373B3B"),
            ColorTranslator.FromHtml("#373C3D"),
            ColorTranslator.FromHtml("#353A3B"),
            ColorTranslator.FromHtml("#363B3C"),
            ColorTranslator.FromHtml("#383B3B")
        };

        public static readonly IReadOnlyList<Color> ChestGridMatrixColors = new List<Color>
        {
            ColorTranslator.FromHtml("#4D443C"),
            ColorTranslator.FromHtml("#433C35"),
            ColorTranslator.FromHtml("#3A342E"),
            ColorTranslator.FromHtml("#544B42")
        };

        public ChestScanner(IDetector? detector = null, TesseractOcrDetector? tesseractDetector = null)
        {
            _detector = detector ?? new Detector();
            _tesseractDetector = tesseractDetector;
        }

        public bool IsChestOpen(int chestX, int chestY, int chestW, int chestH)
        {
            if (chestW <= 20 || chestH <= 20) return false;

            try
            {
                using var bmp = new Bitmap(chestW, chestH, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(chestX, chestY, 0, 0, new Size(chestW, chestH), CopyPixelOperation.SourceCopy);
                }
                return CheckIsChestOpenFromBitmap(bmp);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ChestScanner IsChestOpen Error]: {ex.Message}");
                return false;
            }
        }

        public bool CheckIsChestOpenFromBitmap(Bitmap bmp)
        {
            if (bmp == null || bmp.Width <= 20 || bmp.Height <= 20) return false;

            int totalSamples = 0;
            int validChestBgMatches = 0;
            int nightTintMatches = 0;
            int matrixGridMatches = 0;

            int stepX = Math.Max(2, bmp.Width / 35);
            int stepY = Math.Max(2, bmp.Height / 35);

            for (int y = stepY; y < bmp.Height - stepY; y += stepY)
            {
                for (int x = stepX; x < bmp.Width - stepX; x += stepX)
                {
                    Color px = bmp.GetPixel(x, y);
                    totalSamples++;

                    if (px.B > px.R + 8 && px.B > px.G + 6)
                    {
                        nightTintMatches++;
                    }

                    if (IsColorMatch(px, ChestSlotBackgroundColors, 14.0))
                    {
                        int maxDiff = Math.Max(Math.Abs(px.R - px.G), Math.Max(Math.Abs(px.G - px.B), Math.Abs(px.R - px.B)));
                        if (maxDiff <= 6)
                        {
                            validChestBgMatches++;
                        }
                    }

                    if (IsColorMatch(px, ChestGridMatrixColors, 12.0))
                    {
                        matrixGridMatches++;
                    }
                }
            }

            if (totalSamples == 0) return false;

            double nightRatio = (double)nightTintMatches / totalSamples;
            double chestBgRatio = (double)validChestBgMatches / totalSamples;
            double matrixRatio = (double)matrixGridMatches / totalSamples;

            if (nightRatio >= 0.12)
            {
                Debug.WriteLine($"[Chest Check] Rejected: Night Blue Tint Detected ({nightRatio:P1})");
                return false;
            }

            bool isOpen = (chestBgRatio >= 0.20) && (matrixRatio >= 0.015 || chestBgRatio >= 0.40);
            return isOpen;
        }

        private static bool IsColorMatch(Color pixel, IEnumerable<Color> targetColors, double tolerance)
        {
            foreach (var target in targetColors)
            {
                if (CalculateColorDistance(pixel, target) <= tolerance)
                    return true;
            }
            return false;
        }

        public List<ChestSlotResult> ScanChestSlots(int chestX, int chestY, int chestW, int chestH, IEnumerable<Item>? candidateItems = null)
        {
            var results = new List<ChestSlotResult>();
            if (chestW <= 20 || chestH <= 20) return results;

            try
            {
                using var bmp = new Bitmap(chestW, chestH, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(chestX, chestY, 0, 0, new Size(chestW, chestH), CopyPixelOperation.SourceCopy);
                }

                if (!CheckIsChestOpenFromBitmap(bmp))
                {
                    return results;
                }

                return ScanChestSlotsFromBitmap(bmp, rows: 5, cols: 5, candidateItems);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ChestScanner ScanChestSlots Error]: {ex.Message}");
                return results;
            }
        }

        public List<ChestSlotResult> ScanChestSlotsFromBitmap(Bitmap bitmap, int rows = 4, int cols = 5, IEnumerable<Item>? candidateItems = null)
        {
            var results = new List<ChestSlotResult>();
            if (rows <= 0 || cols <= 0 || bitmap.Width <= 10 || bitmap.Height <= 10) return results;

            var itemsList = (candidateItems != null && candidateItems.Any())
                ? candidateItems.ToList()
                : ItemsRegistry.GetDefaultItems();

            double cellW = (double)bitmap.Width / cols;
            double cellH = (double)bitmap.Height / rows;

            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    int startX = (int)Math.Round(c * cellW);
                    int startY = (int)Math.Round(r * cellH);
                    int endX = (int)Math.Round((c + 1) * cellW);
                    int endY = (int)Math.Round((r + 1) * cellH);

                    int slotW = Math.Max(1, Math.Min(endX, bitmap.Width) - startX);
                    int slotH = Math.Max(1, Math.Min(endY, bitmap.Height) - startY);

                    var slotRect = new Rectangle(startX, startY, slotW, slotH);
                    using var slotBmp = bitmap.Clone(slotRect, bitmap.PixelFormat);

                    var slotResult = AnalyzeSingleSlot(slotBmp, r, c, itemsList);

                    if (slotResult.HasItem)
                    {
                        slotResult.Quantity = TryReadQuantity(slotBmp);
                    }

                    results.Add(slotResult);
                }
            }

            return results;
        }

        public ChestSlotResult ScanSingleSlotFromBitmap(Bitmap slotBitmap, int row, int col, IEnumerable<Item>? candidateItems = null)
        {
            if (slotBitmap == null || slotBitmap.Width <= 4 || slotBitmap.Height <= 4)
                return new ChestSlotResult { Row = row, Col = col, HasItem = false, Item = null, Quantity = 0 };

            var itemsList = (candidateItems != null && candidateItems.Any())
                ? candidateItems.ToList()
                : ItemsRegistry.GetDefaultItems();

            var slotResult = AnalyzeSingleSlot(slotBitmap, row, col, itemsList);
            if (slotResult.HasItem)
            {
                slotResult.Quantity = TryReadQuantity(slotBitmap);
            }
            return slotResult;
        }

        private static void LogTop15SlotColors(List<Color> slotPixels, int row, int col)
        {
            // 1. LẤY RA TOP 15 MÀU XUẤT HIỆN NHIỀU NHẤT TRONG SLOT
            var slotTopColorsWithCount = slotPixels
                .GroupBy(c => c)
                .OrderByDescending(g => g.Count())
                .Take(15)
                .Select(g => new { Color = g.Key, Hex = ColorTranslator.ToHtml(g.Key), Count = g.Count() })
                .ToList();

            // Log Top 15 Colors (Giữ nguyên 100%)
            Debug.WriteLine($"--- [Slot ({row + 1}x{col + 1})] TOP 15 COLORS ---");
            foreach (var colorItem in slotTopColorsWithCount)
            {
                Debug.WriteLine($"  - Hex: {colorItem.Hex} | RGB: ({colorItem.Color.R}, {colorItem.Color.G}, {colorItem.Color.B}) | Total: {colorItem.Color.R + colorItem.Color.G + colorItem.Color.B}");
            }
            Debug.WriteLine("------------------------------------------");
        }

        private ChestSlotResult AnalyzeSingleSlot(Bitmap slotBmp, int row, int col, List<Item> candidateItems)
        {
            var result = new ChestSlotResult { Row = row, Col = col, HasItem = false, Item = null, Quantity = 0 };

            int w = slotBmp.Width;
            int h = slotBmp.Height;

            int insetX = (int)(w * 0.15);
            int insetY = (int)(h * 0.15);
            int innerW = Math.Max(1, w - insetX * 2);
            int innerH = Math.Max(1, h - insetY * 2);

            int qtyStartX = (int)(w * 0.55);
            int qtyStartY = (int)(h * 0.55);

            BitmapData data = slotBmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            byte[] bytes = new byte[Math.Abs(data.Stride) * h];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            slotBmp.UnlockBits(data);

            var slotPixels = new List<Color>();

            for (int y = insetY; y < insetY + innerH; y++)
            {
                int rowOffset = y * data.Stride;
                for (int x = insetX; x < insetX + innerW; x++)
                {
                    if (x >= qtyStartX && y >= qtyStartY) continue;

                    int px = rowOffset + (x * 4);
                    byte b = bytes[px];
                    byte g = bytes[px + 1];
                    byte r = bytes[px + 2];

                    Color pxColor = Color.FromArgb(r, g, b);

                    if (!IsStrictChestBackground(pxColor))
                    {
                        slotPixels.Add(pxColor);
                    }
                }
            }

            bool hasLeftDurabilityBar = HasLeftDurabilityBar(bytes, data.Stride, w, h);
            bool hasRealItemContent = HasRealItemVisualContent(bytes, data.Stride, w, h);
            if (slotPixels.Any())
            {
                // Tạm tắt log màu Top 15 để tối ưu tốc độ quét (bỏ comment dòng dưới khi cần lấy bảng màu mới)
                // LogTop15SlotColors(slotPixels, row, col);

                Item? bestItem = null;
                double maxMatchedScore = 0.0;
                Item? unknownItem = null;

                foreach (var item in candidateItems)
                {
                    if (item.Name == ItemName.Unknown)
                    {
                        unknownItem = item;
                        continue;
                    }

                    double currentMatchedScore = CalculateSlotScore(slotPixels, item);

                    if (currentMatchedScore <= 0)
                    {
                        continue;
                    }

                    if (currentMatchedScore > maxMatchedScore)
                    {
                        maxMatchedScore = currentMatchedScore;
                        bestItem = item;
                    }
                }

                // Any item with a left-edge durability bar (worn armor/weapons) that is NOT a Tool -> force to Unknown (disabled/remove)
                if (hasLeftDurabilityBar && hasRealItemContent && (bestItem == null || bestItem.Type != ItemType.Tool))
                {
                    result.HasItem = true;
                    result.Item = unknownItem ?? new Item { Name = ItemName.Unknown, Type = ItemType.Unknown, DisplayName = "Unknown", EnabledByDefault = false };
                    Debug.WriteLine($"[Slot ({row + 1}x{col + 1})] Durability bar detected -> forced Unknown (was: {bestItem?.DisplayName ?? "none"})");
                }
                else if (bestItem != null && maxMatchedScore >= 500.0)
                {
                    result.HasItem = true;
                    result.Item = bestItem;
                    Debug.WriteLine($"[Slot ({row + 1}x{col + 1})] Selected: {bestItem.DisplayName} | Score: {maxMatchedScore:F1}");
                }
                else if (unknownItem != null && hasRealItemContent)
                {
                    double unknownScore = CalculateSlotScore(slotPixels, unknownItem);
                    if (unknownScore >= 500.0)
                    {
                        result.HasItem = true;
                        result.Item = unknownItem;
                        Debug.WriteLine($"[Slot ({row + 1}x{col + 1})] Selected: {unknownItem.DisplayName} (Fallback) | Score: {unknownScore:F1}");
                    }
                }
            }
            else
            {
                Debug.WriteLine("Not Found Item " + slotPixels.Count + "Count");
            }

            return result;
        }

        /// <summary>
        /// Detects the vertical durability bar on the left edge (x: 2%..16%, y: 8%..92%) of worn/damaged equipment slots
        /// (boots, quilted shirts, trousers, helmets, weapons). Stackable resources/consumables/specials NEVER have this bar.
        /// </summary>
        /// <summary>
        /// Verifies that the strict interior core of a slot (20%..80%, excluding bottom-right quantity corner)
        /// actually contains a drawn item icon (sharp local edges + dark ink outline / vivid chroma / bright highlight),
        /// rejecting empty active slots (RGB ~39..46), empty locked/inactive slots (RGB ~49..76), and smooth selection glows.
        /// </summary>
        public static bool HasRealItemVisualContent(byte[] bytes, int stride, int w, int h)
        {
            if (w < 20 || h < 20) return false;

            int xStart = Math.Max(1, (int)(w * 0.20));
            int xEnd = Math.Min(w - 2, (int)(w * 0.80));
            int yStart = Math.Max(1, (int)(h * 0.20));
            int yEnd = Math.Min(h - 2, (int)(h * 0.80));
            int qtyStartX = (int)(w * 0.58);
            int qtyStartY = (int)(h * 0.58);

            int darkOutline = 0;
            int vividChroma = 0;
            int brightHighlight = 0;
            int strongEdges = 0;
            int nonNeutralBg = 0;

            for (int y = yStart; y < yEnd; y++)
            {
                int rowOffset = y * stride;
                int nextRowOffset = (y + 1) * stride;
                for (int x = xStart; x < xEnd; x++)
                {
                    if (x >= qtyStartX && y >= qtyStartY) continue;

                    int px = rowOffset + (x * 4);
                    byte b = bytes[px];
                    byte g = bytes[px + 1];
                    byte r = bytes[px + 2];

                    int maxC = Math.Max(r, Math.Max(g, b));
                    int minC = Math.Min(r, Math.Min(g, b));
                    int diff = maxC - minC;

                    // Reject neutral empty/locked slot gray background (RGB 32..76, low chroma)
                    bool isNeutralSlotBg = (minC >= 32 && maxC <= 76 && diff <= 10);
                    if (!isNeutralSlotBg)
                    {
                        nonNeutralBg++;
                    }

                    // Grim Soul icons have crisp dark ink outlines (RGB <= 24)
                    if (maxC <= 24) darkOutline++;
                    if (diff >= 18 && maxC >= 45) vividChroma++;
                    if (maxC >= 100) brightHighlight++;

                    // Measure sharp local icon edge contrast (empty/locked/glowing slots have ~0 sharp interior edges)
                    int pxR = rowOffset + ((x + 1) * 4);
                    int pxD = nextRowOffset + (x * 4);
                    int luma = (r + g + b) / 3;
                    int lumaR = (bytes[pxR + 2] + bytes[pxR + 1] + bytes[pxR]) / 3;
                    int lumaD = (bytes[pxD + 2] + bytes[pxD + 1] + bytes[pxD]) / 3;
                    if (Math.Abs(luma - lumaR) + Math.Abs(luma - lumaD) >= 22)
                    {
                        strongEdges++;
                    }
                }
            }

            return strongEdges >= 45
                && nonNeutralBg >= 120
                && (darkOutline >= 25 || vividChroma >= 45 || brightHighlight >= 60);
        }

        public static bool HasLeftDurabilityBar(byte[] bytes, int stride, int w, int h)
        {
            if (w < 24 || h < 24) return false;

            int xStart = Math.Max(1, (int)(w * 0.02));
            int xEnd = Math.Min(w - 2, (int)(w * 0.16));
            int yStart = Math.Max(2, (int)(h * 0.08));
            int yEnd = Math.Min(h - 2, (int)(h * 0.92));
            int spanH = Math.Max(1, yEnd - yStart);
            int minTotalRows = (int)(spanH * 0.72);
            int minLongestRun = (int)(spanH * 0.65);
            int minFillRows = Math.Max(4, (int)(spanH * 0.05));

            int consecutiveBarCols = 0;

            for (int x = xStart; x <= xEnd; x++)
            {
                int trackRows = 0;
                int fillRows = 0;
                int longestRun = 0;
                int currentRun = 0;

                for (int y = yStart; y < yEnd; y++)
                {
                    int px = y * stride + (x * 4);
                    byte b = bytes[px];
                    byte g = bytes[px + 1];
                    byte r = bytes[px + 2];

                    int maxDiff = Math.Max(Math.Abs(r - g), Math.Max(Math.Abs(g - b), Math.Abs(r - b)));

                    // Empty gray durability track (normal RGB ~73..75 or warm-tinted ~110..155 when slot is selected)
                    bool isGrayTrack = r >= 65 && r <= 165 && g >= 65 && g <= 165 && b >= 58 && b <= 160 && maxDiff <= 24 && r >= b - 5;
                    // Filled durability bar (red/coral low, orange/yellow mid, green high)
                    bool isRedFill = r >= 155 && (r - g) >= 45 && (r - b) >= 55 && b <= 125;
                    bool isYellowFill = r >= 155 && g >= 105 && b <= 95 && (r - b) >= 65;
                    bool isGreenFill = g >= 115 && (g - r) >= 20 && (g - b) >= 25;

                    if (isGrayTrack)
                    {
                        trackRows++;
                        currentRun++;
                        if (currentRun > longestRun) longestRun = currentRun;
                    }
                    else if (isRedFill || isYellowFill || isGreenFill)
                    {
                        fillRows++;
                        currentRun++;
                        if (currentRun > longestRun) longestRun = currentRun;
                    }
                    else
                    {
                        currentRun = 0;
                    }
                }

                bool colIsBar = (trackRows + fillRows) >= minTotalRows
                             && longestRun >= minLongestRun
                             && fillRows >= minFillRows;

                if (colIsBar)
                {
                    consecutiveBarCols++;
                    if (consecutiveBarCols >= 2)
                        return true;
                }
                else
                {
                    consecutiveBarCols = 0;
                }
            }

            return false;
        }

        private int TryReadQuantity(Bitmap slotBmp)
        {
            if (_tesseractDetector == null || !_tesseractDetector.IsAvailable)
                return 1;

            try
            {
                int w = slotBmp.Width;
                int h = slotBmp.Height;

                int cropX = (int)(w * 0.58);
                int cropY = (int)(h * 0.58);
                int cropW = w - cropX;
                int cropH = h - cropY;

                var cropRect = new Rectangle(cropX, cropY, cropW, cropH);
                using var numBmp = slotBmp.Clone(cropRect, slotBmp.PixelFormat);

                using var processedBmp = PreprocessQuantityForOcr(numBmp);

                string text = _tesseractDetector.RecognizeText(processedBmp).Trim();
                if (!string.IsNullOrEmpty(text))
                {
                    string digits = new string(text.Where(char.IsDigit).ToArray());
                    if (int.TryParse(digits, out int qty) && qty >= 1 && qty <= 999)
                    {
                        return qty;
                    }
                }
            }
            catch
            {
                // Fallback nếu không đọc được
            }

            return 1;
        }

        private static Bitmap PreprocessQuantityForOcr(Bitmap src)
        {
            int w = src.Width * 3;
            int h = src.Height * 3;

            var dst = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(src, 0, 0, w, h);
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

                    bool isWhiteDigit = (r >= 170 && g >= 170 && b >= 170);

                    if (isWhiteDigit)
                    {
                        bytes[px] = 0;
                        bytes[px + 1] = 0;
                        bytes[px + 2] = 0;
                    }
                    else
                    {
                        bytes[px] = 255;
                        bytes[px + 1] = 255;
                        bytes[px + 2] = 255;
                    }
                }
            }

            Marshal.Copy(bytes, 0, data.Scan0, bytes.Length);
            dst.UnlockBits(data);

            return dst;
        }

        private static double CalculateSlotScore(List<Color> slotPixels, Item item)
        {
            if (slotPixels == null || slotPixels.Count < 80) return 0.0;

            // 1. Náº¿u item cÃ³ hÃ m Ä‘Ã¡nh giÃ¡ Ä‘áº·c trÆ°ng riÃªng
            if (item.CustomEvaluator != null)
            {
                return item.CustomEvaluator(slotPixels);
            }

            // 2. Fallback so khá»›p theo danh sÃ¡ch Colors chuáº©n
            if (item.Colors != null && item.Colors.Count > 0)
            {
                double matched = 0.0;
                foreach (var px in slotPixels)
                {
                    if (item.Colors.Any(c => CalculateColorDistance(px, c) <= item.ColorTolerance))
                    {
                        matched++;
                    }
                }
                return matched;
            }

            return 0.0;
        }

        public static bool IsStrictChestBackground(Color c)
        {
            // Ná»n rÆ°Æ¡ng lÃ  mÃ u xÃ¡m trung tÃ­nh (RGB tá»« 40 Ä‘áº¿n 46, vÃ  Ä‘á»™ lá»‡ch giá»¯a cÃ¡c kÃªnh <= 2)
            if (c.R >= 40 && c.R <= 46 &&
                Math.Abs(c.R - c.G) <= 2 &&
                Math.Abs(c.G - c.B) <= 2 &&
                Math.Abs(c.R - c.B) <= 2)
            {
                return true;
            }

            // Danh sÃ¡ch cÃ¡c mÃ£ mÃ u ná»n cá»‘ Ä‘á»‹nh
            for (int i = 0; i < ChestSlotBackgroundColors.Count; i++)
            {
                var bg = ChestSlotBackgroundColors[i];
                if (c.R == bg.R && c.G == bg.G && c.B == bg.B)
                {
                    return true;
                }
            }

            return false;
        }
        public static double CalculateColorDistance(Color c1, Color c2)
        {
            int rDiff = c1.R - c2.R;
            int gDiff = c1.G - c2.G;
            int bDiff = c1.B - c2.B;
            return Math.Sqrt(rDiff * rDiff + gDiff * gDiff + bDiff * bDiff);
        }
    }
}
