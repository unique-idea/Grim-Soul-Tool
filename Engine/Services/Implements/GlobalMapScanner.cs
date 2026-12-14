using Engine.Helpers;
using Engine.Models;
using Engine.Services.Interfaces;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;

namespace Engine.Services.Implements
{
    /// <summary>
    /// Detects Global Map travel markers (Skull-1, Skull-2, Stronghold/Home) and the "Enter" button
    /// inside Main Region (MR).
    /// </summary>
    public class GlobalMapScanner : IGlobalMapScanner
    {
        private readonly ITextScanner? _textScanner;

        public GlobalMapScanner(ITextScanner? textScanner = null)
        {
            _textScanner = textScanner;
        }

        private static Bitmap? CaptureScreenRect(int x, int y, int w, int h)
        {
            if (w <= 40 || h <= 40) return null;
            try
            {
                var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(x, y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
                }
                return bmp;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[GlobalMapScanner Capture Error]: {ex.Message}");
                return null;
            }
        }

        private static (byte[] Bytes, int Stride, int Width, int Height) ExtractBytes(Bitmap bitmap)
        {
            int w = bitmap.Width;
            int h = bitmap.Height;
            BitmapData data = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            int stride = Math.Abs(data.Stride);
            byte[] bytes = new byte[stride * h];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            bitmap.UnlockBits(data);
            return (bytes, data.Stride, w, h);
        }

        // ═══════════════════════════════════════════════════════════════════
        // 1. SKULL-1 DETECTION (Pine Thicket)
        // ═══════════════════════════════════════════════════════════════════
        public List<DetectedMapLocation> FindSkull1LocationsFromScreen(int mrX, int mrY, int mrW, int mrH)
        {
            using var bmp = CaptureScreenRect(mrX, mrY, mrW, mrH);
            if (bmp == null) return new List<DetectedMapLocation>();
            return FindSkull1LocationsFromBitmap(bmp, mrX, mrY);
        }

        public List<DetectedMapLocation> FindSkull1LocationsFromBitmap(Bitmap bitmap, int screenOffsetX = 0, int screenOffsetY = 0)
        {
            var results = new List<DetectedMapLocation>();
            if (bitmap == null || bitmap.Width <= 40 || bitmap.Height <= 40)
                return results;

            var (bytes, stride, w, h) = ExtractBytes(bitmap);
            const int step = 2;

            int marginLeft = w <= 120 ? 0 : (int)(w * 0.02);
            int marginRight = w <= 120 ? w : (int)(w * 0.94);
            // Ignore top 11% HUD/Energy strip where Stone Ridge or clipped icons often sit behind the Energy bar
            int marginTop = h <= 120 ? 0 : (int)(h * 0.01);
            int marginBottom = h <= 120 ? h : (int)(h * 0.92);

            var blobs = FindConnectedBlobs(bytes, stride, w, h, step, marginLeft, marginRight, marginTop, marginBottom, 2, IsSkull1YellowPixel);

            foreach (var blob in blobs)
            {
                if (blob.BoxW < 12 || blob.BoxH < 12 || blob.BoxW > 95 || blob.BoxH > 95)
                    continue;

                double aspect = (double)blob.BoxW / blob.BoxH;
                if (aspect < 0.65 || aspect > 1.38)
                    continue;

                if (blob.Density < 0.25 || blob.CellCount < 14)
                    continue;

                double badgeScore = VerifyRingColor(bytes, stride, w, h, blob.CenterX, blob.CenterY,
                    (blob.BoxW + blob.BoxH) * 0.46, (blob.BoxW + blob.BoxH) * 0.46, IsOliveBadgePixel);

                if (badgeScore < 0.50)
                    continue;

                // Reject icons sitting directly next to a Purple Boss marker or heavily clipped at top HUD
                if (w > 120 && HasPurpleBossNearby(bytes, stride, w, h, blob.CenterX, blob.CenterY, (int)(blob.BoxH * 3.5)))
                    continue;

                // Distinguish Pine Thicket (warm brown pine trees below) vs Stone Ridge (blue-gray rocks below)
                bool hasPineTrees = w > 120 && HasBrownPineTreesBelow(bytes, stride, w, h, blob.CenterX, blob.CenterY, blob.BoxW, blob.BoxH);
                bool hasGrayRocks = w > 120 && HasGrayRocksBelow(bytes, stride, w, h, blob.CenterX, blob.CenterY, blob.BoxW, blob.BoxH);
                double terrainAdjust = (hasPineTrees ? 0.20 : 0.0) - (hasGrayRocks && !hasPineTrees ? 0.25 : 0.0);
                double hudPenalty = (h > 200 && blob.CenterY < h * 0.12) ? -0.15 : 0.0;

                double aspectScore = Math.Max(0.0, 1.0 - Math.Abs(aspect - 0.96) / 0.50);
                double confidence = Math.Clamp(badgeScore * 0.60 + aspectScore * 0.22 + terrainAdjust + hudPenalty, 0.0, 1.0);

                results.Add(new DetectedMapLocation
                {
                    RelativeX = blob.CenterX,
                    RelativeY = blob.CenterY,
                    ScreenX = screenOffsetX + blob.CenterX,
                    ScreenY = screenOffsetY + blob.CenterY,
                    Width = blob.BoxW,
                    Height = blob.BoxH,
                    SkullLevel = 1,
                    Confidence = Math.Round(confidence, 3)
                });
            }

            return results.OrderByDescending(r => r.Confidence).ToList();
        }

        // ═══════════════════════════════════════════════════════════════════
        // 2. SKULL-2 DETECTION (Pine Grove)
        // ═══════════════════════════════════════════════════════════════════
        public List<DetectedMapLocation> FindSkull2LocationsFromScreen(int mrX, int mrY, int mrW, int mrH)
        {
            using var bmp = CaptureScreenRect(mrX, mrY, mrW, mrH);
            if (bmp == null) return new List<DetectedMapLocation>();
            return FindSkull2LocationsFromBitmap(bmp, mrX, mrY);
        }

        public List<DetectedMapLocation> FindSkull2LocationsFromBitmap(Bitmap bitmap, int screenOffsetX = 0, int screenOffsetY = 0)
        {
            var results = new List<DetectedMapLocation>();
            if (bitmap == null || bitmap.Width <= 40 || bitmap.Height <= 40)
                return results;

            var (bytes, stride, w, h) = ExtractBytes(bitmap);
            const int step = 2;

            int marginLeft = w <= 120 ? 0 : (int)(w * 0.02);
            int marginRight = w <= 120 ? w : (int)(w * 0.95);
            int marginTop = h <= 120 ? 0 : (int)(h * 0.02);
            int marginBottom = h <= 120 ? h : (int)(h * 0.92);

            var blobs = FindConnectedBlobs(bytes, stride, w, h, step, marginLeft, marginRight, marginTop, marginBottom, 2, IsSkull2AmberPixel);

            foreach (var blob in blobs)
            {
                // Twin skulls side-by-side: wider horizontal bounding box (aspect ~1.35..2.55)
                if (blob.BoxW < 24 || blob.BoxH < 12 || blob.BoxW > 140 || blob.BoxH > 80)
                    continue;

                double aspect = (double)blob.BoxW / blob.BoxH;
                if (aspect < 1.28 || aspect > 2.65)
                    continue;

                if (blob.Density < 0.25 || blob.CellCount < 22)
                    continue;

                // Verify warm amber-brown octagon badge surrounding the twin skulls
                double radX = blob.BoxW * 0.62;
                double radY = blob.BoxH * 1.02;
                double badgeScore = VerifyRingColor(bytes, stride, w, h, blob.CenterX, blob.CenterY, radX, radY, IsAmberBadgePixel);

                if (badgeScore < 0.45)
                    continue;

                double aspectScore = Math.Max(0.0, 1.0 - Math.Abs(aspect - 1.85) / 0.90);
                double confidence = Math.Clamp(badgeScore * 0.70 + aspectScore * 0.30, 0.0, 1.0);

                results.Add(new DetectedMapLocation
                {
                    RelativeX = blob.CenterX,
                    RelativeY = blob.CenterY,
                    ScreenX = screenOffsetX + blob.CenterX,
                    ScreenY = screenOffsetY + blob.CenterY,
                    Width = blob.BoxW,
                    Height = blob.BoxH,
                    SkullLevel = 2,
                    Confidence = Math.Round(confidence, 3)
                });
            }

            return results.OrderByDescending(r => r.Confidence).ToList();
        }

