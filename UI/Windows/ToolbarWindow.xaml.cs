using Engine.Characters;
using Engine.Helpers;
using Engine.Enums;
using Engine.Models;
using Engine.References.Models;
using Engine.Services.Implements;
using Engine.Services.Interfaces;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using UI.Helpers;
using UI.Models;
using UI.Services;
using UI.Windows;
using DrawingColor = System.Drawing.Color;

namespace UI.Windows
{
    /// <summary>
    /// Floating toolbar that controls the OverlayWindow, SubRegionConfigWindow, and ItemListWindow.
    /// </summary>
    public partial class ToolbarWindow : Window
    {
        private readonly IScreenScanner _screenScanner;
        private readonly IDetector _colorItemDetector;
        private readonly IItemCluster _itemCluster;
        private readonly IMoveStep _moveStep;
        private readonly IHealthBarScanner _healthBarScanner;
        private readonly IMiniMapScanner _miniMapScanner;
        private readonly IAction _action;
        private readonly DispatcherTimer _scanTimer;

        /// <summary>
        /// Trạng thái tự động Farm khi phát hiện tài nguyên trong Mini-map (phím P).
        /// </summary>
        public bool IsFarming { get; set; } = false;
        private int _noResourceCount = 0;
        private double _lastNearestDeltaX = 0;
        private double _lastNearestDeltaY = 0;
        private double _lastNearestDistance = 0;
        private int _stationaryScanCount = 0;
        private DateTime? _stationarySinceUtc = null;
        private const int StationaryRetryMinScans = 8;
        private const double StationaryRetryMinSeconds = 8.0;
        private DateTime _lastFarmPressTime = DateTime.MinValue;

        // ─── Sub-Region Dedicated Pipeline Timers ────────────────────────
        private readonly Dictionary<int, DispatcherTimer> _subRegionTimers = new();
        private readonly SemaphoreSlim _healthBarLock = new(1, 1);
        private readonly SemaphoreSlim _miniMapLock = new(1, 1);
        private readonly SemaphoreSlim _enemyLock = new(1, 1);
        private bool _isCombatActive = false;
        private bool _isEnergyBlocked = false;
        private readonly IEnemyScanner _enemyScanner;
        private readonly IChestScanner _chestScanner;
        private readonly SemaphoreSlim _chestLock = new(1, 1);
        private readonly ITextScanner _textScanner;
        private readonly IGlobalMapScanner _globalMapScanner;
        private DateTime _lastStrongholdMoveUtc = DateTime.MinValue;
        private DateTime _lastTextScanUtc = DateTime.MinValue;
        private readonly SemaphoreSlim _textScanLock = new(1, 1);

        /// <summary>
        /// Most recent text recognized from Region 7 (Scan Text).
        /// </summary>
        public string LastScannedText { get; private set; } = string.Empty;

        /// <summary>
        /// Temporary test mode: When true, only Chest (R6) pipeline scans periodically (every 1s),
        /// while all other pipelines skip early without performing actions.
        /// Set to false to restore normal full automation.
        /// </summary>
        public bool IsTestMode { get; set; } = false;
        public bool IsInventoryTestLoop { get; set; } = false;



        /// <summary>
        /// Player main character state tracked by scanning pipelines.
        /// </summary>
        public Main MainCharacter { get; } = new Main();

        // ─── Grid size cycling ────────────────────────────────────────────
        private static readonly int[] GridSteps = { 10, 20, 30, 40, 50 };
        private int _gridStepIndex = 0;   // starts at 10×10

        // ─── Setting for scan ─────────────────
        private double _timerInterval = 5000; // milliseconds (5s)
        private bool _isScanning = false;

        // ─── Colours used for active-state buttons ────────────────────────
        private static readonly SolidColorBrush BrushNormal = new(Color.FromArgb(42, 255, 255, 255));
        private static readonly SolidColorBrush BrushActive = new(Color.FromArgb(80, 0, 230, 118));
        private static readonly SolidColorBrush BorderNormal = new(Color.FromArgb(48, 255, 255, 255));
        private static readonly SolidColorBrush BorderActive = new(Color.FromArgb(170, 0, 230, 118));

        // ─── References ──────────────────────────────────────────────────
        private readonly OverlayWindow _overlay;
        private readonly ItemListWindow _itemList;
        private readonly SubRegionConfigWindow _subRegionConfig;
        private readonly TerminalLogWindow _terminalLog;
        private bool _itemListVisible = false;
        private bool _subRegionConfigVisible = false;
        private bool _terminalLogVisible = false;

        // ─── Win32 Global Hotkey (F2) ────────────────────────────────────
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private const int HOTKEY_ID_F2 = 0x9002;
        private const int HOTKEY_ID_ESC = 0x9003;
        private const uint VK_ESCAPE = 0x1B; // ESC key
        private const uint MOD_NONE = 0x0000;
        private const uint VK_F2 = 0x71; // F2 key
        private const int WM_HOTKEY = 0x0312;

        // ─── Constructor ──────────────────────────────────────────────────
        public ToolbarWindow(
            OverlayWindow overlay,
            IScreenScanner screenScanner,
            IDetector? colorItemDetector = null,
            IItemCluster? itemCluster = null,
            IMoveStep? moveStep = null,
            IHealthBarScanner? healthBarScanner = null,
            IMiniMapScanner? miniMapScanner = null,
            IEnemyScanner? enemyScanner = null,
            IChestScanner? chestScanner = null,
            ITextScanner? textScanner = null,
            IGlobalMapScanner? globalMapScanner = null,
            IAction? action = null)
        {
            InitializeComponent();

            _overlay = overlay;
            _itemList = new ItemListWindow();
            _subRegionConfig = new SubRegionConfigWindow(overlay);
            _terminalLog = new TerminalLogWindow();
            _screenScanner = screenScanner;
            _miniMapScanner = miniMapScanner ?? new MiniMapScanner();
            _enemyScanner = enemyScanner ?? new EnemyScanner();
            _chestScanner = chestScanner ?? new ChestScanner();
            _textScanner = textScanner ?? new TextScanner();
            _globalMapScanner = globalMapScanner ?? new GlobalMapScanner(_textScanner);
            _action = action ?? new Engine.Services.Implements.Action();
            Engine.Services.Implements.Action.OnActionTriggered += OnActionTriggeredLog;

            // ─── Set Z-Order: Toolbar is stacked above Overlay ───────────────────
            try
            {
                if (overlay != null && overlay.IsVisible)
                {
                    Owner = overlay;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Toolbar Owner Warning]: {ex.Message}");
            }

            // ─── Exclude All Tool UI From Screen Captures ─────────────────────────
            // Even if a tool window is accidentally dragged over MR or any R,
            // screen captures (CopyFromScreen) capture the game beneath, never the UI.
            WindowHelper.ExcludeFromCapture(this);
            WindowHelper.ExcludeFromCapture(_overlay);
            WindowHelper.ExcludeFromCapture(_subRegionConfig);
            WindowHelper.ExcludeFromCapture(_itemList);
            WindowHelper.ExcludeFromCapture(_terminalLog);

            _terminalLog.IsVisibleChanged += (s, e) =>
            {
                if (!_terminalLog.IsVisible)
                {
                    _terminalLogVisible = false;
                    BtnTerminalLog.Background = BrushNormal;
                    BtnTerminalLog.BorderBrush = BorderNormal;
                }
            };

            // Dùng mặc định nếu không inject từ ngoài vào
            _colorItemDetector = colorItemDetector ?? new Detector();
            _itemCluster = itemCluster ?? new ItemCluster();
            _moveStep = moveStep ?? new MoveStep();
            _healthBarScanner = healthBarScanner ?? new HealthBarScanner();

            // Panels follow toolbar when it moves
            LocationChanged += OnToolbarRepositioned;
            SizeChanged += OnToolbarRepositioned;

            // Place toolbar on the right edge once layout is complete
            Loaded += OnLoaded;

            // ─── Khởi tạo Main MR Timer ──────────────────────────────────────
            _scanTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(_timerInterval)
            };
            _scanTimer.Tick += OnScanTimerTick;

