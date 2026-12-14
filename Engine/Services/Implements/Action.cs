using Engine.Enums;
using Engine.Models;
using Engine.Services.Interfaces;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Engine.Services.Implements
{
    public class Action : IAction
    {
        // ─── Win32 API ───────────────────────────────────────────────────────
        [DllImport("user32.dll", SetLastError = true)]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);

        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;

        private const uint KEYEVENTF_KEYDOWN = 0x0000; // Win32 standard key down is 0
        private const uint KEYEVENTF_KEYUP = 0x0002;

        private const byte VK_F = 0x46;
        private const byte VK_H = 0x48; // Phím H (Quick Heal)
        private const byte VK_A = 0x41; // Phím A 
        private const byte VK_P = 0x50; // Phím P (Auto Farm)
        private const byte VK_C = 0x43; // Phím C (Sneak / Crouch)
        private const byte VK_X = 0x58; // Phím X (Close Chest / Loot)
        private const byte VK_R = 0x52; // Phim R (Remove item)
        private const byte VK_O = 0x4F; // Phim O (Confirm Yes)
        private const byte VK_Y = 0x59; // Phim Y (Confirm Yes)
        private const byte VK_1 = 0x31;
        private const byte VK_5 = 0x65; // Phím Numpad 5 (Switch back to secondary weapon)
        private const byte VK_6 = 0x66; // Phím Numpad 6 (Switch to strong weapon)
        private const byte VK_7 = 0x67; // Phím Numpad 7 (Craft Tool 1x1)
        private const byte VK_8 = 0x68; // Phím Numpad 8 (Craft Tool 1x2)
        private const byte VK_9 = 0x69; // Phím Numpad 9 (Open Crafting)
        private const byte VK_W = 0x57; // Phím W (Travel / Move Up)
        private const byte VK_S = 0x53; // Phím S (Move Down)
        private const byte VK_D = 0x44; // Phím D (Move Right)

        private int KeyPressDuration = 300;

        // ─── THIẾT LẬP CHỐNG OVER-HEAL (ATOMIC & NON-BLOCKING) ─────────────────
        // 0 = Rảnh (Ready), 1 = Đang trong quá trình Heal/Cooldown (Busy)
        private static long _healEndTimeUtcTicks = 0;
        private static int _isExecutingHeal = 0; // 0 = Idle, 1 = Pressing Key
        private static int _isExecutingFarm = 0;
        private static int _isHoldingF = 0;
        private static int _isHoldingMoveKey = 0;

        public readonly record struct ActionLogContext(int PipelineId, string Source);
        private static readonly AsyncLocal<ActionLogContext?> _logContext = new();

        /// <summary>
        /// Fires whenever an input action (key press / mouse click / drag) is actually dispatched.
        /// Parameters: (pipelineId, actionLabel, callerLoopSource).
        /// </summary>
        public static event System.Action<int, string, string>? OnActionTriggered;

        /// <summary>
        /// Attaches a pipeline/loop label to the current async execution flow (flows across awaits and Task.Run).
        /// </summary>
        public static IDisposable BeginContext(int pipelineId, string source)
        {
            var previous = _logContext.Value;
            _logContext.Value = new ActionLogContext(pipelineId, source);
            return new ActionContextScope(previous);
        }

        private sealed class ActionContextScope : IDisposable
        {
            private readonly ActionLogContext? _previous;
            private bool _disposed;
            public ActionContextScope(ActionLogContext? previous) => _previous = previous;
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _logContext.Value = _previous;
            }
        }

        private static void NotifyAction(string actionLabel)
        {
            var ctx = _logContext.Value;
            int pipelineId = ctx?.PipelineId ?? 0;
            string source = string.IsNullOrWhiteSpace(ctx?.Source) ? "Unknown" : ctx.Value.Source;
            Debug.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] [Action] {actionLabel} - {source}");
            try
            {
                OnActionTriggered?.Invoke(pipelineId, actionLabel, source);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Action Log Callback Error]: {ex.Message}");
            }
        }

        public bool IsHoldingAttack => Volatile.Read(ref _isHoldingF) == 1;

        // Cooldown thực tế trong Grim Soul, mặc định 1000ms
        public static int HealCooldownMs { get; set; } = 1000;

        /// <summary>
        /// Thời gian còn lại (ms) trong quá trình countdown cooldown hồi máu.
        /// </summary>
        public static int RemainingCooldownMs
        {
            get
            {
                long endTicks = Volatile.Read(ref _healEndTimeUtcTicks);
                if (endTicks == 0) return 0;
                long nowTicks = DateTime.UtcNow.Ticks;
                if (nowTicks >= endTicks) return 0;
                return (int)((endTicks - nowTicks) / TimeSpan.TicksPerMillisecond);
            }
        }


        int IAction.HealCooldownMs
        {
            get => HealCooldownMs;
            set => HealCooldownMs = value;
        }



        public static bool BlockC { get; set; } = false;
        public static bool BlockAutoFarm { get; set; } = false;

        public void Attack()
        {
            PressAttack();
        }

        public void StartHoldingAttack()
        {



            if (Interlocked.CompareExchange(ref _isHoldingF, 1, 0) == 0)
            {
                byte scan = (byte)MapVirtualKey(VK_F, 0);
                keybd_event(VK_F, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
                NotifyAction("Hold F (Attack)");
            }
        }

        public void StopHoldingAttack()
        {
            if (Interlocked.CompareExchange(ref _isHoldingF, 0, 1) == 1)
            {
                byte scan = (byte)MapVirtualKey(VK_F, 0);
                keybd_event(VK_F, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
                NotifyAction("Release F (Attack)");
            }
        }

        public void PressAttack()
        {


            ExecutePressAttack();
        }




        private void ExecutePressAttack()
        {
            byte scan = (byte)MapVirtualKey(VK_F, 0);
            keybd_event(VK_F, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
            Thread.Sleep(120);
            keybd_event(VK_F, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
            NotifyAction("Press F");
        }

        public void Crouch() => PressC();

        public void PressC() => PressC(false);

        public void PressC(bool ignoreBlock = false)
        {
            if (BlockC && !ignoreBlock)
            {
                Debug.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] [Action] Key C blocked.");
                return;
            }

            byte scan = (byte)MapVirtualKey(VK_C, 0);
            keybd_event(VK_C, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
            Thread.Sleep(120);
            keybd_event(VK_C, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
            NotifyAction("Press C");
        }

        public void CloseChest() => PressX();

        public void PressX()
        {
            byte scan = (byte)MapVirtualKey(VK_X, 0);
            keybd_event(VK_X, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
            Thread.Sleep(120);
            keybd_event(VK_X, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
            NotifyAction("Press X");
        }

        public void ClickAt(int x, int y)
        {
            SetCursorPos(x, y);
            Thread.Sleep(40);
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(60);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            NotifyAction($"Click ({x}, {y})");
        }

        public void DoubleClickAt(int x, int y)
        {
            SetCursorPos(x, y);
            Thread.Sleep(40);
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(50);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(70);
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(50);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            NotifyAction($"DoubleClick ({x}, {y})");
        }

        public void Drag(int startX, int startY, int endX, int endY, int durationMs = 300)
        {
            SetCursorPos(startX, startY);
            Thread.Sleep(40);
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(60);

            int steps = Math.Clamp(durationMs / 16, 10, 30);
            int stepDelay = Math.Max(8, durationMs / steps);

            for (int i = 1; i <= steps; i++)
            {
                double t = (double)i / steps;
                int cx = (int)Math.Round(startX + (endX - startX) * t);
                int cy = (int)Math.Round(startY + (endY - startY) * t);
                SetCursorPos(cx, cy);
                Thread.Sleep(stepDelay);
            }

            // Hold briefly at end point to stop emulator map inertia before releasing
            Thread.Sleep(80);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            NotifyAction($"Drag ({startX},{startY})->({endX},{endY})");
        }

        public void PressR()
        {
            byte scan = (byte)MapVirtualKey(VK_R, 0);
            keybd_event(VK_R, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
            Thread.Sleep(200);
            keybd_event(VK_R, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
            NotifyAction("Press R");
        }

        public void PressO()
        {
            byte scan = (byte)MapVirtualKey(VK_O, 0);
            keybd_event(VK_O, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
            Thread.Sleep(200);
            keybd_event(VK_O, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
            NotifyAction("Press O");
        }

        public void PressY() => PressO();

        public void Press1()
        {
            byte scan = (byte)MapVirtualKey(VK_1, 0);
            keybd_event(VK_1, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
            Thread.Sleep(150);
            keybd_event(VK_1, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
            NotifyAction("Press 1");
        }

        public void PressP(bool ignoreBlock = false)
        {
            if (BlockAutoFarm && !ignoreBlock)
            {
                Debug.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] [Action] Key P blocked.");
                return;
            }

            byte scan = (byte)MapVirtualKey(VK_P, 0);
            keybd_event(VK_P, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
            Thread.Sleep(150);
            keybd_event(VK_P, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
            NotifyAction("Press P");
        }

        public void Press5()
        {
            byte scan = (byte)MapVirtualKey(VK_5, 0);
            keybd_event(VK_5, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
            Thread.Sleep(150);
            keybd_event(VK_5, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
            NotifyAction("Press Num5");
        }

        public void Press6()
        {
            byte scan = (byte)MapVirtualKey(VK_6, 0);
            keybd_event(VK_6, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
            Thread.Sleep(150);
            keybd_event(VK_6, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
            NotifyAction("Press Num6");
        }

        public void Press7()
        {
            byte scan = (byte)MapVirtualKey(VK_7, 0);
            keybd_event(VK_7, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
            Thread.Sleep(150);
            keybd_event(VK_7, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
            NotifyAction("Press Num7");
        }

        public void Press8()
        {
            byte scan = (byte)MapVirtualKey(VK_8, 0);
            keybd_event(VK_8, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
            Thread.Sleep(150);
            keybd_event(VK_8, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
            NotifyAction("Press Num8");
        }

        public void Press9()
        {
            byte scan = (byte)MapVirtualKey(VK_9, 0);
            keybd_event(VK_9, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
            Thread.Sleep(150);
            keybd_event(VK_9, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
            NotifyAction("Press Num9");
        }

        public void PressW()
        {
            byte scan = (byte)MapVirtualKey(VK_W, 0);
            keybd_event(VK_W, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
            Thread.Sleep(150);
            keybd_event(VK_W, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
            NotifyAction("Press W");
        }

        public void PressA()
        {
            byte scan = (byte)MapVirtualKey(VK_A, 0);
            keybd_event(VK_A, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
            Thread.Sleep(150);
            keybd_event(VK_A, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
            NotifyAction("Press A");
        }

        public void HoldMoveKey(char directionKey, int durationMs)
        {
            byte vk = char.ToUpperInvariant(directionKey) switch
            {
                'W' => VK_W,
                'A' => VK_A,
                'S' => VK_S,
                'D' => VK_D,
                _ => VK_W
            };

            int holdMs = Math.Clamp(durationMs, 200, 5000);
            byte scan = (byte)MapVirtualKey(vk, 0);
            try
            {
                Interlocked.Exchange(ref _isHoldingMoveKey, 1);
                keybd_event(vk, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
                NotifyAction($"Hold {char.ToUpperInvariant(directionKey)} ({holdMs}ms)");
                Thread.Sleep(holdMs);
            }
            finally
            {
                keybd_event(vk, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
                Interlocked.Exchange(ref _isHoldingMoveKey, 0);
                Debug.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] [Action] Released [{char.ToUpperInvariant(directionKey)}].");
            }
        }

        public void HoldMoveKeys(string directionKeys, int durationMs)
        {
            if (string.IsNullOrWhiteSpace(directionKeys))
                directionKeys = "W";

            var pressed = new System.Collections.Generic.List<(char Key, byte Vk, byte Scan)>();
            foreach (char raw in directionKeys.ToUpperInvariant())
            {
                byte vk = raw switch
                {
                    'W' => VK_W,
                    'A' => VK_A,
                    'S' => VK_S,
                    'D' => VK_D,
                    _ => 0
                };
                if (vk != 0 && !pressed.Exists(k => k.Vk == vk))
                {
                    pressed.Add((raw, vk, (byte)MapVirtualKey(vk, 0)));
                }
            }

            if (pressed.Count == 0)
            {
                pressed.Add(('W', VK_W, (byte)MapVirtualKey(VK_W, 0)));
            }

            int holdMs = Math.Clamp(durationMs, 200, 5000);
            string label = string.Join("+", pressed.ConvertAll(k => k.Key.ToString()));

            try
            {
                Interlocked.Exchange(ref _isHoldingMoveKey, 1);
                foreach (var k in pressed)
                {
                    keybd_event(k.Vk, k.Scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
                }
                NotifyAction($"Hold {label} ({holdMs}ms)");
                Thread.Sleep(holdMs);
            }
            finally
            {
                foreach (var k in pressed)
                {
                    keybd_event(k.Vk, k.Scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
                }
                Interlocked.Exchange(ref _isHoldingMoveKey, 0);
                Debug.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] [Action] Released [{label}].");
            }
        }

        public void ReleaseAllMovementKeys()
        {
            bool wasHolding = Interlocked.Exchange(ref _isHoldingMoveKey, 0) == 1;
            foreach (byte vk in new[] { VK_W, VK_A, VK_S, VK_D })
            {
                byte scan = (byte)MapVirtualKey(vk, 0);
                keybd_event(vk, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
            }
            if (wasHolding)
            {
                NotifyAction("Release WASD");
            }
        }

        public void AutoFarm()
        {
            // Đảm bảo tại một thời điểm chỉ có 1 lệnh bấm phím P được gửi đi
            if (BlockAutoFarm) return;
            if (Interlocked.CompareExchange(ref _isExecutingFarm, 1, 0) != 0)
                return;

            try
            {
                byte scan = (byte)MapVirtualKey(VK_P, 0);

                // Gửi sự kiện nhấn phím P
                NotifyAction("Press P (AutoFarm)");
                keybd_event(VK_P, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
                Thread.Sleep(KeyPressDuration > 0 ? KeyPressDuration : 120);

                // Gửi sự kiện nhả phím P
                keybd_event(VK_P, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);

                // Đệm 100ms để cửa sổ game/giản lập ghi nhận nhịp bấm phím hoàn chỉnh
                Thread.Sleep(100);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Action AutoFarm Error]: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _isExecutingFarm, 0);
            }
        }

        public void OpenChest()
        {
            int OpenChestDelay = 5000;
            NotifyAction("Press F (OpenChest)");
            byte scan = (byte)MapVirtualKey(VK_F, 0);
            keybd_event(VK_F, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
            Thread.Sleep(KeyPressDuration);
            keybd_event(VK_F, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
            Thread.Sleep(OpenChestDelay);
        }

        public void PlaceAllItems()
        {
            throw new NotImplementedException();
        }

        public void ChangeWeapon()
        {
            throw new NotImplementedException();
        }

        public void CollectItem()
        {
            NotifyAction("Press F (CollectItem)");
            byte scan = (byte)MapVirtualKey(VK_F, 0);
            keybd_event(VK_F, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
            Thread.Sleep(KeyPressDuration);
            keybd_event(VK_F, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);
            Thread.Sleep(100);
        }

        public void InteractItem()
        {
            const int totalHits = 4;
            NotifyAction("Press F x4 (InteractItem)");
            const int ActionDelay = 500;
            byte scan = (byte)MapVirtualKey(VK_F, 0);

            for (int i = 0; i < totalHits; i++)
            {
                keybd_event(VK_F, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
                Thread.Sleep(KeyPressDuration);
                keybd_event(VK_F, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);

                if (i < totalHits - 1)
                {
                    Thread.Sleep(ActionDelay);
                }
            }

            Thread.Sleep(200);
        }

        public void CraftItem(Item item)
        {
            throw new NotImplementedException();
        }

        public void DoubleClickItem(Input input)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// Thực thi phím H để hồi máu (Quick Heal).
        /// Sử dụng Atomic Ticks Lock để loại bỏ hoàn toàn lỗi Double Click và Over-heal.
        /// </summary>

        public bool Heal()
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            long endTicks = Volatile.Read(ref _healEndTimeUtcTicks);

            // 1. Kiểm tra Cooldown Ticks: Nếu còn trong thời gian chờ 2.2s -> Bỏ qua lập tức
            if (nowTicks < endTicks)
            {
                return false;
            }

            // 2. Atomic Lock: Đảm bảo chỉ duy nhất 1 Thread được bấm phím tại một thời điểm
            if (Interlocked.CompareExchange(ref _isExecutingHeal, 1, 0) != 0)
            {
                return false;
            }

            int cooldown = HealCooldownMs > 0 ? HealCooldownMs : 1000;
            // Cập nhật ngay lập tức mốc Ticks kết thúc mới trước khi bấm phím
            Volatile.Write(ref _healEndTimeUtcTicks, DateTime.UtcNow.Ticks + (cooldown * TimeSpan.TicksPerMillisecond));

            try
            {
                byte scan = (byte)MapVirtualKey(VK_H, 0);

                // Gửi sự kiện KeyDown
                keybd_event(VK_H, scan, KEYEVENTF_KEYDOWN, UIntPtr.Zero);
                Thread.Sleep(KeyPressDuration);

                // Gửi sự kiện KeyUp
                keybd_event(VK_H, scan, KEYEVENTF_KEYUP, UIntPtr.Zero);

                // Bouncing Guard: Đệm 150ms để giả lập và game ghi nhận nhịp bấm phím đơn chuẩn xác
                Thread.Sleep(150);

                NotifyAction("Press H (Heal)");
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Action Heal Error]: {ex.Message}");
                // Nếu lỗi Win32, reset lại Ticks để cho phép bấm lại
                Volatile.Write(ref _healEndTimeUtcTicks, 0);
                return false;
            }
            finally
            {
                // Nhả cờ thực thi phím H
                Interlocked.Exchange(ref _isExecutingHeal, 0);
            }
        }

        public void InitInventory()
        {
            throw new NotImplementedException();
        }

        public void FinishFarmingTurn()
        {
            throw new NotImplementedException();
        }
    }
}