        // ═══════════════════════════════════════════════════════════════════
        // 3. HOME / STRONGHOLD DETECTION (House Icon or Scroll Icon on Stronghold)
        // ═══════════════════════════════════════════════════════════════════
        public List<DetectedMapLocation> FindHomeLocationsFromScreen(int mrX, int mrY, int mrW, int mrH)
        {
            using var bmp = CaptureScreenRect(mrX, mrY, mrW, mrH);
            if (bmp == null) return new List<DetectedMapLocation>();
            return FindHomeLocationsFromBitmap(bmp, mrX, mrY);
        }

        public List<DetectedMapLocation> FindHomeLocationsFromBitmap(Bitmap bitmap, int screenOffsetX = 0, int screenOffsetY = 0)
        {
            var results = new List<DetectedMapLocation>();
            if (bitmap == null || bitmap.Width <= 40 || bitmap.Height <= 40)
                return results;

            var (bytes, stride, w, h) = ExtractBytes(bitmap);
            const int step = 2;

            // Strategy A (Highest accuracy — works day/night, House or Quest Scroll icon, any zoom):
            // Only Stronghold has a floating bright cream-white Player Name label (e.g. "Riscenter") on the map!
            var nameBasedHomes = FindHomeByFloatingPlayerName(bitmap, bytes, stride, w, h, screenOffsetX, screenOffsetY);
            results.AddRange(nameBasedHomes);

            // Strategy B (Icon + Taupe Badge + Player Name / Stronghold Village verification):
            int marginLeft = w <= 120 ? 0 : (int)(w * 0.01);
            int marginRight = w <= 120 ? w : (int)(w * 0.85);
            int marginTop = h <= 120 ? 0 : (int)(h * 0.03);
            int marginBottom = h <= 120 ? h : (int)(h * 0.88);

            var blobs = FindConnectedBlobs(bytes, stride, w, h, step, marginLeft, marginRight, marginTop, marginBottom, 2, IsHomeCreamIconPixel);

            foreach (var blob in blobs)
            {
                if (blob.BoxW < 18 || blob.BoxH < 18 || blob.BoxW > 125 || blob.BoxH > 125)
                    continue;

                double aspect = (double)blob.BoxW / blob.BoxH;
                if (aspect < 0.55 || aspect > 1.55)
                    continue;

                if (blob.Density < 0.28 || blob.CellCount < 20)
                    continue;

                // Verify dark taupe-brown octagon badge surrounding the cream house/scroll icon
                double rad = (blob.BoxW + blob.BoxH) * 0.44;
                double badgeScore = VerifyRingColor(bytes, stride, w, h, blob.CenterX, blob.CenterY, rad, rad, IsHomeTaupeBadgePixel);

                if (badgeScore < 0.32)
                    continue;

                // Reject Boss statues / Purple event icons (never Stronghold!)
                if (w > 120 && HasPurpleBossNearby(bytes, stride, w, h, blob.CenterX, blob.CenterY, (int)(blob.BoxH * 2.4)))
                    continue;

                // Stronghold sits directly above its olive/yellow-green village AND uniquely has the Player Name text label above its icon!
                string detectedName = string.Empty;
                bool hasPlayerName = w > 120 && HasPlayerNameTextAbove(bitmap, bytes, stride, w, h, blob.CenterX, blob.CenterY, blob.BoxW, blob.BoxH, out detectedName);
                bool hasVillage = HasStrongholdVillageBelow(bytes, stride, w, h, blob.CenterX, blob.CenterY, blob.BoxW, blob.BoxH);

                // Reject candidates that have NEITHER a player name label above NOR a Stronghold village below (e.g. Merchant Tent, Quest Ruin)
                if (w > 120 && !hasPlayerName && !hasVillage)
                    continue;

                // Skip if already found very close by Strategy A
                if (results.Any(existing => Math.Abs(existing.RelativeX - blob.CenterX) < 55 && Math.Abs(existing.RelativeY - blob.CenterY) < 65))
                    continue;

                double nameBonus = hasPlayerName ? 0.50 : 0.0;
                double villageBonus = hasVillage ? 0.25 : 0.0;
                double westBonus = (w > 120 && blob.CenterX < w * 0.65) ? 0.05 : 0.0;
                double aspectScore = Math.Max(0.0, 1.0 - Math.Abs(aspect - 1.0) / 0.65);
                double confidence = Math.Clamp(badgeScore * 0.25 + aspectScore * 0.10 + nameBonus + villageBonus + westBonus, 0.0, 1.0);

                if (hasPlayerName)
                {
                    Debug.WriteLine($"[GlobalMapScanner Home] Player name text detected above ({blob.CenterX},{blob.CenterY}): \"{detectedName}\" (conf={confidence:P0})");
                }

                results.Add(new DetectedMapLocation
                {
                    RelativeX = blob.CenterX,
                    RelativeY = blob.CenterY,
                    ScreenX = screenOffsetX + blob.CenterX,
                    ScreenY = screenOffsetY + blob.CenterY,
                    Width = blob.BoxW,
                    Height = blob.BoxH,
                    SkullLevel = 0,
                    Confidence = Math.Round(confidence, 3)
                });
            }

            return results.OrderByDescending(r => r.Confidence).ToList();
        }

        // ═══════════════════════════════════════════════════════════════════
        // 4. PLAYER KNIGHT PIN & "ENTER" BUTTON DETECTION
        // ═══════════════════════════════════════════════════════════════════
        public DetectedMapLocation? FindPlayerPinFromBitmap(Bitmap bitmap, int screenOffsetX = 0, int screenOffsetY = 0)
        {
            if (bitmap == null || bitmap.Width <= 40 || bitmap.Height <= 40)
                return null;

            var (bytes, stride, w, h) = ExtractBytes(bitmap);
            var pin = FindPlayerKnightPin(bytes, stride, w, h);
            if (pin == null) return null;

            pin.ScreenX = screenOffsetX + pin.RelativeX;
            pin.ScreenY = screenOffsetY + pin.RelativeY;
            return pin;
        }

        public DetectedMapLocation? FindEnterButtonFromScreen(int mrX, int mrY, int mrW, int mrH)
        {
            using var bmp = CaptureScreenRect(mrX, mrY, mrW, mrH);
            if (bmp == null) return null;
            return FindEnterButtonFromBitmap(bmp, mrX, mrY);
        }

