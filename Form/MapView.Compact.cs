using Moble_Proj01.Services;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Moble_Proj01.Form
{
    /// <summary>
    /// Compact minimap with every function + one-key flight hotkeys.
    ///   Space  take-off / land toggle (ArduPilotCommander.SpaceAction)
    ///   A      AUTO(RL) ↔ MANUAL          H  hold (hover here)       R  RTL
    ///   F2     minimap small ↔ large      C  chat panel
    /// The same hotkeys arrive from the Webots 3D view as POST /command "key:&lt;name&gt;" (nearest_supervisor.py).
    /// </summary>
    public partial class MapView
    {
        private Button btnSpace = null!;
        private Button btnExpand = null!;
        private Label lblMiniHud = null!;
        private bool _minimapLarge;
        private bool _flightKeyBusy;
        private readonly List<(System.Windows.Forms.Control C, Rectangle Bounds, AnchorStyles Anchor, Font Font)> _savedLayout = new();

        private static readonly Size MinimapLargeSize =
            ParseSize(Environment.GetEnvironmentVariable("MOBLE_MINIMAP_SIZE_LARGE"), new Size(640, 470));
        private const int StripH = 24;
        private const int MiniHudH = 34;

        /// <summary>Hotkey names shared by the app keyboard and the Webots bridge ("key:space" ...).</summary>
        public static string? HotkeyName(Keys key) => key switch
        {
            Keys.Space => "space",
            Keys.A => "auto",
            Keys.H => "hold",
            Keys.R => "rtl",
            Keys.F2 or Keys.M => "expand",
            Keys.C => "chat",
            _ => null,
        };

        private void InitializeCompactControls()
        {
            btnSpace = new Button
            {
                Text = "SPACE: 이륙",
                Size = new Size(110, 32),
                Location = new Point(this.ClientSize.Width - 390, 12),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                BackColor = Color.FromArgb(234, 88, 12),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("맑은 고딕", 9F, FontStyle.Bold),
                Cursor = Cursors.Hand,
                TabStop = false
            };
            btnSpace.FlatAppearance.BorderSize = 0;
            btnSpace.Click += async (s, e) => await RunHotkeyAsync("space");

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
            this.Controls.Add(btnSpace);
            this.Controls.Add(btnExpand);
            this.Controls.Add(lblMiniHud);
            btnSpace.BringToFront();
        }

        // ------------------------------------------------------------------ hotkeys

        /// <summary>Runs one hotkey (UI thread). Returns the log line.</summary>
        private async Task<string> RunHotkeyAsync(string name)
        {
            string line;
            switch (name)
            {
                case "space":
                case "hold":
                case "rtl":
                    if (_flightKeyBusy) return "이전 비행 명령 처리 중입니다.";
                    if (!_commander.CanCommand)
                    {
                        line = "ArduPilot 미연결: 비행 명령을 보내지 않았습니다. (scripts\\run_sitl_windows.ps1 실행)";
                        break;
                    }
                    _flightKeyBusy = true;
                    UpdateSpaceButton();
                    try
                    {
                        if (name == "hold") line = await _commander.HoldAsync();
                        else if (name == "rtl") line = await _commander.RtlAsync();
                        else if (ArduPilotCommander.SpaceAction(_mavlink.Latest) == FlightCommandKind.Land)
                            line = await _commander.LandAsync();
                        else
                        {
                            txtChatLog.AppendText("[SITL] 이륙 시퀀스: GUIDED → 시동 → 이륙 ...\r\n");
                            line = await _commander.TakeoffAsync(30.0);
                        }
                    }
                    finally { _flightKeyBusy = false; }
                    break;
                case "auto":
                    SetAutoMode(!_isAutoMode);
                    line = _isAutoMode ? "AUTO (1) 강화학습 모드" : "MANUAL (0) 모드";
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
            UpdateSpaceButton();
            return line;
        }

        private bool TryHandleHotkey(ref Message msg, Keys keyData)
        {
            if (ActiveControl is TextBoxBase || (txtChatInput != null && txtChatInput.Focused)) return false; // typing
            if ((keyData & (Keys.Control | Keys.Alt)) != 0) return false;
            string? name = HotkeyName(keyData & Keys.KeyCode);
            if (name == null) return false;
            // auto-repeat (lParam bit 30 = key was already down): holding Space must not ping-pong take-off/land
            if ((msg.LParam.ToInt64() & 0x40000000) != 0) return true;
            _ = RunHotkeyAsync(name);
            return true;
        }

        /// <summary>Space button label follows the state: what will Space do now?</summary>
        private void UpdateSpaceButton()
        {
            if (btnSpace == null) return;
            var s = _sitlActive ? _mavlink.Latest : null;
            string what = _flightKeyBusy ? "처리중…"
                : ArduPilotCommander.SpaceAction(s) == FlightCommandKind.Land ? "착륙" : "이륙";
            string text = (_minimapMode ? "␣ " : "SPACE: ") + what;
            if (btnSpace.Text != text) btnSpace.Text = text;
            bool linked = _commander != null && _commander.CanCommand;
            btnSpace.BackColor = !linked
                ? Color.FromArgb(100, 116, 139)
                : what == "착륙" ? Color.FromArgb(220, 38, 38) : Color.FromArgb(234, 88, 12);

            if (lblMiniHud != null && lblMiniHud.Visible)
            {
                string mode = s != null ? CopterMode.Name(s.CustomMode) + (s.Armed ? " ARMED" : "") : "SITL -";
                string alt = s != null ? $"{s.RelAltM:F0}m {s.GroundSpeedMps:F1}m/s" : "";
                string src = !_isAutoMode ? "MANUAL" : _lastCommand?.ActiveSource ?? "AUTO";
                string tgt = _targetLat.HasValue ? "TGT set" : "TGT -";
                lblMiniHud.Text = $"{mode} {alt} HDG {mainTrack:000}\r\n{src} | {tgt} | K {_lastNearest.Count}";
            }
        }

        // ------------------------------------------------------------------ compact minimap layout

        /// <summary>Keeps the AUTO / Space / chat buttons, a 2-line HUD (full HUD when large) and the chat panel.</summary>
        private void EnterCompactOverlay()
        {
            _savedLayout.Clear();
            foreach (var c in new System.Windows.Forms.Control[] { btnAutoMode, btnToggleChat, btnSpace, pnlTelemetryHud, pnlChatbot, txtChatLog, txtChatInput, btnChatSend })
                _savedLayout.Add((c, c.Bounds, c.Anchor, c.Font));
            foreach (var c in new System.Windows.Forms.Control[] { btnAutoMode, btnToggleChat, btnSpace, pnlTelemetryHud, pnlChatbot })
                c.Anchor = AnchorStyles.Top | AnchorStyles.Left; // positions are set explicitly in LayoutMinimap
            var small = new Font("맑은 고딕", 7.5F, FontStyle.Bold);
            btnAutoMode.Font = small;
            btnToggleChat.Font = small;
            btnSpace.Font = small;
            btnToggleChat.Text = "CHAT";
            btnAutoMode.Visible = btnToggleChat.Visible = btnSpace.Visible = btnExpand.Visible = true;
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
            UpdateSpaceButton();
        }

        private void LayoutMinimap()
        {
            var size = _minimapLarge ? MinimapLargeSize : MinimapSize;
            if (ClientSize != size) ClientSize = size;
            int w = size.Width, h = size.Height;
            gMapControl1.Bounds = new Rectangle(0, 0, w, h);

            // top strip
            btnAutoMode.Bounds = new Rectangle(4, 2, 104, StripH - 2);
            btnSpace.Bounds = new Rectangle(112, 2, 78, StripH - 2);
            btnToggleChat.Bounds = new Rectangle(194, 2, 50, StripH - 2);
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

            foreach (var c in new System.Windows.Forms.Control[] { pnlChatbot, pnlTelemetryHud, lblMiniHud, btnAutoMode, btnSpace, btnToggleChat, btnExpand })
                c.BringToFront();
            UpdateSpaceButton();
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
