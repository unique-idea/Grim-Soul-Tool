using Engine.Enums;
using Engine.Models;
using Engine.References.Models;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using UI.Models;

namespace UI.Windows
{
    public partial class ToolbarWindow
    {
        private readonly SemaphoreSlim _inventoryLock = new(1, 1);

        // Chest reference single-slot size (95x93 px/slot = 475x465 for 5x5) used as a secondary pass ONLY for Unknown slots
        // so ItemsRegistry thresholds calibrated on Chest (R6) also match cleanly on larger Inventory (R3) slots
        // without altering any color rules in ItemsRegistry.
        private const int InventoryNormalizedRefSlotWidth = 95;
        private const int InventoryNormalizedRefSlotHeight = 93;

        /// <summary>
        /// Structured snapshot of a single Region 3 (Inventory 5x5) scan pass.
        /// Ready to be reused both by the temporary test loop and by future trigger-based logic.
        /// </summary>
        public sealed class InventorySlotTarget
        {
            public int Row { get; init; }
            public int Col { get; init; }
            public int ScreenX { get; init; }
            public int ScreenY { get; init; }
            public ChestSlotResult Slot { get; init; } = null!;
            public string SlotLabel => $"{Row + 1}x{Col + 1}";
        }

        public sealed class InventoryScanResult
        {
            public bool IsOpen { get; init; }
            public List<ChestSlotResult> AllSlots { get; init; } = new();
            public bool Slot1ToolOk { get; init; }
            public bool Slot2ToolOk { get; init; }
            public List<InventorySlotTarget> ToolSlotsToRemove { get; init; } = new();
            public List<InventorySlotTarget> ToolSlotsNeedCraft { get; init; } = new();
            public List<InventorySlotTarget> OtherItems { get; init; } = new();
        }

        /// <summary>
        /// R3: Inventory Pipeline entry point (currently driven by a temporary test loop; later triggered on demand).
        /// Reuses IChestScanner (5x5 grid + ItemsRegistry color rules).
        /// </summary>
        private async Task ExecuteInventoryPipelineAsync(SubRegion region)
        {
            await ProcessInventoryAsync(performActions: true);
        }