        public DetectedMapLocation? FindEnterButtonFromBitmap(Bitmap bitmap, int screenOffsetX = 0, int screenOffsetY = 0)
        {
            if (bitmap == null || bitmap.Width <= 40 || bitmap.Height <= 40)
                return null;

            var (bytes, stride, w, h) = ExtractBytes(bitmap);

            // Primary method (fast & scale-invariant): locate the unique sage-green Player Knight Pin
            // and click directly below it (+1.45 * pinHeight = dead center of the "Enter" button).
            var knightPin = FindPlayerKnightPin(bytes, stride, w, h);
            if (knightPin != null)
            {
                int enterRelX = Math.Clamp(knightPin.RelativeX, 5, w - 5);
                int enterRelY = Math.Clamp(knightPin.RelativeY + (int)Math.Round(knightPin.Height * 1.45), 5, h - 5);

                Debug.WriteLine($"[GlobalMapScanner Enter via PlayerPin] Pin=({knightPin.RelativeX},{knightPin.RelativeY}) {knightPin.Width}x{knightPin.Height} -> Enter=({enterRelX},{enterRelY})");

                return new DetectedMapLocation
                {
                    RelativeX = enterRelX,
                    RelativeY = enterRelY,
                    ScreenX = screenOffsetX + enterRelX,
                    ScreenY = screenOffsetY + enterRelY,
                    Width = (int)Math.Round(knightPin.Width * 2.1),
                    Height = (int)Math.Round(knightPin.Height * 0.85),
                    SkullLevel = -1,
                    Confidence = Math.Round(Math.Clamp(knightPin.Confidence, 0.85, 1.0), 3)
                };
            }

            // Fallback method if Player Knight Pin is obscured/off-screen: scan tan-beige button blobs + OCR "ENTER"
            const int step = 2;
            int mL = (int)(w * 0.01);
            int mR = (int)(w * 0.99);
            int mT = (int)(h * 0.08);
            int mB = (int)(h * 0.98);

            var candidates = FindConnectedBlobs(bytes, stride, w, h, step, mL, mR, mT, mB, 3, IsEnterButtonFillPixel)
                .Where(b =>
                {
                    if (b.BoxW < 75 || b.BoxW > 340 || b.BoxH < 24 || b.BoxH > 115) return false;
                    double asp = (double)b.BoxW / b.BoxH;
                    if (asp < 1.55 || asp > 5.0) return false;
                    return b.Density >= 0.35;
                })
                .Select(b =>
                {
                    double idealAsp = 1.0 - Math.Min(1.0, Math.Abs(((double)b.BoxW / b.BoxH) - 2.65) / 2.0);
                    return (Blob: b, Priority: 0.5 + idealAsp * 0.15);
                })
                .OrderByDescending(x => x.Priority)
                .Take(6)
                .ToList();

            foreach (var item in candidates)
            {
                var b = item.Blob;
                int insetX = Math.Max(4, (int)(b.BoxW * 0.14));
                int insetY = Math.Max(3, (int)(b.BoxH * 0.16));
                int cropX = Math.Clamp(b.MinX + insetX, 0, Math.Max(0, w - 10));
                int cropY = Math.Clamp(b.MinY + insetY, 0, Math.Max(0, h - 10));
                int cropW = Math.Min(w - cropX, Math.Max(10, b.BoxW - insetX * 2));
                int cropH = Math.Min(h - cropY, Math.Max(10, b.BoxH - insetY * 2));

                if (_textScanner != null && cropW > 10 && cropH > 10)
                {
                    using var crop = bitmap.Clone(new Rectangle(cropX, cropY, cropW, cropH), bitmap.PixelFormat);
                    string ocrText = _textScanner.ScanTextFromBitmap(crop);
                    double sim = TextMatcher.CalculateSimilarity(ocrText, "ENTER");
                    if (sim >= 0.58)
                    {
                        return new DetectedMapLocation
                        {
                            RelativeX = b.CenterX,
                            RelativeY = b.CenterY,
                            ScreenX = screenOffsetX + b.CenterX,
                            ScreenY = screenOffsetY + b.CenterY,
                            Width = b.BoxW,
                            Height = b.BoxH,
                            SkullLevel = -1,
                            Confidence = Math.Round(sim, 3)
                        };
                    }
                }
            }

            return null;
        }

        private static DetectedMapLocation? FindPlayerKnightPin(byte[] bytes, int stride, int w, int h)
        {
            const int step = 2;
            // Exclude right-edge NEWS HUD ribbon (x > 94.5%) and bottom HUD bar (y > 88%); allow left edge (x=0) for Stronghold
            var blobs = FindConnectedBlobs(bytes, stride, w, h, step,
                0, (int)(w * 0.945), (int)(h * 0.04), (int)(h * 0.88), 2, IsPlayerKnightGreenPixel);

            BlobInfo? best = null;
            double bestScore = 0;

            foreach (var b in blobs)
            {
                if (b.BoxW < 24 || b.BoxH < 24 || b.BoxW > 130 || b.BoxH > 140) continue;
                double asp = (double)b.BoxW / b.BoxH;
                if (asp < 0.60 || asp > 1.30) continue;
                if (b.Density < 0.22 || b.CellCount < 35) continue;

                // Knight pin octagon with pointer consistently has aspect ~0.83 (width/height)
                double aspScore = 1.0 - Math.Min(1.0, Math.Abs(asp - 0.84) / 0.45);
                double sizeScore = Math.Min(1.0, b.CellCount / 220.0);
                double score = aspScore * 0.55 + b.Density * 0.25 + sizeScore * 0.20;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = b;
                }
            }

            if (best == null) return null;

            return new DetectedMapLocation
            {
                RelativeX = best.CenterX,
                RelativeY = best.CenterY,
                Width = best.BoxW,
                Height = best.BoxH,
                Confidence = bestScore
            };
        }

        // ═══════════════════════════════════════════════════════════════════
        // 5. TRAVEL POPUP "RUN" & "WALK" BUTTON DETECTION (3-btn or 4-btn layout)
        // ═══════════════════════════════════════════════════════════════════
        public (DetectedMapLocation? RunButton, DetectedMapLocation? WalkButton) FindTravelButtonsFromScreen(int mrX, int mrY, int mrW, int mrH)
        {
            using var bmp = CaptureScreenRect(mrX, mrY, mrW, mrH);
            if (bmp == null) return (null, null);
            return FindTravelButtonsFromBitmap(bmp, mrX, mrY);
        }

        public (DetectedMapLocation? RunButton, DetectedMapLocation? WalkButton) FindTravelButtonsFromBitmap(Bitmap bitmap, int screenOffsetX = 0, int screenOffsetY = 0)
        {
            if (bitmap == null || bitmap.Width <= 40 || bitmap.Height <= 40)
                return (null, null);

            var (bytes, stride, w, h) = ExtractBytes(bitmap);
            const int step = 2;

            // Travel buttons appear in the bottom 44% of Main Region (handles tall popups, short Stronghold popup, and cropped regions)
            int mT = (int)(h * 0.56);
            int mB = (int)(h * 0.99);

            // Resolution-independent button size bounds (works across 720p, 1080p, 125%-150% DPI scaling, and cropped screenshots)
            int minBtnW = Math.Max(65, (int)(w * 0.10));
            int maxBtnW = Math.Max(420, (int)(w * 0.36));
            int minBtnH = Math.Max(20, (int)(h * 0.045));
            int maxBtnH = Math.Max(120, (int)(h * 0.18));

            var orangeBlobs = FindConnectedBlobs(bytes, stride, w, h, step, 0, w, mT, mB, 3, IsRunButtonOrangePixel);

            BlobInfo? bestRun = null;
            double bestRunScore = 0.0;

            foreach (var b in orangeBlobs)
            {
                if (b.BoxW < minBtnW || b.BoxW > maxBtnW || b.BoxH < minBtnH || b.BoxH > maxBtnH) continue;
                double asp = (double)b.BoxW / b.BoxH;
                if (asp < 1.80 || asp > 5.50) continue;
                if (b.Density < 0.30 || b.CellCount < 100) continue;

                // RUN button consistently has aspect ratio ~3.85 (width/height) and high solid orange density
                double aspScore = 1.0 - Math.Min(1.0, Math.Abs(asp - 3.85) / 2.20);
                double score = aspScore * 0.55 + Math.Min(1.0, b.Density) * 0.45;
                if (score > bestRunScore)
                {
                    bestRunScore = score;
                    bestRun = b;
                }
            }

            DetectedMapLocation? runBtn = null;
            DetectedMapLocation? walkBtn = null;

            if (bestRun != null)
            {
                runBtn = new DetectedMapLocation
                {
                    RelativeX = bestRun.CenterX,
                    RelativeY = bestRun.CenterY,
                    ScreenX = screenOffsetX + bestRun.CenterX,
                    ScreenY = screenOffsetY + bestRun.CenterY,
                    Width = bestRun.BoxW,
                    Height = bestRun.BoxH,
                    SkullLevel = -2,
                    Confidence = Math.Round(Math.Clamp(bestRunScore, 0.0, 1.0), 3)
                };

                // WALK button is ALWAYS the identical-sized beige button immediately to the right of RUN
                int walkRelX = bestRun.CenterX + (int)Math.Round(bestRun.BoxW * 1.09);
                int walkRelY = bestRun.CenterY;

                if (walkRelX >= 5 && walkRelX < w - 5)
                {
                    walkBtn = new DetectedMapLocation
                    {
                        RelativeX = walkRelX,
                        RelativeY = walkRelY,
                        ScreenX = screenOffsetX + walkRelX,
                        ScreenY = screenOffsetY + walkRelY,
                        Width = bestRun.BoxW,
                        Height = bestRun.BoxH,
                        SkullLevel = -3,
                        Confidence = runBtn.Confidence
                    };
                }

                Debug.WriteLine($"[GlobalMapScanner TravelButtons] RUN=({runBtn.RelativeX},{runBtn.RelativeY}) {runBtn.Width}x{runBtn.Height} | WALK={(walkBtn != null ? $"({walkBtn.RelativeX},{walkBtn.RelativeY})" : "null")}");
                return (runBtn, walkBtn);
            }

            // Fallback: if orange RUN button wasn't found (e.g. insufficient energy / dimmed), scan for beige WALK button + OCR
            if (_textScanner != null)
            {
                var beigeBlobs = FindConnectedBlobs(bytes, stride, w, h, step, 0, w, mT, mB, 3, IsEnterButtonFillPixel)
                    .Where(b => b.BoxW >= minBtnW && b.BoxW <= maxBtnW && b.BoxH >= minBtnH && b.BoxH <= maxBtnH)
                    .Where(b =>
                    {
                        double asp = (double)b.BoxW / b.BoxH;
                        return asp >= 1.9 && asp <= 5.5 && b.Density >= 0.30;
                    })
                    .OrderByDescending(b => b.CenterX) // WALK is always the rightmost button
                    .Take(4)
                    .ToList();

                foreach (var b in beigeBlobs)
                {
                    int insetX = Math.Max(4, (int)(b.BoxW * 0.12));
                    int insetY = Math.Max(3, (int)(b.BoxH * 0.14));
                    int cropX = Math.Clamp(b.MinX + insetX, 0, Math.Max(0, w - 10));
                    int cropY = Math.Clamp(b.MinY + insetY, 0, Math.Max(0, h - 10));
                    int cropW = Math.Min(w - cropX, Math.Max(10, b.BoxW - insetX * 2));
                    int cropH = Math.Min(h - cropY, Math.Max(10, b.BoxH - insetY * 2));

                    using var crop = bitmap.Clone(new Rectangle(cropX, cropY, cropW, cropH), bitmap.PixelFormat);
                    string ocr = _textScanner.ScanTextFromBitmap(crop);
                    double walkSim = TextMatcher.CalculateSimilarity(ocr, "WALK");
                    if (walkSim >= 0.60)
                    {
                        walkBtn = new DetectedMapLocation
                        {
                            RelativeX = b.CenterX,
                            RelativeY = b.CenterY,
                            ScreenX = screenOffsetX + b.CenterX,
                            ScreenY = screenOffsetY + b.CenterY,
                            Width = b.BoxW,
                            Height = b.BoxH,
                            SkullLevel = -3,
                            Confidence = Math.Round(walkSim, 3)
                        };

                        // Derive RUN button immediately to the left of WALK
                        int runRelX = b.CenterX - (int)Math.Round(b.BoxW * 1.09);
                        if (runRelX >= 5 && runRelX < w - 5)
                        {
                            runBtn = new DetectedMapLocation
                            {
                                RelativeX = runRelX,
                                RelativeY = b.CenterY,
                                ScreenX = screenOffsetX + runRelX,
                                ScreenY = screenOffsetY + b.CenterY,
                                Width = b.BoxW,
                                Height = b.BoxH,
                                SkullLevel = -2,
                                Confidence = walkBtn.Confidence
                            };
                        }
                        break;
                    }
                }
            }

            return (runBtn, walkBtn);
        }

