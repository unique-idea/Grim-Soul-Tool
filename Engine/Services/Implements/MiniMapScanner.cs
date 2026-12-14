using Engine.Enums;
using Engine.Models;
using Engine.References.Models;
using Engine.Services.Interfaces;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Engine.Services.Implements
{
    public class MiniMapScanner : IMiniMapScanner
    {
        private const double COLOR_TOLERANCE = 24.0;
        private const double COLOR_TOLERANCE_SQ = COLOR_TOLERANCE * COLOR_TOLERANCE; // 576.0
        private const int CELL_SIZE = 12; // pixels
        private const int MIN_CLUSTER_PIXELS = 4;

        public async Task<List<DetectedMapObject>> ScanObjectsFromScreenAsync(int screenX, int screenY, int width, int height, List<Item>? targets = null)
        {
            if (width <= 10 || height <= 10)
                return new List<DetectedMapObject>();

            return await Task.Run(() => ScanObjectsFromScreen(screenX, screenY, width, height, targets));
        }

        public List<DetectedMapObject> ScanObjectsFromScreen(int screenX, int screenY, int width, int height, List<Item>? targets = null)
        {
            if (width <= 10 || height <= 10)
                return new List<DetectedMapObject>();

            using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(screenX, screenY, 0, 0, new Size(width, height), CopyPixelOperation.SourceCopy);
            }

            return ScanObjects(bmp, targets);
        }

        public List<DetectedMapObject> ScanObjects(Bitmap bitmap, List<Item>? targets = null)
        {
            var results = new List<DetectedMapObject>();
            if (bitmap == null || bitmap.Width <= 10 || bitmap.Height <= 10)
                return results;

            targets ??= MapObjectRegistry.GetDefaultMapObjects();
            int width = bitmap.Width;
            int height = bitmap.Height;
            int centerX = width / 2;
            int centerY = height / 2;

            // Bỏ qua vùng tâm xung quanh nhân vật (tránh match phải mũi tên người chơi)
            int ignoreRadius = Math.Max(8, Math.Min(width, height) / 14);
            int ignoreRadiusSq = ignoreRadius * ignoreRadius;

            var rect = new Rectangle(0, 0, width, height);
            BitmapData data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            byte[] bytes = new byte[Math.Abs(data.Stride) * height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            bitmap.UnlockBits(data);

            int gridW = (width + CELL_SIZE - 1) / CELL_SIZE;
            int gridH = (height + CELL_SIZE - 1) / CELL_SIZE;

            foreach (var target in targets)
            {
                if (target.Colors == null || !target.Colors.Any())
                    continue;

                // Gom pixel vào lưới ô (Spatial Grid Binning) để đạt hiệu năng O(N) cực nhanh
                int[,] cellCount = new int[gridW, gridH];
                long[,] cellSumX = new long[gridW, gridH];
                long[,] cellSumY = new long[gridW, gridH];

                for (int y = 0; y < height; y++)
                {
                    int rowOffset = y * data.Stride;
                    int dy = y - centerY;
                    int dySq = dy * dy;
                    int cellY = y / CELL_SIZE;

                    for (int x = 0; x < width; x++)
                    {
                        int dx = x - centerX;
                        if (dx * dx + dySq < ignoreRadiusSq)
                            continue;

                        int px = rowOffset + (x * 4);
                        byte b = bytes[px];
                        byte g = bytes[px + 1];
                        byte r = bytes[px + 2];

                        foreach (var sampleColor in target.Colors)
                        {
                            int rDiff = r - sampleColor.R;
                            int gDiff = g - sampleColor.G;
                            int bDiff = b - sampleColor.B;

                            if (rDiff * rDiff + gDiff * gDiff + bDiff * bDiff <= COLOR_TOLERANCE_SQ)
                            {
                                int cellX = x / CELL_SIZE;
                                cellCount[cellX, cellY]++;
                                cellSumX[cellX, cellY] += x;
                                cellSumY[cellX, cellY] += y;
                                break;
                            }
                        }
                    }
                }

                // Kết nối các ô lân cận thành cụm icon vật thể
                bool[,] visitedCell = new bool[gridW, gridH];

                for (int gx = 0; gx < gridW; gx++)
                {
                    for (int gy = 0; gy < gridH; gy++)
                    {
                        if (visitedCell[gx, gy] || cellCount[gx, gy] < 2)
                            continue;

                        int clusterCount = 0;
                        long clusterSumX = 0;
                        long clusterSumY = 0;

                        var queue = new Queue<(int x, int y)>();
                        queue.Enqueue((gx, gy));
                        visitedCell[gx, gy] = true;

                        while (queue.Count > 0)
                        {
                            var (cx, cy) = queue.Dequeue();
                            clusterCount += cellCount[cx, cy];
                            clusterSumX += cellSumX[cx, cy];
                            clusterSumY += cellSumY[cx, cy];

                            for (int ndx = -1; ndx <= 1; ndx++)
                            {
                                for (int ndy = -1; ndy <= 1; ndy++)
                                {
                                    int nx = cx + ndx;
                                    int ny = cy + ndy;
                                    if (nx >= 0 && nx < gridW && ny >= 0 && ny < gridH &&
                                        !visitedCell[nx, ny] && cellCount[nx, ny] >= 2)
                                    {
                                        visitedCell[nx, ny] = true;
                                        queue.Enqueue((nx, ny));
                                    }
                                }
                            }
                        }

                        if (clusterCount >= MIN_CLUSTER_PIXELS)
                        {
                            int avgX = (int)(clusterSumX / clusterCount);
                            int avgY = (int)(clusterSumY / clusterCount);
                            double dx = avgX - centerX;
                            double dy = avgY - centerY;
                            double dist = Math.Sqrt(dx * dx + dy * dy);

                            results.Add(new DetectedMapObject
                            {
                                Name = target.Name,
                                DisplayName = target.DisplayName,
                                Center = new Point(avgX, avgY),
                                DistanceFromCenter = Math.Round(dist, 1),
                                DeltaX = dx,
                                DeltaY = dy,
                                PixelMatchCount = clusterCount
                            });
                        }
                    }
                }
            }

            return results.OrderBy(o => o.DistanceFromCenter).ToList();
        }

        public bool HasRedCorpseNearPlayerFromScreen(int screenX, int screenY, int width, int height, double searchRadiusRatio = 0.22)
        {
            if (width <= 10 || height <= 10)
                return false;

            try
            {
                using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(screenX, screenY, 0, 0, new Size(width, height), CopyPixelOperation.SourceCopy);
                }

                return HasRedCorpseNearPlayer(bmp, searchRadiusRatio);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Checks the center region immediately around the white Player arrow icon on the Mini Map
        /// for the red crossed-bones (Red X) corpse loot marker.
        /// </summary>
        public bool HasRedCorpseNearPlayer(Bitmap bitmap, double searchRadiusRatio = 0.22)
        {
            if (bitmap == null || bitmap.Width <= 10 || bitmap.Height <= 10)
                return false;

            int width = bitmap.Width;
            int height = bitmap.Height;
            int centerX = width / 2;
            int centerY = height / 2;
            int radius = Math.Max(18, (int)Math.Round(Math.Min(width, height) * searchRadiusRatio));
            int radiusSq = radius * radius;

            int startX = Math.Max(0, centerX - radius);
            int endX = Math.Min(width - 1, centerX + radius);
            int startY = Math.Max(0, centerY - radius);
            int endY = Math.Min(height - 1, centerY + radius);

            var rect = new Rectangle(0, 0, width, height);
            BitmapData data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            byte[] bytes = new byte[Math.Abs(data.Stride) * height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            bitmap.UnlockBits(data);

            int minRequiredPixels = Math.Max(15, (int)(radiusSq * 0.008));
            int matchedPixels = 0;

            for (int y = startY; y <= endY; y++)
            {
                int rowOffset = y * data.Stride;
                int dy = y - centerY;
                int dySq = dy * dy;

                for (int x = startX; x <= endX; x++)
                {
                    int dx = x - centerX;
                    if (dx * dx + dySq > radiusSq)
                        continue;

                    int px = rowOffset + (x * 4);
                    byte b = bytes[px];
                    byte g = bytes[px + 1];
                    byte r = bytes[px + 2];

                    if (IsRedCorpseXPixel(r, g, b))
                    {
                        matchedPixels++;
                        if (matchedPixels >= minRequiredPixels)
                            return true;
                    }
                }
            }

            return false;
        }

        private static bool IsRedCorpseXPixel(byte r, byte g, byte b)
        {
            // Grim Soul mini-map Red X (crossed bones) corpse marker: crimson coral-red RGB ~(145..240, 75..120, 60..95)
            // Strictly excludes parchment brown (R-G <= 25), white player arrow (R-G <= 20), and orange animal arrow (G >= 140, G-B >= 70).
            if (r < 140 || g > 125 || b > 105) return false;
            if ((r - g) < 55 || (r - b) < 70) return false;
            if ((g - b) > 45) return false;

            return true;
        }

        public Bitmap? CaptureMiniMapSnapshot(int screenX, int screenY, int width, int height)
        {
            if (width <= 10 || height <= 10)
                return null;

            try
            {
                var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                using var g = Graphics.FromImage(bmp);
                g.CopyFromScreen(screenX, screenY, 0, 0, new Size(width, height), CopyPixelOperation.SourceCopy);
                return bmp;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Computes average per-pixel RGB difference between two Mini Map frames (excluding the center player arrow)
        /// to detect whether the character actually moved or is blocked by an obstacle.
        /// </summary>
        public double ComputeMiniMapChangeScore(Bitmap before, Bitmap after)
        {
            if (before == null || after == null || before.Width != after.Width || before.Height != after.Height)
                return 100.0;

            int w = before.Width;
            int h = before.Height;
            int cx = w / 2;
            int cy = h / 2;
            int ignoreR = Math.Max(10, Math.Min(w, h) / 10);
            int ignoreRSq = ignoreR * ignoreR;

            var rect = new Rectangle(0, 0, w, h);
            BitmapData d1 = before.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            BitmapData d2 = after.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            byte[] b1 = new byte[Math.Abs(d1.Stride) * h];
            byte[] b2 = new byte[Math.Abs(d2.Stride) * h];
            Marshal.Copy(d1.Scan0, b1, 0, b1.Length);
            Marshal.Copy(d2.Scan0, b2, 0, b2.Length);
            before.UnlockBits(d1);
            after.UnlockBits(d2);

            double totalDiff = 0;
            int samples = 0;

            // Sample inner 80% (avoiding parchment frame edges) with step=2 for speed
            int mX = (int)(w * 0.10);
            int mY = (int)(h * 0.10);
            for (int y = mY; y < h - mY; y += 2)
            {
                int off1 = y * d1.Stride;
                int off2 = y * d2.Stride;
                int dy = y - cy;
                int dySq = dy * dy;

                for (int x = mX; x < w - mX; x += 2)
                {
                    int dx = x - cx;
                    if (dx * dx + dySq <= ignoreRSq)
                        continue;

                    int p1 = off1 + (x * 4);
                    int p2 = off2 + (x * 4);

                    int diff = Math.Abs(b1[p1] - b2[p2])
                             + Math.Abs(b1[p1 + 1] - b2[p2 + 1])
                             + Math.Abs(b1[p1 + 2] - b2[p2 + 2]);
                    totalDiff += diff / 3.0;
                    samples++;
                }
            }

            return samples > 0 ? totalDiff / samples : 0.0;
        }

        /// <summary>
        /// Captures the Mini Map region from screen and locates the nearest continuous light gray-brown fog
        /// ("màn sương" / zone exit border) relative to the player at the center.
        /// </summary>
        public MiniMapFogDirection DetectNearestFogDirectionFromScreen(int screenX, int screenY, int width, int height)
        {
            if (width <= 16 || height <= 16)
                return new MiniMapFogDirection { HasFog = false };

            try
            {
                using var bmp = CaptureMiniMapSnapshot(screenX, screenY, width, height);
                if (bmp == null) return new MiniMapFogDirection { HasFog = false };
                return DetectNearestFogDirection(bmp);
            }
            catch
            {
                return new MiniMapFogDirection { HasFog = false };
            }
        }

        /// <summary>
        /// Scans the Mini Map for a continuous, ultra-smooth lighter gray-brown/white-tinted fog region
        /// (distinct from darker playable ground RGB ~100,80,71 and brighter tan cliffs RGB ~153,125,96),
        /// then computes the nearest exit vector and WASD key combination (single or 45-degree diagonal).
        /// </summary>
        public MiniMapFogDirection DetectNearestFogDirection(Bitmap bitmap)
        {
            var result = new MiniMapFogDirection { HasFog = false };
            if (bitmap == null || bitmap.Width <= 16 || bitmap.Height <= 16)
                return result;

            int w = bitmap.Width;
            int h = bitmap.Height;
            double cx = w / 2.0;
            double cy = h / 2.0;

            var rect = new Rectangle(0, 0, w, h);
            BitmapData data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            int stride = Math.Abs(data.Stride);
            byte[] bytes = new byte[stride * h];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            bitmap.UnlockBits(data);

            // Exclude outer 8% parchment frame and central player arrow
            int mX = Math.Max(4, (int)(w * 0.08));
            int mY = Math.Max(4, (int)(h * 0.08));
            int innerW = w - mX * 2;
            int innerH = h - mY * 2;
            if (innerW <= 12 || innerH <= 12) return result;

            int cellSize = Math.Max(4, Math.Min(w, h) / 28);
            int gridW = (innerW + cellSize - 1) / cellSize;
            int gridH = (innerH + cellSize - 1) / cellSize;

            // Pass 1: Calibrated daytime smooth warm gray-brown fog (e.g. avg RGB ~116,97,81)
            result = EvaluateFogMask(bytes, stride, w, h, mX, mY, cx, cy, cellSize, gridW, gridH, adaptiveMode: false, medianSmoothLuma: 0);
            if (result.HasFog)
                return result;

            // Pass 2 (Fallback for night/darker lighting): find median smooth ground luma and detect
            // contiguous smooth lighter neutral/gray-brown regions (+8..+35 luma brighter than playable ground)
            var smoothLumas = new List<int>(2048);
            for (int y = mY + 2; y < h - mY - 2; y += 2)
            {
                int rowOff = y * stride;
                for (int x = mX + 2; x < w - mX - 2; x += 2)
                {
                    int px = rowOff + x * 4;
                    byte b = bytes[px], g = bytes[px + 1], r = bytes[px + 2];
                    int maxC = Math.Max(r, Math.Max(g, b));
                    int minC = Math.Min(r, Math.Min(g, b));
                    if (maxC - minC > 46) continue;
                    if (IsLocallySmooth(bytes, stride, x, y, maxDelta: 5))
                    {
                        smoothLumas.Add((r + g + b) / 3);
                    }
                }
            }

            if (smoothLumas.Count >= 60)
            {
                smoothLumas.Sort();
                int medianLuma = smoothLumas[smoothLumas.Count / 2];
                result = EvaluateFogMask(bytes, stride, w, h, mX, mY, cx, cy, cellSize, gridW, gridH, adaptiveMode: true, medianSmoothLuma: medianLuma);
            }

            return result;
        }

        private static bool IsLocallySmooth(byte[] bytes, int stride, int x, int y, int maxDelta)
        {
            int px = y * stride + x * 4;
            int b = bytes[px], g = bytes[px + 1], r = bytes[px + 2];

            int pR = y * stride + (x + 2) * 4;
            int pL = y * stride + (x - 2) * 4;
            int pD = (y + 2) * stride + x * 4;
            int pU = (y - 2) * stride + x * 4;

            return Math.Abs(r - bytes[pR + 2]) <= maxDelta && Math.Abs(g - bytes[pR + 1]) <= maxDelta && Math.Abs(b - bytes[pR]) <= maxDelta
                && Math.Abs(r - bytes[pL + 2]) <= maxDelta && Math.Abs(g - bytes[pL + 1]) <= maxDelta && Math.Abs(b - bytes[pL]) <= maxDelta
                && Math.Abs(r - bytes[pD + 2]) <= maxDelta && Math.Abs(g - bytes[pD + 1]) <= maxDelta && Math.Abs(b - bytes[pD]) <= maxDelta
                && Math.Abs(r - bytes[pU + 2]) <= maxDelta && Math.Abs(g - bytes[pU + 1]) <= maxDelta && Math.Abs(b - bytes[pU]) <= maxDelta;
        }

        private static MiniMapFogDirection EvaluateFogMask(
            byte[] bytes, int stride, int w, int h,
            int mX, int mY, double cx, double cy,
            int cellSize, int gridW, int gridH,
            bool adaptiveMode, int medianSmoothLuma)
        {
            var fogCount = new int[gridW, gridH];
            var totalCount = new int[gridW, gridH];
            double minCenterDist = Math.Max(10.0, Math.Min(w, h) * 0.09);

            for (int y = mY + 2; y < h - mY - 2; y++)
            {
                int rowOff = y * stride;
                int gy = (y - mY) / cellSize;
                if (gy < 0 || gy >= gridH) continue;

                for (int x = mX + 2; x < w - mX - 2; x++)
                {
                    int gx = (x - mX) / cellSize;
                    if (gx < 0 || gx >= gridW) continue;

                    totalCount[gx, gy]++;

                    int px = rowOff + x * 4;
                    byte b = bytes[px], g = bytes[px + 1], r = bytes[px + 2];

                    bool isFogColor;
                    if (!adaptiveMode)
                    {
                        int rg = r - g;
                        int gb = g - b;
                        int rb = r - b;
                        isFogColor = r >= 105 && r <= 140
                                  && g >= 86 && g <= 120
                                  && b >= 72 && b <= 104
                                  && rg >= 8 && rg <= 28
                                  && gb >= 6 && gb <= 26
                                  && rb >= 18 && rb <= 48;
                    }
                    else
                    {
                        int luma = (r + g + b) / 3;
                        int maxC = Math.Max(r, Math.Max(g, b));
                        int minC = Math.Min(r, Math.Min(g, b));
                        isFogColor = luma >= medianSmoothLuma + 8 && luma <= medianSmoothLuma + 35
                                  && (maxC - minC) <= 45
                                  && r >= g - 3 && g >= b - 3;
                    }

                    if (isFogColor && IsLocallySmooth(bytes, stride, x, y, maxDelta: adaptiveMode ? 5 : 6))
                    {
                        fogCount[gx, gy]++;
                    }
                }
            }

            // Mark grid cells where >= 45% of pixels are smooth fog
            var isFogCell = new bool[gridW, gridH];
            for (int gx = 0; gx < gridW; gx++)
            {
                for (int gy = 0; gy < gridH; gy++)
                {
                    if (totalCount[gx, gy] > 0 && (double)fogCount[gx, gy] / totalCount[gx, gy] >= 0.45)
                    {
                        isFogCell[gx, gy] = true;
                    }
                }
            }

            // Connected-component filtering: keep ONLY continuous fog blobs (>= 4 cells)
            var visited = new bool[gridW, gridH];
            var validFogCells = new List<(int gx, int gy, int pxCount)>();
            int minBlobCells = adaptiveMode ? 6 : 4;

            for (int gx = 0; gx < gridW; gx++)
            {
                for (int gy = 0; gy < gridH; gy++)
                {
                    if (!isFogCell[gx, gy] || visited[gx, gy]) continue;

                    var comp = new List<(int gx, int gy, int pxCount)>();
                    var q = new Queue<(int x, int y)>();
                    q.Enqueue((gx, gy));
                    visited[gx, gy] = true;

                    while (q.Count > 0)
                    {
                        var (ux, uy) = q.Dequeue();
                        comp.Add((ux, uy, fogCount[ux, uy]));

                        int[] dx4 = { -1, 1, 0, 0 };
                        int[] dy4 = { 0, 0, -1, 1 };
                        for (int k = 0; k < 4; k++)
                        {
                            int nx = ux + dx4[k];
                            int ny = uy + dy4[k];
                            if (nx >= 0 && nx < gridW && ny >= 0 && ny < gridH && isFogCell[nx, ny] && !visited[nx, ny])
                            {
                                visited[nx, ny] = true;
                                q.Enqueue((nx, ny));
                            }
                        }
                    }

                    if (comp.Count >= minBlobCells)
                    {
                        validFogCells.AddRange(comp);
                    }
                }
            }

            int totalFogPixels = validFogCells.Sum(c => c.pxCount);
            if (validFogCells.Count < minBlobCells || totalFogPixels < 120)
            {
                return new MiniMapFogDirection { HasFog = false, FogPixelCount = totalFogPixels };
            }

            // Compute inverse-distance-squared weighted vector from player center toward nearest fog border
            double sumX = 0.0, sumY = 0.0, sumW = 0.0;
            double nearestDist = double.MaxValue;

            foreach (var cell in validFogCells)
            {
                double cellX = mX + (cell.gx + 0.5) * cellSize;
                double cellY = mY + (cell.gy + 0.5) * cellSize;
                double dx = cellX - cx;
                double dy = cellY - cy;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                if (dist < minCenterDist) continue;

                if (dist < nearestDist) nearestDist = dist;

                double weight = cell.pxCount / (dist * dist);
                sumX += dx * weight;
                sumY += dy * weight;
                sumW += weight;
            }

            if (sumW <= 0.0)
                return new MiniMapFogDirection { HasFog = false, FogPixelCount = totalFogPixels };

            double avgDx = sumX / sumW;
            double avgDy = sumY / sumW;
            double mag = Math.Sqrt(avgDx * avgDx + avgDy * avgDy);
            if (mag < 1e-3)
                return new MiniMapFogDirection { HasFog = false, FogPixelCount = totalFogPixels };

            double uxNorm = avgDx / mag;
            double uyNorm = avgDy / mag;

            string keys;
            if (Math.Abs(uxNorm) >= 0.38 && Math.Abs(uyNorm) >= 0.38)
            {
                string vKey = uyNorm < 0 ? "W" : "S";
                string hKey = uxNorm < 0 ? "A" : "D";
                keys = vKey + hKey;
            }
            else if (Math.Abs(uxNorm) >= Math.Abs(uyNorm))
            {
                keys = uxNorm < 0 ? "A" : "D";
            }
            else
            {
                keys = uyNorm < 0 ? "W" : "S";
            }

            return new MiniMapFogDirection
            {
                HasFog = true,
                FogPixelCount = totalFogPixels,
                DirX = Math.Round(avgDx, 1),
                DirY = Math.Round(avgDy, 1),
                NearestDistance = Math.Round(nearestDist, 1),
                Keys = keys
            };
        }
    }
}