        /// <summary>
        /// Captures and scans Region 3 (Inventory 5x5) using ChestScanner + ItemsRegistry color rules.
        /// When performActions is true:
        ///   1) Removes any disabled (unchecked) items in slots 1x3..5x5 (Click -> R -> O, same as Chest).
        ///   2) Checks slots 1x1 & 1x2 individually (reserved Farming Tools):
        ///      - If 1x1 is missing/replaced: remove 1x1 (if occupied), then craft via [Num9 -> Num7 -> C -> P],
        ///        re-scan ONLY slot 1x1 and retry until 1x1 has Farming Tools.
        ///      - If 1x2 is missing/replaced: remove 1x2 (if occupied), then craft via [Num9 -> Num8 -> C -> P],
        ///        re-scan ONLY slot 1x2 and retry until 1x2 has Farming Tools.
        ///      - Only after BOTH 1x1 and 1x2 are verified (2-slot check) to have Farming Tools, press [X] to finish.
        /// </summary>
        public async Task<InventoryScanResult> ProcessInventoryAsync(bool performActions = true)
        {
            if (!await _inventoryLock.WaitAsync(0))
                return new InventoryScanResult { IsOpen = false };

            try
            {
                Rect bounds = _overlay.GetSubRegionScreenBounds(3);
                if (bounds.IsEmpty || bounds.Width <= 20 || bounds.Height <= 20)
                    return new InventoryScanResult { IsOpen = false };

                int invX = (int)Math.Round(bounds.X);
                int invY = (int)Math.Round(bounds.Y);
                int invW = (int)Math.Round(bounds.Width);
                int invH = (int)Math.Round(bounds.Height);

                var allItems = ItemsRegistry.GetDefaultItems();

                // Capture R3 once: check IsOpen AND scan all 25 slots from the same bitmap
                var (isOpen, slots) = await Task.Run(() => CaptureAndScanInventoryWithUnknownFallback(invX, invY, invW, invH, allItems));
                if (!isOpen)
                {
                    _terminalLog.Log(3, "inventory: CLOSED");
                    return new InventoryScanResult { IsOpen = false };
                }

                if (slots == null || slots.Count == 0)
                {
                    _terminalLog.Log(3, "inventory: OPEN | no slots detected");
                    return new InventoryScanResult { IsOpen = true };
                }

                double cellW = (double)invW / 5.0;
                double cellH = (double)invH / 5.0;

                InventorySlotTarget ToTarget(ChestSlotResult s) => new()
                {
                    Row = s.Row,
                    Col = s.Col,
                    ScreenX = (int)Math.Round(invX + (s.Col + 0.5) * cellW),
                    ScreenY = (int)Math.Round(invY + (s.Row + 0.5) * cellH),
                    Slot = s
                };

                var toolSlotsToRemove = new List<InventorySlotTarget>();
                var toolSlotsNeedCraft = new List<InventorySlotTarget>();
                var otherItems = new List<InventorySlotTarget>();

                var slot1 = slots.FirstOrDefault(s => s.Row == 0 && s.Col == 0);
                var slot2 = slots.FirstOrDefault(s => s.Row == 0 && s.Col == 1);

                bool slot1Ok = EvaluateToolSlot(slot1, ToTarget, toolSlotsToRemove, toolSlotsNeedCraft, out string slot1Status);
                bool slot2Ok = EvaluateToolSlot(slot2, ToTarget, toolSlotsToRemove, toolSlotsNeedCraft, out string slot2Status);

                int otherEmptyCount = 0;
                foreach (var s in slots)
                {
                    // First 2 slots (1x1, 1x2) are reserved for farming tools
                    if (s.Row == 0 && (s.Col == 0 || s.Col == 1))
                        continue;

                    if (s.HasItem && s.Item != null)
                    {
                        otherItems.Add(ToTarget(s));
                    }
                    else
                    {
                        otherEmptyCount++;
                    }
                }

                _terminalLog.Log(3, $"inventory: OPEN | tools => 1x1: {slot1Status} | 1x2: {slot2Status}");

                if (otherItems.Any())
                {
                    string itemsStr = string.Join(", ", otherItems.Select(t => $"{t.SlotLabel}: {t.Slot.ItemDisplayName}"));
                    _terminalLog.Log(3, $"items ({otherItems.Count}): {itemsStr} | empty: {otherEmptyCount}");
                }
                else
                {
                    _terminalLog.Log(3, $"items (0): none | empty: {otherEmptyCount}");
                }

                if (performActions && _isScanning)
                {
                    // Step 1: Remove any disabled (unchecked in ItemRegistry UI) items in slots 1x3..5x5 (same as Chest)
                    var selectedItems = _itemList.GetSelectedItems();
                    foreach (var target in otherItems)
                    {
                        if (!_isScanning) break;

                        bool isEnabled = selectedItems.Any(sel =>
                            sel.Name == target.Slot.Item!.Name ||
                            (!string.IsNullOrEmpty(sel.DisplayName) && sel.DisplayName == target.Slot.ItemDisplayName));

                        if (!isEnabled)
                        {
                            await RemoveInventorySlotAsync(target, $"{target.Slot.ItemDisplayName} (Disabled)");
                        }
                    }

                    // Step 2: Repair/craft missing or replaced Farming Tools individually.
                    // Because slots 1x3..5x5 are already cleaned in Step 1, all re-scans during/after crafting
                    // scan ONLY slots 1x1 and 1x2 (never all 25 slots).
                    if (_isScanning && (!slot1Ok || !slot2Ok))
                    {
                        if (!slot1Ok && _isScanning)
                        {
                            slot1Ok = await RepairAndCraftToolSlotAsync(
                                targetCol: 0,
                                currentSlot: slot1,
                                invX: invX, invY: invY, invW: invW, invH: invH,
                                allItems: allItems,
                                toTarget: ToTarget);
                        }

                        if (!slot2Ok && _isScanning)
                        {
                            // Refresh ONLY slot 1x2 after repairing 1x1
                            var latestSlot2 = await Task.Run(() => ScanSingleInventorySlot(invX, invY, invW, invH, row: 0, col: 1, allItems));
                            slot2Ok = latestSlot2 != null && latestSlot2.HasItem && latestSlot2.Item?.Name == ItemName.FarmingTools;

                            if (!slot2Ok && _isScanning)
                            {
                                slot2Ok = await RepairAndCraftToolSlotAsync(
                                    targetCol: 1,
                                    currentSlot: latestSlot2,
                                    invX: invX, invY: invY, invW: invW, invH: invH,
                                    allItems: allItems,
                                    toTarget: ToTarget);
                            }
                        }

                        // Final 2-slot verification: scan ONLY 1x1 and 1x2 before pressing X
                        if (_isScanning)
                        {
                            var f1 = await Task.Run(() => ScanSingleInventorySlot(invX, invY, invW, invH, row: 0, col: 0, allItems));
                            var f2 = await Task.Run(() => ScanSingleInventorySlot(invX, invY, invW, invH, row: 0, col: 1, allItems));
                            slot1Ok = f1 != null && f1.HasItem && f1.Item?.Name == ItemName.FarmingTools;
                            slot2Ok = f2 != null && f2.HasItem && f2.Item?.Name == ItemName.FarmingTools;

                            if (slot1Ok && slot2Ok)
                            {
                                _terminalLog.Log(3, "craft tools: verified 1x1 & 1x2 BOTH have Farming Tools -> closing with [X]!");
                                await DelayWhileScanningAsync(500);
                                if (_isScanning)
                                {
                                    await Task.Run(() => _action.PressX());
                                    await DelayWhileScanningAsync(500);
                                }
                            }
                            else
                            {
                                _terminalLog.Log(3, $"craft tools: incomplete (1x1={slot1Ok}, 1x2={slot2Ok}) -> skipping [X] until both tools are present.");
                            }
                        }
                    }
                }

                return new InventoryScanResult
                {
                    IsOpen = true,
                    AllSlots = slots,
                    Slot1ToolOk = slot1Ok,
                    Slot2ToolOk = slot2Ok,
                    ToolSlotsToRemove = toolSlotsToRemove,
                    ToolSlotsNeedCraft = toolSlotsNeedCraft,
                    OtherItems = otherItems
                };
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Inventory Pipeline Error]: {ex.Message}");
                return new InventoryScanResult { IsOpen = false };
            }
            finally
            {
                _inventoryLock.Release();
            }
        }