        // ═══════════════════════════════════════════════════════════════════
        // 6. TRAVEL POPUP FRAME, TITLE OCR & CLOSE BUTTON DETECTION
        // ═══════════════════════════════════════════════════════════════════
        public string ReadTravelPopupTitleFromScreen(int mrX, int mrY, int mrW, int mrH)
        {
            using var bmp = CaptureScreenRect(mrX, mrY, mrW, mrH);
            if (bmp == null) return string.Empty;
            return ReadTravelPopupTitleFromBitmap(bmp);
        }

        public string ReadTravelPopupTitleFromBitmap(Bitmap bitmap)
        {
            if (bitmap == null || _textScanner == null || bitmap.Width <= 80 || bitmap.Height <= 80)
                return string.Empty;

            var (bytes, stride, w, h) = ExtractBytes(bitmap);

            // Strategy 1: Locate the popup's top horizontal gold border line — works for BOTH tall popups
            // (Pine Thicket / Pine Grove at y~10%) AND shorter popups (Your Stronghold at y~25%).
            var frame = FindPopupFrameBounds(bytes, stride, w, h);
            if (frame.Found)
            {
                int frameW = frame.RightX - frame.LeftX;
                int cropX = Math.Clamp(frame.LeftX + Math.Max(6, (int)(frameW * 0.015)), 0, Math.Max(0, w - 20));
                int cropY = Math.Clamp(frame.TopY + Math.Max(4, (int)(h * 0.012)), 0, Math.Max(0, h - 16));
                int cropW = Math.Min(w - cropX, Math.Max(40, (int)(frameW * 0.48)));
                int cropH = Math.Min(h - cropY, Math.Max(30, (int)(h * 0.115)));

                if (cropW > 20 && cropH > 12)
                {
                    using var crop = bitmap.Clone(new Rectangle(cropX, cropY, cropW, cropH), bitmap.PixelFormat);
                    string ocr = CleanPopupTitleOcr(_textScanner.ScanTextFromBitmap(crop));
                    if (ocr.Count(char.IsLetter) >= 3)
                        return ocr;
                }
            }

            // Strategy 2: Multi-band fallback (tall zone popup y: 8%-23%, short Stronghold popup y: 23%-38%)
            (double yStart, double yHeight)[] bands =
            {
                (0.08, 0.15),
                (0.23, 0.15)
            };

            string bestFallback = string.Empty;
            int bestLetters = 0;

            foreach (var (yStart, yHeight) in bands)
            {
                int cropX = (int)(w * 0.06);
                int cropY = (int)(h * yStart);
                int cropW = Math.Min(w - cropX, (int)(w * 0.44));
                int cropH = Math.Min(h - cropY, (int)(h * yHeight));
                if (cropW <= 20 || cropH <= 12) continue;

                using var titleCrop = bitmap.Clone(new Rectangle(cropX, cropY, cropW, cropH), bitmap.PixelFormat);
                string ocr = CleanPopupTitleOcr(_textScanner.ScanTextFromBitmap(titleCrop));
                int letters = ocr.Count(char.IsLetter);
                if (letters > bestLetters)
                {
                    bestLetters = letters;
                    bestFallback = ocr;
                }
            }

            return bestFallback;
        }

        public DetectedMapLocation? FindPopupCloseButtonFromScreen(int mrX, int mrY, int mrW, int mrH)
        {
            using var bmp = CaptureScreenRect(mrX, mrY, mrW, mrH);
            if (bmp == null) return null;
            return FindPopupCloseButtonFromBitmap(bmp, mrX, mrY);
        }

        public DetectedMapLocation? FindPopupCloseButtonFromBitmap(Bitmap bitmap, int screenOffsetX = 0, int screenOffsetY = 0)
        {
            if (bitmap == null || bitmap.Width <= 80 || bitmap.Height <= 80)
                return null;

            var (bytes, stride, w, h) = ExtractBytes(bitmap);
            var frame = FindPopupFrameBounds(bytes, stride, w, h);
            if (!frame.Found) return null;

            int frameW = frame.RightX - frame.LeftX;
            int closeRelX = Math.Clamp(frame.RightX - Math.Max(14, (int)(frameW * 0.032)), 5, w - 5);
            int closeRelY = Math.Clamp(frame.TopY + Math.Max(14, (int)(h * 0.055)), 5, h - 5);

            return new DetectedMapLocation
            {
                RelativeX = closeRelX,
                RelativeY = closeRelY,
                ScreenX = screenOffsetX + closeRelX,
                ScreenY = screenOffsetY + closeRelY,
                Width = 24,
                Height = 24,
                Confidence = 0.90
            };
        }

        private static (bool Found, int TopY, int LeftX, int RightX) FindPopupFrameBounds(byte[] bytes, int stride, int w, int h)
        {
            // Popup's outer top gold border spans ~75-85% of viewport width between y=2% and y=42%
            int minY = Math.Max(2, (int)(h * 0.02));
            int maxY = Math.Min(h - 20, (int)(h * 0.42));
            int scanLeft = (int)(w * 0.04);
            int scanRight = (int)(w * 0.96);

            int bestY = -1;
            int bestRunLen = 0;
            int bestLeftX = 0;
            int bestRightX = 0;

            for (int y = minY; y <= maxY; y++)
            {
                int rowOffset = y * stride;
                int goldCount = 0;
                int firstX = -1;
                int lastX = -1;

                // Also check adjacent y+1 row for 1-2px thin gold border
                int nextRowOffset = Math.Min(h - 1, y + 1) * stride;

                for (int x = scanLeft; x < scanRight; x += 2)
                {
                    int px1 = rowOffset + (x * 4);
                    int px2 = nextRowOffset + (x * 4);

                    bool isGold = IsPopupGoldBorderPixel(bytes[px1 + 2], bytes[px1 + 1], bytes[px1])
                               || IsPopupGoldBorderPixel(bytes[px2 + 2], bytes[px2 + 1], bytes[px2]);

                    if (isGold)
                    {
                        goldCount++;
                        if (firstX < 0) firstX = x;
                        lastX = x;
                    }
                }

                int spanW = (firstX >= 0 && lastX > firstX) ? (lastX - firstX) : 0;
                double lineFill = spanW > 0 ? (double)(goldCount * 2) / spanW : 0.0;

                // Top horizontal popup gold line covers at least 62% of width with high continuity
                if (spanW >= w * 0.62 && lineFill >= 0.62)
                {
                    bestY = y;
                    bestRunLen = spanW;
                    bestLeftX = firstX;
                    bestRightX = lastX;
                    break; // Take the TOPMOST gold border line of the popup
                }
            }

            if (bestY >= 0 && bestRunLen >= w * 0.62)
                return (true, bestY, bestLeftX, bestRightX);

            return (false, 0, 0, 0);
        }

