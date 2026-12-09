using GMap.NET;
using GMap.NET.MapProviders;
using GMap.NET.Projections;
using GMap.NET.WindowsForms;
using GMap.NET.WindowsForms.Markers;
using Moble_Proj01.Data; // 데이터 폴더 참조
using Moble_Proj01.Services;
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Data.Entity.Migrations.Model;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;


namespace Moble_Proj01.Form
{

    public partial class MapView : System.Windows.Forms.Form
    {
        private GMapOverlay markerOverlay;
        private Map_Data dataForm;
        private Dictionary<string, DTO_flight> flight_Dict = new Dictionary<string, DTO_flight>();
        private RTreeNode rtreeRoot = new RTreeNode(new RTreeRect(-90, 90, -180, 180));



        //private Bitmap others_png = new Bitmap(@"C:\Users\moble\source\repos\hdy4567\Moble_Proj01\assets\main.png");
        //private Bitmap main_png = new Bitmap(@"C:\Users\함동윤\source\repos\hdy4567\Moble_Proj01\assets\main.png");
        //C:\Users\moble\source\repos\hdy4567\Moble_Proj01\Resources\others.png

        // 상대 경로로 수정.
        private Bitmap others = Properties.Resources.others;
        private Bitmap main = Properties.Resources.main;

        /// <summary> 마우스/마우스휠을 통한 지도 줌 기능(확대/축소)의 활성화 여부를 제어하는 메서드입니다.  </summary>
        /// <param name="enable">true일 경우 마우스 줌 가능 모드, false일 경우 마우스 줌 불가능 모드</param>
        public void SetZoomMode(bool enable)
        {
            this.gMapControl1.MouseWheelZoomEnabled = enable;
        }


        private PointLatLng center = new PointLatLng(37.5665, 126.9780); // 플레이 위치

        private int form_Index = 2; // 폼 인덱스

        // 방향 데이터 저장 전역변수
        private float mainTrack = 0f;
        private int score = 0;

        // 강화학습(Fast Loop) 및 챗봇 브릿지(Slow Loop)
        private readonly AvoidanceEngine _avoidanceEngine;
        private readonly TelemetryBridgeServer _telemetryBridge;
        private static readonly HttpClient _chatHttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        private Process? _chatbotProcess;
        private double _ownSpeedMps = 220.0;
        /// <summary>Owner decision 2026-12-09: the app always starts in MANUAL; AUTO only by the A key / AUTO button / chat.</summary>
        public const bool StartInAutoMode = false;
        private bool _isAutoMode = StartInAutoMode;
        private AvoidanceCommand? _lastCommand;
        private const double AutoStepSeconds = 0.5;

        // 동적 HUD & 챗봇 UI 컨트롤
        private Button btnAutoMode = null!;
        private Button btnToggleChat = null!;
        private Panel pnlTelemetryHud = null!;
        private Label lblHudSource = null!;
        private Label lblHudCoords = null!;
        private Label lblHudKinematics = null!;
        private Label lblHudCommand = null!;
        private Label lblHudTarget = null!;
        private double? _targetLat;
        private double? _targetLng;
        private Panel pnlChatbot = null!;
        private TextBox txtChatLog = null!;
        private TextBox txtChatInput = null!;
        private Button btnChatSend = null!;


        //  파괴된 비행기 ID를 보관
        private HashSet<string> destroyedFlights = new HashSet<string>();

        // 추측 항법(Dead Reckoning) + 합성 온도 + Nearest-K 3D 내보내기 + SITL 자기 기체
        private readonly FlightTracker _tracker = new FlightTracker();
        private readonly NearestKSelector _nearestSelector = new NearestKSelector(ReadIntEnv("MOBLE_NEAREST_K", 8));
        private NearestSharedMemory? _nearestShm;
        private volatile NearestPayload? _nearestPayload;
        private IReadOnlyList<NearestEntry> _lastNearest = Array.Empty<NearestEntry>();
        private readonly MavlinkOwnshipReceiver _mavlink = new MavlinkOwnshipReceiver();
        private ArduPilotCommander _commander = null!; // 앱(두뇌) → ArduPilot(몸) 명령 송신
        private string _lastUplinkSkip = "";
        private readonly Dictionary<string, GMapMarkerRotated> _markersById = new Dictionary<string, GMapMarkerRotated>();
        private System.Windows.Forms.Timer? _drTimer;
        private const int DeadReckoningIntervalMs = 100;
        private bool _sitlActive;
        private double _ownAltM;
        private Label lblHudSitl = null!;
        private Label lblHudNearest = null!;

        // 미니맵 모드: Webots 3D 화면이 메인, 이 G-map 폼은 Webots 3D 뷰 오른쪽 아래에 붙는 보조 미니맵
        private System.Windows.Forms.Timer? _minimapTimer;
        private IntPtr _webotsHwnd = IntPtr.Zero;
        private int _minimapRefind;
        private bool _minimapMode;
        private bool _minimapSuspended;   // 미니맵 더블클릭 → 전체 창으로 잠시 복귀
        private Rectangle _savedBounds;
        private Rectangle _savedMapBounds;
        private FormBorderStyle _savedBorder;
        private double _savedZoom;
        private readonly List<(System.Windows.Forms.Control C, bool Visible)> _savedVisibility = new();
        private int _tickCount;
        private static readonly bool MinimapEnabled = Environment.GetEnvironmentVariable("MOBLE_MINIMAP") != "0";
        private static readonly Size MinimapSize = ParseSize(Environment.GetEnvironmentVariable("MOBLE_MINIMAP_SIZE"), new Size(340, 250));
        private const int MinimapMargin = 12;
        private const double MinimapZoom = 9;

        private static Size ParseSize(string? s, Size fallback)
        {
            var p = s?.Split('x', 'X');
            return p != null && p.Length == 2 && int.TryParse(p[0], out int w) && int.TryParse(p[1], out int h) ? new Size(w, h) : fallback;
        }

        private static int ReadIntEnv(string name, int fallback)
            => int.TryParse(Environment.GetEnvironmentVariable(name), out int v) ? v : fallback;

        private static double NowUnix() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

        private int Score // 프로퍼티
        {
            get => score;
            set
            {
                score = value;
                label2.Text = $"Count : {Score}";
            }
        }

        public MapView()
        {
            InitializeComponent();
            // data 이벤트 구독, 실시간 데이터 수신용
            Map_Data.OnFlightDataUpdated += Map_Data_OnFlightDataUpdated;
            Map_Data.OnGateStatus += s => AppendChatLineSafe($"[OpenSky] {s}"); // 429 대기 / 계정 잠금 / 2번째 인스턴스

            // OSM 타일 서버 차단 방지용 UserAgent 설정 (반드시 타일 다운로드 요청 전에 설정되어야 함)
            GMapProvider.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) GMap.NET/1.0";

            /// <summary> 지도 디자인 (패시브) </summary>
            //입체 산악 릴리프 / 음영 특화 맵 고르기
            // this.gMapControl1.MapProvider = GMap.NET.MapProviders.GoogleTerrainMapProvider.Instance;
            this.gMapControl1.MapProvider = GMap.NET.MapProviders.OpenStreetMapProvider.Instance;

            // 다크모드 설정
            this.gMapControl1.NegativeMode = true;

            this.gMapControl1.Position = center;
            this.gMapControl1.MaxZoom = 24;
            this.gMapControl1.Zoom = 7;

            // 요구사항 
            // .leaflet-tile-pane {
            //   /* 🌗 [NIGHT-MODE-CORE] Only invert the map tiles, leaving markers in high-contrast neon */
            //   filter: var(--kzm-map-master-filter) !important;
            //   transition: filter 0.6s ease-in-out;
            // }


            // 마커 오버레이 초기화 및 추가
            markerOverlay = new GMapOverlay("flights");
            this.gMapControl1.Overlays.Add(markerOverlay);






            /// <summary> 지도 기능 (액티브) </summary>
            // 마우스 통한 줌/아웃 시, 커서 이동 이벤트 차단
            this.gMapControl1.MouseWheelZoomType = MouseWheelZoomType.MousePositionWithoutCenter;
            SetZoomMode(false);
            this.gMapControl1.DragButton = MouseButtons.Left;

            string cachePath = System.IO.Path.Combine(Application.StartupPath, "..", "..", "..", "Properties", "MapCache");

            // 로컬 캐시가 이미 존재한다면 인터넷 다운로드 없이 캐시 타일을 먼저 사용하도록 설정
            GMap.NET.GMaps.Instance.Mode = GMap.NET.AccessMode.ServerAndCache;
            if (!System.IO.Directory.Exists(cachePath))
            {
                System.IO.Directory.CreateDirectory(cachePath);
            }
            // 프로젝트 폴더 하위의 Properties\MapCache를 가리키도록 설정
            this.gMapControl1.CacheLocation = cachePath;