        /// <summary>
        /// Scan-only wrapper (no clicks/removals/crafting) for read-only inspection.
        /// </summary>
        public Task<InventoryScanResult> ScanInventoryAsync() => ProcessInventoryAsync(performActions: false);

        /// <summary>
        /// Removes an item at the given Inventory slot using the exact same sequence as Chest:
        /// Click slot center -> 250ms -> Press R -> 500ms -> Press O -> 700ms.
        /// </summary>
        private async Task RemoveInventorySlotAsync(InventorySlotTarget target, string reason)
        {
            if (!_isScanning) return;

            _terminalLog.Log(3, $"Slot {target.SlotLabel}: {reason} -> Removing (Click -> R -> O)...");

            await Task.Run(() => _action.ClickAt(target.ScreenX, target.ScreenY));
            await DelayWhileScanningAsync(250);
            if (!_isScanning) return;

            await Task.Run(() => _action.PressR());
            await DelayWhileScanningAsync(500);
            if (!_isScanning) return;

            await Task.Run(() => _action.PressO());
            await DelayWhileScanningAsync(700);
        }

        /// <summary>
        /// Repairs a single tool slot (1x1 => Num9 -> Num7 -> C -> P; 1x2 => Num9 -> Num8 -> C -> P),
        /// re-scanning ONLY that single slot after each craft pass and retrying until it contains Farming Tools.
        /// </summary>
        private async Task<bool> RepairAndCraftToolSlotAsync(
            int targetCol,
            ChestSlotResult? currentSlot,
            int invX, int invY, int invW, int invH,
            List<Item> allItems,
            Func<ChestSlotResult, InventorySlotTarget> toTarget)
        {
            const int maxCraftRetries = 5;
            string slotLabel = $"1x{targetCol + 1}";
            string toolKeyLabel = targetCol == 0 ? "Num7" : "Num8";

            // If slot currently has a non-tool item, remove it first
            if (currentSlot != null && currentSlot.HasItem && currentSlot.Item?.Name != ItemName.FarmingTools)
            {
                await RemoveInventorySlotAsync(toTarget(currentSlot), $"{currentSlot.ItemDisplayName} (Not Farming Tool)");
                if (!_isScanning) return false;
            }

            for (int attempt = 1; attempt <= maxCraftRetries && _isScanning; attempt++)
            {
                _terminalLog.Log(3, $"craft {slotLabel} (attempt {attempt}/{maxCraftRetries}): [Num9] -> [{toolKeyLabel}] -> [C] -> [P]");

                await DelayWhileScanningAsync(450);
                if (!_isScanning) return false;

                // 1. Open Craft Menu (Numpad 9)
                await Task.Run(() => _action.Press9());
                await DelayWhileScanningAsync(900);
                if (!_isScanning) return false;

                // 2. Select Tool recipe (1x1 -> Numpad 7, 1x2 -> Numpad 8)
                if (targetCol == 0)
                    await Task.Run(() => _action.Press7());
                else
                    await Task.Run(() => _action.Press8());
                await DelayWhileScanningAsync(800);
                if (!_isScanning) return false;

                // 3. Craft (C)
                await Task.Run(() => _action.PressC(ignoreBlock: true));
                await DelayWhileScanningAsync(900);
                if (!_isScanning) return false;

                // 4. Return to Inventory view (P)
                await Task.Run(() => _action.PressP(ignoreBlock: true));
                await DelayWhileScanningAsync(1000);
                if (!_isScanning) return false;

                // 5. Re-scan ONLY the target slot (1x1 or 1x2) instead of all 25 slots
                var checkSlot = await Task.Run(() => ScanSingleInventorySlot(invX, invY, invW, invH, row: 0, col: targetCol, allItems));

                if (checkSlot != null && checkSlot.HasItem && checkSlot.Item?.Name == ItemName.FarmingTools)
                {
                    _terminalLog.Log(3, $"craft {slotLabel}: verified OK (Farming Tools detected)!");
                    return true;
                }

                // If slot got filled with a non-tool item, remove it before retrying
                if (checkSlot != null && checkSlot.HasItem && checkSlot.Item?.Name != ItemName.FarmingTools)
                {
                    _terminalLog.Log(3, $"craft {slotLabel}: still replaced by {checkSlot.ItemDisplayName} -> removing & retrying...");
                    await RemoveInventorySlotAsync(toTarget(checkSlot), $"{checkSlot.ItemDisplayName} (Not Farming Tool)");
                }
                else
                {
                    _terminalLog.Log(3, $"craft {slotLabel}: still EMPTY after craft -> retrying sequence...");
                }
            }

            _terminalLog.Log(3, $"craft {slotLabel}: max retries ({maxCraftRetries}) reached without detecting Farming Tools.");
            return false;
        }