        private static bool IsPopupGoldBorderPixel(byte r, byte g, byte b)
        {
            // Warm gold frame border of Grim Soul travel dialogs: RGB ~(135..235, 115..205, 55..150), Hue 28-58
            if (r < 128 || g < 108 || b < 45 || b > 165) return false;
            if (r - b < 32 || g - b < 18) return false;
            int rgDiff = r - g;
            if (rgDiff < 2 || rgDiff > 48) return false;

            double hue = ComputeHue(r, g, b);
            return hue >= 28.0 && hue <= 58.0;
        }

        private static string CleanPopupTitleOcr(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string cleaned = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return cleaned.Trim('_', '-', '.', '|', ':', ';', ',', ' ');
        }

        // ═══════════════════════════════════════════════════════════════════
        // 7. GLOBAL MAP EVENT POPUP DETECTION (Title top-right + [CLOSE]/[SHOW])
        // ═══════════════════════════════════════════════════════════════════
        public DetectedMapLocation? FindEventPopupCloseButtonFromScreen(int mrX, int mrY, int mrW, int mrH)
        {
            using var bmp = CaptureScreenRect(mrX, mrY, mrW, mrH);
            if (bmp == null) return null;
            return FindEventPopupCloseButtonFromBitmap(bmp, mrX, mrY);
        }

        public DetectedMapLocation? FindEventPopupCloseButtonFromBitmap(Bitmap bitmap, int screenOffsetX = 0, int screenOffsetY = 0)
        {
            if (bitmap == null || bitmap.Width <= 120 || bitmap.Height <= 100)
                return null;

            var (bytes, stride, w, h) = ExtractBytes(bitmap);

            // Fast pre-check (< 2ms): Event popups have a centered medium-width double gold border frame
            // (span ~44%-72% of MR width, topY ~15%-42%, bottomY ~55%-80%).
            // Wider Travel Popups (Your Stronghold / Pine Thicket / Pine Grove) span ~76%-88% width and are rejected immediately.
            var frame = FindEventPopupFrameBounds(bytes, stride, w, h);
            if (!frame.Found)
                return null;

            int frameW = frame.RightX - frame.LeftX;
            int frameH = frame.BottomY - frame.TopY;

            // [CLOSE] button sits bottom-left directly below the popup's bottom gold border;
            // [SHOW] button sits bottom-right directly beside it.
            int btnTopY = Math.Clamp(frame.BottomY + 2, 0, h - 16);
            int btnH = Math.Min(h - btnTopY, Math.Max(26, (int)(h * 0.125)));

            int closeLeftX = Math.Clamp(frame.LeftX + (int)(frameW * 0.12), 0, w - 20);
            int closeW = Math.Min(w - closeLeftX, Math.Max(40, (int)(frameW * 0.37)));

            int showLeftX = Math.Clamp(frame.LeftX + (int)(frameW * 0.51), 0, w - 20);
            int showW = Math.Min(w - showLeftX, Math.Max(40, (int)(frameW * 0.37)));

            double closeSim = 0.0;
            double showSim = 0.0;
            bool hasRightTitle = false;

            if (_textScanner != null && btnH >= 16)
            {
                // 1. OCR verify [CLOSE] button on bottom-left
                if (closeW >= 24)
                {
                    using var closeCrop = bitmap.Clone(new Rectangle(closeLeftX, btnTopY, closeW, btnH), bitmap.PixelFormat);
                    string closeOcr = CleanPopupTitleOcr(_textScanner.ScanTextFromBitmap(closeCrop));
                    closeSim = TextMatcher.CalculateSimilarity(closeOcr, "CLOSE");
                }

                // 2. OCR verify [SHOW] button on bottom-right (if CLOSE wasn't already super confident)
                if (closeSim < 0.75 && showW >= 24)
                {
                    using var showCrop = bitmap.Clone(new Rectangle(showLeftX, btnTopY, showW, btnH), bitmap.PixelFormat);
                    string showOcr = CleanPopupTitleOcr(_textScanner.ScanTextFromBitmap(showCrop));
                    showSim = TextMatcher.CalculateSimilarity(showOcr, "SHOW");
                }

                // 3. OCR verify Event title on TOP-RIGHT of the popup (e.g. "FALLEN KNIGHT IV")
                int titleX = Math.Clamp(frame.LeftX + (int)(frameW * 0.42), 0, w - 20);
                int titleY = Math.Clamp(frame.TopY + (int)(frameH * 0.04), 0, h - 16);
                int titleW = Math.Min(w - titleX, Math.Max(40, frame.RightX - titleX - 8));
                int titleH = Math.Min(h - titleY, Math.Max(26, (int)(frameH * 0.28)));
                if (titleW >= 24 && titleH >= 16)
                {
                    using var titleCrop = bitmap.Clone(new Rectangle(titleX, titleY, titleW, titleH), bitmap.PixelFormat);
                    string titleOcr = CleanPopupTitleOcr(_textScanner.ScanTextFromBitmap(titleCrop));
                    hasRightTitle = titleOcr.Count(char.IsLetter) >= 4;
                }
            }

            // Confirm Event Popup: must match CLOSE or SHOW button text (or strong CLOSE+SHOW/right-title combo)
            double bestBtnSim = Math.Max(closeSim, showSim);
            if (bestBtnSim < 0.58)
                return null;

            int closeCenterX = closeLeftX + closeW / 2;
            int closeCenterY = btnTopY + btnH / 2;
            double conf = Math.Clamp(bestBtnSim * (hasRightTitle ? 1.0 : 0.92), 0.60, 1.0);

            Debug.WriteLine($"[GlobalMapScanner EventPopup] CLOSE=({closeCenterX},{closeCenterY}) closeSim={closeSim:P0} showSim={showSim:P0} rightTitle={hasRightTitle}");

            return new DetectedMapLocation
            {
                RelativeX = closeCenterX,
                RelativeY = closeCenterY,
                ScreenX = screenOffsetX + closeCenterX,
                ScreenY = screenOffsetY + closeCenterY,
                Width = closeW,
                Height = btnH,
                Confidence = Math.Round(conf, 3)
            };
        }

        private static (bool Found, int TopY, int BottomY, int LeftX, int RightX) FindEventPopupFrameBounds(byte[] bytes, int stride, int w, int h)
        {
            int scanLeft = (int)(w * 0.10);
            int scanRight = (int)(w * 0.90);

            // 1. Find topmost centered horizontal gold border line (y: 12%..42%)
            int topY = -1, topLeft = 0, topRight = 0;
            int topMinY = Math.Max(2, (int)(h * 0.12));
            int topMaxY = Math.Min(h - 20, (int)(h * 0.42));

            for (int y = topMinY; y <= topMaxY; y++)
            {
                if (TryFindGoldBorderRow(bytes, stride, w, h, y, scanLeft, scanRight, 0.44, 0.72, out int lx, out int rx))
                {
                    int midX = (lx + rx) / 2;
                    if (Math.Abs(midX - w / 2) <= w * 0.10)
                    {
                        topY = y;
                        topLeft = lx;
                        topRight = rx;
                        break;
                    }
                }
            }

            if (topY < 0)
                return (false, 0, 0, 0, 0);

            // 2. Find bottommost matching horizontal gold border line (y: 52%..84%)
            int botY = -1;
            int botMinY = Math.Max(topY + (int)(h * 0.28), (int)(h * 0.52));
            int botMaxY = Math.Min(h - 10, (int)(h * 0.84));

            for (int y = botMaxY; y >= botMinY; y--)
            {
                if (TryFindGoldBorderRow(bytes, stride, w, h, y, scanLeft, scanRight, 0.44, 0.72, out int lx, out int rx))
                {
                    if (Math.Abs(lx - topLeft) <= w * 0.06 && Math.Abs(rx - topRight) <= w * 0.06)
                    {
                        botY = y;
                        break;
                    }
                }
            }

            if (botY < 0 || (botY - topY) < h * 0.28)
                return (false, 0, 0, 0, 0);

            return (true, topY, botY, topLeft, topRight);
        }

