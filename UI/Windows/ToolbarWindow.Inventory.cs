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
        private readonly SemaphoreSlim _hpStartLock = new(1, 1);
        private volatile bool _isEmergencyCombatInterrupt = false;
        private bool _isInventoryCheckActive = false;  // Blocks R2 MiniMap stationary-P retry while pausing & checking Inventory
        private bool _isInventoryUiOpen = false;       // Blocks R1 Healthbar & R5 EnemyBar only while Inventory UI is actually open
        private bool _isChestLootingActive = false;    // Blocks R1 Healthbar & R5 EnemyBar while Chest UI is open
        private bool IsContainerUiOpen => _isInventoryUiOpen || _isChestLootingActive;
        private double _inventoryCheckElapsedSec = 0.0;
        private DateTime? _inventoryCheckLastTickUtc = null;
        private const double PeriodicInventoryCheckIntervalSeconds = 30.0;

        /// <summary>
        /// Advances the 30s periodic Inventory check accumulator ONLY while outside Chest/Inventory UI.
        /// Opening Chest or Inventory PAUSES the clock instead of resetting accumulated seconds back to 0.
        /// </summary>
        private void TickInventoryCheckClock()
        {
            DateTime now = DateTime.UtcNow;
            if (IsContainerUiOpen || _isInventoryCheckActive)
            {
                _inventoryCheckLastTickUtc = now;
                return;
            }

            if (_inventoryCheckLastTickUtc.HasValue)
            {
                double delta = (now - _inventoryCheckLastTickUtc.Value).TotalSeconds;
                if (delta > 0 && delta < 15.0)
                {
                    _inventoryCheckElapsedSec += delta;
                }
            }
            _inventoryCheckLastTickUtc = now;
        }

        private void PauseInventoryCheckClock()
        {
            if (_inventoryCheckLastTickUtc.HasValue && !IsContainerUiOpen)
            {
                double delta = (DateTime.UtcNow - _inventoryCheckLastTickUtc.Value).TotalSeconds;
                if (delta > 0 && delta < 15.0)
                {
                    _inventoryCheckElapsedSec += delta;
                }
            }
            _inventoryCheckLastTickUtc = null;
        }

        private void ResumeInventoryCheckClock()
        {
            _inventoryCheckLastTickUtc = DateTime.UtcNow;
        }

        private void ResetInventoryCheckClock()
        {
            _inventoryCheckElapsedSec = 0.0;
            _inventoryCheckLastTickUtc = DateTime.UtcNow;
        }

        /// <summary>
        /// Starts R8 (HP Start) scan loop strictly while Inventory UI is open,
        /// synced to R8's customizable ScanIntervalMs.
        /// </summary>
        private void StartHpStartMonitorLoop()
        {
            if (!_isScanning) return;

            void StartOnUiThread()
            {
                if (!_isScanning || !_isInventoryUiOpen) return;
                if (_subRegionTimers.TryGetValue(8, out var timer))
                {
                    var r8 = _overlay.SubRegions.FirstOrDefault(r => r.Id == 8);
                    if (r8 != null)
                    {
                        timer.Interval = TimeSpan.FromMilliseconds(Math.Max(50, r8.ScanIntervalMs));
                    }

                    if (!timer.IsEnabled)
                    {
                        timer.Start();
                        _terminalLog.Log(8, $"hp start: monitor STARTED (Inventory open, interval: {timer.Interval.TotalMilliseconds:0}ms)");
                    }

                    if (r8 != null && r8.IsVisible)
                    {
                        _ = ExecuteHpStartPipelineAsync(r8);
                    }
                }
            }

            if (Dispatcher.CheckAccess())
                StartOnUiThread();
            else
                Dispatcher.BeginInvoke(StartOnUiThread);
        }

        /// <summary>
        /// Stops R8 (HP Start) scan loop immediately once Inventory UI is closed.
        /// </summary>
        private void StopHpStartMonitorLoop()
        {
            void StopOnUiThread()
            {
                if (_isInventoryUiOpen && _isScanning) return;
                if (_subRegionTimers.TryGetValue(8, out var timer) && timer.IsEnabled)
                {
                    timer.Stop();
                    _terminalLog.Log(8, "hp start: monitor STOPPED (Inventory closed)");
                }
            }

            if (Dispatcher.CheckAccess())
                StopOnUiThread();
            else
                Dispatcher.BeginInvoke(StopOnUiThread);
        }

        /// <summary>
        /// R8: HP Start Pipeline — runs ONLY while Inventory UI is open.
        /// Scans OCR TEXT ONLY for current HP, computes % against Max HP from R1 (Healthbar);
        /// if HP % drops below the configured threshold (default 50%), immediately aborts ongoing Inventory actions,
        /// presses [X] to close Inventory, stops the R8 monitor loop, and enters combat.
        /// </summary>
        private async Task ExecuteHpStartPipelineAsync(SubRegion region)
        {
            if (!_isScanning || !_isInventoryUiOpen || _isEmergencyCombatInterrupt)
                return;

            using var actionCtx = Engine.Services.Implements.Action.BeginContext(8, "Region HP Start (Emergency)");

            if (!await _hpStartLock.WaitAsync(0))
                return;

            try
            {
                if (!_isScanning || !_isInventoryUiOpen || _isEmergencyCombatInterrupt)
                    return;

                Rect bounds = _overlay.GetSubRegionScreenBounds(8);
                if (bounds.IsEmpty || bounds.Width <= 4 || bounds.Height <= 4)
                    return;

                int x = (int)Math.Round(bounds.X);
                int y = (int)Math.Round(bounds.Y);
                int w = (int)Math.Round(bounds.Width);
                int h = (int)Math.Round(bounds.Height);

                // Always pull Max HP from Region 1 (Healthbar)
                var r1 = _overlay.SubRegions.FirstOrDefault(r => r.Id == 1);
                int maxHp = (r1 != null && r1.MaxHealthValue > 0) ? r1.MaxHealthValue : 120;
                int alertThreshold = region.HealThresholdPercent > 0 ? region.HealThresholdPercent : 50;

                var info = await _healthBarScanner.ScanSingleHpBoxFromScreenAsync(x, y, w, h, maxHp);

                if (info.OcrCurrentHp < 0 || info.FinalHealthPercentage < 0)
                {
                    string rawDisp = string.IsNullOrWhiteSpace(info.RawOcrText) ? "(empty)" : $"\"{info.RawOcrText}\"";
                    _terminalLog.Log(8, $"hp start: N/A (raw: {rawDisp}) | max(R1): {maxHp} | alert < {alertThreshold}%");
                    return;
                }

                _terminalLog.Log(8, $"hp start: {info.OcrCurrentHp}/{maxHp} ({info.FinalHealthPercentage:F0}%) [{info.DetectionMethod}] | alert < {alertThreshold}%");

                // Trigger emergency combat abort when OCR current HP % < threshold while Inventory UI is open
                if (info.FinalHealthPercentage < alertThreshold && _isInventoryUiOpen && _isScanning)
                {
                    bool wasDuringInventory = _isInventoryCheckActive || _isInventoryUiOpen;
                    bool wasDuringCombatLoot = _isCombatActive;

                    _isEmergencyCombatInterrupt = true;
                    _terminalLog.Log(8, $"EMERGENCY: HP {info.OcrCurrentHp}/{maxHp} ({info.FinalHealthPercentage:F0}%) < {alertThreshold}% while UI open -> pressing [X], aborting UI & entering combat!");
                    _terminalLog.Log(5, $"EMERGENCY (HP Start {info.OcrCurrentHp}/{maxHp} = {info.FinalHealthPercentage:F0}% < {alertThreshold}%) -> closing UI [X] & fighting!");

                    // Press X immediately to close Chest / Inventory UI
                    await Task.Run(() => _action.PressX());
                    await DelayWhileScanningAsync(350);

                    // Verify Chest (R6) & Inventory (R3) are closed (retry X up to 2 more times if still open)
                    Rect r3Bounds = _overlay.GetSubRegionScreenBounds(3);
                    Rect r6Bounds = _overlay.GetSubRegionScreenBounds(6);
                    for (int retry = 0; retry < 2 && _isScanning; retry++)
                    {
                        bool r3Open = !r3Bounds.IsEmpty && r3Bounds.Width > 20 && r3Bounds.Height > 20
                            && await Task.Run(() => _chestScanner.IsChestOpen((int)Math.Round(r3Bounds.X), (int)Math.Round(r3Bounds.Y), (int)Math.Round(r3Bounds.Width), (int)Math.Round(r3Bounds.Height)));
                        bool r6Open = !r6Bounds.IsEmpty && r6Bounds.Width > 20 && r6Bounds.Height > 20
                            && await Task.Run(() => _chestScanner.IsChestOpen((int)Math.Round(r6Bounds.X), (int)Math.Round(r6Bounds.Y), (int)Math.Round(r6Bounds.Width), (int)Math.Round(r6Bounds.Height)));
                        if (!r3Open && !r6Open) break;

                        await Task.Run(() => _action.PressX());
                        await DelayWhileScanningAsync(350);
                    }

                    // Release container UI locks so R1/R5 wake up and stop R8 monitor loop immediately
                    _isInventoryUiOpen = false;
                    _isChestLootingActive = false;
                    _isInventoryCheckActive = false;
                    StopHpStartMonitorLoop();
                    ResetInventoryCheckClock();

                    // If we were interrupted during Inventory (outside combat lock), immediately enter Enemy Combat pipeline!
                    // (If we were interrupted during Chest loot inside CheckEnemyCombatPipelineAsync, it detects _isEmergencyCombatInterrupt and re-enters combat itself.)
                    if (!wasDuringCombatLoot && _isScanning)
                    {
                        await DelayWhileScanningAsync(150);
                        _isEmergencyCombatInterrupt = false;
                        _ = CheckEnemyCombatPipelineAsync(forceEngageCombat: true, resumeFarmingAfter: wasDuringInventory);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[R8 HP Start Pipeline Error]: {ex.Message}");
            }
            finally
            {
                _hpStartLock.Release();
            }
        }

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
            using var actionCtx = Engine.Services.Implements.Action.BeginContext(3, "Region Inventory");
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
        public async Task<InventoryScanResult> ProcessInventoryAsync(bool performActions = true, bool closeWhenDone = false)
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

                // Pause Player HP (R1), Enemy Bar (R5), and 30s Inventory clock while Inventory UI is open, and start R8 HP Start loop
                PauseInventoryCheckClock();
                _isInventoryUiOpen = true;
                StartHpStartMonitorLoop();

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

                if (performActions && _isScanning && !_isEmergencyCombatInterrupt)
                {
                    // Step 1: Remove any disabled (unchecked in ItemRegistry UI) items in slots 1x3..5x5 (same as Chest)
                    var selectedItems = _itemList.GetSelectedItems();
                    foreach (var target in otherItems)
                    {
                        if (!_isScanning || _isEmergencyCombatInterrupt) break;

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
                    if (_isScanning && !_isEmergencyCombatInterrupt && (!slot1Ok || !slot2Ok))
                    {
                        if (!slot1Ok && _isScanning && !_isEmergencyCombatInterrupt)
                        {
                            slot1Ok = await RepairAndCraftToolSlotAsync(
                                targetCol: 0,
                                currentSlot: slot1,
                                invX: invX, invY: invY, invW: invW, invH: invH,
                                allItems: allItems,
                                toTarget: ToTarget);
                        }

                        if (!slot2Ok && _isScanning && !_isEmergencyCombatInterrupt)
                        {
                            // Refresh ONLY slot 1x2 after repairing 1x1
                            var latestSlot2 = await Task.Run(() => ScanSingleInventorySlot(invX, invY, invW, invH, row: 0, col: 1, allItems));
                            slot2Ok = latestSlot2 != null && latestSlot2.HasItem && latestSlot2.Item?.Name == ItemName.FarmingTools;

                            if (!slot2Ok && _isScanning && !_isEmergencyCombatInterrupt)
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
                        if (_isScanning && !_isEmergencyCombatInterrupt)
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

                    // When triggered from farming loop (closeWhenDone = true), guarantee Inventory is CLOSED via [X]
                    // (retrying up to 6 times until confirmed closed) before returning so P is never pressed while open.
                    if (closeWhenDone && _isScanning && !_isCombatActive && !_isEmergencyCombatInterrupt)
                    {
                        for (int closeAttempt = 1; closeAttempt <= 6 && _isScanning && !_isCombatActive && !_isEmergencyCombatInterrupt; closeAttempt++)
                        {
                            bool stillOpen = await Task.Run(() => _chestScanner.IsChestOpen(invX, invY, invW, invH));
                            if (!stillOpen)
                            {
                                if (closeAttempt > 1)
                                {
                                    _terminalLog.Log(3, "inventory: confirmed CLOSED.");
                                }
                                break;
                            }

                            _terminalLog.Log(3, $"inventory: still OPEN -> closing (press: X, attempt {closeAttempt}/6)");
                            await Task.Run(() => _action.PressX());
                            await DelayWhileScanningAsync(500);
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
                _isInventoryUiOpen = false;
                StopHpStartMonitorLoop();
                ResetInventoryCheckClock(); // Fresh 30s countdown starts ONLY after Inventory UI closes
                _inventoryLock.Release();
            }
        }

        /// <summary>
        /// Scan-only wrapper (no clicks/removals/crafting) for read-only inspection.
        /// </summary>
        public Task<InventoryScanResult> ScanInventoryAsync() => ProcessInventoryAsync(performActions: false);

        /// <summary>
        /// Periodic (every 15s during auto-farming) Inventory check trigger:
        /// 1) Set _isInventoryCheckActive = true (prevents R2 MiniMap stationary check from re-pressing P!)
        /// 2) Press F to pause farming, then check Mini Map until player has stopped moving
        /// 3) Press X to open Inventory (pauses R1/R5 while open)
        /// 4) Trigger ProcessInventoryAsync (remove disabled items, check/craft 1x1 & 1x2 tools, confirm Inventory closed with X)
        /// 5) Reset flag & press P to resume auto-farming
        /// </summary>
        private async Task RunPeriodicFarmingInventoryCheckAsync()
        {
            if (_isInventoryCheckActive || _isCombatActive || _isEnergyBlocked || !_isScanning)
                return;

            using var actionCtx = Engine.Services.Implements.Action.BeginContext(3, "Region Inventory (30s Check)");

            _isInventoryCheckActive = true;
            _stationaryScanCount = 0;
            _stationarySinceUtc = null;
            bool wasFarming = IsFarming;
            IsFarming = false;

            try
            {
                Rect invBounds = _overlay.GetSubRegionScreenBounds(3);
                if (invBounds.IsEmpty || invBounds.Width <= 20 || invBounds.Height <= 20)
                {
                    _terminalLog.Log(3, "periodic check (30s): skipped because Region 3 (Inventory) is hidden/not visible on overlay!");
                    return;
                }

                int invX = (int)Math.Round(invBounds.X);
                int invY = (int)Math.Round(invBounds.Y);
                int invW = (int)Math.Round(invBounds.Width);
                int invH = (int)Math.Round(invBounds.Height);

                // 1. Pause auto-farm by pressing F
                _terminalLog.Log(3, "periodic check (30s): pressing [F] to pause farm...");
                await Task.Run(() => _action.PressAttack());
                await DelayWhileScanningAsync(350);
                if (!_isScanning || _isCombatActive) return;

                // 2. Verify on Mini Map that character has actually stopped moving before opening Inventory
                // (_isInventoryCheckActive == true prevents R2 MiniMap from seeing stationary and pressing P!)
                bool stopped = await WaitForPlayerStoppedOnMiniMapAsync();
                if (!_isScanning || _isCombatActive) return;
                if (!stopped)
                {
                    _terminalLog.Log(3, "periodic check (30s): player still moving after timeout -> opening inventory anyway...");
                }

                // 3. Open Inventory by pressing X (wait up to 3.5s for R3 grid to appear, retrying X once at 1.5s)
                _terminalLog.Log(3, "periodic check (30s): pressing [X] to open inventory...");
                await Task.Run(() => _action.PressX());

                bool invOpened = false;
                DateTime openStart = DateTime.UtcNow;
                bool retriedX = false;

                while (_isScanning && !_isCombatActive && (DateTime.UtcNow - openStart).TotalSeconds < 3.5)
                {
                    await DelayWhileScanningAsync(250);
                    if (!_isScanning || _isCombatActive) return;

                    if (await Task.Run(() => _chestScanner.IsChestOpen(invX, invY, invW, invH)))
                    {
                        invOpened = true;
                        break;
                    }

                    if (!retriedX && (DateTime.UtcNow - openStart).TotalMilliseconds >= 1500)
                    {
                        retriedX = true;
                        _terminalLog.Log(3, "periodic check (30s): inventory not open yet -> pressing [X] again...");
                        await Task.Run(() => _action.PressX());
                    }
                }

                // 4. Trigger full Inventory pipeline (remove disabled items, check/craft tools 1x1 & 1x2, confirm Inventory closed with X)
                if (invOpened && _isScanning && !_isCombatActive)
                {
                    await ProcessInventoryAsync(performActions: true, closeWhenDone: true);
                }
                else if (_isScanning && !_isCombatActive)
                {
                    _terminalLog.Log(3, "periodic check (30s): inventory did not open (timeout) -> resuming farm...");
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Periodic Inventory Check Error]: {ex.Message}");
            }
            finally
            {
                ResetInventoryCheckClock();
                _stationaryScanCount = 0;
                _stationarySinceUtc = null;
                _isInventoryUiOpen = false;
                _isInventoryCheckActive = false;

                // 5. Resume auto-farm by pressing P (unless emergency combat interrupted!)
                if (wasFarming && _isScanning && !_isCombatActive && !_isEmergencyCombatInterrupt && !_isEnergyBlocked && !Engine.Services.Implements.Action.BlockAutoFarm)
                {
                    await DelayWhileScanningAsync(300);
                    if (_isScanning && !_isCombatActive && !Engine.Services.Implements.Action.BlockAutoFarm)
                    {
                        IsFarming = true;
                        _stationaryScanCount = 0;
                        _stationarySinceUtc = null;
                        _ = Task.Run(() => { using (Engine.Services.Implements.Action.BeginContext(3, "Region Inventory (30s Check - Resume Farm)")) _action.AutoFarm(); });
                        _terminalLog.Log(2, $"farming: {IsFarming} | moving: false | resource found: true | action: resume farm after inventory check (press: P)");
                    }
                }
            }
        }

        /// <summary>
        /// Compares consecutive Mini Map frames (350ms apart) after pressing [F] to confirm the player has stopped moving
        /// before opening Inventory. Retries [F] once if still moving after 3 checks.
        /// </summary>
        private async Task<bool> WaitForPlayerStoppedOnMiniMapAsync()
        {
            Rect mmBounds = _overlay.GetSubRegionScreenBounds(2);
            if (mmBounds.IsEmpty || mmBounds.Width <= 10 || mmBounds.Height <= 10)
                return true;

            int mmX = (int)Math.Round(mmBounds.X);
            int mmY = (int)Math.Round(mmBounds.Y);
            int mmW = (int)Math.Round(mmBounds.Width);
            int mmH = (int)Math.Round(mmBounds.Height);

            const int maxChecks = 8;
            const double stoppedThreshold = 2.2;

            for (int check = 1; check <= maxChecks && _isScanning && !_isCombatActive; check++)
            {
                using var snap1 = await Task.Run(() => _miniMapScanner.CaptureMiniMapSnapshot(mmX, mmY, mmW, mmH));
                await DelayWhileScanningAsync(350);
                if (!_isScanning || _isCombatActive) return false;

                using var snap2 = await Task.Run(() => _miniMapScanner.CaptureMiniMapSnapshot(mmX, mmY, mmW, mmH));
                if (snap1 == null || snap2 == null)
                    return true;

                double moveScore = await Task.Run(() => _miniMapScanner.ComputeMiniMapChangeScore(snap1, snap2));
                if (moveScore < stoppedThreshold)
                {
                    _terminalLog.Log(3, $"periodic check (30s): player stopped on mini map (move={moveScore:F1}) -> ready to open inventory.");
                    return true;
                }

                _terminalLog.Log(3, $"periodic check (30s): player still moving (move={moveScore:F1}, check {check}/{maxChecks})...");

                // If still moving on check 3 (first F didn't stop auto-farm), press F once more
                if (check == 3)
                {
                    _terminalLog.Log(3, "periodic check (30s): pressing [F] again to stop movement...");
                    await Task.Run(() => _action.PressAttack());
                    await DelayWhileScanningAsync(250);
                }
            }

            return false;
        }

        /// <summary>
        /// Removes an item at the given Inventory slot using the exact same sequence as Chest:
        /// Click slot center -> 250ms -> Press R -> 500ms -> Press O -> 700ms.
        /// </summary>
        private async Task RemoveInventorySlotAsync(InventorySlotTarget target, string reason)
        {
            if (!_isScanning || _isEmergencyCombatInterrupt) return;

            _terminalLog.Log(3, $"Slot {target.SlotLabel}: {reason} -> Removing (Click -> R -> O)...");

            await Task.Run(() => _action.ClickAt(target.ScreenX, target.ScreenY));
            await DelayWhileScanningAsync(250);
            if (!_isScanning || _isEmergencyCombatInterrupt) return;

            await Task.Run(() => _action.PressR());
            await DelayWhileScanningAsync(500);
            if (!_isScanning || _isEmergencyCombatInterrupt) return;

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
            using var actionCtx = Engine.Services.Implements.Action.BeginContext(3, $"Region Inventory (Craft {slotLabel})");

            // If slot currently has a non-tool item, remove it first
            if (currentSlot != null && currentSlot.HasItem && currentSlot.Item?.Name != ItemName.FarmingTools)
            {
                await RemoveInventorySlotAsync(toTarget(currentSlot), $"{currentSlot.ItemDisplayName} (Not Farming Tool)");
                if (!_isScanning) return false;
            }

            for (int attempt = 1; attempt <= maxCraftRetries && _isScanning && !_isEmergencyCombatInterrupt; attempt++)
            {
                _terminalLog.Log(3, $"craft {slotLabel} (attempt {attempt}/{maxCraftRetries}): [Num9] -> [{toolKeyLabel}] -> [C] -> [P]");

                await DelayWhileScanningAsync(450);
                if (!_isScanning || _isEmergencyCombatInterrupt) return false;

                // 1. Open Craft Menu (Numpad 9)
                await Task.Run(() => _action.Press9());
                await DelayWhileScanningAsync(900);
                if (!_isScanning || _isEmergencyCombatInterrupt) return false;

                // 2. Select Tool recipe (1x1 -> Numpad 7, 1x2 -> Numpad 8)
                if (targetCol == 0)
                    await Task.Run(() => _action.Press7());
                else
                    await Task.Run(() => _action.Press8());
                await DelayWhileScanningAsync(800);
                if (!_isScanning || _isEmergencyCombatInterrupt) return false;

                // 3. Craft (C)
                await Task.Run(() => _action.PressC(ignoreBlock: true));
                await DelayWhileScanningAsync(900);
                if (!_isScanning || _isEmergencyCombatInterrupt) return false;

                // 4. Return to Inventory view (P)
                await Task.Run(() => _action.PressP(ignoreBlock: true));
                await DelayWhileScanningAsync(1000);
                if (!_isScanning || _isEmergencyCombatInterrupt) return false;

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