            // 키보드 입력에 따라 중앙 시점 이동 
            this.KeyPreview = true;
            this.KeyDown += Map_View_KeyDown;

            // 강화학습 & 챗봇 엔진 초기화 및 HUD/컨트롤 배치
            _avoidanceEngine = new AvoidanceEngine();
            _avoidanceEngine.OnCommandComputed += AvoidanceEngine_OnCommandComputed;
            _telemetryBridge = new TelemetryBridgeServer(_avoidanceEngine, nearestProvider: () => _nearestPayload,
                commandHandler: HandleBridgeCommandAsync, sensorHandler: HandleSensorFrame, webotsInputStats: WebotsInputStats);

            InitializeAiOverlayControls();
            this.FormClosing += (s, e) =>
            {
                _drTimer?.Stop();
                _avoidanceEngine.OnCommandComputed -= AvoidanceEngine_OnCommandComputed;
                _avoidanceEngine.Dispose();
                _telemetryBridge.Dispose();
                _mavlink.Dispose();
                _nearestShm?.Dispose();
                StopChatbotServer();
            };
        }






        public MapView(int index) : this()
        {
            this.form_Index = index;

            // 버튼 테두리 설정 
            button1.FlatAppearance.BorderSize = 3;
            button2.FlatAppearance.BorderSize = 3;
            button3.FlatAppearance.BorderSize = 3;
            button4.FlatAppearance.BorderSize = 3;


        }










        /// <summary>
        /// Map_Data 폼에서 실시간으로 업데이트되는 비행기 데이터를 받아와서 마커를 갱신하는 이벤트 핸들러
        /// </summary>
        /// <param name="flight_Dict"></param>
        private void Map_Data_OnFlightDataUpdated(Dictionary<string, DTO_flight> flight_Dict)
        {

            if (this.InvokeRequired)
            {
                this.Invoke(new Action(() => Map_Data_OnFlightDataUpdated(flight_Dict)));
                return;
            }

            // 새 Fix 는 추측 항법 트래커에 넣고(OpenSky time_position 기준), 화면/RTree/충돌검사는
            // 100ms 타이머(DeadReckoningTick)가 예측 위치로 갱신합니다. 파괴된 블랙리스트 기체는 제외.
            _tracker.ApplyFixes(flight_Dict.Values, NowUnix(), destroyedFlights);
            DeadReckoningTick();
        }

        /// <summary>
        /// 100ms 주기 (UI 스레드, WinForms Timer): SITL 자기 기체 반영 → 예측 위치 계산 → RTree 재빌드 →
        /// 마커 위치 갱신(재사용) → 충돌 검사 → Nearest-K 선택 → 공유 메모리/브릿지 스냅샷 갱신.
        /// </summary>
        private void DeadReckoningTick()
        {
            if (IsDisposed) return;
            double now = NowUnix();

            ApplySitlOwnship();

            // 1. 예측 위치 스냅샷 (매 틱 새 객체 → 다른 스레드가 읽어도 안전)
            var predicted = _tracker.Step(now);
            var dict = new Dictionary<string, DTO_flight>(predicted.Count);
            foreach (var f in predicted)
            {
                if (destroyedFlights.Contains(f.icao24)) continue;
                dict[f.icao24] = f;
            }
            MergeTestbed(dict, now); // VIRTUAL TESTBED HOOK (Form/MapView.Testbed.cs) - delete to remove the test bed
            this.flight_Dict = dict;

            // 2. 예측 위치 기준 전역 공간 인덱스 R-Tree 재빌드
            var root = new RTreeNode(new RTreeRect(-90, 90, -180, 180));
            foreach (var flight in dict.Values) root.Insert(flight);
            rtreeRoot = root;

            _avoidanceEngine.UpdateWorldState(gMapControl1.Position.Lat, gMapControl1.Position.Lng, mainTrack, _ownSpeedMps, rtreeRoot);

            // 3. 예측 위치로 충돌 검사 (충돌 기체는 트래커/마커에서 제거)
            Bumffercar();

            // 4. 마커 재사용 갱신 (매 틱 Clear/재생성 하지 않음)
            SyncMarkers();

            // 5. Nearest-K (3D 내보내기)
            PublishNearest(now);

            UpdateTelemetryHud();
            // 미니맵 모드는 화면 갱신 5Hz (데이터/공유메모리는 계속 10Hz)
            if (!_minimapMode || (++_tickCount % 2) == 0)
                gMapControl1.Invalidate();
        }

        /// <summary>250ms 마다 Webots 창을 찾아 미니맵 모드 진입/위치 추적/해제.</summary>
        private void MinimapTick()
        {
            if (IsDisposed) return;
            // re-find when the held window is gone/hidden, and every ~2 s anyway (the loading dialog may have been
            // the biggest window when we first looked); re-own the minimap if the Webots window changed
            if (!MinimapDocker.IsUsable(_webotsHwnd) || ++_minimapRefind % 8 == 0)
            {
                var h = MinimapDocker.FindWebotsWindow();
                if (h != _webotsHwnd)
                {
                    _webotsHwnd = h;
                    if (_minimapMode && h != IntPtr.Zero) MinimapDocker.SetOwner(Handle, h);
                }
            }

            // --minimap: compact from the start; until Webots is up it docks to the screen's bottom-right
            bool want = MinimapEnabled && !_minimapSuspended && (_webotsHwnd != IntPtr.Zero || StartMinimap);
            if (want && !_minimapMode) EnterMinimapMode();
            else if (!want && _minimapMode) ExitMinimapMode();

            if (!_minimapMode) return;
            if (_webotsHwnd != IntPtr.Zero && MinimapDocker.IsMinimized(_webotsHwnd))
            {
                if (Visible) Hide();
                return;
            }
            if (!Visible) Show();
            var view = _webotsHwnd != IntPtr.Zero ? MinimapDocker.Find3DViewRect(_webotsHwnd) : Screen.FromControl(this).WorkingArea;
            var pos = MinimapDocker.DockPosition(view, Size, MinimapMargin);
            if (Location != pos) Location = pos;
        }

        private void EnterMinimapMode()
        {
            _minimapMode = true;
            _savedBounds = Bounds;
            _savedBorder = FormBorderStyle;
            _savedMapBounds = gMapControl1.Bounds;
            _savedZoom = gMapControl1.Zoom;
            _savedVisibility.Clear();
            foreach (System.Windows.Forms.Control c in Controls)
            {
                if (c == gMapControl1) continue;
                _savedVisibility.Add((c, c.Visible));
                c.Visible = false; // 원래 화면의 버튼들은 숨기고, 아래 EnterCompactOverlay 가 미니맵용 조작부만 다시 배치
            }
            FormBorderStyle = FormBorderStyle.None;
            ClientSize = MinimapSize;
            gMapControl1.Bounds = new Rectangle(0, 0, MinimapSize.Width, MinimapSize.Height);
            gMapControl1.Zoom = MinimapZoom;
            EnterCompactOverlay(); // AUTO/MANUAL · Space(이륙/착륙) · 채팅 · 2줄 HUD · ⤢ 크게 (MapView.Compact.cs)
            // 미니맵도 원래 Kuzmo 필터(색상반전+딥블루) 디자인 유지 — 340x250 @5Hz라 비용 미미
            MinimapDocker.SetOwner(Handle, _webotsHwnd); // Webots 창 위에 붙어 다님 (전역 TopMost 아님)
        }

        private void ExitMinimapMode()
        {
            _minimapMode = false;
            MinimapDocker.SetOwner(Handle, IntPtr.Zero);
            FormBorderStyle = _savedBorder;
            Bounds = _savedBounds;
            ExitCompactOverlay();
            gMapControl1.Bounds = _savedMapBounds;
            gMapControl1.Zoom = _savedZoom;
            if (gMapControl1 is KuzmoMapControl k) k.FilterEnabled = true;
            foreach (var (c, v) in _savedVisibility) c.Visible = v;
            _savedVisibility.Clear();
            if (!Visible) Show();
        }

        /// <summary>미니맵에 Nearest-K(열화상 색 링) + 3D 추적 카메라 시야 부채꼴 표시.</summary>
        private void DrawNearestOverlay(Graphics g, float cx, float cy)
        {
            // 3D chase camera looks along the own heading → forward wedge ±35°
            float r = Math.Min(gMapControl1.Width, gMapControl1.Height) * 0.45f;
            using (var wedge = new SolidBrush(Color.FromArgb(40, 255, 255, 255)))
                g.FillPie(wedge, cx - r, cy - r, 2 * r, 2 * r, mainTrack - 90f - 35f, 70f);

            foreach (var e in _lastNearest)
            {
                GPoint p = gMapControl1.FromLatLngToLocal(new PointLatLng(e.Flight.Latitude, e.Flight.Longitude));
                using var pen = new Pen(ThermalColormap.FromTemp(e.Flight.SynthTempC), 2.5f);
                g.DrawEllipse(pen, p.X - 11, p.Y - 11, 22, 22);
            }
        }