        private static bool TryFindGoldBorderRow(
            byte[] bytes, int stride, int w, int h, int y,
            int scanLeft, int scanRight, double minWidthRatio, double maxWidthRatio,
            out int firstX, out int lastX)
        {
            firstX = -1;
            lastX = -1;
            int rowOffset = y * stride;
            int nextRowOffset = Math.Min(h - 1, y + 1) * stride;
            int goldCount = 0;

            for (int x = scanLeft; x < scanRight; x += 2)
            {
                int px1 = rowOffset + (x * 4);
                int px2 = nextRowOffset + (x * 4);

                bool isGold = IsPopupGoldBorderPixel(bytes[px1 + 2], bytes[px1 + 1], bytes[px1])
                           || IsPopupGoldBorderPixel(bytes[px2 + 2], bytes[px2 + 1], bytes[px2]);

                if (isGold)
                {
                    goldCount++;
                    if (firstX < 0) firstX = x;
                    lastX = x;
                }
            }

            int spanW = (firstX >= 0 && lastX > firstX) ? (lastX - firstX) : 0;
            if (spanW < w * minWidthRatio || spanW > w * maxWidthRatio)
                return false;

            double lineFill = (double)(goldCount * 2) / spanW;
            return lineFill >= 0.62;
        }

        // ═══════════════════════════════════════════════════════════════════
        // CONNECTED-COMPONENT CLUSTERING & COLOR PREDICATES
        // ═══════════════════════════════════════════════════════════════════
        private sealed class BlobInfo
        {
            public int MinX, MaxX, MinY, MaxY;
            public int BoxW => MaxX - MinX + 1;
            public int BoxH => MaxY - MinY + 1;
            public int CenterX => (MinX + MaxX) / 2;
            public int CenterY => (MinY + MaxY) / 2;
            public int CellCount;
            public double Density;
        }

        private static List<BlobInfo> FindConnectedBlobs(
            byte[] bytes, int stride, int w, int h, int step,
            int marginLeft, int marginRight, int marginTop, int marginBottom,
            int bridgeRadius, Func<byte, byte, byte, bool> predicate)
        {
            int gw = (w + step - 1) / step;
            int gh = (h + step - 1) / step;
            bool[,] mask = new bool[gw, gh];

            for (int y = marginTop; y < marginBottom; y += step)
            {
                int rowOffset = y * stride;
                int gy = y / step;
                for (int x = marginLeft; x < marginRight; x += step)
                {
                    int px = rowOffset + (x * 4);
                    byte b = bytes[px];
                    byte g = bytes[px + 1];
                    byte r = bytes[px + 2];

                    if (predicate(r, g, b))
                    {
                        mask[x / step, gy] = true;
                    }
                }
            }

            bool[,] visited = new bool[gw, gh];
            var queue = new Queue<(int gx, int gy)>();
            var blobs = new List<BlobInfo>();

            for (int gy = 0; gy < gh; gy++)
            {
                for (int gx = 0; gx < gw; gx++)
                {
                    if (!mask[gx, gy] || visited[gx, gy])
                        continue;

                    int minGx = gx, maxGx = gx, minGy = gy, maxGy = gy;
                    int cellCount = 0;

                    visited[gx, gy] = true;
                    queue.Enqueue((gx, gy));

                    while (queue.Count > 0)
                    {
                        var (cx, cy) = queue.Dequeue();
                        cellCount++;
                        if (cx < minGx) minGx = cx;
                        if (cx > maxGx) maxGx = cx;
                        if (cy < minGy) minGy = cy;
                        if (cy > maxGy) maxGy = cy;

                        for (int dy = -bridgeRadius; dy <= bridgeRadius; dy++)
                        {
                            int ny = cy + dy;
                            if (ny < 0 || ny >= gh) continue;
                            for (int dx = -bridgeRadius; dx <= bridgeRadius; dx++)
                            {
                                int nx = cx + dx;
                                if (nx < 0 || nx >= gw) continue;
                                if (mask[nx, ny] && !visited[nx, ny])
                                {
                                    visited[nx, ny] = true;
                                    queue.Enqueue((nx, ny));
                                }
                            }
                        }
                    }

                    double boxCells = (maxGx - minGx + 1) * (maxGy - minGy + 1);
                    blobs.Add(new BlobInfo
                    {
                        MinX = minGx * step,
                        MaxX = maxGx * step,
                        MinY = minGy * step,
                        MaxY = maxGy * step,
                        CellCount = cellCount,
                        Density = cellCount / Math.Max(1.0, boxCells)
                    });
                }
            }

            return blobs;
        }

        private static double VerifyRingColor(
            byte[] bytes, int stride, int width, int height,
            int centerX, int centerY, double radiusX, double radiusY,
            Func<byte, byte, byte, bool> badgePredicate)
        {
            const int sampleCount = 16;
            int matched = 0;
            int valid = 0;

            for (int i = 0; i < sampleCount; i++)
            {
                double angle = (2.0 * Math.PI * i) / sampleCount;
                int sx = (int)Math.Round(centerX + Math.Cos(angle) * radiusX);
                int sy = (int)Math.Round(centerY + Math.Sin(angle) * radiusY);

                if (sx < 0 || sx >= width || sy < 0 || sy >= height)
                    continue;

                valid++;
                int px = sy * stride + (sx * 4);
                byte b = bytes[px];
                byte g = bytes[px + 1];
                byte r = bytes[px + 2];

                if (badgePredicate(r, g, b))
                {
                    matched++;
                }
            }

            if (valid < 8)
                return 0.0;

            return (double)matched / valid;
        }

        private static bool IsSkull1YellowPixel(byte r, byte g, byte b)
        {
            if (r < 160 || g < 145 || b > 125) return false;
            if (r - b < 70 || g - b < 55) return false;
            int rgDiff = r - g;
            if (rgDiff < -12 || rgDiff > 38) return false;

            double hue = ComputeHue(r, g, b);
            return hue >= 45.0 && hue <= 64.0;
        }

        private static bool IsOliveBadgePixel(byte r, byte g, byte b)
        {
            if (r < 38 || r > 175 || g < 35 || g > 165 || b > 80) return false;
            if (r - b < 14 || g - b < 12) return false;
            int rgDiff = r - g;
            if (rgDiff < -12 || rgDiff > 28) return false;

            double hue = ComputeHue(r, g, b);
            return hue >= 42.0 && hue <= 66.0;
        }

        private static bool IsSkull2AmberPixel(byte r, byte g, byte b)
        {
            if (r < 165 || g < 120 || b > 115) return false;
            if (r - b < 75 || g - b < 45) return false;
            int rgDiff = r - g;
            if (rgDiff < 25 || rgDiff > 78) return false;

            double hue = ComputeHue(r, g, b);
            return hue >= 30.0 && hue <= 45.5;
        }

        private static bool IsAmberBadgePixel(byte r, byte g, byte b)
        {
            if (r < 45 || r > 195 || g < 35 || g > 160 || b > 85) return false;
            if (r - b < 18 || g - b < 10) return false;
            int rgDiff = r - g;
            if (rgDiff < 8 || rgDiff > 55) return false;

            double hue = ComputeHue(r, g, b);
            return hue >= 26.0 && hue <= 46.5;
        }