            // ─── Khởi tạo các Pipeline Timer cho từng Sub-Region (R1..R5) ─────
            InitializeSubRegionPipelines();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var source = (HwndSource?)PresentationSource.FromVisual(this);
            source?.AddHook(WndProc);

            IntPtr handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                RegisterHotKey(handle, HOTKEY_ID_F2, MOD_NONE, VK_F2);
                RegisterHotKey(handle, HOTKEY_ID_ESC, MOD_NONE, VK_ESCAPE);
            }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_HOTKEY)
            {
                int id = wParam.ToInt32();
                if (id == HOTKEY_ID_F2)
                {
                    ToggleClickThrough();
                    handled = true;
                }
                else if (id == HOTKEY_ID_ESC)
                {
                    PauseScanning();
                    handled = true;
                }
            }
            return IntPtr.Zero;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Key == Key.F2)
            {
                ToggleClickThrough();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                PauseScanning();
                e.Handled = true;
            }
        }

        private void InitializeSubRegionPipelines()
        {
            foreach (var region in _overlay.SubRegions)
            {
                bool hasInterval = region.HasInterval || (region.Id == 3 && IsInventoryTestLoop);
                if (!hasInterval) continue;
                int rId = region.Id;
                int intervalMs = (rId == 7 || rId == 3) ? 2000 : Math.Max(50, region.ScanIntervalMs);
                var timer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(intervalMs)
                };
                timer.Tick += (s, e) => OnSubRegionTimerTick(rId);
                _subRegionTimers[rId] = timer;
            }

            // Đồng bộ chu kỳ quét khi người dùng thay đổi trên thanh Sub-Region Taskbar
            _overlay.SubRegionsUpdated += (s, e) =>
            {
                foreach (var region in _overlay.SubRegions)
                {
                    if (_subRegionTimers.TryGetValue(region.Id, out var timer))
                    {
                        TimeSpan newInterval = TimeSpan.FromMilliseconds(region.Id == 7 ? Math.Max(2000, region.ScanIntervalMs) : Math.Max(50, region.ScanIntervalMs));
                        if (timer.Interval != newInterval)
                        {
                            timer.Interval = newInterval;
                        }
                    }
                }
            };
        }

        // ─── Auto-place on right edge of screen & Safe Owner Setup ──────
        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            var work = SystemParameters.WorkArea;
            Left = work.Right - ActualWidth - 12;
            Top = work.Top + (work.Height - ActualHeight) / 2;

            // Now that Toolbar is shown, safely attach ownership of child windows
            try
            {
                _subRegionConfig.Owner = this;
                _itemList.Owner = this;
                _terminalLog.Owner = this;

                if (_overlay.HasLoadedConfig)
                {
                    _terminalLog.Log(0, "[Config] Restored saved positions and settings from config.json.");
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Child Window Owner Setup Warning]: {ex.Message}");
            }
        }

        // ─── Drag to move ─────────────────────────────────────────────────
        private void DragHandle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
                DragMove();
        }

        // ─── Keep Child Windows Anchored to Toolbar ───────────────────────
        private void OnToolbarRepositioned(object? sender, EventArgs e)
        {
            PositionPanels();
        }

        private void PositionPanels()
        {
            var work = SystemParameters.WorkArea;

            // If toolbar is near right edge, dock panels to the left of toolbar; otherwise to the right
            bool dockLeft = (Left + ActualWidth + 320 > work.Right);

            double currentX = dockLeft ? Left : (Left + ActualWidth);

            if (_subRegionConfigVisible && !_subRegionConfig.IsCustomPositioned)
            {
                double panelW = _subRegionConfig.ActualWidth > 0 ? _subRegionConfig.ActualWidth : 300;
                if (dockLeft)
                {
                    currentX -= (panelW + 6);
                    _subRegionConfig.Left = currentX;
                }
                else
                {
                    currentX += 6;
                    _subRegionConfig.Left = currentX;
                    currentX += panelW;
                }
                _subRegionConfig.Top = Top;
            }

            if (_itemListVisible && !_itemList.IsCustomPositioned)
            {
                double panelW = _itemList.ActualWidth > 0 ? _itemList.ActualWidth : 260;
                if (dockLeft)
                {
                    currentX -= (panelW + 6);
                    _itemList.Left = currentX;
                }
                else
                {
                    currentX += 6;
                    _itemList.Left = currentX;
                }
                _itemList.Top = Top;
            }

            if (_terminalLogVisible && !_terminalLog.IsCustomPositioned)
            {
                double panelW = _terminalLog.ActualWidth > 0 ? _terminalLog.ActualWidth : 540;
                if (dockLeft)
                {
                    currentX -= (panelW + 6);
                    _terminalLog.Left = currentX;
                }
                else
                {
                    currentX += 6;
                    _terminalLog.Left = currentX;
                    currentX += panelW;
                }
                _terminalLog.Top = Top;
            }
        }

        private void OnActionTriggeredLog(int pipelineId, string actionLabel, string source)
        {
            _terminalLog.Log(pipelineId, $"[KEY] {actionLabel} - {source}");
        }

        // ─── Timer Tick Handler: Tự động chạy mỗi _timerInterval ───────────
        private async void OnScanTimerTick(object? sender, EventArgs e)
        {
            if (!_isScanning) return;
            await ExecuteScanPipelineAsync();
        }

        // ─── Pipeline Quét Màn Hình (Vòng lặp quét MR: kiểm tra Enemy & Mini Map) ───
        private async Task ExecuteScanPipelineAsync()
        {
            if (IsTestMode) return;
            using var actionCtx = Engine.Services.Implements.Action.BeginContext(0, "Main Region (MR)");
            try
            {
                // 1. Kiểm tra Enemy trước: Nếu phát hiện quái -> Dừng farming, giữ phím F tấn công
                bool hasEnemy = await CheckEnemyCombatPipelineAsync();
                if (hasEnemy || _isEnergyBlocked || _isInventoryCheckActive || _isExitingZone)
                {
                    return;
                }

                // 2. Không có enemy -> Tiếp tục vòng lặp quét Mini Map & Auto Farm
                await CheckMiniMapFarmingAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Scan Error]: {ex.Message}");
            }
        }

        // ─── Button 1 : Toggle Grid ───────────────────────────────────────
        private void BtnToggleGrid_Click(object sender, RoutedEventArgs e)
        {
            _overlay.ToggleGrid();

            bool active = _overlay.IsGridVisible;
            BtnToggleGrid.Background = active ? BrushActive : BrushNormal;
            BtnToggleGrid.BorderBrush = active ? BorderActive : BorderNormal;
        }

        // ─── Button 2 : Cycle Grid Size ───────────────────────────────────
        private void BtnGridSize_Click(object sender, RoutedEventArgs e)
        {
            _gridStepIndex = (_gridStepIndex + 1) % GridSteps.Length;
            int n = GridSteps[_gridStepIndex];
            _overlay.SetGridSize(n, GetCenterIgnoredRadius(n));
            GridSizeLabel.Text = $"{n}×{n}";
        }

        private int GetCenterIgnoredRadius(int gridN)
        {
            if (gridN <= 15) return 1;
            if (gridN <= 25) return 2;
            if (gridN <= 35) return 3;
            if (gridN <= 45) return 4;
            return 5;
        }

        // ─── Button : Sub-Regions Control (Zones) ─────────────────────────
        private void BtnSubRegions_Click(object sender, RoutedEventArgs e)
        {
            _subRegionConfigVisible = !_subRegionConfigVisible;

            if (_subRegionConfigVisible)
            {
                if (!_subRegionConfig.IsCustomPositioned) PositionPanels();
                _subRegionConfig.RefreshUI();
                _subRegionConfig.Show();
                BtnSubRegions.Background = BrushActive;
                BtnSubRegions.BorderBrush = BorderActive;
            }
            else
            {
                SaveConfiguration();
                _subRegionConfig.Hide();
                BtnSubRegions.Background = BrushNormal;
                BtnSubRegions.BorderBrush = BorderNormal;
                PositionPanels();
            }
        }

        // ─── Button : Click-Through / Play Mode Toggle ────────────────────
        private Button? ClickThroughBtn => FindName("BtnClickThrough") as Button;
        private TextBlock? ClickThroughIcon => FindName("TxtClickThroughIcon") as TextBlock;
        private TextBlock? ClickThroughLabel => FindName("TxtClickThroughLabel") as TextBlock;

        private void BtnClickThrough_Click(object sender, RoutedEventArgs e)
        {
            ToggleClickThrough();
        }

        private void ToggleClickThrough()
        {
            bool nextState = !_overlay.IsClickThrough;
            _overlay.SetClickThrough(nextState);

            var btn = ClickThroughBtn;
            var icon = ClickThroughIcon;
            var lbl = ClickThroughLabel;

            if (nextState)
            {
                if (btn != null)
                {
                    btn.Background = BrushActive;
                    btn.BorderBrush = BorderActive;
                    btn.ToolTip = "Click-Through is ON (Play Mode) [F2]: Clicks pass directly into game. Click or press F2 to edit MR/zones.";
                }
                if (icon != null)
                {
                    icon.Text = "🎮";
                    icon.Foreground = Brushes.LightGreen;
                }
                if (lbl != null)
                {
                    lbl.Text = "Play ON";
                }

                // Update configuration file when locked (Play Mode activated)
                SaveConfiguration();

                _terminalLog.Log(0, "[Click-Through] Play Mode ACTIVATED: Mouse clicks now pass through into the game. Press [F2] or click Toolbar to edit.");
            }
            else
            {
                if (btn != null)
                {
                    btn.Background = BrushNormal;
                    btn.BorderBrush = BorderNormal;
                    btn.ToolTip = "Click-Through is OFF (Edit Mode) [F2]: You can drag/resize MR and scan zones. Click or press F2 to pass clicks into game.";
                }
                if (icon != null)
                {
                    icon.Text = "🖱️";
                    icon.Foreground = new SolidColorBrush(Color.FromRgb(64, 196, 255));
                }
                if (lbl != null)
                {
                    lbl.Text = "Click-Thru";
                }
                _terminalLog.Log(0, "[Click-Through] Edit Mode ACTIVATED: You can now drag and resize MR and Sub-Regions.");
            }
        }

        private void SaveConfiguration()
        {
            try
            {
                bool success = ConfigService.Save(_overlay, _itemList);
                if (success)
                {
                    _terminalLog.Log(0, "[Config] Saved configuration to config.json (MR & Sub-Regions).");
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Config] Save error: {ex.Message}");
            }
        }

        // ─── Button 3 : Toggle Item List ──────────────────────────────────
        private void BtnItemList_Click(object sender, RoutedEventArgs e)
        {
            _itemListVisible = !_itemListVisible;

            if (_itemListVisible)
            {
                if (!_itemList.IsCustomPositioned) PositionPanels();
                _itemList.Show();
                BtnItemList.Background = BrushActive;
                BtnItemList.BorderBrush = BorderActive;
            }
            else
            {
                _itemList.Hide();
                BtnItemList.Background = BrushNormal;
                BtnItemList.BorderBrush = BorderNormal;
                PositionPanels();
            }
        }

        // ─── Button : Pipeline Terminal Logs ──────────────────────────────
        private void BtnTerminalLog_Click(object sender, RoutedEventArgs e)
        {
            _terminalLogVisible = !_terminalLogVisible;

            if (_terminalLogVisible)
            {
                if (!_terminalLog.IsCustomPositioned) PositionPanels();
                _terminalLog.Show();
                BtnTerminalLog.Background = BrushActive;
                BtnTerminalLog.BorderBrush = BorderActive;
            }
            else
            {
                _terminalLog.Hide();
                BtnTerminalLog.Background = BrushNormal;
                BtnTerminalLog.BorderBrush = BorderNormal;
                PositionPanels();
            }
        }

        // ─── Button 4 : Start ─────────────────────────────────────────────
        private void BtnStart_Click(object sender, RoutedEventArgs e)
        {
            _isScanning = true;
            BtnStart.Background = BrushActive;
            BtnPause.Background = BrushNormal;

            // Start Main MR pipeline timer
            _scanTimer.Start();

            // Start each Sub-Region pipeline timer (except R8 HP Start, which starts ONLY while Chest/Inventory is open)
            foreach (var kv in _subRegionTimers)
            {
                if (kv.Key == 8) continue;
                kv.Value.Start();
            }

            _terminalLog.Log(0, "Scanning started. Pipelines active.");

            // Immediately run an initial scan pass
            if (IsTestMode)
            {
                _terminalLog.SelectTab(IsInventoryTestLoop ? 3 : 7);
                // R6 (Chest) is trigger-only (no automatic timer or start scan)
                _ = ExecuteSubRegionPipelineAsync(IsInventoryTestLoop ? 3 : 7);
            }
            else
            {
                _ = ExecuteScanPipelineAsync();
                _ = ExecuteSubRegionPipelineAsync(1); // R1: Healthbar pipeline
                _ = ExecuteSubRegionPipelineAsync(7); // R7: Scan Text pipeline
            }
        }

        // â”€â”€â”€ Button 5 : Pause â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        private void BtnPause_Click(object sender, RoutedEventArgs e)
        {
            PauseScanning();
        }

        public void PauseScanning()
        {
            using var actionCtx = Engine.Services.Implements.Action.BeginContext(0, "Toolbar (Pause)");
            _isScanning = false;
            _isCombatActive = false;
            _isInventoryCheckActive = false;
            _stationaryScanCount = 0;
            _stationarySinceUtc = null;
            _action.StopHoldingAttack();
            _action.ReleaseAllMovementKeys();
            _isInventoryUiOpen = false;
            _isChestLootingActive = false;
            _isEmergencyCombatInterrupt = false;
            _isExitingZone = false;
            _isImmediateZoneExit = false;
            _zoneFarmStartUtc = null;
            _inventoryCheckElapsedSec = 0.0;
            _inventoryCheckLastTickUtc = null;
            BtnPause.Background = BrushActive;
            BtnStart.Background = BrushNormal;

            _scanTimer.Stop();
            foreach (var timer in _subRegionTimers.Values)
            {
                timer.Stop();
            }

            _terminalLog.Log(0, "Scanning paused via [ESC] / Pause button.");
        }

        // â”€â”€â”€ Button 6 : Close â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            StopAllTimers();
            Application.Current.Shutdown();
        }

        protected override void OnClosed(EventArgs e)
        {
            Engine.Services.Implements.Action.OnActionTriggered -= OnActionTriggeredLog;
            SaveConfiguration();

            try
            {
                IntPtr handle = new WindowInteropHelper(this).Handle;
                if (handle != IntPtr.Zero)
                {
                    UnregisterHotKey(handle, HOTKEY_ID_F2);
                    UnregisterHotKey(handle, HOTKEY_ID_ESC);
                }
            }
            catch { }

            base.OnClosed(e);
            StopAllTimers();
            // WPF tu dong quan ly va dong cac owned windows (_subRegionConfig, _itemList, _terminalLog).
            // Khong goi .Close() thu cong khi window dang closing de tranh InvalidOperationException.
            if (Application.Current != null && !Application.Current.Dispatcher.HasShutdownStarted)
            {
                Application.Current.Shutdown();
            }
        }

        private void StopAllTimers()
        {
            using var actionCtx = Engine.Services.Implements.Action.BeginContext(0, "Toolbar (Stop)");
            _isScanning = false;
            _isCombatActive = false;
            _isInventoryCheckActive = false;
            _stationaryScanCount = 0;
            _stationarySinceUtc = null;
            _action.StopHoldingAttack();
            _action.ReleaseAllMovementKeys();
            _isInventoryUiOpen = false;
            _isChestLootingActive = false;
            _isEmergencyCombatInterrupt = false;
            _isExitingZone = false;
            _isImmediateZoneExit = false;
            _zoneFarmStartUtc = null;
            _inventoryCheckElapsedSec = 0.0;
            _inventoryCheckLastTickUtc = null;
            _scanTimer.Stop();
            foreach (var timer in _subRegionTimers.Values)
            {
                timer.Stop();
            }
        }

        // ─── Sub-Region Pipeline Handler ───────────────────────────────────
        private async void OnSubRegionTimerTick(int regionId)
        {
            if (!_isScanning) return;
            await ExecuteSubRegionPipelineAsync(regionId);
        }

        private async Task ExecuteSubRegionPipelineAsync(int regionId)
        {
            if (!_isScanning) return;

            var region = _overlay.SubRegions.FirstOrDefault(r => r.Id == regionId);
            if (region == null || !region.IsVisible) return;

            if (IsTestMode)
            {
                if (IsInventoryTestLoop) { if (regionId == 3) { await ExecuteInventoryPipelineAsync(region); } return; }
                if (regionId == 7)
                {
                    await ExecuteFarmCyclePipelineAsync(region);
                    return;
                }
                if (regionId == 6)
                {
                    await ExecuteChestPipelineAsync(region);
                }
                return;
            }

            switch (regionId)
            {
                case 1:
                    await ExecuteHealthBarPipelineAsync(region);
                    break;
                case 2:
                    await ExecuteMiniMapPipelineAsync(region);
                    break;
                case 3:
                    await ExecuteInventoryPipelineAsync(region);
                    break;
                case 4:
                    ExecuteEquipmentPipeline(region);
                    break;
                case 5:
                    await ExecuteEnemyBarPipelineAsync(region);
                    break;
                case 7:
                    await ExecuteFarmCyclePipelineAsync(region);
                    break;
                case 6:
                    await ExecuteChestPipelineAsync(region);
                    break;
                case 8:
                    await ExecuteHpStartPipelineAsync(region);
                    break;
            }
        }

        // ─── R1: Healthbar Scan Pipeline (Text OCR & Health Object Model) ─
        private async Task ExecuteHealthBarPipelineAsync(SubRegion region)
        {
            using var actionCtx = Engine.Services.Implements.Action.BeginContext(1, "Region Healthbar");
            // Pause Player HP scan while Inventory or Chest UI is open
            if (IsContainerUiOpen) return;

            // Avoid overlapping OCR scans if the previous frame is still processing
            if (!await _healthBarLock.WaitAsync(0))
                return;

            try
            {
                Rect boundsBar = _overlay.GetSubRegionScreenBounds(1);
                Rect boundsText = _overlay.GetHealthBarTextScreenBounds();

                if (boundsBar.IsEmpty || boundsBar.Width <= 4 || boundsBar.Height <= 4 ||
                    boundsText.IsEmpty || boundsText.Width <= 4 || boundsText.Height <= 4)
                    return;

                int barX = (int)Math.Round(boundsBar.X);
                int barY = (int)Math.Round(boundsBar.Y);
                int barW = (int)Math.Round(boundsBar.Width);
                int barH = (int)Math.Round(boundsBar.Height);

                int textX = (int)Math.Round(boundsText.X);
                int textY = (int)Math.Round(boundsText.Y);
                int textW = (int)Math.Round(boundsText.Width);
                int textH = (int)Math.Round(boundsText.Height);

                PlayerHealthInfo info = await _healthBarScanner.ScanSeparateRegionsFromScreenAsync(
                    barX, barY, barW, barH,
                    textX, textY, textW, textH,
                    region.MaxHealthValue,
                    region.HealThresholdPercent);

                // Update Player main character model in Engine
                MainCharacter.HealthInfo = info;

                // Format concise real-time log: text: % | heathBar: % | final: %
                string textDisplay = (info.OcrCurrentHp >= 0 && info.TextPercentage >= 0)
                    ? $"{info.TextPercentage:F0}%"
                    : "N/A";

                // Ensure engine action has current region cooldown
                Engine.Services.Implements.Action.HealCooldownMs = region.HealCooldownMs;

                // Call Quick Heal action when health is low (at or below configured threshold)
                bool healTriggered = false;
                if (info.FinalHealthPercentage <= region.HealThresholdPercent && info.FinalHealthPercentage > 0)
                {
                    healTriggered = _action.Heal();
                    info.HealTriggered = healTriggered;
                }

                string actionLog = healTriggered ? " | action: heal (press: H)" : "";
                string logMessage = $"text: {textDisplay} | heathBar: {info.VisualBarPercentage:F0}% | final: {info.FinalHealthPercentage:F0}%{actionLog}";

                _terminalLog.Log(1, logMessage);

                Debug.WriteLine($"[R1 Healthbar Pipeline]: {logMessage}");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[HealthBar Pipeline Error]: {ex.Message}");
            }
            finally
            {
                _healthBarLock.Release();
            }
        }

        // ─── R2: Mini Map Pipeline ────────────────────────────────────────
        private async Task ExecuteMiniMapPipelineAsync(SubRegion region)
        {
            await CheckMiniMapFarmingAsync(region);
        }

        private async Task CheckMiniMapFarmingAsync(SubRegion? region = null)
        {
            if (_isCombatActive || _isEnergyBlocked || _isInventoryCheckActive || _isExitingZone) return;
            using var actionCtx = Engine.Services.Implements.Action.BeginContext(2, "Region Mini Map");

            // Start zone farm timer automatically on first in-zone farming tick if not already running
            if (!_zoneFarmStartUtc.HasValue)
            {
                _zoneFarmStartUtc = DateTime.UtcNow;
                _terminalLog.Log(2, $"farm timer: started (max {GetConfiguredMaxFarmMinutes()}m)");
            }

            // If max zone farm duration reached -> exit current zone (W/A/S/D) to Global Map
            if (HasExceededMaxZoneFarmTime())
            {
                await ExitCurrentZoneToGlobalMapAsync();
                return;
            }
            TickInventoryCheckClock();
            if (_inventoryCheckElapsedSec >= PeriodicInventoryCheckIntervalSeconds)
            {
                await RunPeriodicFarmingInventoryCheckAsync();
                return;
            }
            if (!await _miniMapLock.WaitAsync(0))
                return;

            try
            {
                region ??= _overlay.SubRegions.FirstOrDefault(r => r.Id == 2);
                if (region == null || !region.IsVisible) return;

                Rect bounds = _overlay.GetSubRegionScreenBounds(2);
                if (bounds.IsEmpty || bounds.Width <= 10 || bounds.Height <= 10) return;

                int sx = (int)Math.Round(bounds.X);
                int sy = (int)Math.Round(bounds.Y);
                int sw = (int)Math.Round(bounds.Width);
                int sh = (int)Math.Round(bounds.Height);

                var detected = await _miniMapScanner.ScanObjectsFromScreenAsync(sx, sy, sw, sh);
                bool hasResource = (detected != null && detected.Any());
                bool isMoving = false;
                string actionLog = "";

                if (hasResource)
                {
                    _noResourceCount = 0;
                    var nearest = detected!.First();

                    if (!IsFarming)
                    {
                        IsFarming = true;
                        _inventoryCheckLastTickUtc ??= DateTime.UtcNow;
                        isMoving = false;
                        _lastNearestDeltaX = nearest.DeltaX;
                        _lastNearestDeltaY = nearest.DeltaY;
                        _lastNearestDistance = nearest.DistanceFromCenter;
                        _stationaryScanCount = 0;
                        _stationarySinceUtc = null;

                        _ = Task.Run(() => { using (Engine.Services.Implements.Action.BeginContext(2, "Region Mini Map (Start Farm)")) _action.AutoFarm(); });
                        actionLog = " | action: farm (press: P)";
                    }
                    else
                    {
                        double diffX = Math.Abs(nearest.DeltaX - _lastNearestDeltaX);
                        double diffY = Math.Abs(nearest.DeltaY - _lastNearestDeltaY);

                        bool isStationary = (diffX <= 2.0 && diffY <= 2.0);
                        isMoving = !isStationary;

                        if (isStationary && !_isInventoryCheckActive && !_isExitingZone && !_isCombatActive)
                        {
                            _stationaryScanCount++;
                            _stationarySinceUtc ??= DateTime.UtcNow;
                            double stationarySeconds = (DateTime.UtcNow - _stationarySinceUtc.Value).TotalSeconds;
                            if (_stationaryScanCount >= StationaryRetryMinScans && stationarySeconds >= StationaryRetryMinSeconds)
                            {
                                _stationaryScanCount = 0;
                                _stationarySinceUtc = null;
                                _lastNearestDeltaX = nearest.DeltaX;
                                _lastNearestDeltaY = nearest.DeltaY;
                                _lastNearestDistance = nearest.DistanceFromCenter;

                                _ = Task.Run(() => { using (Engine.Services.Implements.Action.BeginContext(2, "Region Mini Map (Stationary Retry)")) _action.AutoFarm(); });
                                actionLog = $" | action: farm (press: P retry after {stationarySeconds:F1}s stationary)";
                            }
                        }
                        else
                        {
                            _lastNearestDeltaX = nearest.DeltaX;
                            _lastNearestDeltaY = nearest.DeltaY;
                            _lastNearestDistance = nearest.DistanceFromCenter;
                            _stationaryScanCount = 0;
                            _stationarySinceUtc = null;
                        }
                    }
                }
                else
                {
                    _stationaryScanCount = 0;
                    _stationarySinceUtc = null;
                    isMoving = false;

                    _noResourceCount++;
                    bool shouldStopFarm = (_noResourceCount >= 3);
                    if (shouldStopFarm) _noResourceCount = 0;
                    if (shouldStopFarm && IsFarming)
                    {
                        IsFarming = false;
                        _lastFarmPressTime = DateTime.UtcNow;
                        _ = Task.Run(() => { using (Engine.Services.Implements.Action.BeginContext(2, "Region Mini Map (No Resource Stop)")) _action.AutoFarm(); });


                        actionLog = " | action: stop farm (press: P)";
                    }
                }

                _terminalLog.Log(2, $"farming: {IsFarming} | moving: {isMoving} | resource found: {hasResource}{actionLog}");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MiniMap Check Error]: {ex.Message}");
            }
            finally
            {
                _miniMapLock.Release();
            }
        }

        private void ExecuteInventoryPipelineUnused(SubRegion region)
        {
            // Dedicated inventory items scanning logic
        }

        // ─── R7: Scan Text Pipeline (OCR) ─────────────────────────────────
        private async Task ExecuteTextScanPipelineAsync(SubRegion region)
        {
            using var actionCtx = Engine.Services.Implements.Action.BeginContext(7, "Region Scan Text");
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

                int x = (int)Math.Round(bounds.X);
                int y = (int)Math.Round(bounds.Y);
                int w = (int)Math.Round(bounds.Width);
                int h = (int)Math.Round(bounds.Height);

                string text = await _textScanner.ScanTextFromScreenAsync(x, y, w, h);
                LastScannedText = text;

                string display = string.IsNullOrWhiteSpace(text) ? "(empty)" : $"\"{text}\"";
                _terminalLog.Log(7, $"text: {display}");
                Debug.WriteLine($"[R7 Scan Text Pipeline]: {display}");

                if (IsStrongholdText(text, out double strongholdSim))


                {
                    if ((DateTime.UtcNow - _lastStrongholdMoveUtc).TotalSeconds < 5.0)
                        return;

                    Rect mrBounds = _overlay.GetScreenBounds();
                    if (mrBounds.IsEmpty || mrBounds.Width <= 40 || mrBounds.Height <= 40)
                        return;

                    int mrX = (int)Math.Round(mrBounds.X);
                    int mrY = (int)Math.Round(mrBounds.Y);
                    int mrW = (int)Math.Round(mrBounds.Width);
                    int mrH = (int)Math.Round(mrBounds.Height);

                    var skull1List = await Task.Run(() =>
                        _globalMapScanner.FindSkull1LocationsFromScreen(mrX, mrY, mrW, mrH));

                    if (skull1List.Any() && _isScanning)
                    {
                        var target = skull1List[0];
                        _lastStrongholdMoveUtc = DateTime.UtcNow;

                        _terminalLog.Log(7,
                            $"Stronghold detected ({strongholdSim:P0}) -> found {skull1List.Count} Skull-1, best at ({target.ScreenX}, {target.ScreenY}) [conf: {target.Confidence:P0}] -> clicking Skull-1");

                        await Task.Run(() => _action.ClickAt(target.ScreenX, target.ScreenY));
                        await DelayWhileScanningAsync(1200);

                        if (_isScanning)
                        {
                            const int maxPressWRetries = 8;
                            bool arrivedPineThicket = false;

                            for (int attempt = 1; attempt <= maxPressWRetries && _isScanning; attempt++)
                            {
                                _terminalLog.Log(7, $"travel: pressing [W] (attempt {attempt}/{maxPressWRetries})");
                                await Task.Run(() => _action.PressW());
    

                                await DelayWhileScanningAsync(2000);
                                if (!_isScanning || _isEmergencyCombatInterrupt) break;

                                string verifyText = await _textScanner.ScanTextFromScreenAsync(x, y, w, h);
                                LastScannedText = verifyText;
                                _lastTextScanUtc = DateTime.UtcNow;

                                string verifyDisplay = string.IsNullOrWhiteSpace(verifyText) ? "(empty)" : $"\"{verifyText}\"";
                                _terminalLog.Log(7, $"verify after [W]: {verifyDisplay}");

                                if (IsPineThicketText(verifyText, out double pineSim))
                                {
                                    arrivedPineThicket = true;
                                    _terminalLog.Log(7, $"travel confirmed: detected {verifyDisplay} ({pineSim:P0} ~ \"Pine Thicket\")!");
                                    break;
                                }

                                if (attempt < maxPressWRetries)
                                {
                                    _terminalLog.Log(7, $"not Pine Thicket ({verifyDisplay}) -> pressing [W] again...");
                                }
                            }

                            _lastStrongholdMoveUtc = DateTime.UtcNow;
                            if (!arrivedPineThicket && _isScanning)
                            {
                                _terminalLog.Log(7, "travel: max [W] retries reached without detecting Pine Thicket.");
                            }

                        }
                    }
                    else
                    {
                        _terminalLog.Log(7, "Stronghold detected -> no Skull-1 location found in Main Region.");
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Text Scan Pipeline Error]: {ex.Message}");
            }
            finally
            {
                _textScanLock.Release();
            }
        }

        private async Task DelayWhileScanningAsync(int totalMs)
        {
            int elapsed = 0;
            while (elapsed < totalMs && _isScanning)
            {
                int step = Math.Min(200, totalMs - elapsed);
                await Task.Delay(step);
                elapsed += step;
            }
        }

        private static bool IsStrongholdText(string? text, out double similarity, double minSimilarity = 0.70)
        {
            return TextMatcher.IsSimilarToAny(text, new[] { "Your Stronghold", "Stronghold" }, out similarity, minSimilarity);
        }

        private static bool IsPineThicketText(string? text, out double similarity, double minSimilarity = 0.70)
        {
            similarity = TextMatcher.CalculateSimilarity(text, "Pine Thicket");
            return similarity >= minSimilarity;
        }

        private static bool IsPineThicketText(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;

            return text.Contains("Pine Thicket", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Pine Thicked", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Thicket", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Thicked", StringComparison.OrdinalIgnoreCase);
        }

        // ─── R4: Equipment Pipeline ───────────────────────────────────────
        private void ExecuteEquipmentPipeline(SubRegion region)
        {
            // Dedicated equipment gear scanning logic
        }

        // â”€â”€â”€ R6: Chest / Container Pipeline â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        private async Task ExecuteChestPipelineAsync(SubRegion region)
        {
            if (!await _chestLock.WaitAsync(0)) return;
            try
            {
                Rect bounds = _overlay.GetSubRegionScreenBounds(6);
                if (bounds.IsEmpty || bounds.Width <= 20 || bounds.Height <= 20) return;

                int cX = (int)Math.Round(bounds.X);
                int cY = (int)Math.Round(bounds.Y);
                int cW = (int)Math.Round(bounds.Width);
                int cH = (int)Math.Round(bounds.Height);

                await ProcessChestLootingAsync(cX, cY, cW, cH);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Chest Pipeline Error]: {ex.Message}");
            }
            finally
            {
                _chestLock.Release();
            }
        }

        private async Task<bool> ProcessChestLootingAsync(int cX, int cY, int cW, int cH)
        {
            using var actionCtx = Engine.Services.Implements.Action.BeginContext(6, "Region Chest (Loot)");
            PauseInventoryCheckClock();
            _isChestLootingActive = true;
            try
            {
                bool looted = await ProcessChestLootingCoreAsync(cX, cY, cW, cH);
                if (!_isEmergencyCombatInterrupt) await EnsureChestClosedAsync(cX, cY, cW, cH);
                return looted;
            }
            finally
            {
                _isChestLootingActive = false;
                ResumeInventoryCheckClock(); // Resume 30s countdown from where it paused (do NOT wipe accumulated time)
                _isEmergencyCombatInterrupt = false;
            }
        }

        /// <summary>
        /// Repeatedly verifies that the Chest (R6) UI is closed, pressing [X] up to 6 times until confirmed CLOSED.
        /// Returns true only when IsChestOpen returns false.
        /// </summary>
        private async Task<bool> EnsureChestClosedAsync(int cX, int cY, int cW, int cH)
        {
            if (cW <= 20 || cH <= 20) return true;

            const int maxCloseAttempts = 6;
            bool pressedAnyX = false;

            for (int attempt = 1; attempt <= maxCloseAttempts && _isScanning; attempt++)
            {
                bool isOpen = await Task.Run(() => _chestScanner.IsChestOpen(cX, cY, cW, cH));
                if (!isOpen)
                {
                    if (pressedAnyX)
                    {
                        _terminalLog.Log(6, "loot: chest confirmed CLOSED.");
                    }
                    return true;
                }

                pressedAnyX = true;
                _terminalLog.Log(6, $"loot: chest still OPEN -> pressing [X] to close (attempt {attempt}/{maxCloseAttempts})");
                await Task.Run(() => _action.PressX());
                await DelayWhileScanningAsync(500);
            }

            bool finalClosed = !await Task.Run(() => _chestScanner.IsChestOpen(cX, cY, cW, cH));
            if (finalClosed)
            {
                _terminalLog.Log(6, "loot: chest confirmed CLOSED.");
            }
            else
            {
                _terminalLog.Log(6, "loot: chest still OPEN after max [X] attempts!");
            }
            return finalClosed;
        }

        private async Task<bool> ProcessChestLootingCoreAsync(int cX, int cY, int cW, int cH)
        {
            var allItems = ItemsRegistry.GetDefaultItems();

            // 1. Confirm chest is open, then press [C] once more (Take All) to loot everything possible BEFORE scanning
            if (!_chestScanner.IsChestOpen(cX, cY, cW, cH))
            {
                _terminalLog.Log(6, "chest: CLOSED");
                return false;
            }

            _terminalLog.Log(6, "chest: OPEN -> pressing [C] (Take All) to loot all before scanning remaining items...");
            await Task.Run(() =>
            {
                using (Engine.Services.Implements.Action.BeginContext(6, "Region Chest (Take All)"))
                    _action.PressC(ignoreBlock: true);
            });
            await DelayWhileScanningAsync(600);
            if (!_isScanning || _isEmergencyCombatInterrupt) return false;

            int pass = 0;
            string? previousRemainingSignature = null;
            int unchangedPasses = 0;

            // 2. Scan remaining unlooted items and remove ALL of them (Click -> R -> O) until chest is empty
            while (_isScanning && !_isEmergencyCombatInterrupt && pass < 5)
            {
                pass++;
                bool isOpen = _chestScanner.IsChestOpen(cX, cY, cW, cH);
                _terminalLog.Log(6, isOpen ? "chest: OPEN" : "chest: CLOSED");
                if (!isOpen)
                {
                    return true;
                }

                var slots = _chestScanner.ScanChestSlots(cX, cY, cW, cH, allItems);
                if (slots == null || slots.Count == 0)
                {
                    _terminalLog.Log(6, "chest summary: all 25 slots empty -> closing chest (press: X)");
                    await Task.Delay(250);
                    _action.PressX();
                    await Task.Delay(350);
                    return true;
                }

                var found = slots.Where(s => s.HasItem && s.Item != null).ToList();
                if (!found.Any())
                {
                    _terminalLog.Log(6, pass == 1
                        ? "chest summary: all 25 slots empty after [C] (Take All) -> closing chest (press: X)"
                        : "chest summary: all remaining items removed, verified empty -> closing chest (press: X)");
                    await Task.Delay(250);
                    _action.PressX();
                    await Task.Delay(350);
                    return true;
                }

                // Safety guard: if the exact same slots remain after 2 full removal passes, stop to prevent infinite remove loop
                string remainingSignature = string.Join(",", found.Select(s => $"{s.Row}x{s.Col}"));
                if (remainingSignature == previousRemainingSignature)
                {
                    unchangedPasses++;
                    if (unchangedPasses >= 2)
                    {
                        _terminalLog.Log(6, $"chest: remaining slots unchanged ({remainingSignature}) after retries -> stopping remove & closing chest (press: X)");
                        break;
                    }
                }
                else
                {
                    previousRemainingSignature = remainingSignature;
                    unchangedPasses = 0;
                }

                // Log danh sÃ¡ch cÃ¡c item quÃ©t Ä‘Æ°á»£c trong lÆ°á»£t nÃ y
                string itemsStr = string.Join(", ", found.Select(s => $"{s.Row + 1}x{s.Col + 1}: {s.ItemDisplayName}"));
                _terminalLog.Log(6, $"chest remaining after [C] (pass {pass}): {itemsStr} -> removing all ({found.Count} slots)");



                for (int i = 0; i < found.Count; i++)
                {
                    if (!_isScanning || _isEmergencyCombatInterrupt) break;

                    var s = found[i];

                    // TÃ­nh tá»a Ä‘á»™ chÃ­nh giá»¯a cá»§a Ã´ slot dá»±a trÃªn tá»· lá»‡ lÆ°á»›i 5x5
                    double cellW = (double)cW / 5.0;
                    double cellH = (double)cH / 5.0;
                    int centerX = (int)Math.Round(cX + (s.Col + 0.5) * cellW);
                    int centerY = (int)Math.Round(cY + (s.Row + 0.5) * cellH);

                    _terminalLog.Log(6, $"Slot {s.Row + 1}x{s.Col + 1}: {s.ItemDisplayName} (Not looted) -> Removing (Click -> R -> O)");
                    _action.ClickAt(centerX, centerY);
                    await DelayWhileScanningAsync(250);
                    if (!_isScanning || _isEmergencyCombatInterrupt) break;

                    _action.PressR();
                    await DelayWhileScanningAsync(450);
                    if (!_isScanning || _isEmergencyCombatInterrupt) break;

                    _action.PressO();
                    await DelayWhileScanningAsync(600);

                    // Khi loot/xá»­ lÃ½ tá»›i Ã´ cuá»‘i cÃ¹ng, thÃ´ng bÃ¡o chuáº©n bá»‹ quÃ©t láº¡i Ä‘á»ƒ Ä‘áº£m báº£o Ä‘Ã£ láº¥y háº¿t
                    if (i == found.Count - 1)
                    {
                        _terminalLog.Log(6, "loot: reached last item slot -> rescanning chest to verify all items taken...");
                    }
                }

                // Äá»‡m thá»i gian giá»¯a cÃ¡c lÆ°á»£t nháº·t trÆ°á»›c khi quÃ©t láº¡i
                await Task.Delay(400);
            }

            // Äáº£m báº£o Ä‘Ã³ng rÆ°Æ¡ng náº¿u káº¿t thÃºc chu ká»³ quÃ©t mÃ  rÆ°Æ¡ng váº«n Ä‘ang má»Ÿ
            if (_chestScanner.IsChestOpen(cX, cY, cW, cH))
            {
                _terminalLog.Log(6, "loot: finished loot cycle -> closing chest (press: X)");
                _action.PressX();
                await Task.Delay(350);
            }

            return true;
        }

        // â”€â”€â”€ R5: Enemy Bar & Attached Energy Pipeline â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        private async Task ExecuteEnemyBarPipelineAsync(SubRegion region)
        {
            await CheckEnemyCombatPipelineAsync(region);
        }

        private async Task<bool> CheckEnemyCombatPipelineAsync(SubRegion? enemyRegion = null, bool forceEngageCombat = false, bool resumeFarmingAfter = false)
        {
            using var actionCtx = Engine.Services.Implements.Action.BeginContext(5, forceEngageCombat ? "Region Enemy Bar (HP Start Emergency)" : "Region Enemy Bar (Combat)");
            // Pause Enemy Bar scan while Inventory/Chest UI is open or during immediate Skull-2 fog exit
            if (IsContainerUiOpen || _isImmediateZoneExit) return false;

            if (!await _enemyLock.WaitAsync(0))
                return false;

            try
            {
                enemyRegion ??= _overlay.SubRegions.FirstOrDefault(r => r.Id == 5);
                if (enemyRegion == null || !enemyRegion.IsVisible) return false;

                Rect enemyBounds = _overlay.GetSubRegionScreenBounds(5);
                Rect energyBounds = _overlay.GetEnemyEnergyTextScreenBounds();

                if (enemyBounds.IsEmpty || enemyBounds.Width <= 4 || enemyBounds.Height <= 4)
                    return false;

                int enemyX = (int)Math.Round(enemyBounds.X);
                int enemyY = (int)Math.Round(enemyBounds.Y);
                int enemyW = (int)Math.Round(enemyBounds.Width);
                int enemyH = (int)Math.Round(enemyBounds.Height);

                int energyX = (int)Math.Round(energyBounds.X);
                int energyY = (int)Math.Round(energyBounds.Y);
                int energyW = (int)Math.Round(energyBounds.Width);
                int energyH = (int)Math.Round(energyBounds.Height);

                var info = await _enemyScanner.ScanEnemyAndEnergyFromScreenAsync(
                    enemyX, enemyY, enemyW, enemyH,
                    energyX, energyY, energyW, energyH,
                    enemyRegion.MaxEnergyValue);

                string energyDisplay = info.CurrentEnergy >= 0 ? $"{info.CurrentEnergy}%" : "N/A";

                // If energy bar detected text number -> Block C and Block P (F is unblocked)
                bool hasEnergyNumber = (info.CurrentEnergy >= 0);
                if (hasEnergyNumber) { _zoneFarmStartUtc = null; _inventoryCheckElapsedSec = 0.0; _inventoryCheckLastTickUtc = null; }
                _isEnergyBlocked = hasEnergyNumber;
                Engine.Services.Implements.Action.BlockC = hasEnergyNumber;
                Engine.Services.Implements.Action.BlockAutoFarm = hasEnergyNumber;

                if (hasEnergyNumber && IsFarming)
                {
                    IsFarming = false;
                    _terminalLog.Log(2, $"farming: {IsFarming} | moving: false | resource found: false");
                }

                info.HasEnemy = info.EnemyHpPercentage >= 4.5;

                if (info.HasEnemy || forceEngageCombat)
                {
                    // Priority: hold F attack until enemy is defeated (F is never blocked)
                    bool wasFarming = IsFarming || resumeFarmingAfter;
                    IsFarming = false;
                    _isCombatActive = true; // Pause/stop current scan pipeline throughout combat and looting

                    Rect chestBounds = _overlay.GetSubRegionScreenBounds(6);
                    int cX = (int)Math.Round(chestBounds.X);
                    int cY = (int)Math.Round(chestBounds.Y);
                    int cW = (int)Math.Round(chestBounds.Width);
                    int cH = (int)Math.Round(chestBounds.Height);

                    bool needCombatCycle = true;
                    while (_isScanning && needCombatCycle)
                    {
                        needCombatCycle = false;

                        // 1. Combat loop: spam [F] continuously until enemy red bar disappears, then wait 2s to ensure no more enemies appear
                        // Includes anti-stuck escape: if attacking too long (bar unchanged >= 10s after 12s, or >= 18s continuous),
                        // hold a random W/A/S/D direction to reposition away from any false-positive red background object.
                        bool abortedByStuckEscape = false;
                        int stuckEscapeCount = 0;
                        char lastEscapeDir = '\0';
                        char[] escapeDirections = { 'W', 'A', 'S', 'D' };

                        while (_isScanning)
                        {
                            _terminalLog.Log(5, $"enemy: true (hp: {info.EnemyHpPercentage:F0}%) | energy: {energyDisplay} | action: attack (spamming F)");

                            DateTime attackStartUtc = DateTime.UtcNow;
                            DateTime lastBarChangeUtc = attackStartUtc;
                            double lastObservedBarPct = info.EnemyHpPercentage;

                            while (_isScanning)
                            {
                                await Task.Run(() => _action.PressAttack());
                                await DelayWhileScanningAsync(120);
                                if (!_isScanning) break;

                                double currentBarPct = _enemyScanner.MeasureEnemyRedBarPercentageFromScreen(enemyX, enemyY, enemyW, enemyH);
                                bool enemyStillPresent = currentBarPct >= 4.5 || _enemyScanner.CheckEnemyRedBarFromScreen(enemyX, enemyY, enemyW, enemyH);
                                if (!enemyStillPresent)
                                {
                                    break;
                                }

                                if (Math.Abs(currentBarPct - lastObservedBarPct) > 2.5)
                                {
                                    lastObservedBarPct = currentBarPct;
                                    lastBarChangeUtc = DateTime.UtcNow;
                                }

                                double attackElapsedSec = (DateTime.UtcNow - attackStartUtc).TotalSeconds;
                                double barStagnantSec = (DateTime.UtcNow - lastBarChangeUtc).TotalSeconds;
                                bool attackTimedOut = (attackElapsedSec >= 12.0 && barStagnantSec >= 10.0) || attackElapsedSec >= 18.0;

                                if (attackTimedOut)
                                {
                                    stuckEscapeCount++;
                                    var escapeCandidates = escapeDirections.Where(d => d != lastEscapeDir).ToArray();
                                    char escapeDir = escapeCandidates[_exitRng.Next(escapeCandidates.Length)];
                                    lastEscapeDir = escapeDir;

                                    _terminalLog.Log(5, $"combat: attacked too long ({attackElapsedSec:F1}s, stagnant {barStagnantSec:F1}s) -> moving away [{escapeDir}] to escape false red area!");
                                    await Task.Run(() =>
                                    {
                                        using (Engine.Services.Implements.Action.BeginContext(5, "Region Enemy Bar (Attack Timeout Escape)"))
                                            _action.HoldMoveKey(escapeDir, 1500);
                                    });
                                    await DelayWhileScanningAsync(300);
                                    if (!_isScanning) break;

                                    bool stillPresentAfterMove = _enemyScanner.CheckEnemyRedBarFromScreen(enemyX, enemyY, enemyW, enemyH);
                                    if (!stillPresentAfterMove || stuckEscapeCount >= 2)
                                    {
                                        abortedByStuckEscape = true;
                                        _terminalLog.Log(5, !stillPresentAfterMove
                                            ? "combat: red bar cleared after moving away -> was false positive, exiting combat!"
                                            : "combat: max attack timeout escapes reached -> exiting combat!");
                                        break;
                                    }

                                    // Real enemy still present -> reset timers & continue fighting
                                    attackStartUtc = DateTime.UtcNow;
                                    lastBarChangeUtc = attackStartUtc;
                                    lastObservedBarPct = _enemyScanner.MeasureEnemyRedBarPercentageFromScreen(enemyX, enemyY, enemyW, enemyH);
                                }
                            }

                            if (abortedByStuckEscape)
                            {
                                break;
                            }

                            _terminalLog.Log(5, $"enemy: false | energy: {energyDisplay}");

                            // Wait ~2s after kill to verify no more enemies appear before looting
                            bool moreEnemies = false;
                            for (int i = 0; i < 10 && _isScanning; i++) // 10 * 200ms = 2000ms (2s)
                            {
                                await Task.Delay(200);
                                double nextBarPct = _enemyScanner.MeasureEnemyRedBarPercentageFromScreen(enemyX, enemyY, enemyW, enemyH);
                                if (nextBarPct >= 4.5 || _enemyScanner.CheckEnemyRedBarFromScreen(enemyX, enemyY, enemyW, enemyH))
                                {
                                    moreEnemies = true;
                                    info.EnemyHpPercentage = nextBarPct > 0 ? nextBarPct : 20.0;
                                    break;
                                }
                            }

                            if (!moreEnemies)
                            {
                                break;
                            }
                        }

                        // 2. Multi-corpse Looting loop:
                        // Spam [C] up to 3 times; whenever a chest opens, loot & close it, then repeat pressing [C] up to 3 times
                        // to open all nearby corpses until 3 [C] presses open NO chest (or R8 HP Start emergency combat triggers).
                        int chestsLootedCount = 0;
                        while (_isScanning && !_isEmergencyCombatInterrupt && !abortedByStuckEscape)
                        {
                            bool chestOpened = false;
                            const int maxLootCPresses = 3;

                            for (int attempt = 1; attempt <= maxLootCPresses && _isScanning && !_isEmergencyCombatInterrupt; attempt++)
                            {
                                _terminalLog.Log(6, $"loot: pressing C ({attempt}/{maxLootCPresses})");
                                await Task.Run(() => { using (Engine.Services.Implements.Action.BeginContext(5, "Region Enemy Bar (Open Corpse)")) _action.PressC(ignoreBlock: true); });

                                // Short pause (~880ms) polling every 220ms so Chest opening is caught immediately
                                for (int w = 0; w < 4 && _isScanning && !_isEmergencyCombatInterrupt; w++)
                                {
                                    await Task.Delay(220);
                                    if (cW > 20 && cH > 20 && _chestScanner.IsChestOpen(cX, cY, cW, cH))
                                    {
                                        chestOpened = true;
                                        _terminalLog.Log(6, $"loot: chest #{chestsLootedCount + 1} opened");
                                        break;
                                    }
                                }

                                if (chestOpened)
                                {
                                    break;
                                }
                            }

                            if (!chestOpened)
                            {
                                _terminalLog.Log(6, chestsLootedCount > 0
                                    ? $"loot: no more chests nearby after 3 [C] presses (looted {chestsLootedCount}) -> done looting"
                                    : "loot: no chest after 3 [C] presses -> returning to farm");
                                break;
                            }

                            chestsLootedCount++;
                            await ProcessChestLootingAsync(cX, cY, cW, cH);
                            await Task.Delay(250);

                            if (_isEmergencyCombatInterrupt)
                            {
                                break;
                            }

                            // Strictly verify chest is CLOSED before pressing C again for the next nearby corpse
                            await EnsureChestClosedAsync(cX, cY, cW, cH);
                            await Task.Delay(250);
                        }

                        // If R8 (HP Start) triggered an emergency interrupt during chest looting:
                        // ensure chest is closed, clear interrupt flag, and re-enter combat immediately!
                        if (_isEmergencyCombatInterrupt && _isScanning)
                        {
                            await EnsureChestClosedAsync(cX, cY, cW, cH);
                            _isEmergencyCombatInterrupt = false;
                            info.EnemyHpPercentage = Math.Max(20.0, _enemyScanner.MeasureEnemyRedBarPercentageFromScreen(enemyX, enemyY, enemyW, enemyH));
                            _terminalLog.Log(5, "combat: re-engaging enemy after HP Start emergency interrupt!");
                            needCombatCycle = true;
                        }
                    }

                    _isCombatActive = false;
                    _isInventoryCheckActive = false;
            _stationaryScanCount = 0;
            _stationarySinceUtc = null; // Scan pipeline resumes now
                    ResumeInventoryCheckClock(); // Resume 30s countdown cleanly after combat/chest closes (do NOT reset to 0)

                    // Then press P again to auto farm if was farming before enemy combat and AutoFarm is not blocked
                    // Strictly ensure chest is CLOSED before pressing P to resume Auto-Farm
                    Rect verifyChestBounds = _overlay.GetSubRegionScreenBounds(6);
                    bool chestStillOpen = !verifyChestBounds.IsEmpty && verifyChestBounds.Width > 20 && verifyChestBounds.Height > 20
                        && !await EnsureChestClosedAsync(
                            (int)Math.Round(verifyChestBounds.X), (int)Math.Round(verifyChestBounds.Y),
                            (int)Math.Round(verifyChestBounds.Width), (int)Math.Round(verifyChestBounds.Height));

                    if (chestStillOpen)
                    {
                        _terminalLog.Log(6, "loot: chest is still OPEN -> NOT pressing P yet.");
                    }

                    if (wasFarming && !chestStillOpen && !Engine.Services.Implements.Action.BlockAutoFarm)
                    {
                        await Task.Delay(250);
                        IsFarming = true;
                        _inventoryCheckLastTickUtc ??= DateTime.UtcNow;
                        _ = Task.Run(() => { using (Engine.Services.Implements.Action.BeginContext(5, "Region Enemy Bar (Resume Farm)")) _action.AutoFarm(); });
                        _terminalLog.Log(2, $"farming: {IsFarming} | moving: false | resource found: true | action: farm (press: P)");
                    }

                    return true;
                }
                else
                {
                    if (hasEnergyNumber)
                    {
                        _terminalLog.Log(5, $"enemy: {info.HasEnemy} | energy: {energyDisplay} | blocked: energy number detected");
                    }
                    else
                    {
                        _terminalLog.Log(5, $"enemy: {info.HasEnemy} | energy: {energyDisplay}");
                    }
                    return false;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Enemy Pipeline Error]: {ex.Message}");
                _action.StopHoldingAttack();
                _isCombatActive = false;
            _isInventoryCheckActive = false;
            _stationaryScanCount = 0;
            _stationarySinceUtc = null;
                return false;
            }
            finally
            {
                _enemyLock.Release();
            }
        }
    }
}