        private void SyncMarkers()
        {
            foreach (var flight in flight_Dict.Values)
            {
                var point = new PointLatLng(flight.Latitude, flight.Longitude);
                string tip = $"Callsign: {flight.Callsign}\nID: {flight.icao24}\nTrack: {flight.TrueTrack:F0}°\n" +
                             $"Alt: {flight.AltitudeM:F0} m\nTemp: {flight.SynthTempC:F1} °C [SYNTH]" + (flight.IsStale ? "\nSTALE (no update)" : "");
                if (_markersById.TryGetValue(flight.icao24, out var m))
                {
                    m.Position = point;
                    m.Angle = (float)flight.TrueTrack;
                    m.ToolTipText = tip;
                }
                else
                {
                    // OpenSky API의 침로(TrueTrack) 각도를 회전 각도로 전달하여 사용자 지정 회전 마커 생성
                    m = new GMapMarkerRotated(point, others, (float)flight.TrueTrack)
                    {
                        Tag = flight.icao24, // 충돌 감지 식별용 태그
                        ToolTipText = tip,
                        ToolTipMode = MarkerTooltipMode.OnMouseOver
                    };
                    _markersById[flight.icao24] = m;
                    markerOverlay.Markers.Add(m);
                }
            }

            if (_markersById.Count > flight_Dict.Count)
            {
                foreach (var id in _markersById.Keys.Where(id => !flight_Dict.ContainsKey(id)).ToList())
                {
                    markerOverlay.Markers.Remove(_markersById[id]);
                    _markersById.Remove(id);
                }
            }
        }

        private OwnshipFrame CurrentOwnshipFrame()
        {
            var s = _sitlActive ? _mavlink.Latest : null;
            return new OwnshipFrame(
                gMapControl1.Position.Lat, gMapControl1.Position.Lng, _ownAltM, mainTrack, _ownSpeedMps,
                _sitlActive ? 1 : 0,
                s?.BaroTempC is double t ? (float)t : float.NaN,
                s != null ? (float)s.RollDeg : 0f,
                s != null ? (float)s.PitchDeg : 0f,
                s?.BatteryV is double v ? (float)v : float.NaN);
        }

        private void PublishNearest(double now)
        {
            var dict = flight_Dict;
            _lastNearest = _nearestSelector.Select(rtreeRoot, gMapControl1.Position.Lat, gMapControl1.Position.Lng,
                id => dict.TryGetValue(id, out var f) ? f : null);
            var own = CurrentOwnshipFrame();
            try { _nearestShm?.Write(own, _lastNearest, _nearestSelector.K, now); } catch { }
            _nearestPayload = NearestPayload.Build(own, _lastNearest, _nearestSelector.K, now, dict.Count);
        }

        private readonly (AvoidanceProfile Aircraft, AvoidanceProfile Drone) _profiles = AvoidanceProfile.Load(); // assets/config/avoidance_profiles.json

        /// <summary>SITL 연결 시 자기 기체 = SITL 위치/방위. 끊기면 방향키 모드로 자동 복귀.</summary>
        private void ApplySitlOwnship()
        {
            bool connected = _mavlink.IsConnected;
            var s = connected ? _mavlink.Latest : null;
            _sitlActive = s != null;
            // ownship = SITL drone -> drone profile (goal 15 m, 0..15 m/s, safety 0.3 km); otherwise aircraft profile
            var profile = _sitlActive ? _profiles.Drone : _profiles.Aircraft;
            if (!ReferenceEquals(_avoidanceEngine.Profile, profile))
            {
                _avoidanceEngine.Profile = profile;
                if (_sitlActive) _commander?.ApplyProfile(profile);
                AppendChatLineSafe($"[RL] 프로필: {profile.Name} (도착 {profile.GoalReachedKm * 1000:F0} m, 속도 {profile.MinOwnSpeedMps:F0}~{profile.MaxOwnSpeedMps:F0} m/s, 안전반경 {profile.DefaultSafetyKm:F2} km)");
            }
            if (s == null) return;
            gMapControl1.Position = new PointLatLng(s.Lat, s.Lng);
            mainTrack = (float)s.HeadingDeg;
            _ownSpeedMps = s.GroundSpeedMps;
            _ownAltM = s.AltMslM;
        }



        // .leaflet-tile-pane {
        //   /* 🌗 [NIGHT-MODE-CORE] Only invert the map tiles, leaving markers in high-contrast neon */
        //   filter: var(--kzm-map-master-filter) !important;
        //   transition: filter 0.6s ease-in-out;
        // }


        // 3개 형태로 데이터 받아와서 성능비교.

        // 객체 할당 Didctionary 자료구조로,
        //private double ()
        // 객체 할당 list 자료구조로,

        // 객체할당 MySQL DB로, 



        // 마커 생성하는 기법()
        // 기존 픽처박스 1개의 이미지 주소 참조해서 마커 생성하는 방법 
        // 정중앙 마커 위치 기반으로 시점이 이동돼는 기법 
        // 방향키 기반으로 정중앙 마커가 이동하는 기능

        //private double Move(double latitude, double longitude)
        //{

        //}


        private void Move(ref double latitude, ref double longitude)
        {
            if (_flightMode == FlightMode.Defense)
            {
                Defense_Move(ref latitude, ref longitude);
            }
        }



        /// <summary>
        /// 시스템 명령키를 사전에 가로채서 방향키 입력이 버튼 포커스 전환에 씹히지 않도록 강제 매핑합니다.
        /// </summary>
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (txtChatInput != null && txtChatInput.Focused)
            {
                return base.ProcessCmdKey(ref msg, keyData);
            }

            // 수동 조종(누르고 있는 동안): Space 상승 · X/Ctrl+Enter 하강 · ↑ 전진 · ←→ 회전 (SITL 연결 시). ↓ = 3D 화면 아래 보기
            // 단발 키: A(AUTO↔MANUAL) · H(정지) · R(귀환) · M/F2(미니맵 크기) · C(채팅) — MapView.Compact.cs
            if (TryHandleHotkey(ref msg, keyData)) return true;