        private static bool HasPurpleBossNearby(
            byte[] bytes, int stride, int width, int height,
            int centerX, int centerY, int radius)
        {
            int startX = Math.Clamp(centerX - radius, 0, width - 1);
            int endX = Math.Clamp(centerX + radius, 0, width - 1);
            int startY = Math.Clamp(centerY - radius, 0, height - 1);
            int endY = Math.Clamp(centerY + radius, 0, height - 1);

            int purpleCount = 0;
            for (int y = startY; y <= endY; y += 4)
            {
                int rowOffset = y * stride;
                for (int x = startX; x <= endX; x += 4)
                {
                    int px = rowOffset + (x * 4);
                    byte b = bytes[px];
                    byte g = bytes[px + 1];
                    byte r = bytes[px + 2];

                    // Purple Boss octagon badge & horned skull: magenta/violet Hue 265-335 deg, R & B both higher than G
                    if (r >= 70 && b >= 75 && r > g + 18 && b > g + 18)
                    {
                        double hue = ComputeHue(r, g, b);
                        if (hue >= 265.0 && hue <= 335.0)
                        {
                            purpleCount++;
                            if (purpleCount >= 22) return true;
                        }
                    }
                }
            }
            return false;
        }

        private static bool HasBrownPineTreesBelow(
            byte[] bytes, int stride, int width, int height,
            int centerX, int centerY, int iconW, int iconH)
        {
            int startY = Math.Clamp(centerY + (int)(iconH * 1.1), 0, height - 1);
            int endY = Math.Clamp(centerY + (int)(iconH * 3.2), 0, height - 1);
            int startX = Math.Clamp(centerX - (int)(iconW * 1.8), 0, width - 1);
            int endX = Math.Clamp(centerX + (int)(iconW * 1.8), 0, width - 1);

            int brownCount = 0;
            for (int y = startY; y <= endY; y += 3)
            {
                int rowOffset = y * stride;
                for (int x = startX; x <= endX; x += 3)
                {
                    int px = rowOffset + (x * 4);
                    byte b = bytes[px];
                    byte g = bytes[px + 1];
                    byte r = bytes[px + 2];

                    // Warm brown pine tree canopies & trunks (Hue 18-38, R - B >= 32)
                    if (r >= 95 && r <= 205 && g >= 60 && g <= 150 && b >= 25 && b <= 105 && (r - b) >= 35 && (r - g) >= 18)
                    {
                        double hue = ComputeHue(r, g, b);
                        if (hue >= 16.0 && hue <= 39.0)
                        {
                            brownCount++;
                            if (brownCount >= 24) return true;
                        }
                    }
                }
            }
            return false;
        }