        /// <summary>
        /// Captures Region 3 once, checks if Inventory is open, runs Pass 1 on all 25 slots,
        /// and runs Pass 2 (95x93 Chest reference scale) ONLY on individual Unknown slots.
        /// </summary>
        private (bool IsOpen, List<ChestSlotResult> Slots) CaptureAndScanInventoryWithUnknownFallback(
            int invX, int invY, int invW, int invH, List<Item> allItems)
        {
            using var nativeBmp = new Bitmap(invW, invH, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(nativeBmp))
            {
                g.CopyFromScreen(invX, invY, 0, 0, new System.Drawing.Size(invW, invH), CopyPixelOperation.SourceCopy);
            }

            if (!_chestScanner.CheckIsChestOpenFromBitmap(nativeBmp))
                return (false, new List<ChestSlotResult>());

            // Pass 1: Scan all 25 slots at native R3 capture size
            var slots = _chestScanner.ScanChestSlotsFromBitmap(nativeBmp, rows: 5, cols: 5, allItems);
            if (slots == null || slots.Count == 0)
                return (true, new List<ChestSlotResult>());

            // Pass 2: Re-scan ONLY the slot(s) that returned Unknown (resized individually to Chest's 95x93 slot scale)
            double cellW = (double)invW / 5.0;
            double cellH = (double)invH / 5.0;
            bool slotSizeDiffers = Math.Abs(cellW - InventoryNormalizedRefSlotWidth) > 3.0
                                || Math.Abs(cellH - InventoryNormalizedRefSlotHeight) > 3.0;

            if (slotSizeDiffers)
            {
                for (int i = 0; i < slots.Count; i++)
                {
                    var s = slots[i];
                    if (s.HasItem && s.Item != null && s.Item.Name == ItemName.Unknown)
                    {
                        int startX = (int)Math.Round(s.Col * cellW);
                        int startY = (int)Math.Round(s.Row * cellH);
                        int endX = (int)Math.Round((s.Col + 1) * cellW);
                        int endY = (int)Math.Round((s.Row + 1) * cellH);
                        int slotW = Math.Max(1, Math.Min(endX, invW) - startX);
                        int slotH = Math.Max(1, Math.Min(endY, invH) - startY);

                        using var normSlotBmp = ResizeRectToReferenceSlot(nativeBmp, new Rectangle(startX, startY, slotW, slotH));
                        var normMatch = _chestScanner.ScanSingleSlotFromBitmap(normSlotBmp, s.Row, s.Col, allItems);
                        if (normMatch.HasItem && normMatch.Item != null && normMatch.Item.Name != ItemName.Unknown)
                        {
                            slots[i] = normMatch;
                        }
                    }
                }
            }

            return (true, slots);
        }