            Keys key = keyData & Keys.KeyCode;
            if (key == Keys.Up || key == Keys.Down || key == Keys.Left || key == Keys.Right)
            {
                // 방향키 입력 시 KeyDown 핸들러를 수동으로 바로 실행시킵니다.
                Map_View_KeyDown(this, new KeyEventArgs(keyData));
                return true; // OS 단의 포커스 전환 기능을 무력화
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        /// <summary>
        /// 구조체이므로, 값 타입이라 1초에 수십 번 객체 생성 파괴돼지 않으므로, 클래스와 사용법이 다름 
        /// </summary>
        private void Map_View_KeyDown(object sender, KeyEventArgs e)
        {
            // 줌 레벨에 따라 쾌적하게 미끄러지듯 스크롤되도록 동적 밸런싱 스텝 공식 적용
            // (step_size가 3이나 10처럼 크면 한 번에 330km를 순간이동하므로 지도가 로딩되지 않아 멈춘 것처럼 보입니다.)
            double step_size = 0.03 / Math.Pow(2, gMapControl1.Zoom - 7);
            bool positionChanged = false;

            // SITL 연결 중에는 SITL 이 자기 기체 위치의 권한을 가짐 (방향키는 SITL 미연결 시 fallback)
            if (_sitlActive) return;

            switch (e.KeyCode)
            {
                case Keys.Right:
                    gMapControl1.Position = new PointLatLng(gMapControl1.Position.Lat, gMapControl1.Position.Lng + step_size);
                    button4.Focus();
                    mainTrack = 90f; // 동쪽 회전


                    positionChanged = true;
                    break;

                case Keys.Left:
                    gMapControl1.Position = new PointLatLng(gMapControl1.Position.Lat, gMapControl1.Position.Lng - step_size);
                    button3.Focus();
                    mainTrack = 270f; // 서쪽 회전
                    positionChanged = true;
                    break;

                case Keys.Up:
                    gMapControl1.Position = new PointLatLng(gMapControl1.Position.Lat + step_size, gMapControl1.Position.Lng);
                    button1.Focus();
                    mainTrack = 0f; // 북쪽 회전
                    positionChanged = true;
                    break;

                case Keys.Down:
                    gMapControl1.Position = new PointLatLng(gMapControl1.Position.Lat - step_size, gMapControl1.Position.Lng);
                    button2.Focus();
                    mainTrack = 180f; // 남쪽 회전
                    positionChanged = true;
                    break;


            }

            if (positionChanged)
            {
                e.Handled = true;
                _avoidanceEngine.UpdateWorldState(
                    gMapControl1.Position.Lat,
                    gMapControl1.Position.Lng,
                    mainTrack,
                    _ownSpeedMps,
                    rtreeRoot);
                UpdateTelemetryHud();
                gMapControl1.Refresh();
            }

            // 기체에 라운드 값 주고, 이동 시 즉각 경량 충돌 검사 수행
            Bumffercar();
        }

        private void gMapControl1_Load(object sender, EventArgs e)
        {

        }

        private void MapView_Load(object sender, EventArgs e)
        {
            dataForm = new Map_Data();
            _avoidanceEngine.UpdateWorldState(
                gMapControl1.Position.Lat,
                gMapControl1.Position.Lng,
                mainTrack,
                _ownSpeedMps,
                rtreeRoot);
            _avoidanceEngine.Start();
            _telemetryBridge.Start();
            StartChatbotServer();

            // Nearest-K 공유 메모리 (Webots supervisor 가 읽음), SITL MAVLink 수신, 100ms 추측 항법 타이머
            try { _nearestShm = NearestSharedMemory.CreateWriter(); } catch { _nearestShm = null; }
            StartWebotsInput(); // Webots -> app held keys: shared memory + event (MapView.WebotsInput.cs)
            _mavlink.Start();
            _commander = new ArduPilotCommander(_mavlink);
            _commander.Log += line => AppendChatLineSafe(line); // ACK/STATUSTEXT → 채팅 로그
            LaunchCompanions(); // --all: SITL + Webots 도 이 앱이 띄우고, 앱 종료 시 같이 종료 (MapView.Launcher.cs)
            _drTimer = new System.Windows.Forms.Timer { Interval = DeadReckoningIntervalMs };
            _drTimer.Tick += (s, ev) => DeadReckoningTick();
            _drTimer.Start();

            // Webots(메인 3D) 가 뜨면 이 폼은 오른쪽 아래 미니맵으로 자동 전환. 더블클릭 = 전체창 ↔ 미니맵 토글
            _minimapTimer = new System.Windows.Forms.Timer { Interval = 250 };
            _minimapTimer.Tick += (s, ev) => MinimapTick();
            _minimapTimer.Start();
            gMapControl1.MouseDoubleClick += (s, me) =>
            {
                if (_minimapMode) _minimapSuspended = true;
                else if (_webotsHwnd != IntPtr.Zero || StartMinimap) _minimapSuspended = false;
                MinimapTick();
            };
            this.FormClosing += (s, ev) => _minimapTimer?.Stop();
            UpdateTelemetryHud();

            // 전투기 배경 누끼따기 (흰색 배경 제거), 
            // 흰색 배경을 투명처리 해주는 함수이므로, 누끼 따주는 작업 필수임. 그레이색이여도 아마 안됌
            others.MakeTransparent(Color.White);
            main.MakeTransparent(Color.White);

            // 비트맵 매인 객체 창 크기 기준 가로 50%, 세로 50%의 정확한 정중앙이라는 중심축 배치
            gMapControl1.MouseClick += (s, me) =>
            {
                if ((ModifierKeys & Keys.Shift) == Keys.Shift && me.Button == MouseButtons.Left)
                {
                    var targetPt = gMapControl1.FromLocalToLatLng(me.X, me.Y);
                    SetTargetCoordinates(targetPt.Lat, targetPt.Lng);
                }
            };

            // sensor symbols after the dark-map ColorMatrix: inside Paint the filter turned yellow into light blue
            gMapControl1.PaintAfterFilter += (s, pe) => DrawSensorOverlay(pe.Graphics, gMapControl1.Width / 2f, gMapControl1.Height / 2f);

            gMapControl1.Paint += (s, pe) =>
            {
                float flight_x = gMapControl1.Width / 2f;
                float flight_y = gMapControl1.Height / 2f;

                if (_targetLat.HasValue && _targetLng.HasValue)
                {
                    GPoint tgtLocal = gMapControl1.FromLatLngToLocal(new PointLatLng(_targetLat.Value, _targetLng.Value));
                    using var routePen = new Pen(Color.FromArgb(200, 16, 185, 129), 2f)
                    {
                        DashStyle = System.Drawing.Drawing2D.DashStyle.Dash
                    };
                    using var tgtBrush = new SolidBrush(Color.FromArgb(220, 16, 185, 129));
                    pe.Graphics.DrawLine(routePen, flight_x, flight_y, tgtLocal.X, tgtLocal.Y);
                    pe.Graphics.FillEllipse(tgtBrush, tgtLocal.X - 6, tgtLocal.Y - 6, 12, 12);
                    pe.Graphics.DrawEllipse(Pens.White, tgtLocal.X - 9, tgtLocal.Y - 9, 18, 18);
                }

                // 1. 0.3도 거리를 현재 줌 레벨에 맞는 화면 픽셀 범위로 계산 (시각화 목적)
                PointLatLng mainPos = gMapControl1.Position;
                PointLatLng offsetPos = new PointLatLng(mainPos.Lat, mainPos.Lng + 0.3);
                GPoint p1 = gMapControl1.FromLatLngToLocal(mainPos);
                GPoint p2 = gMapControl1.FromLatLngToLocal(offsetPos);
                float pixelRange = (float)Math.Abs(p2.X - p1.X);

                DrawNearestOverlay(pe.Graphics, flight_x, flight_y);

                pe.Graphics.TranslateTransform(flight_x, flight_y); // 중심축

                // 2. 0.3 범위 반경 원통형 그리기 (보라색 입체 원통 모델 시각화)
                int opacity = 60; // 투명도
                Color purple = Color.FromArgb(opacity, 147, 51, 234); // 보라색
                Color deepPurple = Color.FromArgb(opacity + 40, 107, 33, 168); // 짙은 보라 테두리

                // 원통의 높이(두께)
                float cylinderHeight = 15f;

                // 아래쪽 원 (밑면)
                using (SolidBrush bottomBrush = new SolidBrush(purple))
                using (Pen borderPen = new Pen(deepPurple, 1.5f))
                {
                    // 밑면 채우기
                    pe.Graphics.FillEllipse(bottomBrush, -pixelRange, -pixelRange + cylinderHeight, pixelRange * 2, pixelRange * 2);
                    pe.Graphics.DrawEllipse(borderPen, -pixelRange, -pixelRange + cylinderHeight, pixelRange * 2, pixelRange * 2);

                    // 원통의 옆면 입체감 시각화 (좌우측 끝 수직선 연결)
                    pe.Graphics.DrawLine(borderPen, -pixelRange, 0f, -pixelRange, cylinderHeight);
                    pe.Graphics.DrawLine(borderPen, pixelRange, 0f, pixelRange, cylinderHeight);

                    // 윗면 채우기 및 테두리 (조금 더 밝게 표현)
                    using (SolidBrush topBrush = new SolidBrush(Color.FromArgb(opacity + 20, 168, 85, 247)))
                    {
                        pe.Graphics.FillEllipse(topBrush, -pixelRange, -pixelRange, pixelRange * 2, pixelRange * 2);
                        pe.Graphics.DrawEllipse(borderPen, -pixelRange, -pixelRange, pixelRange * 2, pixelRange * 2);
                    }
                }

                pe.Graphics.RotateTransform(mainTrack);  // e.ketcode 키보드 입력값에 따라 방향 회전
                pe.Graphics.DrawImage(main, -main.Width / 2f, -main.Height / 2f); // 이미지의 중심을 (cx, cy)에 맞춤
                pe.Graphics.ResetTransform();   // 지도가 삐뚤어지기 전으로 회복
            };
        }

        private static readonly bool EnableBumffercar = false;

        /// <summary>
        /// 위도/경도 오차 범위 0.3도 내에 들어오는 항공기 를 식별하여 맵과 딕셔너리에서 영구 제거
        /// </summary>
        private void Bumffercar()
        {
            if (!EnableBumffercar) return;
            double mainLat = gMapControl1.Position.Lat;
            double mainLng = gMapControl1.Position.Lng;
            double range = 0.3;

            List<string> toRemoveKeys = new List<string>();

            // 1. 충돌 영역 사각형 설정
            RTreeRect searchRect = new RTreeRect(mainLat - range, mainLat + range, mainLng - range, mainLng + range);

            // 2. 이미 구축되어 있는 전역 R-Tree에서 영역 내 후보군 고속 필터링 (주소 참조)
            List<DTO_flight> candidateFlights = new List<DTO_flight>();
            rtreeRoot.Query(searchRect, candidateFlights);

            foreach (var flight in candidateFlights)
            {
                if (TestbedSurvivesCollision(flight, mainLat, mainLng)) continue; // VIRTUAL TESTBED HOOK (Form/MapView.Testbed.cs) - delete to remove the test bed
                if (Math.Abs(flight.Latitude - mainLat) < range && Math.Abs(flight.Longitude - mainLng) < range)
                {
                    toRemoveKeys.Add(flight.icao24);
                }
            }

            // 2. 충돌한 기체가 없으면 즉시 종료 (얼리 리턴으로 연산 낭비 차단)
            if (toRemoveKeys.Count == 0) return;

            // 3. 일치하는 기체 제거, 블랙리스트 등록 및 점수 누적
            foreach (var key in toRemoveKeys)
            {
                flight_Dict.Remove(key);
                _tracker.Remove(key);      // 추측 항법 트랙도 제거
                destroyedFlights.Add(key); // icao24 고유 키를 블랙리스트에 등록하여 영구 제외
            }
            Score += toRemoveKeys.Count; //  프로퍼티 호출 score 누적

            // 4. RTree 에서도 제거된 상태로 재빌드, 마커 동기화 및 화면 갱신
            var root = new RTreeNode(new RTreeRect(-90, 90, -180, 180));
            foreach (var flight in flight_Dict.Values) root.Insert(flight);
            rtreeRoot = root;
            SyncMarkers();
            gMapControl1.Invalidate();
        }





        private void gMapControl2_Load(object sender, EventArgs e)
        {

        }

        private void gMapControl2_MouseDoubleClick(object sender, MouseEventArgs e)
        {
            //    // 더블클릭 시, 우선 10% 줌 인, 수치를 모르겠으므로 임시 설정.
            //    gMapControl1.Zoom = gMapControl1.Zoom * 10 / 100;
            //}

            //     @ 마우스 롤 아웃 시 휠 인식마다 10% 증가 
            //     @ 드래그 시, 파랑색 생기는 윈도 API
        }

        private void InitializeAiOverlayControls()
        {
            btnAutoMode = new Button
            {
                Text = StartInAutoMode ? "MODE: AUTO (1)" : "MODE: MANUAL (0)",
                Size = new Size(135, 32),
                Location = new Point(this.ClientSize.Width - 275, 12),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                BackColor = StartInAutoMode ? Color.FromArgb(14, 165, 233) : Color.FromArgb(71, 85, 105),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("맑은 고딕", 9F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnAutoMode.FlatAppearance.BorderSize = 0;
            btnAutoMode.Click += (s, e) => CycleFlightMode();

            btnToggleChat = new Button
            {
                Text = "ATC CHATBOT",
                Size = new Size(120, 32),
                Location = new Point(this.ClientSize.Width - 132, 12),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                BackColor = Color.FromArgb(16, 185, 129),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("맑은 고딕", 9F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnToggleChat.FlatAppearance.BorderSize = 0;
            btnToggleChat.Click += (s, e) =>
            {
                pnlChatbot.Visible = !pnlChatbot.Visible;
                if (pnlChatbot.Visible)
                {
                    pnlChatbot.BringToFront();
                    txtChatInput.Focus();
                }
            };

            pnlTelemetryHud = new Panel
            {
                Size = new Size(330, 152),
                Location = new Point(14, this.ClientSize.Height - 166),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left,
                BackColor = Color.FromArgb(220, 15, 23, 42)
            };

            lblHudSource = new Label
            {
                Text = "AUTOPILOT: ONNX_RL",
                Location = new Point(10, 8),
                Size = new Size(255, 18),
                ForeColor = Color.FromArgb(56, 189, 248),
                Font = new Font("Consolas", 9.5F, FontStyle.Bold),
                BackColor = Color.Transparent
            };
            lblHudCoords = new Label
            {
                Text = "POS: 37.5665° N, 126.9780° E",
                Location = new Point(10, 28),
                Size = new Size(255, 18),
                ForeColor = Color.White,
                Font = new Font("Consolas", 9F),
                BackColor = Color.Transparent
            };
            lblHudKinematics = new Label
            {
                Text = "HDG: 000.0° | SPD: 220 m/s",
                Location = new Point(10, 48),
                Size = new Size(255, 18),
                ForeColor = Color.FromArgb(52, 211, 153),
                Font = new Font("Consolas", 9F),
                BackColor = Color.Transparent
            };
            lblHudCommand = new Label
            {
                Text = "RL CMD: ΔHDG +0.0° | ΔSPD +0.0",
                Location = new Point(10, 68),
                Size = new Size(275, 18),
                ForeColor = Color.FromArgb(203, 213, 225),
                Font = new Font("Consolas", 8.5F),
                BackColor = Color.Transparent
            };
            lblHudTarget = new Label
            {
                Text = "TARGET: NONE (Shift+Click / Chat)",
                Location = new Point(10, 88),
                Size = new Size(275, 18),
                ForeColor = Color.FromArgb(167, 243, 208),
                Font = new Font("Consolas", 8.5F),
                BackColor = Color.Transparent
            };

            lblHudSitl = new Label
            {
                Text = "OWN: KEYBOARD (SITL udp 14550 waiting)",
                Location = new Point(10, 108),
                Size = new Size(315, 18),
                ForeColor = Color.FromArgb(251, 191, 36),
                Font = new Font("Consolas", 8.5F),
                BackColor = Color.Transparent
            };
            lblHudNearest = new Label
            {
                Text = "NEAREST-K: -",
                Location = new Point(10, 128),
                Size = new Size(315, 18),
                ForeColor = Color.FromArgb(244, 114, 182),
                Font = new Font("Consolas", 8.5F),
                BackColor = Color.Transparent
            };
            pnlTelemetryHud.Controls.Add(lblHudSitl);
            pnlTelemetryHud.Controls.Add(lblHudNearest);
            pnlTelemetryHud.Controls.Add(lblHudSource);
            pnlTelemetryHud.Controls.Add(lblHudCoords);
            pnlTelemetryHud.Controls.Add(lblHudKinematics);
            pnlTelemetryHud.Controls.Add(lblHudCommand);
            pnlTelemetryHud.Controls.Add(lblHudTarget);

            pnlChatbot = new Panel
            {
                Size = new Size(300, 220),
                Location = new Point(this.ClientSize.Width - 312, 50),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                BackColor = Color.FromArgb(235, 15, 23, 42),
                Visible = false
            };

            txtChatLog = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Location = new Point(8, 8),
                Size = new Size(284, 168),
                BackColor = Color.FromArgb(30, 41, 59),
                ForeColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("맑은 고딕", 8.5F),
                Text = "[ATC AI] 연결 포트: 18081 (Telemetry: 18080)\r\n질문을 입력하세요. (예: 현재 주변 위험 기체 알려줘)\r\n"
            };

            txtChatInput = new TextBox
            {
                Location = new Point(8, 184),
                Size = new Size(216, 26),
                BackColor = Color.FromArgb(30, 41, 59),
                ForeColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("맑은 고딕", 9F)
            };
            txtChatInput.KeyDown += async (s, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    await SendChatQueryAsync();
                }
            };

            btnChatSend = new Button
            {
                Text = "SEND",
                Location = new Point(230, 183),
                Size = new Size(62, 26),
                BackColor = Color.FromArgb(14, 165, 233),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("맑은 고딕", 8.5F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnChatSend.FlatAppearance.BorderSize = 0;
            btnChatSend.Click += async (s, e) => await SendChatQueryAsync();

            pnlChatbot.Controls.Add(txtChatLog);
            pnlChatbot.Controls.Add(txtChatInput);
            pnlChatbot.Controls.Add(btnChatSend);

            this.Controls.Add(btnAutoMode);
            this.Controls.Add(btnToggleChat);
            this.Controls.Add(pnlTelemetryHud);
            this.Controls.Add(pnlChatbot);

            btnAutoMode.BringToFront();
            btnToggleChat.BringToFront();
            pnlTelemetryHud.BringToFront();
            InitializeCompactControls();
        }

        private void AvoidanceEngine_OnCommandComputed(object? sender, AvoidanceCommand cmd)
        {
            if (!_isAutoMode || cmd.ActiveSource == "MANUAL")
                return;

            if (IsDisposed || !IsHandleCreated)
                return;

            BeginInvoke(new Action(() =>
            {
                if (IsDisposed || !_isAutoMode)
                    return;

                _lastCommand = cmd;
                if (_sitlActive)
                {
                    // SITL 연결 시: RL 출력 → ArduPilot GUIDED 속도/방위 명령 (위치는 ArduPilot 이 비행해서 결정).
                    // 이륙·GUIDED 상태에서만 보냄 (RL 이 스스로 시동/모드 변경은 하지 않음), 2 Hz 제한.
                    var snap = _avoidanceEngine.GetSnapshot();
                    bool hasGoal = snap.TargetLat.HasValue; // 채팅/18080 /params 어느 쪽 목적지든
                    // 목적지 방위 + (주변 기체가 있을 때만) RL 회피 오프셋 — 빈 하늘에서 RL 의 고정 선회가 드론을 돌리지 않게
                    bool trafficNear = snap.CpaAlerts.Count > 0;
                    string? skip = _commander.TrySendAvoidance(cmd, DateTime.UtcNow, hasGoal, snap.TargetLat, snap.TargetLng, trafficNear);
                    if (skip != null && skip != "rate" && skip != _lastUplinkSkip && skip != "link" && skip != "no goal")
                        AppendChatLineSafe($"[SITL] RL 명령 대기: {skip} (이륙 완료 후 GUIDED 에서 적용)");
                    if (skip != "rate") _lastUplinkSkip = skip ?? "";
                    UpdateTelemetryHud();
                    return;
                }
                if (cmd.ActiveSource == "GOAL_REACHED")
                {
                    UpdateTelemetryHud();
                    return;
                }

                double newHeading = ((mainTrack + cmd.DeltaHeadingDeg) % 360.0 + 360.0) % 360.0;
                double newSpeed = Math.Clamp(_ownSpeedMps + cmd.DeltaSpeedMps, AvoidanceEngine.MinOwnSpeedMps, AvoidanceEngine.MaxOwnSpeedMps);
                double rad = newHeading * Math.PI / 180.0;
                double stepKm = (newSpeed / 1000.0) * AutoStepSeconds;
                double cosLat = Math.Max(0.1, Math.Cos(gMapControl1.Position.Lat * Math.PI / 180.0));
                double newLat = gMapControl1.Position.Lat + (stepKm * Math.Cos(rad)) / 111.0;
                double newLng = gMapControl1.Position.Lng + (stepKm * Math.Sin(rad)) / (111.0 * cosLat);

                mainTrack = (float)newHeading;
                _ownSpeedMps = newSpeed;
                gMapControl1.Position = new PointLatLng(newLat, newLng);

                _avoidanceEngine.UpdateWorldState(newLat, newLng, mainTrack, _ownSpeedMps, rtreeRoot);
                UpdateTelemetryHud();
                gMapControl1.Refresh();
                Bumffercar();
            }));
        }

        private void UpdateTelemetryHud()
        {
            if (lblHudSource == null || IsDisposed)
                return;

            lblHudCoords.Text = $"POS: {gMapControl1.Position.Lat:F4}° N, {gMapControl1.Position.Lng:F4}° E";
            lblHudKinematics.Text = $"HDG: {mainTrack:000.0}° | SPD: {_ownSpeedMps:F0} m/s";

            if (lblHudSitl != null)
            {
                var s = _sitlActive ? _mavlink.Latest : null;
                lblHudSitl.Text = s != null
                    ? $"OWN: SITL alt {s.RelAltM:F0}m baro {(s.BaroTempC.HasValue ? s.BaroTempC.Value.ToString("F1") : "-")}°C bat {(s.BatteryV.HasValue ? s.BatteryV.Value.ToString("F1") : "-")}V"
                    : _mavlink.IsListening ? $"OWN: KEYBOARD (SITL udp {_mavlink.BindEndPoint.Port} waiting)" : "OWN: KEYBOARD (MAVLink port busy)";
                var near = _lastNearest;
                string first = near.Count > 0 ? $" 1st {near[0].Flight.Callsign} {near[0].DistanceKm:F1}km {near[0].Flight.SynthTempC:F0}°C[SYNTH]" : "";
                lblHudNearest.Text = $"NEAREST-K: {near.Count}/{_nearestSelector.K} trk {_tracker.Count}{(_nearestShm != null ? " shm" : "")}{first}";
            }
            UpdateFlightIndicator(); // 비행 상태 표시(이륙/비행/착륙, 표시 전용) + 미니맵 2줄 HUD

            if (!_isAutoMode)
            {
                lblHudSource.Text = "AUTOPILOT: MANUAL";
                lblHudSource.ForeColor = Color.FromArgb(148, 163, 184);
                lblHudCommand.Text = "RL CMD: ΔHDG +0.0° | ΔSPD +0.0";
                return;
            }

            if (_lastCommand != null)
            {
                lblHudSource.Text = $"AUTOPILOT: {_lastCommand.ActiveSource}";
                lblHudSource.ForeColor = _lastCommand.ActiveSource switch
                {
                    "HARD_INTERLOCK" => Color.FromArgb(248, 113, 113),
                    "GOAL_REACHED" => Color.FromArgb(52, 211, 153),
                    "ONNX_RL+GOAL" => Color.FromArgb(56, 189, 248),
                    "ONNX_RL" => Color.FromArgb(56, 189, 248),
                    _ => Color.FromArgb(52, 211, 153)
                };
                lblHudCommand.Text = $"RL CMD: ΔHDG {_lastCommand.DeltaHeadingDeg:+0.0;-0.0;+0.0}° | ΔSPD {_lastCommand.DeltaSpeedMps:+0.0;-0.0;+0.0}";
            }

            if (_targetLat.HasValue && _targetLng.HasValue)
            {
                double cosLat = Math.Max(0.1, Math.Cos(gMapControl1.Position.Lat * Math.PI / 180.0));
                double dy = (_targetLat.Value - gMapControl1.Position.Lat) * 111.0;
                double dx = (_targetLng.Value - gMapControl1.Position.Lng) * 111.0 * cosLat;
                double distKm = Math.Sqrt(dx * dx + dy * dy);
                lblHudTarget.Text = $"TARGET: {_targetLat.Value:F2}, {_targetLng.Value:F2} ({distKm:F1} km)";
            }
            else
            {
                lblHudTarget.Text = "TARGET: NONE (Shift+Click / Chat)";
            }
        }

        private void SetTargetCoordinates(double lat, double lng)
        {
            _targetLat = lat;
            _targetLng = lng;
            _avoidanceEngine.TryUpdateParams(null, null, out _, targetLat: lat, targetLng: lng);
            UpdateTelemetryHud();
            gMapControl1.Refresh();
        }

        private void ClearTargetCoordinates()
        {
            _targetLat = null;
            _targetLng = null;
            _avoidanceEngine.TryUpdateParams(null, null, out _, clearTarget: true);
            UpdateTelemetryHud();
            gMapControl1.Refresh();
        }

        private async Task SendChatQueryAsync()
        {
            string query = txtChatInput.Text.Trim();
            if (string.IsNullOrEmpty(query))
                return;

            txtChatInput.Clear();
            txtChatLog.AppendText($"\r\n[YOU] {query}\r\n");
            btnChatSend.Enabled = false;

            try
            {
                // 비행 명령(이륙/착륙/귀환/정지/이동)은 챗봇 서버 상태와 무관하게 앱이 직접 ArduPilot 으로 보냄
                if (await TryHandleFlightCommandAsync(query))
                    return;

                string payload = JsonSerializer.Serialize(new { query });
                HttpResponseMessage? resp = null;
                Exception? lastConnEx = null;

                for (int attempt = 0; attempt < 6; attempt++)
                {
                    try
                    {
                        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                        resp = await _chatHttpClient.PostAsync("http://127.0.0.1:18081/chat", content);
                        lastConnEx = null;
                        break;
                    }
                    catch (HttpRequestException ex)
                    {
                        lastConnEx = ex;
                        if (attempt == 0)
                            StartChatbotServer();
                        await Task.Delay(500);
                    }
                }

                if (resp == null)
                {
                    txtChatLog.AppendText($"[ATC:OFFLINE] 챗봇 서버(18081) 연결 실패: {lastConnEx?.Message}\r\n");
                    HandleOfflineChatCommandAndTelemetry(query);
                    return;
                }

                using (resp)
                {
                    string body = await resp.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(body);
                    if (resp.IsSuccessStatusCode && doc.RootElement.TryGetProperty("summary", out var sumProp))
                    {
                        string risk = doc.RootElement.TryGetProperty("risk_level", out var rProp) ? rProp.GetString() ?? "NORMAL" : "NORMAL";
                        txtChatLog.AppendText($"[ATC:{risk}] {sumProp.GetString()}\r\n");
                    }
                    else if ((int)resp.StatusCode == 503)
                    {
                        HandleOfflineChatCommandAndTelemetry(query);
                    }
                    else
                    {
                        string err = doc.RootElement.TryGetProperty("message", out var mProp) ? mProp.GetString() ?? body : body;
                        txtChatLog.AppendText($"[ATC:ERR] {err}\r\n");
                    }
                }
            }
            catch (Exception ex)
            {
                txtChatLog.AppendText($"[ATC:ERR] {ex.Message}\r\n");
            }
            finally
            {
                btnChatSend.Enabled = true;
            }
        }

        /// <summary>UI-thread-safe chat log line (commander events arrive on the MAVLink receive thread).</summary>
        private void AppendChatLineSafe(string line)
        {
            if (IsDisposed || !IsHandleCreated || txtChatLog == null) return;
            try { BeginInvoke(new Action(() => { if (!IsDisposed) txtChatLog.AppendText(line + "\r\n"); })); }
            catch (InvalidOperationException) { }
        }

        /// <summary>
        /// 비행 명령 → ArduPilot (SITL). 처리했으면 true.
        ///   이륙 [고도m] / takeoff · 착륙 / land · 귀환 / 복귀 / rtl · 정지 / 호버 / hold
        ///   이동 / goto + 도시명 또는 "위도 경도" (AUTO 모드면 RL 목적지로 넘겨 회피하며 비행)
        /// </summary>
        private async Task<bool> TryHandleFlightCommandAsync(string query)
        {
            string? result = await ExecuteFlightCommandAsync(query);
            if (result == null) return false;
            txtChatLog.AppendText($"[SITL] {result}\r\n");
            return true;
        }

        /// <summary>Runs a flight command (UI thread). Returns the result line, or null if the text is not a flight command.</summary>
        private async Task<string?> ExecuteFlightCommandAsync(string query)
        {
            var kind = FlightCommandParser.Parse(query, out double? number, out (double Lat, double Lng)? target);
            if (kind == FlightCommandKind.None) return null;

            if (!_commander.CanCommand)
                return "ArduPilot 미연결: 비행 명령을 보내지 않았습니다. (scripts\\run_sitl_windows.ps1 실행)";

            string result;
            switch (kind)
            {
                case FlightCommandKind.Takeoff:
                    txtChatLog.AppendText("[SITL] 이륙 시퀀스: GUIDED → 시동 → 이륙 ...\r\n");
                    result = await _commander.TakeoffAsync(number ?? 30.0);
                    break;
                case FlightCommandKind.Land: result = await _commander.LandAsync(); break;
                case FlightCommandKind.Rtl: result = await _commander.RtlAsync(); break;
                case FlightCommandKind.Hold: result = await _commander.HoldAsync(); break;
                case FlightCommandKind.Goto when target.HasValue:
                    if (_isAutoMode)
                    {
                        // AUTO: RL 이 목적지로 향하면서 회피 → TrySendAvoidance 가 속도 명령으로 비행
                        SetTargetCoordinates(target.Value.Lat, target.Value.Lng);
                        result = $"AUTO: RL 목적지 ({target.Value.Lat:F5}, {target.Value.Lng:F5}) 설정, 회피하며 이동합니다.";
                    }
                    else result = await _commander.GotoAsync(target.Value.Lat, target.Value.Lng, number);
                    break;
                default:
                    result = "이동할 위치를 찾지 못했습니다. 예) '이동 37.5670 126.9790' 또는 '이동 서울'";
                    break;
            }
            return result;
        }

        /// <summary>
        /// POST /command (18080, loopback): same text commands as the chat box. Runs on the UI thread.
        /// Flight commands → ArduPilot and the reply is the result line; other text → local ATC handler (chat log).
        /// </summary>
        private Task<string> HandleBridgeCommandAsync(string text)
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (IsDisposed || !IsHandleCreated) { tcs.SetResult("app not ready"); return tcs.Task; }
            BeginInvoke(new Action(async () =>
            {
                try
                {
                    if (text.StartsWith("keys:", StringComparison.OrdinalIgnoreCase))
                    {
                        // held flight keys in the Webots 3D view (manual stick), no chat log: it repeats every 0.3 s
                        SetWebotsKeys(text.Substring(5));
                        tcs.TrySetResult("ok");
                        return;
                    }
                    if (text.StartsWith("key:", StringComparison.OrdinalIgnoreCase))
                    {
                        // hotkeys from the Webots 3D view (nearest_supervisor.py keyboard → POST /command)
                        tcs.TrySetResult(await RunHotkeyAsync(text.Substring(4).Trim().ToLowerInvariant()));
                        return;
                    }
                    txtChatLog.AppendText($"\r\n[BRIDGE] {text}\r\n");
                    string? r = await ExecuteFlightCommandAsync(text);
                    if (r != null)
                    {
                        txtChatLog.AppendText($"[SITL] {r}\r\n");
                        tcs.TrySetResult(r);
                        return;
                    }
                    HandleOfflineChatCommandAndTelemetry(text);
                    tcs.TrySetResult("처리됨 (앱 채팅 로그 참고)");
                }
                catch (Exception ex) { tcs.TrySetResult("error: " + ex.Message); }
            }));
            return tcs.Task;
        }

        private void SetAutoMode(bool isAuto)
        {
            SetFlightMode(isAuto ? FlightMode.Auto : FlightMode.Manual);
        }

        private void HandleOfflineChatCommandAndTelemetry(string query)
        {
            string lower = query.ToLowerInvariant();

            if (TryHandleTestbedCommand(query)) return; // VIRTUAL TESTBED HOOK (Form/MapView.Testbed.cs) - delete to remove the test bed

            if (lower.Contains("수동") || lower.Contains("manual"))
            {
                SetAutoMode(false);
                txtChatLog.AppendText("[ATC:LOCAL] MANUAL (0) 모드로 전환했습니다.\r\n");
                return;
            }

            if (lower.Contains("방호") || lower.Contains("defense"))
            {
                SetFlightMode(FlightMode.Defense);
                txtChatLog.AppendText("[ATC:LOCAL] DEFENSE (2) 방호 모드로 전환했습니다.\r\n");
                return;
            }

            if (lower.Contains("자동") || lower.Contains("auto"))
            {
                SetAutoMode(true);
                txtChatLog.AppendText("[ATC:LOCAL] AUTO (1) 강화학습 모드로 전환했습니다.\r\n");
                return;
            }

            if (lower.Contains("해제") || lower.Contains("취소") || lower.Contains("clear"))
            {
                ClearTargetCoordinates();
                txtChatLog.AppendText("[ATC:LOCAL] 목적지 좌표를 해제했습니다.\r\n");
                return;
            }

            foreach (var city in FlightCommandParser.Cities)
            {
                if (query.Contains(city.Name))
                {
                    SetTargetCoordinates(city.Lat, city.Lng);
                    txtChatLog.AppendText($"[ATC:LOCAL] 목적지를 {city.Name} ({city.Lat:F4}, {city.Lng:F4})로 설정했습니다. 회피 비행 시작!\r\n");
                    return;
                }
            }

            var coordMatches = Regex.Matches(query, @"-?\d+(?:\.\d+)?");
            if (coordMatches.Count >= 2 &&
                double.TryParse(coordMatches[0].Value, out double parsedLat) &&
                double.TryParse(coordMatches[1].Value, out double parsedLng) &&
                Math.Abs(parsedLat) <= 90.0 && Math.Abs(parsedLng) <= 180.0)
            {
                SetTargetCoordinates(parsedLat, parsedLng);
                txtChatLog.AppendText($"[ATC:LOCAL] 목적지 좌표를 ({parsedLat:F4}, {parsedLng:F4})로 설정했습니다. 회피 비행 시작!\r\n");
                return;
            }

            if (lower.Contains("안전") || lower.Contains("회피") || lower.Contains("거리") || lower.Contains("safety") || lower.Contains("km"))
            {
                var m = Regex.Match(query, @"(\d+(?:\.\d+)?)");
                if (m.Success && double.TryParse(m.Groups[1].Value, out double km))
                {
                    bool ok = _avoidanceEngine.TryUpdateParams(km, null, out string msg);
                    txtChatLog.AppendText(ok
                        ? $"[ATC:LOCAL] 안전 회피 반경을 {km:F1}km로 변경했습니다. ({msg})\r\n"
                        : $"[ATC:LOCAL] 변경 실패: {msg}\r\n");
                    return;
                }
            }

            var snap = _avoidanceEngine.GetSnapshot();
            txtChatLog.AppendText(
                $"[ATC:LOCAL] 모드={snap.Mode} ({snap.LastCommand.ActiveSource}, {snap.LastCommand.InferenceMs:F1}ms), " +
                $"안전반경={snap.SafetyKm:F1}km, 위치=({snap.OwnLat:F4}, {snap.OwnLng:F4}), " +
                $"주변={snap.NearbyAircraft.Count}기, CPA경보={snap.CpaAlerts.Count}건\r\n");

            foreach (var alert in snap.CpaAlerts.Take(3))
            {
                string tag = alert.InterlockTriggered ? "CRITICAL" : "ADVISORY";
                txtChatLog.AppendText(
                    $"  - [경보:{tag}] {alert.Callsign} ({alert.Icao24}) 거리={alert.CurrentDistKm:F1}km, CPA={alert.CpaDistKm:F1}km\r\n");
            }

            foreach (var f in snap.NearbyAircraft.Take(3))
            {
                txtChatLog.AppendText(
                    $"  - [주변] {f.Callsign} ({f.icao24}) ({f.Latitude:F3}, {f.Longitude:F3}) HDG={f.TrueTrack:F0}° SPD={f.Velocity:F0}m/s\r\n");
            }
        }

        private void StartChatbotServer()
        {
            try
            {
                using (var probe = new TcpClient())
                {
                    if (probe.ConnectAsync("127.0.0.1", 18081).Wait(250))
                    {
                        return; // 이미 실행 중
                    }
                }
            }
            catch { }

            string? repoRoot = FindRepoRootWithChatbot();
            if (repoRoot == null)
                return;

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "python",
                    Arguments = "-m uvicorn chatbot.app:app --host 127.0.0.1 --port 18081",
                    WorkingDirectory = repoRoot,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = false,
                    RedirectStandardError = false
                };
                psi.Environment["MOBLE_PARENT_PID"] = Environment.ProcessId.ToString(); // chatbot exits when the app is gone
                _chatbotProcess = Process.Start(psi);
                if (_chatbotProcess != null) Job?.Assign(_chatbotProcess); // 앱이 강제 종료돼도 같이 종료 (고아 uvicorn 방지)
            }
            catch
            {
                // Python 미설치 시에도 Fast Loop 비행은 정상 동작
            }
        }

        private void StopChatbotServer()
        {
            try
            {
                if (_chatbotProcess != null && !_chatbotProcess.HasExited)
                {
                    _chatbotProcess.Kill(entireProcessTree: true);
                }
                _chatbotProcess?.Dispose();
                _chatbotProcess = null;
            }
            catch { }
        }

        private static string? FindRepoRootWithChatbot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "chatbot", "app.py")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
            return null;
        }
    }

    /// <summary>
    /// 실제 비행 침로 각도(Angle)를 반영하여 회전 드로잉을 수행하는 커스텀 GMap 마커 클래스입니다.
    /// </summary>
    public class GMapMarkerRotated : GMapMarker
    {
        private Bitmap bitmap;
        public float Angle { get; set; }

        public GMapMarkerRotated(PointLatLng pos, Bitmap others, float angle) : base(pos)
        {
            this.bitmap = others;
            this.Angle = angle;

            // 마커 사이즈 지정
            Size = new Size(others.Width, others.Height);
            Offset = new Point(-Size.Width / 2, -Size.Height / 2);
        }

        public override void OnRender(Graphics g)
        {
            // 1. 도화지 축을 마커의 화면 픽셀 좌표 중심으로 이동
            g.TranslateTransform(LocalPosition.X + Size.Width / 2f, LocalPosition.Y + Size.Height / 2f);

            // 2. 비행 방향 침로 각도만큼 회전
            g.RotateTransform(Angle);

            // 3. 축 원점에 맞게 이미지 출력
            g.DrawImage(bitmap, -Size.Width / 2f, -Size.Height / 2f);

            // 4. 도화지 원점 매트릭스 리셋
            g.ResetTransform();
        }
    }


    /// <summary>
    /// R-Tree에서 사용할 경량 2차원 사각형 구조체
    /// </summary>
    public struct RTreeRect
    {
        public double MinLat;
        public double MaxLat;
        public double MinLng;
        public double MaxLng;

        public RTreeRect(double minLat, double maxLat, double minLng, double maxLng)
        {
            MinLat = minLat;
            MaxLat = maxLat;
            MinLng = minLng;
            MaxLng = maxLng;
        }

        // 특정 좌표가 사각형 영역 내에 있는지 검사
        public bool Contains(double lat, double lng)
        {
            return lat >= MinLat && lat <= MaxLat && lng >= MinLng && lng <= MaxLng;
        }

        // 다른 사각형 영역과 교차(겹침)하는지 검사
        public bool Intersects(RTreeRect other)
        {
            return !(MinLat > other.MaxLat || MaxLat < other.MinLat ||
                     MinLng > other.MaxLng || MaxLng < other.MinLng);
        }
    }

    /// <summary>
    /// 간이 공간 인덱싱을 위한 R-Tree 노드 클래스
    /// </summary>
    public class RTreeNode
    {
        public RTreeRect Boundary { get; private set; }
        public List<DTO_flight> Flights { get; } = new List<DTO_flight>();
        public List<RTreeNode> Children { get; } = new List<RTreeNode>();
        public bool IsLeaf => Children.Count == 0;

        public RTreeNode(RTreeRect boundary)
        {
            Boundary = boundary;
        }

        // 노드에 비행기 데이터 삽입 및 자식 분할 관리
        public void Insert(DTO_flight flight, int maxCapacity = 4)
        {
            if (!Boundary.Contains(flight.Latitude, flight.Longitude)) return;

            if (IsLeaf)
            {
                Flights.Add(flight);
                if (Flights.Count > maxCapacity)
                {
                    SplitNode();
                }
            }
            else
            {
                foreach (var child in Children)
                {
                    if (child.Boundary.Contains(flight.Latitude, flight.Longitude))
                    {
                        child.Insert(flight, maxCapacity);
                        break;
                    }
                }
            }
        }

        // 노드 4분할 (쿼드분할 기반의 R-Tree 노드 빌드)
        private void SplitNode()
        {
            double midLat = (Boundary.MinLat + Boundary.MaxLat) / 2.0;
            double midLng = (Boundary.MinLng + Boundary.MaxLng) / 2.0;

            Children.Add(new RTreeNode(new RTreeRect(midLat, Boundary.MaxLat, Boundary.MinLng, midLng))); // NW
            Children.Add(new RTreeNode(new RTreeRect(midLat, Boundary.MaxLat, midLng, Boundary.MaxLng))); // NE
            Children.Add(new RTreeNode(new RTreeRect(Boundary.MinLat, midLat, Boundary.MinLng, midLng))); // SW
            Children.Add(new RTreeNode(new RTreeRect(Boundary.MinLat, midLat, midLng, Boundary.MaxLng))); // SE

            foreach (var flight in Flights)
            {
                foreach (var child in Children)
                {
                    if (child.Boundary.Contains(flight.Latitude, flight.Longitude))
                    {
                        child.Insert(flight);
                        break;
                    }
                }
            }
            Flights.Clear();
        }

        // 범위 내의 비행기 리스트 검색 및 수집
        public void Query(RTreeRect searchArea, List<DTO_flight> results)
        {
            if (!Boundary.Intersects(searchArea)) return;

            if (IsLeaf)
            {
                foreach (var flight in Flights)
                {
                    if (searchArea.Contains(flight.Latitude, flight.Longitude))
                    {
                        results.Add(flight);
                    }
                }
            }
            else
            {
                foreach (var child in Children)
                {
                    child.Query(searchArea, results);
                }
            }
        }
    }

    // -------------------------------------------------------------
    // 커스텀 GMapControl (Kuzmo CSS 필터 100% GDI+ 구현체) 상속받기.
    // -------------------------------------------------------------
    public class KuzmoMapControl : GMapControl
    {
        /// <summary>false = skip the full-frame ColorMatrix pass (minimap mode saves a bitmap alloc + filter per paint).</summary>
        public bool FilterEnabled { get; set; } = true;

        /// <summary>Drawn AFTER the dark-map ColorMatrix: symbols whose colour must stay exact (sensor yellow/red).</summary>
        public event PaintEventHandler? PaintAfterFilter;

        protected override void OnPaint(PaintEventArgs e)
        {
            if (!FilterEnabled || this.Width <= 0 || this.Height <= 0)
            {
                base.OnPaint(e);
                PaintAfterFilter?.Invoke(this, e);
                return;
            }

            // 1. 메모리 비트맵에 원본 지도 및 마커를 먼저 렌더링
            using (Bitmap bmp = new Bitmap(this.Width, this.Height))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    PaintEventArgs memArgs = new PaintEventArgs(g, e.ClipRectangle);
                    base.OnPaint(memArgs);
                }

                // 2. GDI+ ColorMatrix를 사용해 Kuzmo의 CSS 필터(색상반전+딥블루)를 100% 모방
                System.Drawing.Imaging.ColorMatrix cm = new System.Drawing.Imaging.ColorMatrix(new float[][]
                {
                    new float[] { -1.435f,  1.065f,  1.065f,  0f, 0f }, // 🛣️ RoadFactor (2.50), R 도로 붉은색 인자 
                    new float[] {  2.074f, -0.413f,  2.074f,  0f, 0f }, // ⛰️ MountainFactor (1.45), G 산 채도 조절 
                    new float[] {  0.360f,  0.360f, -2.140f,  0f, 0f }, // 🌊 SeaFactor (2.50), B 바다 파란색 인자 
                    new float[] {  0f,      0f,      0f,      1f, 0f }, // Alpha (불투명도 유지)
                    new float[] {  0.02f,   0.04f,   0.06f,   0f, 1f }  // 앰비언트 다크 오프셋
                });

                using (System.Drawing.Imaging.ImageAttributes ia = new System.Drawing.Imaging.ImageAttributes())
                {
                    ia.SetColorMatrix(cm);

                    // 3. 필터가 적용된 지도를 최종 화면 장치(e.Graphics)에 출력
                    e.Graphics.DrawImage(bmp, new Rectangle(0, 0, this.Width, this.Height), 0, 0, this.Width, this.Height, GraphicsUnit.Pixel, ia);
                }
            }
            PaintAfterFilter?.Invoke(this, e);
        }
    }
}