using Moble_Proj01.Services;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Moble_Proj01.Form
{
    /// <summary>
    /// Compact minimap with every function + manual flight keys.
    ///
    /// MANUAL mode = the pilot flies (keys HELD = stick, release = stop and hold):
    ///   Space  climb (on the ground: arm + lift off, then keeps climbing while held)
    ///   X or Ctrl+Enter  descend (near the ground: land)
    ///   ↑  forward along the heading                                                    ← / →  yaw
    ///   ↓  look down (owner order 2026-12-09): a 3D-view key, handled in Webots (sim3d/view_tilt.py); no back key.
    /// AUTO mode = only the RL autopilot flies (and takes off by itself once a goal is set). Pressing a flight key in
    /// AUTO hands control back to the pilot (MANUAL), like stick override on a real drone.
    /// One-shot keys: A auto↔manual, H hold, R RTL, M/F2 minimap size, C chat.
    /// From the Webots 3D view the same keys arrive as POST /command "keys:up,fwd" (held set) and "key:auto" (one-shot).
    /// The take-off/land state is shown in lblFlightState (display only, not a button).
    /// </summary>
    public partial class MapView
    {
        private Label lblFlightState = null!;
        private Button btnExpand = null!;
        private Label lblMiniHud = null!;
        private bool _minimapLarge = StartMinimapLarge;
        private bool _flightKeyBusy;
        private System.Windows.Forms.Timer? _manualTimer;
        private ManualKeys _webotsKeys;
        private DateTime _webotsKeysUtc = DateTime.MinValue;
        private DateTime _autoTakeoffNextUtc = DateTime.MinValue;
        private string _lastManualSkip = "";
        private readonly List<(System.Windows.Forms.Control C, Rectangle Bounds, AnchorStyles Anchor, Font Font)> _savedLayout = new();

        /// <summary>`--minimap` (or `--minimap-large`): start as the compact minimap right away, even before Webots is up.</summary>
        private static readonly bool StartMinimapLarge = Environment.GetCommandLineArgs().Any(a => a.Equals("--minimap-large", StringComparison.OrdinalIgnoreCase));
        private static readonly bool StartMinimap = StartMinimapLarge
            || Environment.GetCommandLineArgs().Any(a => a.Equals("--minimap", StringComparison.OrdinalIgnoreCase) || a.Equals("--all", StringComparison.OrdinalIgnoreCase));
        private static readonly Size MinimapLargeSize =
            ParseSize(Environment.GetEnvironmentVariable("MOBLE_MINIMAP_SIZE_LARGE"), new Size(640, 470));
        private const int StripH = 24;
        private const int MiniHudH = 34;
        private const double AutoTakeoffAltM = 30.0;
        private static readonly TimeSpan WebotsKeysFresh = TimeSpan.FromMilliseconds(800);

        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);

        /// <summary>One-shot hotkeys (app keyboard and Webots "key:&lt;name&gt;").</summary>
        public static string? HotkeyName(Keys key) => key switch
        {
            Keys.A => "auto",
            Keys.H => "hold",
            Keys.R => "rtl",
            Keys.F2 or Keys.M => "expand",
            Keys.C => "chat",
            _ => null,
        };

        /// <summary>Held flight keys -> stick flags (keyData may carry modifiers: Ctrl+Enter = descend).</summary>
        public static ManualKeys ManualKeyOf(Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            if (key == Keys.Enter) return (keyData & (Keys.Control | Keys.Alt)) == Keys.Control ?ManualKeys.Down : ManualKeys.None;
            if ((keyData & (Keys.Control | Keys.Alt)) != 0) return ManualKeys.None;
            return key switch
            {
                Keys.Space => ManualKeys.Up,
                Keys.X => ManualKeys.Down,
                Keys.Up => ManualKeys.Forward,
                Keys.Left => ManualKeys.YawLeft,
                Keys.Right => ManualKeys.YawRight,
                _ => ManualKeys.None,   // Down = look down (3D view only), no back key
            };
        }

        private static readonly Keys[] PolledKeys = { Keys.Space, Keys.X, Keys.Up, Keys.Left, Keys.Right };

        private void InitializeCompactControls()
        {
            lblFlightState = new Label
            {
                Text = "SITL 미연결",
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleCenter,
                Size = new Size(150, 32),
                Location = new Point(this.ClientSize.Width - 430, 12),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                BackColor = Color.FromArgb(100, 116, 139),
                ForeColor = Color.White,
                Font = new Font("맑은 고딕", 9F, FontStyle.Bold),
            };

            btnExpand = new Button
            {
                Text = "⤢",
                Size = new Size(26, StripH - 2),
                BackColor = Color.FromArgb(51, 65, 85),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI Symbol", 9F, FontStyle.Bold),
                Cursor = Cursors.Hand,
                TabStop = false,
                Visible = false
            };
            btnExpand.FlatAppearance.BorderSize = 0;
            btnExpand.Click += async (s, e) => await RunHotkeyAsync("expand");

            lblMiniHud = new Label
            {
                AutoSize = false,
                BackColor = Color.FromArgb(15, 23, 42),
                ForeColor = Color.FromArgb(226, 232, 240),
                Font = new Font("Consolas", 8F),
                Padding = new Padding(4, 2, 4, 0),
                Visible = false
            };

            btnAutoMode.TabStop = false;
            btnToggleChat.TabStop = false;
            this.Controls.Add(lblFlightState);
            this.Controls.Add(btnExpand);
            this.Controls.Add(lblMiniHud);
            lblFlightState.BringToFront();

            _manualTimer = new System.Windows.Forms.Timer { Interval = 100 };
            _manualTimer.Tick += (s, e) => ManualTick();
            _manualTimer.Start();
            this.FormClosing += (s, e) => _manualTimer?.Stop();
        }

        // ------------------------------------------------------------------ manual flight (held keys)

        private ManualKeys LocalHeldKeys()
        {
            if (System.Windows.Forms.Form.ActiveForm != this) return ManualKeys.None;   // keys typed into Webots are not ours
            if (ActiveControl is TextBoxBase) return ManualKeys.None;
            var k = ManualKeys.None;
            foreach (var key in PolledKeys)
                if (IsDown(key)) k |= ManualKeyOf(key);
            if (IsDown(Keys.ControlKey) && IsDown(Keys.Enter)) k |= ManualKeyOf(Keys.Control | Keys.Enter);
            return k;

            static bool IsDown(Keys key) => (GetAsyncKeyState((int)key) & 0x8000) != 0;
        }

        private void ManualTick()
        {
            if (IsDisposed || _commander == null) return;
            var now = DateTime.UtcNow;
            var keys = LocalHeldKeys();
            if (now - _webotsKeysUtc < WebotsKeysFresh) keys |= _webotsKeys;

            if (keys != ManualKeys.None && _flightMode != FlightMode.Manual)
            {
                SetFlightMode(FlightMode.Manual); // stick override: the pilot takes over from AUTO/DEFENSE
                txtChatLog.AppendText("[MANUAL] 조종 키 입력 → MANUAL 모드로 전환 (자동 비행은 A 로 다시 AUTO)\r\n");
            }

            if (_flightMode == FlightMode.Defense)
            {
                double lat = gMapControl1.Position.Lat;
                double lng = gMapControl1.Position.Lng;
                Move(ref lat, ref lng);
                if (_sitlActive) UpdateFlightIndicator();
                return;
            }

            if (!_sitlActive) return;

            if (_isAutoMode)
            {
                TryAutoTakeoff(now);
                UpdateFlightIndicator();
                return;
            }

            string? skip = _commander.TrySendManual(keys, now, out var need);
            if (skip != _lastManualSkip && skip is "link" or "taking off" or "landing")
            {
                // occasional state lines only (not every tick)
                if (keys != ManualKeys.None) txtChatLog.AppendText($"[MANUAL] {SkipText(skip)}\r\n");
            }
            _lastManualSkip = skip ?? "";
            if (need != ManualNeed.None && !_flightKeyBusy) _ = RunNeedAsync(need);
            UpdateFlightIndicator();
        }

        private static string SkipText(string skip) => skip switch
        {
            "link" => "ArduPilot 미연결",
            "taking off" => "이륙 중… (Space 를 계속 누르면 이어서 상승)",
            "landing" => "착륙 중",
            _ => skip,
        };

        private async Task RunNeedAsync(ManualNeed need)
        {
            _flightKeyBusy = true;
            UpdateFlightIndicator();
            try
            {
                string line = need switch
                {
                    ManualNeed.Takeoff => await _commander.TakeoffAsync(_commander.ManualTakeoffAltM),
                    ManualNeed.Land => await _commander.LandAsync(),
                    ManualNeed.Guided => await _commander.SetModeAsync(CopterMode.Guided) ? "GUIDED: 수동 조종 시작" : "GUIDED 전환 실패",
                    _ => "",
                };
                if (need == ManualNeed.Takeoff) txtChatLog.AppendText("[MANUAL] 시동 → 이륙 (Space 를 누르고 있는 만큼 상승)\r\n");
                txtChatLog.AppendText($"[MANUAL] {line}\r\n");
            }
            finally { _flightKeyBusy = false; }
        }

        /// <summary>AUTO only: a goal is set and the drone is on the ground → take off by itself, then RL flies.</summary>
        private void TryAutoTakeoff(DateTime now)
        {
            if (_flightKeyBusy || !_targetLat.HasValue || !_commander.CanCommand || now < _autoTakeoffNextUtc) return;
            var s = _mavlink.Latest;
            if (s == null || (s.Armed && s.RelAltM >= 1.0)) return;
            _autoTakeoffNextUtc = now.AddSeconds(30);
            txtChatLog.AppendText($"[AUTO] 목적지 설정됨 → 자동 이륙 {AutoTakeoffAltM:F0} m, 이후 강화학습 비행\r\n");
            _ = RunAutoTakeoffAsync();
        }

        private async Task RunAutoTakeoffAsync()
        {
            _flightKeyBusy = true;
            try { txtChatLog.AppendText($"[AUTO] {await _commander.TakeoffAsync(AutoTakeoffAltM)}\r\n"); }
            finally { _flightKeyBusy = false; }
        }

        /// <summary>Webots "keys:up,fwd" over HTTP (fallback when the shared memory path is not available).</summary>
        private void SetWebotsKeys(string csv) => SetWebotsKeys(ArduPilotCommander.ParseManualKeys(csv));

        /// <summary>The set held in the 3D view (re-sent every 0.3 s while held, empty on release). Shared memory event
        /// (MapView.WebotsInput.cs) or HTTP fallback.</summary>
        private void SetWebotsKeys(ManualKeys keys)
        {
            _webotsKeys = keys;
            _webotsKeysUtc = DateTime.UtcNow;
            ManualTick(); // react now, not on the next tick
        }

        // ------------------------------------------------------------------ one-shot hotkeys

        /// <summary>Runs one hotkey (UI thread). Returns the log line.</summary>
        private async Task<string> RunHotkeyAsync(string name)
        {
            string line;
            switch (name)
            {
                case "hold":
                case "rtl":
                    if (_flightKeyBusy) return "이전 비행 명령 처리 중입니다.";
                    _flightKeyBusy = true;
                    try { line = name == "hold" ? await _commander.HoldAsync() : await _commander.RtlAsync(); }
                    finally { _flightKeyBusy = false; }
                    break;
                case "auto":
                    CycleFlightMode();
                    line = _flightMode switch
                    {
                        FlightMode.Auto => "AUTO (1) 강화학습 자동 비행",
                        FlightMode.Defense => "DEFENSE (2) 방호 모드 (포물선 요격)",
                        _ => "MANUAL (0) 수동 조종 (Space 상승 · X/Ctrl+Enter 하강 · ↑ 전진 · ←→ 회전 · ↓ 아래 보기(3D))"
                    };
                    break;
                case "expand":
                    _minimapLarge = !_minimapLarge;
                    if (_minimapMode) LayoutMinimap();
                    line = _minimapLarge ? "미니맵 크게" : "미니맵 작게";
                    break;
                case "chat":
                    pnlChatbot.Visible = !pnlChatbot.Visible;
                    if (_minimapMode) LayoutMinimap();
                    if (pnlChatbot.Visible) { pnlChatbot.BringToFront(); txtChatInput.Focus(); }
                    line = pnlChatbot.Visible ? "채팅 열림" : "채팅 닫힘";
                    break;
                default:
                    return $"알 수 없는 키: {name}";
            }
            txtChatLog.AppendText($"[KEY {name}] {line}\r\n");
            UpdateFlightIndicator();
            return line;
        }

        private bool TryHandleHotkey(ref Message msg, Keys keyData)
        {
            if (ActiveControl is TextBoxBase || (txtChatInput != null && txtChatInput.Focused)) return false; // typing
            if (ManualKeyOf(keyData) == ManualKeys.Down && (keyData & Keys.Control) != 0) return true; // Ctrl+Enter = descend (held, ManualTick)
            if ((keyData & (Keys.Control | Keys.Alt)) != 0) return false;
            Keys key = keyData & Keys.KeyCode;
            // flight keys are read as HELD keys by ManualTick; swallow them so buttons do not react to Space.
            // Arrows keep their old meaning (keyboard own-ship) while SITL is not connected.
            if (key is Keys.Space or Keys.X) return true;
            if (_sitlActive && ManualKeyOf(key) != ManualKeys.None) return true;
            string? name = HotkeyName(key);
            if (name == null) return false;
            if ((msg.LParam.ToInt64() & 0x40000000) != 0) return true; // auto-repeat
            _ = RunHotkeyAsync(name);
            return true;
        }

        /// <summary>Flight state indicator (display only) + the 2-line minimap HUD.</summary>
        private void UpdateFlightIndicator()
        {
            if (lblFlightState == null) return;
            var s = _sitlActive ? _mavlink.Latest : null;
            bool linked = _commander != null && _commander.CanCommand;
            string text = _flightKeyBusy ? "처리중…" : ArduPilotCommander.FlightStateText(s, linked);
            if (lblFlightState.Text != text) lblFlightState.Text = text;
            lblFlightState.BackColor = !linked || s == null ? Color.FromArgb(100, 116, 139)
                : s.CustomMode is CopterMode.Land or CopterMode.Rtl ? Color.FromArgb(220, 38, 38)
                : s.Armed && s.RelAltM >= 1.0 ? Color.FromArgb(22, 163, 74)
                : Color.FromArgb(234, 88, 12);

            if (lblMiniHud != null && lblMiniHud.Visible)
            {
                string alt = s != null ? $"{s.RelAltM:F0}m {s.GroundSpeedMps:F1}m/s" : "SITL -";
                string src = !_isAutoMode ? "MANUAL Space↑ X/^Ent↓ ↑ ←→" : _lastCommand?.ActiveSource ?? "AUTO";
                string tgt = _targetLat.HasValue ? "TGT set" : "TGT -";
                lblMiniHud.Text = $"{alt} HDG {mainTrack:000} | {tgt} | K {_lastNearest.Count}\r\n{src}";
            }
        }

        // ------------------------------------------------------------------ compact minimap layout

        /// <summary>Keeps AUTO / flight state / chat, a 2-line HUD (full HUD when large) and the chat panel.</summary>
        private void EnterCompactOverlay()
        {
            _savedLayout.Clear();
            foreach (var c in new System.Windows.Forms.Control[] { btnAutoMode, btnToggleChat, lblFlightState, pnlTelemetryHud, pnlChatbot, txtChatLog, txtChatInput, btnChatSend })
                _savedLayout.Add((c, c.Bounds, c.Anchor, c.Font));
            foreach (var c in new System.Windows.Forms.Control[] { btnAutoMode, btnToggleChat, lblFlightState, pnlTelemetryHud, pnlChatbot })
                c.Anchor = AnchorStyles.Top | AnchorStyles.Left; // positions are set explicitly in LayoutMinimap
            var small = new Font("맑은 고딕", 7.5F, FontStyle.Bold);
            btnAutoMode.Font = small;
            btnToggleChat.Font = small;
            lblFlightState.Font = small;
            btnToggleChat.Text = "CHAT";
            btnAutoMode.Visible = btnToggleChat.Visible = lblFlightState.Visible = btnExpand.Visible = true;
            LayoutMinimap();
        }

        private void ExitCompactOverlay()
        {
            foreach (var (c, b, a, f) in _savedLayout)
            {
                c.Anchor = a;
                c.Bounds = b;
                c.Font = f;
            }
            _savedLayout.Clear();
            btnToggleChat.Text = "ATC CHATBOT";
            btnExpand.Visible = false;
            lblMiniHud.Visible = false;
            UpdateFlightIndicator();
        }

        private void LayoutMinimap()
        {
            var size = _minimapLarge ? MinimapLargeSize : MinimapSize;
            if (ClientSize != size) ClientSize = size;
            int w = size.Width, h = size.Height;
            gMapControl1.Bounds = new Rectangle(0, 0, w, h);

            // top strip
            btnAutoMode.Bounds = new Rectangle(4, 2, 104, StripH - 2);
            lblFlightState.Bounds = new Rectangle(112, 2, 112, StripH - 2);
            btnToggleChat.Bounds = new Rectangle(228, 2, 50, StripH - 2);
            btnExpand.Bounds = new Rectangle(w - 30, 2, 26, StripH - 2);
            btnExpand.Text = _minimapLarge ? "⤡" : "⤢";

            // HUD: 2 lines when small, the full 7-line HUD when large
            int hudTop;
            if (_minimapLarge)
            {
                lblMiniHud.Visible = false;
                pnlTelemetryHud.Visible = true;
                pnlTelemetryHud.Location = new Point(4, h - pnlTelemetryHud.Height - 4);
                hudTop = pnlTelemetryHud.Top;
            }
            else
            {
                pnlTelemetryHud.Visible = false;
                lblMiniHud.Visible = true;
                lblMiniHud.Bounds = new Rectangle(0, h - MiniHudH, w, MiniHudH);
                hudTop = lblMiniHud.Top;
            }

            // chat panel: between the strip and the HUD, right side when large
            int cw = _minimapLarge ? Math.Min(300, w - 8) : w - 8;
            int ch = Math.Max(90, (_minimapLarge ? h - StripH - 8 : hudTop - StripH - 6));
            pnlChatbot.Bounds = new Rectangle(w - cw - 4, StripH + 2, cw, ch);
            LayoutChatPanel();

            foreach (var c in new System.Windows.Forms.Control[] { pnlChatbot, pnlTelemetryHud, lblMiniHud, btnAutoMode, lblFlightState, btnToggleChat, btnExpand })
                c.BringToFront();
            UpdateFlightIndicator();
        }

        private void LayoutChatPanel()
        {
            int w = pnlChatbot.ClientSize.Width, h = pnlChatbot.ClientSize.Height;
            const int pad = 4, inputH = 24, sendW = 52;
            txtChatLog.Bounds = new Rectangle(pad, pad, w - 2 * pad, h - inputH - 3 * pad);
            txtChatInput.Bounds = new Rectangle(pad, h - inputH - pad, w - sendW - 3 * pad, inputH);
            btnChatSend.Bounds = new Rectangle(w - sendW - pad, h - inputH - pad, sendW, inputH);
        }
    }
}