        private static bool HasGrayRocksBelow(
            byte[] bytes, int stride, int width, int height,
            int centerX, int centerY, int iconW, int iconH)
        {
            int startY = Math.Clamp(centerY + (int)(iconH * 1.1), 0, height - 1);
            int endY = Math.Clamp(centerY + (int)(iconH * 3.0), 0, height - 1);
            int startX = Math.Clamp(centerX - (int)(iconW * 1.6), 0, width - 1);
            int endX = Math.Clamp(centerX + (int)(iconW * 1.6), 0, width - 1);

            int rockCount = 0;
            for (int y = startY; y <= endY; y += 3)
            {
                int rowOffset = y * stride;
                for (int x = startX; x <= endX; x += 3)
                {
                    int px = rowOffset + (x * 4);
                    byte b = bytes[px];
                    byte g = bytes[px + 1];
                    byte r = bytes[px + 2];

                    // Stone Ridge cool blue-gray rocks (B >= R + 4, medium-dark gray)
                    if (b >= 65 && b <= 155 && r >= 55 && r <= 140 && (b - r) >= 4 && Math.Abs(g - r) <= 12)
                    {
                        rockCount++;
                        if (rockCount >= 22) return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Strategy A for Home detection: scans the map playfield for the floating bright cream-white Player Name label
        /// (e.g. "Riscenter"). Because NO other location on the Global Map has a text label above its icon,
        /// detecting any alphabetic word (3+ letters, excluding HUD strings) guarantees Stronghold sits right below it.
        /// </summary>
        private List<DetectedMapLocation> FindHomeByFloatingPlayerName(
            Bitmap bitmap, byte[] bytes, int stride, int w, int h,
            int screenOffsetX, int screenOffsetY)
        {
            var found = new List<DetectedMapLocation>();
            if (w <= 200 || h <= 160) return found;

            const int step = 2;
            // Exclude top Energy/HUD bar (~10% on full MR, 2% on cropped views), right HUD, and bottom chat/HUD bar
            int mL = 0;
            int mR = (int)(w * 0.85);
            int mT = h >= 500 ? (int)(h * 0.10) : (int)(h * 0.02);
            int mB = (int)(h * 0.72);

            // Bridge horizontally across letter spacing (radius 5 cells = 10px) to merge letters of player name into one word box
            var textBlobs = FindConnectedBlobs(bytes, stride, w, h, step, mL, mR, mT, mB, 5, IsFloatingNameTextPixel);

            foreach (var tb in textBlobs)
            {
                // Player name label dimensions: width ~50..230px, height ~12..46px, horizontal text aspect 2.0..11.0
                if (tb.BoxW < 45 || tb.BoxW > 240 || tb.BoxH < 12 || tb.BoxH > 48)
                    continue;

                double asp = (double)tb.BoxW / tb.BoxH;
                if (asp < 1.9 || asp > 11.0)
                    continue;

                if (tb.CellCount < 25)
                    continue;

                // Ensure the region directly below the label isn't next to a Purple Boss
                int estHomeX = tb.CenterX;
                int estHomeY = Math.Clamp(tb.MaxY + (int)Math.Round(tb.BoxH * 2.55), 5, h - 5);
                if (HasPurpleBossNearby(bytes, stride, w, h, estHomeX, estHomeY, 90))
                    continue;

                // Confirm actual readable alphabetic text (3+ letters) via OCR (doesn't need exact name match!)
                if (_textScanner != null)
                {
                    int padX = 10, padY = 6;
                    int cx = Math.Max(0, tb.MinX - padX);
                    int cy = Math.Max(0, tb.MinY - padY);
                    int cw = Math.Min(w - cx, tb.BoxW + padX * 2);
                    int ch = Math.Min(h - cy, tb.BoxH + padY * 2);

                    using var crop = bitmap.Clone(new Rectangle(cx, cy, cw, ch), bitmap.PixelFormat);
                    string ocr = _textScanner.ScanTextFromBitmap(crop);

                    int letters = ocr.Count(char.IsLetter);
                    int digits = ocr.Count(char.IsDigit);

                    // Must be predominantly letters (rejects timers like "22h 50m", "30 seconds", or HUD "ENERGY" / "ENTER")
                    if (letters < 3 || digits > letters)
                        continue;

                    // Reject exact/short HUD labels (avoid substring false-matches like "Riscenter" containing "ENTER"!)
                    string normOcr = TextMatcher.Normalize(ocr);
                    if (IsHudBlacklistText(normOcr))
                        continue;

                    // Verify dark-taupe icon or Stronghold village exists below the player name text
                    bool hasVillage = HasStrongholdVillageBelow(bytes, stride, w, h, estHomeX, estHomeY, 45, 45);
                    double conf = hasVillage ? 0.98 : 0.90;

                    Debug.WriteLine($"[GlobalMapScanner HomeByName] Text=\"{ocr}\" at ({tb.CenterX},{tb.CenterY}) {tb.BoxW}x{tb.BoxH} -> Home=({estHomeX},{estHomeY}) conf={conf:P0}");

                    found.Add(new DetectedMapLocation
                    {
                        RelativeX = estHomeX,
                        RelativeY = estHomeY,
                        ScreenX = screenOffsetX + estHomeX,
                        ScreenY = screenOffsetY + estHomeY,
                        Width = tb.BoxW,
                        Height = tb.BoxH * 2,
                        SkullLevel = 0,
                        Confidence = conf
                    });
                }
            }

            return found;
        }

        private static bool IsHudBlacklistText(string normOcr)
        {
            if (string.IsNullOrWhiteSpace(normOcr)) return true;
            string[] exactHud = { "ENTER", "ENERGY", "ANOTHER MAX", "SECONDS", "CURRENT LOCATION", "RECOMMENDED", "NEW", "NEWS", "WALK", "RUN", "RIDE" };
            foreach (var hud in exactHud)
            {
                if (normOcr.Equals(hud, StringComparison.Ordinal)) return true;
                // Only fuzzy-match when lengths are close (prevents "RISCENTER" matching "ENTER")
                if (Math.Abs(normOcr.Length - hud.Length) <= 2)
                {
                    int dist = TextMatcher.LevenshteinDistance(normOcr, hud);
                    double directSim = 1.0 - ((double)dist / Math.Max(normOcr.Length, hud.Length));
                    if (directSim >= 0.72) return true;
                }
            }
            return false;
        }

        private static bool IsFloatingNameTextPixel(byte r, byte g, byte b)
        {
            // Floating Stronghold player name text: bright warm-white/cream (R>=195, G>=180, B>=145, low chroma)
            if (r < 195 || g < 180 || b < 145) return false;
            return (r - b) <= 65 && Math.Abs(r - g) <= 26;
        }

        /// <summary>
        /// Checks whether there is a bright floating player-name text label (e.g. "Riscenter") directly above a Home candidate icon.
        /// Only Stronghold has a player name floating above its roof icon; no other map location or event has text there.
        /// Does not require exact spelling — detecting any alphabetic text (3+ letters) at that exact position confirms Home.
        /// </summary>
        private bool HasPlayerNameTextAbove(
            Bitmap bitmap, byte[] bytes, int stride, int width, int height,
            int centerX, int centerY, int iconW, int iconH, out string recognizedText)
        {
            recognizedText = string.Empty;

            int cropW = Math.Clamp((int)(iconW * 4.2), 110, 260);
            int cropH = Math.Clamp((int)(iconH * 1.45), 34, 85);
            int cropX = Math.Clamp(centerX - cropW / 2, 0, Math.Max(0, width - 12));
            int cropY = Math.Clamp(centerY - (int)(iconH * 2.45), 0, Math.Max(0, height - 12));
            cropW = Math.Min(width - cropX, cropW);
            cropH = Math.Min(height - cropY, cropH);

            if (cropW < 30 || cropH < 16)
                return false;

            // Fast pixel pre-filter: check for crisp bright cream/white text pixels in that label band
            int brightTextPixels = 0;
            int minTextX = cropX + cropW;
            int maxTextX = cropX;

            for (int y = cropY; y < cropY + cropH; y += 2)
            {
                int rowOffset = y * stride;
                for (int x = cropX; x < cropX + cropW; x += 2)
                {
                    int px = rowOffset + (x * 4);
                    byte b = bytes[px];
                    byte g = bytes[px + 1];
                    byte r = bytes[px + 2];

                    // Floating player name label text is bright cream-white (R>=190, G>=175, B>=140, low saturation)
                    if (r >= 190 && g >= 175 && b >= 140 && (r - b) <= 68 && Math.Abs(r - g) <= 28)
                    {
                        brightTextPixels++;
                        if (x < minTextX) minTextX = x;
                        if (x > maxTextX) maxTextX = x;
                    }
                }
            }

            // Must have enough bright text pixels spread horizontally (not a single specular dot)
            int textSpanW = maxTextX - minTextX;
            if (brightTextPixels < 14 || textSpanW < 24)
                return false;

            // Confirm via OCR that there is actual readable text (at least 3 alphabetic characters)
            if (_textScanner != null)
            {
                using var crop = bitmap.Clone(new Rectangle(cropX, cropY, cropW, cropH), bitmap.PixelFormat);
                string ocr = _textScanner.ScanTextFromBitmap(crop);
                recognizedText = ocr;

                int letterCount = ocr.Count(char.IsLetter);
                // Reject HUD text like "ENERGY" if icon happened to sit right below the top bar
                if (letterCount >= 3 && !TextMatcher.IsSimilar(ocr, "ENERGY", 0.65) && !TextMatcher.IsSimilar(ocr, "ANOTHER MAX", 0.60))
                {
                    return true;
                }
                return false;
            }

            // If no OCR instance provided, rely on horizontal bright text band geometry
            return brightTextPixels >= 24 && textSpanW >= 36;
        }

        private static bool HasStrongholdVillageBelow(
            byte[] bytes, int stride, int width, int height,
            int centerX, int centerY, int iconW, int iconH)
        {
            int startY = Math.Clamp(centerY + (int)(iconH * 1.05), 0, height - 1);
            int endY = Math.Clamp(centerY + (int)(iconH * 2.50), 0, height - 1);
            int startX = Math.Clamp(centerX - (int)(iconW * 1.10), 0, width - 1);
            int endX = Math.Clamp(centerX + (int)(iconW * 1.10), 0, width - 1);

            int yellowGreenCount = 0;
            for (int y = startY; y <= endY; y += 3)
            {
                int rowOffset = y * stride;
                for (int x = startX; x <= endX; x += 3)
                {
                    int px = rowOffset + (x * 4);
                    byte b = bytes[px];
                    byte g = bytes[px + 1];
                    byte r = bytes[px + 2];

                    // Stronghold buildings/palisade have yellow-green/olive roof color (day ~228,212,125 or dusk ~105,105,68; Hue 45-68)
                    if (r >= 82 && g >= 80 && b >= 45 && b <= 155 && (r - b) >= 22 && (g - b) >= 22)
                    {
                        double hue = ComputeHue(r, g, b);
                        if (hue >= 45.0 && hue <= 70.0)
                        {
                            yellowGreenCount++;
                            if (yellowGreenCount >= 18) return true;
                        }
                    }
                }
            }
            return false;
        }

        private static bool IsHomeCreamIconPixel(byte r, byte g, byte b)
        {
            // Cream-parchment House or Quest Scroll icon: RGB ~(155..252, 130..225, 95..195), Hue 26-45
            if (r < 152 || g < 128 || b < 88 || b > 195) return false;
            int rbDiff = r - b;
            int rgDiff = r - g;
            if (rbDiff < 35 || rbDiff > 110) return false;
            if (rgDiff < 10 || rgDiff > 48) return false;

            double hue = ComputeHue(r, g, b);
            return hue >= 26.0 && hue <= 45.0;
        }

        private static bool IsHomeTaupeBadgePixel(byte r, byte g, byte b)
        {
            // Dark taupe-brown octagon badge around Stronghold house/scroll icon
            if (r < 45 || r > 155 || g < 38 || g > 140 || b < 25 || b > 115) return false;
            if (r - b < 10 || g - b < 5) return false;
            int rgDiff = r - g;
            if (rgDiff < 2 || rgDiff > 32) return false;

            double hue = ComputeHue(r, g, b);
            return hue >= 20.0 && hue <= 46.0;
        }

        private static bool IsPlayerKnightGreenPixel(byte r, byte g, byte b)
        {
            // Sage-green knight pin octagon & pale-green knight helmet: Hue 62-115 deg
            if (g < 65 || r < 50 || b > 180) return false;
            if (g - b < 14 || r - b < 8) return false;

            double hue = ComputeHue(r, g, b);
            return hue >= 62.0 && hue <= 115.0;
        }

        private static bool IsRunButtonOrangePixel(byte r, byte g, byte b)
        {
            // Bright orange-amber RUN button vertical gradient (top ~177,135,70 -> bottom ~117,87,47; Hue 24-40.5)
            // Kept strictly separated from beige WALK button (whose r-g <= 23 and r-b <= 59)
            if (r < 100 || g < 68 || b > 82) return false;
            if (r - b < 62 || g - b < 30) return false;
            int rgDiff = r - g;
            if (rgDiff < 25 || rgDiff > 95) return false;

            double hue = ComputeHue(r, g, b);
            return hue >= 24.0 && hue <= 40.5;
        }

        private static bool IsEnterButtonFillPixel(byte r, byte g, byte b)
        {
            // Warm beige-tan Enter button body: RGB ~(92..155, 80..138, 62..112), Hue 26-44, Sat 0.12-0.38
            if (r < 82 || r > 175 || g < 70 || g > 158 || b < 52 || b > 130) return false;
            int rbDiff = r - b;
            int rgDiff = r - g;
            if (rbDiff < 18 || rbDiff > 65) return false;
            if (rgDiff < 6 || rgDiff > 32) return false;

            double hue = ComputeHue(r, g, b);
            return hue >= 24.0 && hue <= 45.0;
        }

        private static double ComputeHue(byte r, byte g, byte b)
        {
            double rf = r / 255.0;
            double gf = g / 255.0;
            double bf = b / 255.0;
            double max = Math.Max(rf, Math.Max(gf, bf));
            double min = Math.Min(rf, Math.Min(gf, bf));
            double delta = max - min;
            if (delta < 1e-6) return 0.0;

            double hue;
            if (max == rf)
                hue = 60.0 * (((gf - bf) / delta) % 6.0);
            else if (max == gf)
                hue = 60.0 * (((bf - rf) / delta) + 2.0);
            else
                hue = 60.0 * (((rf - gf) / delta) + 4.0);

            if (hue < 0) hue += 360.0;
            return hue;
        }
    }
}