        /// <summary>
        /// Fast single-slot screen capture & scan (used exclusively for re-checking 1x1 and 1x2 after crafting tools).
        /// </summary>
        private ChestSlotResult ScanSingleInventorySlot(
            int invX, int invY, int invW, int invH, int row, int col, List<Item> allItems)
        {
            double cellW = (double)invW / 5.0;
            double cellH = (double)invH / 5.0;
            int startX = (int)Math.Round(col * cellW);
            int startY = (int)Math.Round(row * cellH);
            int endX = (int)Math.Round((col + 1) * cellW);
            int endY = (int)Math.Round((row + 1) * cellH);
            int slotW = Math.Max(1, Math.Min(endX, invW) - startX);
            int slotH = Math.Max(1, Math.Min(endY, invH) - startY);

            using var slotBmp = new Bitmap(slotW, slotH, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(slotBmp))
            {
                g.CopyFromScreen(invX + startX, invY + startY, 0, 0, new System.Drawing.Size(slotW, slotH), CopyPixelOperation.SourceCopy);
            }

            var result = _chestScanner.ScanSingleSlotFromBitmap(slotBmp, row, col, allItems);

            // If single slot came back Unknown, re-check ONLY this 1 slot at Chest's 95x93 reference scale
            if (result.HasItem && result.Item != null && result.Item.Name == ItemName.Unknown &&
                (Math.Abs(slotW - InventoryNormalizedRefSlotWidth) > 3 || Math.Abs(slotH - InventoryNormalizedRefSlotHeight) > 3))
            {
                using var normSlotBmp = ResizeRectToReferenceSlot(slotBmp, new Rectangle(0, 0, slotW, slotH));
                var normMatch = _chestScanner.ScanSingleSlotFromBitmap(normSlotBmp, row, col, allItems);
                if (normMatch.HasItem && normMatch.Item != null && normMatch.Item.Name != ItemName.Unknown)
                {
                    result = normMatch;
                }
            }

            return result;
        }

        private static Bitmap ResizeRectToReferenceSlot(Bitmap source, Rectangle srcRect)
        {
            var dst = new Bitmap(InventoryNormalizedRefSlotWidth, InventoryNormalizedRefSlotHeight, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(source, new Rectangle(0, 0, InventoryNormalizedRefSlotWidth, InventoryNormalizedRefSlotHeight), srcRect, GraphicsUnit.Pixel);
            }
            return dst;
        }

        private static bool EvaluateToolSlot(
            ChestSlotResult? slot,
            Func<ChestSlotResult, InventorySlotTarget> toTarget,
            List<InventorySlotTarget> toRemove,
            List<InventorySlotTarget> needCraft,
            out string statusText)
        {
            if (slot == null || !slot.HasItem || slot.Item == null)
            {
                if (slot != null) needCraft.Add(toTarget(slot));
                statusText = "EMPTY (need craft)";
                return false;
            }

            if (slot.Item.Name == ItemName.FarmingTools)
            {
                statusText = "OK (Farming Tools)";
                return true;
            }

            var target = toTarget(slot);
            toRemove.Add(target);
            needCraft.Add(target);
            statusText = $"REPLACED ({slot.ItemDisplayName} -> remove & craft)";
            return false;
        }
    }
}
