using Engine.Helpers;
using Engine.Models;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using UI.Models;

namespace UI.Windows
{
    public partial class ToolbarWindow
    {
        // ─── Farm Cycle State & Travel Timings ────────────────────────────
        public FarmCycleState FarmCycle { get; } = new();

        private const int EnergyFastTravelThreshold = 30;
        private const int FastTravelHomeSkull1Ms = 10_000;                  // 10s (RUN)
        private const int FastTravelSkull1Skull2Ms = 10_000;                // 10s (RUN)
        private const int WalkTravelHomeSkull1Ms = 14 * 60_000 + 30_000;    // 14m30s (WALK)
        private const int WalkTravelSkull1Skull2Ms = 8 * 60_000 + 30_000;   // 8m30s (WALK)

        private const string ZoneStronghold = "Your Stronghold";
        private const string ZonePineThicket = "Pine Thicket";
        private const string ZonePineGrove = "Pine Grove";

        /// <summary>
        /// Main R7 (Scan Text) & Global Map Farm Cycle pipeline. Runs at most once every 2 seconds.
        /// Cycle: Your Stronghold (2) -> Pine Thicket / Skull-1 (2) -> Enter -> Farm -> Leave
        ///        -> Pine Grove / Skull-2 (2) -> Enter -> Farm -> Leave
        ///        -> Pine Thicket / Skull-1 -> Your Stronghold -> Enter Home -> Reset.
        /// </summary>
        private async Task ExecuteFarmCyclePipelineAsync(SubRegion region)
        {
            if (!await _textScanLock.WaitAsync(0))
                return;

            if ((DateTime.UtcNow - _lastTextScanUtc).TotalMilliseconds < 1950)
            {
                _textScanLock.Release();
                return;
            }
            _lastTextScanUtc = DateTime.UtcNow;

            try
            {
                Rect bounds = _overlay.GetSubRegionScreenBounds(7);
                if (bounds.IsEmpty || bounds.Width <= 4 || bounds.Height <= 4)
                    return;

                int r7X = (int)Math.Round(bounds.X);
                int r7Y = (int)Math.Round(bounds.Y);
                int r7W = (int)Math.Round(bounds.Width);
                int r7H = (int)Math.Round(bounds.Height);

                string text = await _textScanner.ScanTextFromScreenAsync(r7X, r7Y, r7W, r7H);
                LastScannedText = text;

                string display = string.IsNullOrWhiteSpace(text) ? "(empty)" : $"\"{text}\"";
                _terminalLog.Log(7, $"text: {display} | cycle: [{FarmCycle.Summary}]");
                Debug.WriteLine($"[R7 FarmCycle]: {display} | {FarmCycle.Summary}");

                bool atHome = IsStrongholdText(text, out double homeSim);
                bool atSkull1 = IsPineThicketText(text, out double s1Sim);
                bool atSkull2 = IsPineGroveText(text, out double s2Sim);

                // Cycle ALWAYS starts when detecting "Your Stronghold"
                if (!FarmCycle.IsCycleActive)
                {
                    if (!atHome) return;

                    FarmCycle.StartNewCycle();
                    _terminalLog.Log(7, $"=== CYCLE STARTED at Stronghold ({homeSim:P0}) | {FarmCycle.Summary} ===");
                }

                // ── LEG 1: Home (2) -> Skull-1 (Pine Thicket) -> Enter ──────
                if (atHome && FarmCycle.HomeCount == 2)
                {
                    _terminalLog.Log(7, "[Leg 1] Stronghold -> Pine Thicket (Skull-1)");
                    bool arrived = await TravelToZoneAsync(
                        ZonePineThicket,
                        (x, y, w, h) => _globalMapScanner.FindSkull1LocationsFromScreen(x, y, w, h),
                        FastTravelHomeSkull1Ms,
                        WalkTravelHomeSkull1Ms,
                        r7X, r7Y, r7W, r7H);

                    if (arrived && _isScanning)
                    {
                        FarmCycle.HomeCount = 1;
                        bool entered = await ClickEnterUntilZoneEnteredAsync(ZonePineThicket, r7X, r7Y, r7W, r7H);
                        if (entered)
                        {
                            FarmCycle.Skull1Count = 1;
                            _terminalLog.Log(7, $"[Leg 1 Done] Entered Pine Thicket! | {FarmCycle.Summary}");
                        }
                    }
                    return;
                }

                // ── RECOVERY: Arrived at Skull-1 (Skull1=2) but haven't entered yet -> retry Enter ──
                if (atSkull1 && FarmCycle.HomeCount == 1 && FarmCycle.Skull1Count == 2)
                {
                    _terminalLog.Log(7, $"[Leg 1 Retry] At Pine Thicket ({s1Sim:P0}) -> clicking Enter...");
                    bool entered = await ClickEnterUntilZoneEnteredAsync(ZonePineThicket, r7X, r7Y, r7W, r7H);
                    if (entered)
                    {
                        FarmCycle.Skull1Count = 1;
                        _terminalLog.Log(7, $"[Leg 1 Done] Entered Pine Thicket! | {FarmCycle.Summary}");
                    }
                    return;
                }

                // ── RECOVERY: Arrived at Skull-2 (Skull2=1) but haven't entered yet -> pan up & retry Enter ──
                if (atSkull2 && FarmCycle.Skull1Count == 1 && FarmCycle.Skull2Count == 1)
                {
                    _terminalLog.Log(7, $"[Leg 2 Retry] At Pine Grove ({s2Sim:P0}) -> panning map up & clicking Enter...");
                    await PanMapUpFromCenterAsync(0.24);
                    bool entered = await ClickEnterUntilZoneEnteredAsync(ZonePineGrove, r7X, r7Y, r7W, r7H);
                    if (entered)
                    {
                        FarmCycle.Skull2Count = 0;
                        _terminalLog.Log(7, $"[Leg 2 Done] Entered Pine Grove! | {FarmCycle.Summary}");
                    }
                    return;
                }

                // ── LEG 2: Skull-1 (1) & Skull-2 (1) -> Skull-2 (Pine Grove) -> Pan Up -> Enter ──
                if (atSkull1 && FarmCycle.Skull1Count == 1 && FarmCycle.Skull2Count == 1)
                {
                    _terminalLog.Log(7, $"[Leg 2] Pine Thicket ({s1Sim:P0}) -> Pine Grove (Skull-2)");
                    bool arrived = await TravelToZoneAsync(
                        ZonePineGrove,
                        (x, y, w, h) => _globalMapScanner.FindSkull2LocationsFromScreen(x, y, w, h),
                        FastTravelSkull1Skull2Ms,
                        WalkTravelSkull1Skull2Ms,
                        r7X, r7Y, r7W, r7H,
                        forceFastTravel: true);

                    if (arrived && _isScanning)
                    {
                        // Skull-2's Enter button sits near/below the bottom HUD -> drag map up from center first
                        await PanMapUpFromCenterAsync(0.24);
                        bool entered = await ClickEnterUntilZoneEnteredAsync(ZonePineGrove, r7X, r7Y, r7W, r7H);
                        if (entered)
                        {
                            FarmCycle.Skull2Count = 0;
                            _terminalLog.Log(7, $"[Leg 2 Done] Entered Pine Grove! | {FarmCycle.Summary}");
                        }
                    }
                    return;
                }

                // ── LEG 3: Left Skull-2 (Skull2=0, Skull1=1) -> Return to Skull-1 (Pine Thicket) -> Enter Skull-1 (2nd farm) ──
                if (atSkull2 && FarmCycle.Skull2Count == 0 && FarmCycle.Skull1Count == 1)
                {
                    _terminalLog.Log(7, $"[Leg 3] Pine Grove ({s2Sim:P0}) -> Returning to Pine Thicket (Skull-1)");
                    bool arrived = await TravelToZoneAsync(
                        ZonePineThicket,
                        (x, y, w, h) => _globalMapScanner.FindSkull1LocationsFromScreen(x, y, w, h),
                        FastTravelSkull1Skull2Ms,
                        WalkTravelSkull1Skull2Ms,
                        r7X, r7Y, r7W, r7H,
                        forceFastTravel: true);

                    if (arrived && _isScanning)
                    {
                        _terminalLog.Log(7, $"[Leg 3] Returned to Pine Thicket -> clicking Enter for 2nd farm! | {FarmCycle.Summary}");

                        bool entered = await ClickEnterUntilZoneEnteredAsync(ZonePineThicket, r7X, r7Y, r7W, r7H);
                        if (entered)
                        {
                            FarmCycle.Skull1Count = 0;
                            _terminalLog.Log(7, $"[Leg 3 Done] Entered Pine Thicket (2nd farm)! | {FarmCycle.Summary}");
                        }
                    }
                    return;
                }

                // ── RECOVERY / 2ND FARM: Back at Skull-1 (Skull1=1, Skull2=0) -> Enter Skull-1 to farm & decrement Skull1 -> 0 ──
                if (atSkull1 && FarmCycle.Skull1Count == 1 && FarmCycle.Skull2Count == 0)
                {
                    _terminalLog.Log(7, $"[Leg 3 Enter] At Pine Thicket ({s1Sim:P0}) with Skull1=1 -> clicking Enter for 2nd farm...");
                    bool entered = await ClickEnterUntilZoneEnteredAsync(ZonePineThicket, r7X, r7Y, r7W, r7H);
                    if (entered)
                    {
                        FarmCycle.Skull1Count = 0;
                        _terminalLog.Log(7, $"[Leg 3 Done] Entered Pine Thicket (2nd farm)! | {FarmCycle.Summary}");
                    }
                    return;
                }

                // ── LEG 4: ONLY go Home when Skull-1 count == 0 && Skull-2 count == 0 ──
                if (atSkull1 && FarmCycle.Skull1Count == 0 && FarmCycle.Skull2Count == 0)
                {
                    await ExecuteReturnHomeAndFinishAsync(r7X, r7Y, r7W, r7H);
                    return;
                }

                // ── LEG 5: Home (1) & Skull-1 (0) & Skull-2 (0) -> Enter Home & Reset ──
                if (atHome && FarmCycle.HomeCount == 1 && FarmCycle.Skull1Count == 0 && FarmCycle.Skull2Count == 0)
                {
                    await ExecuteEnterHomeAndResetAsync(r7X, r7Y, r7W, r7H);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[FarmCycle Pipeline Error]: {ex.Message}");
            }
            finally
            {
                _lastTextScanUtc = DateTime.UtcNow;
                _textScanLock.Release();
            }
        }

        private async Task ExecuteReturnHomeAndFinishAsync(int r7X, int r7Y, int r7W, int r7H)
        {
            if (!_isScanning) return;

            _terminalLog.Log(7, "[Leg 4] Pine Thicket (Skull1=0) -> Returning to Your Stronghold (Home)");

            // Always: scan first -> if not found, pan West gently ONCE -> wait & scan again -> repeat (max 4 pans)
            const int maxPanSteps = 4;
            bool arrivedHome = false;

            for (int step = 0; step <= maxPanSteps && _isScanning; step++)
            {
                Rect mrBounds = _overlay.GetScreenBounds();
                if (mrBounds.IsEmpty || mrBounds.Width <= 40 || mrBounds.Height <= 40)
                    return;

                int mrX = (int)Math.Round(mrBounds.X);
                int mrY = (int)Math.Round(mrBounds.Y);
                int mrW = (int)Math.Round(mrBounds.Width);
                int mrH = (int)Math.Round(mrBounds.Height);

                var homes = await Task.Run(() => _globalMapScanner.FindHomeLocationsFromScreen(mrX, mrY, mrW, mrH));
                if (homes.Any())
                {
                    _terminalLog.Log(7, $"[Leg 4] Found {homes.Count} Stronghold candidate(s) (best conf: {homes[0].Confidence:P0}) -> attempting travel...");
                    arrivedHome = await TravelToZoneAsync(
                        ZoneStronghold,
                        (x, y, w, h) => _globalMapScanner.FindHomeLocationsFromScreen(x, y, w, h),
                        FastTravelHomeSkull1Ms,
                        WalkTravelHomeSkull1Ms,
                        r7X, r7Y, r7W, r7H);

                    if (arrivedHome || !_isScanning)
                        break;
                }

                if (step < maxPanSteps && _isScanning)
                {
                    _terminalLog.Log(7, $"[Leg 4] Stronghold not found -> panning West once ({step + 1}/{maxPanSteps}), then re-scanning...");
                    await PanMapWestFromCenterAsync(0.15);
                    await DelayWhileScanningAsync(350);
                }
            }

            if (arrivedHome && _isScanning)
            {
                _terminalLog.Log(7, $"[Leg 4 Done] Returned to Your Stronghold! | {FarmCycle.Summary}");
                await ExecuteEnterHomeAndResetAsync(r7X, r7Y, r7W, r7H);
            }
        }

        private async Task ExecuteEnterHomeAndResetAsync(int r7X, int r7Y, int r7W, int r7H)
        {
            if (!_isScanning) return;

            _terminalLog.Log(7, $"[Leg 5] Arrived at Your Stronghold -> Panning map right gently to reveal Enter button...");
            await PanMapWestFromCenterAsync(0.15);
            if (!_isScanning) return;

            _terminalLog.Log(7, $"[Leg 5] Cycle counts finishing -> Clicking Enter into Your Stronghold...");
            bool enteredHome = await ClickEnterUntilZoneEnteredAsync(ZoneStronghold, r7X, r7Y, r7W, r7H);
            if (enteredHome)
            {
                FarmCycle.HomeCount = 0;
                _terminalLog.Log(7, $"=== CYCLE COMPLETED (All counts 0)! Resetting for next cycle... ===");
                FarmCycle.Reset();
                _terminalLog.Log(7, $"[Reset] Ready for new cycle | {FarmCycle.Summary}");
            }
        }

        /// <summary>
        /// Reads current energy (0..maxEnergy) from R5's attached Energy region using HP-style multi-stage OCR.
        /// Keeps retrying until a valid meaningful numeric value is read (never guesses or falls back on N/A).
        /// Returns null only if scanning is paused or the Energy region is not visible/configured.
        /// </summary>
        private async Task<int?> ReadValidEnergyForTravelAsync()
        {
            var r5 = _overlay.SubRegions.FirstOrDefault(r => r.Id == 5);
            int maxEnergy = (r5 != null && r5.MaxEnergyValue > 0) ? r5.MaxEnergyValue : 100;

            int attempt = 0;
            while (_isScanning)
            {
                attempt++;
                Rect energyBounds = _overlay.GetEnemyEnergyTextScreenBounds();
                if (energyBounds.IsEmpty || energyBounds.Width <= 4 || energyBounds.Height <= 4)
                {
                    _terminalLog.Log(7, "energy: Energy region (R5 Under) is hidden/not set -> waiting (cannot decide RUN/WALK without valid energy)...");
                    await DelayWhileScanningAsync(2000);
                    continue;
                }

                int ex = (int)Math.Round(energyBounds.X);
                int ey = (int)Math.Round(energyBounds.Y);
                int ew = (int)Math.Round(energyBounds.Width);
                int eh = (int)Math.Round(energyBounds.Height);

                var (currentEnergy, rawText) = await _enemyScanner.ScanEnergyFromScreenAsync(ex, ey, ew, eh, maxEnergy);
                if (currentEnergy >= 0 && currentEnergy <= maxEnergy)
                {
                    string mode = currentEnergy > EnergyFastTravelThreshold ? "[RUN]" : "[WALK]";
                    _terminalLog.Log(7, $"energy: {currentEnergy}/{maxEnergy} (raw: \"{rawText}\") -> {mode}");
                    return currentEnergy;
                }

                _terminalLog.Log(7, $"energy: unreadable (raw: \"{rawText}\", attempt {attempt}) -> retrying until valid number is read...");
                await DelayWhileScanningAsync(1000);
            }

            return null;
        }

        /// <summary>
        /// Checks valid Energy first (for Home <-> Skull-1), clicks the destination marker in Main Region,
        /// dynamically locates and clicks [RUN] or [WALK], retries until R7 confirms the destination zone name,
        /// then waits the travel duration.
        /// </summary>
        private async Task<bool> TravelToZoneAsync(
            string targetZoneName,
            Func<int, int, int, int, List<DetectedMapLocation>> findTargetFunc,
            int fastTravelWaitMs,
            int walkWaitMs,
            int r7X, int r7Y, int r7W, int r7H,
            bool forceFastTravel = false)
        {
            bool useFastTravel;
            if (forceFastTravel)
            {
                useFastTravel = true;
                _terminalLog.Log(7, $"travel: Skull-1 <-> Skull-2 route -> auto [RUN]");
            }
            else
            {
                // Read valid Energy BEFORE opening the travel popup (while top Energy HUD is bright and un-dimmed)
                int? currentEnergy = await ReadValidEnergyForTravelAsync();
                if (!currentEnergy.HasValue || !_isScanning)
                {
                    _terminalLog.Log(7, $"travel: aborted \"{targetZoneName}\" (no valid energy number read).");
                    return false;
                }
                useFastTravel = currentEnergy.Value > EnergyFastTravelThreshold;
            }

            Rect mrBounds = _overlay.GetScreenBounds();
            if (mrBounds.IsEmpty || mrBounds.Width <= 40 || mrBounds.Height <= 40)
                return false;

            int mrX = (int)Math.Round(mrBounds.X);
            int mrY = (int)Math.Round(mrBounds.Y);
            int mrW = (int)Math.Round(mrBounds.Width);
            int mrH = (int)Math.Round(mrBounds.Height);

            var targets = await Task.Run(() => findTargetFunc(mrX, mrY, mrW, mrH));
            if (targets == null || !targets.Any())
            {
                _terminalLog.Log(7, $"travel: target marker for \"{targetZoneName}\" not found in Main Region.");
                return false;
            }

            // Try ranked candidates (top 4) and VERIFY the travel popup title matches targetZoneName
            // so Bosses, random Events, Merchants, or Stone Ridge are NEVER clicked by mistake!
            DetectedMapLocation? confirmedTarget = null;
            int maxCandidates = Math.Min(4, targets.Count);

            for (int cIdx = 0; cIdx < maxCandidates && _isScanning; cIdx++)
            {
                var cand = targets[cIdx];
                _terminalLog.Log(7,
                    $"travel: trying candidate {cIdx + 1}/{maxCandidates} for \"{targetZoneName}\" at ({cand.ScreenX}, {cand.ScreenY}) [conf: {cand.Confidence:P0}]...");

                await Task.Run(() => _action.ClickAt(cand.ScreenX, cand.ScreenY));
                await DelayWhileScanningAsync(1000);
                if (!_isScanning) return false;

                var (checkRun, checkWalk) = await Task.Run(() =>
                    _globalMapScanner.FindTravelButtonsFromScreen(mrX, mrY, mrW, mrH));

                if (checkRun == null && checkWalk == null)
                {
                    _terminalLog.Log(7, $"travel: candidate {cIdx + 1} did not open travel popup -> trying next...");
                    continue;
                }

                string popupTitle = await Task.Run(() =>
                    _globalMapScanner.ReadTravelPopupTitleFromScreen(mrX, mrY, mrW, mrH));

                if (IsMatchingZoneText(popupTitle, targetZoneName, out double titleSim, minSimilarity: 0.62))
                {
                    confirmedTarget = cand;
                    _terminalLog.Log(7, $"popup verified: \"{popupTitle}\" ({titleSim:P0} ~ \"{targetZoneName}\")!");
                    break;
                }

                int titleLetters = string.IsNullOrWhiteSpace(popupTitle) ? 0 : popupTitle.Count(char.IsLetter);
                if (titleLetters >= 3)
                {
                    // Opened a WRONG popup (e.g. Boss, Event, Merchant, or Stone Ridge) -> close it immediately!
                    _terminalLog.Log(7, $"popup MISMATCH: opened \"{popupTitle}\" != \"{targetZoneName}\" -> closing popup & skipping...");
                    await CloseTravelPopupAsync(mrX, mrY, mrW, mrH);
                }
                else if (cand.Confidence >= 0.72)
                {
                    // Travel buttons (RUN/WALK) ARE visible on a high-confidence target, title OCR was unreadable/noise -> proceed
                    confirmedTarget = cand;
                    _terminalLog.Log(7, $"popup title unreadable (raw: \"{popupTitle}\") on high-conf candidate ({cand.Confidence:P0}) -> proceeding...");
                    break;
                }
                else
                {
                    _terminalLog.Log(7, $"popup title unreadable (raw: \"{popupTitle}\") -> closing popup & trying next candidate...");
                    await CloseTravelPopupAsync(mrX, mrY, mrW, mrH);
                }
            }

            if (confirmedTarget == null || !_isScanning)
            {
                if (_isScanning)
                {
                    _terminalLog.Log(7, $"travel: none of the {maxCandidates} candidate(s) opened popup for \"{targetZoneName}\".");
                }
                return false;
            }

            var target = confirmedTarget;
            string actionLabel = useFastTravel ? "RUN" : "WALK";
            int travelWaitMs = useFastTravel ? fastTravelWaitMs : walkWaitMs;

            const int maxClickRetries = 8;
            bool zoneConfirmed = false;

            for (int attempt = 1; attempt <= maxClickRetries && _isScanning; attempt++)
            {
                // Scan MR dynamically for the RUN / WALK buttons on the travel popup form (handles both 3-btn and 4-btn layouts)
                var (runBtn, walkBtn) = await Task.Run(() =>
                    _globalMapScanner.FindTravelButtonsFromScreen(mrX, mrY, mrW, mrH));

                var btnToClick = useFastTravel ? runBtn : walkBtn;
                if (btnToClick != null)
                {
                    _terminalLog.Log(7,
                        $"travel: found [{actionLabel}] button at ({btnToClick.ScreenX}, {btnToClick.ScreenY}) [conf: {btnToClick.Confidence:P0}] -> clicking (attempt {attempt}/{maxClickRetries})");
                    await Task.Run(() => _action.ClickAt(btnToClick.ScreenX, btnToClick.ScreenY));
                }
                else
                {
                    _terminalLog.Log(7,
                        $"travel: [{actionLabel}] button not found in MR (attempt {attempt}/{maxClickRetries}) -> re-clicking \"{targetZoneName}\" marker...");
                    await Task.Run(() => _action.ClickAt(target.ScreenX, target.ScreenY));
                    await DelayWhileScanningAsync(1000);
                    continue;
                }

                await DelayWhileScanningAsync(2000);
                if (!_isScanning) return false;

                string verifyText = await _textScanner.ScanTextFromScreenAsync(r7X, r7Y, r7W, r7H);
                LastScannedText = verifyText;
                _lastTextScanUtc = DateTime.UtcNow;

                string verifyDisplay = string.IsNullOrWhiteSpace(verifyText) ? "(empty)" : $"\"{verifyText}\"";
                if (IsMatchingZoneText(verifyText, targetZoneName, out double sim))
                {
                    zoneConfirmed = true;
                    _terminalLog.Log(7, $"travel confirmed: detected {verifyDisplay} ({sim:P0} ~ \"{targetZoneName}\")!");
                    break;
                }

                if (attempt < maxClickRetries)
                {
                    _terminalLog.Log(7, $"verify after [{actionLabel}]: {verifyDisplay} (not \"{targetZoneName}\") -> retrying [{actionLabel}]...");
                }
            }

            if (!zoneConfirmed || !_isScanning)
            {
                if (_isScanning)
                {
                    _terminalLog.Log(7, $"travel: failed to confirm \"{targetZoneName}\" after {maxClickRetries} attempts.");
                }
                return false;
            }

            // Wait travel duration
            await WaitTravelDurationAsync(travelWaitMs, targetZoneName, actionLabel);
            return _isScanning;
        }

        private async Task CloseTravelPopupAsync(int mrX, int mrY, int mrW, int mrH)
        {
            var closeBtn = await Task.Run(() => _globalMapScanner.FindPopupCloseButtonFromScreen(mrX, mrY, mrW, mrH));
            if (closeBtn != null)
            {
                await Task.Run(() => _action.ClickAt(closeBtn.ScreenX, closeBtn.ScreenY));
            }
            else
            {
                await Task.Run(() => _action.PressX());
            }
            await DelayWhileScanningAsync(600);
        }

        private async Task WaitTravelDurationAsync(int totalWaitMs, string targetZoneName, string keyLabel)
        {
            int remainingMs = totalWaitMs;
            TimeSpan totalSpan = TimeSpan.FromMilliseconds(totalWaitMs);
            string totalFormatted = totalSpan.TotalMinutes >= 1.0
                ? $"{(int)totalSpan.TotalMinutes}m {totalSpan.Seconds:00}s"
                : $"{totalSpan.Seconds}s";

            _terminalLog.Log(7, $"travel [{keyLabel}]: waiting {totalFormatted} to arrive at \"{targetZoneName}\"...");

            int elapsedSinceLog = 0;
            while (remainingMs > 0 && _isScanning)
            {
                int step = Math.Min(200, remainingMs);
                await Task.Delay(step);
                remainingMs -= step;
                elapsedSinceLog += step;

                // Progress heartbeat every 1 minute (60s) for long walks
                if (elapsedSinceLog >= 60_000 && remainingMs > 0)
                {
                    elapsedSinceLog = 0;
                    TimeSpan rem = TimeSpan.FromMilliseconds(remainingMs);
                    _terminalLog.Log(7, $"travel [{keyLabel}]: {(int)rem.TotalMinutes}m {rem.Seconds:00}s left to \"{targetZoneName}\"...");
                }
            }
        }

        /// <summary>
        /// Holds at the center of Main Region and drags upward slightly so bottom-edge buttons (like Enter at Skull-2)
        /// scroll up into clear view before scanning.
        /// </summary>
        private async Task PanMapUpFromCenterAsync(double dragHeightRatio = 0.24)
        {
            if (!_isScanning) return;

            Rect mrBounds = _overlay.GetScreenBounds();
            if (mrBounds.IsEmpty || mrBounds.Width <= 40 || mrBounds.Height <= 40)
                return;

            int centerX = (int)Math.Round(mrBounds.X + mrBounds.Width * 0.50);
            int startY = (int)Math.Round(mrBounds.Y + mrBounds.Height * 0.50);
            int dragPx = Math.Max(60, (int)Math.Round(mrBounds.Height * dragHeightRatio));
            int endY = Math.Max((int)Math.Round(mrBounds.Y + 40), startY - dragPx);

            _terminalLog.Log(7, $"map: panning up from center ({centerX}, {startY}) -> ({centerX}, {endY}) to reveal Enter button...");
            await Task.Run(() => _action.Drag(centerX, startY, centerX, endY, 320));
            await DelayWhileScanningAsync(500);
        }

        /// <summary>
        /// Holds at the center of Main Region and drags right so the western map (Stronghold) scrolls into view.
        /// </summary>
        private async Task PanMapWestFromCenterAsync(double dragWidthRatio = 0.15)
        {
            if (!_isScanning) return;

            Rect mrBounds = _overlay.GetScreenBounds();
            if (mrBounds.IsEmpty || mrBounds.Width <= 40 || mrBounds.Height <= 40)
                return;

            int startX = (int)Math.Round(mrBounds.X + mrBounds.Width * 0.45);
            int centerY = (int)Math.Round(mrBounds.Y + mrBounds.Height * 0.50);
            int dragPx = Math.Max(50, (int)Math.Round(mrBounds.Width * dragWidthRatio));
            int endX = Math.Min((int)Math.Round(mrBounds.X + mrBounds.Width - 40), startX + dragPx);

            _terminalLog.Log(7, $"map: panning West gently ({startX}, {centerY}) -> ({endX}, {centerY}) to reveal Stronghold...");
            await Task.Run(() => _action.Drag(startX, centerY, endX, centerY, 380));
            await DelayWhileScanningAsync(500);
        }

        /// <summary>
        /// Scans Main Region for the "Enter" button and clicks it repeatedly until R7 no longer detects the zone name.
        /// </summary>
        private async Task<bool> ClickEnterUntilZoneEnteredAsync(string zoneName, int r7X, int r7Y, int r7W, int r7H)
        {
            const int maxEnterAttempts = 10;

            for (int attempt = 1; attempt <= maxEnterAttempts && _isScanning; attempt++)
            {
                Rect mrBounds = _overlay.GetScreenBounds();
                if (mrBounds.IsEmpty || mrBounds.Width <= 40 || mrBounds.Height <= 40)
                    return false;

                int mrX = (int)Math.Round(mrBounds.X);
                int mrY = (int)Math.Round(mrBounds.Y);
                int mrW = (int)Math.Round(mrBounds.Width);
                int mrH = (int)Math.Round(mrBounds.Height);

                var enterBtn = await Task.Run(() => _globalMapScanner.FindEnterButtonFromScreen(mrX, mrY, mrW, mrH));
                if (enterBtn != null && _isScanning)
                {
                    // If computed Enter point is still too close to the left edge (< 14% of MR width), pan right gently
                    if (enterBtn.RelativeX < mrW * 0.14)
                    {
                        _terminalLog.Log(7, $"enter: position ({enterBtn.RelativeX}, {enterBtn.RelativeY}) too close to left edge -> panning map right gently...");
                        await PanMapWestFromCenterAsync(0.15);
                        if (!_isScanning) return false;
                        enterBtn = await Task.Run(() => _globalMapScanner.FindEnterButtonFromScreen(mrX, mrY, mrW, mrH));
                    }

                    // If computed Enter point is still too close to the bottom HUD (> 84% of MR height), pan up once more
                    if (enterBtn != null && enterBtn.RelativeY > mrH * 0.84)
                    {
                        _terminalLog.Log(7, $"enter: position ({enterBtn.RelativeX}, {enterBtn.RelativeY}) too low near HUD -> panning map up...");
                        await PanMapUpFromCenterAsync(0.18);
                        if (!_isScanning) return false;
                        enterBtn = await Task.Run(() => _globalMapScanner.FindEnterButtonFromScreen(mrX, mrY, mrW, mrH));
                    }
                }
                else if (enterBtn == null && _isScanning && zoneName.Equals(ZoneStronghold, StringComparison.OrdinalIgnoreCase))
                {
                    _terminalLog.Log(7, $"enter: \"Enter\" not visible yet at Home -> panning map right gently...");
                    await PanMapWestFromCenterAsync(0.15);
                    if (!_isScanning) return false;
                    enterBtn = await Task.Run(() => _globalMapScanner.FindEnterButtonFromScreen(mrX, mrY, mrW, mrH));
                }

                if (enterBtn != null && _isScanning)
                {
                    _terminalLog.Log(7,
                        $"enter: found \"Enter\" at ({enterBtn.ScreenX}, {enterBtn.ScreenY}) [conf: {enterBtn.Confidence:P0}] -> clicking (attempt {attempt}/{maxEnterAttempts})");
                    await Task.Run(() => _action.ClickAt(enterBtn.ScreenX, enterBtn.ScreenY));
                }
                else
                {
                    _terminalLog.Log(7, $"enter: \"Enter\" button not found in MR (attempt {attempt}/{maxEnterAttempts})");
                }

                await DelayWhileScanningAsync(2500);
                if (!_isScanning) return false;

                string checkText = await _textScanner.ScanTextFromScreenAsync(r7X, r7Y, r7W, r7H);
                LastScannedText = checkText;
                _lastTextScanUtc = DateTime.UtcNow;

                bool stillOnZoneBanner = IsMatchingZoneText(checkText, zoneName, out double sim);
                string checkDisplay = string.IsNullOrWhiteSpace(checkText) ? "(empty)" : $"\"{checkText}\"";

                if (!stillOnZoneBanner)
                {
                    _terminalLog.Log(7, $"enter confirmed: \"{zoneName}\" no longer visible (R7={checkDisplay}) -> entered zone!");
                    return true;
                }

                _terminalLog.Log(7, $"enter: still detects \"{zoneName}\" ({checkDisplay}, {sim:P0}) -> retrying Enter...");
            }

            return false;
        }

        private static bool IsPineGroveText(string? text, out double similarity, double minSimilarity = 0.70)
        {
            similarity = TextMatcher.CalculateSimilarity(text, ZonePineGrove);
            return similarity >= minSimilarity;
        }

        private static bool IsMatchingZoneText(string? scannedText, string expectedZoneName, out double similarity, double minSimilarity = 0.70)
        {
            if (expectedZoneName.Equals(ZoneStronghold, StringComparison.OrdinalIgnoreCase))
                return IsStrongholdText(scannedText, out similarity, minSimilarity);

            if (expectedZoneName.Equals(ZonePineThicket, StringComparison.OrdinalIgnoreCase))
                return IsPineThicketText(scannedText, out similarity, minSimilarity);

            if (expectedZoneName.Equals(ZonePineGrove, StringComparison.OrdinalIgnoreCase))
                return IsPineGroveText(scannedText, out similarity, minSimilarity);

            similarity = TextMatcher.CalculateSimilarity(scannedText, expectedZoneName);
            return similarity >= minSimilarity;
        }
    }
}
