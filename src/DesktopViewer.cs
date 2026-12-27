// Lien avec SteamVR de LunaQuest :
// - écrans du PC dans le casque : un panneau SteamVR (overlay) par écran, capturé par la carte graphique,
//   affichés ou masqués par un double appui sur le bouton menu de la manette gauche, déplaçables au grip ;
// - perfs en direct dans le casque, affichées ou masquées en enfonçant les deux joysticks en même temps ;
// - alertes (batterie faible) affichées quelques secondes devant les yeux ;
// - relevé en direct des appareils (casque, manettes, trackers) pour l'aperçu de la page Corps.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Valve.VR;

namespace LunaQuest
{
    class DesktopViewer
    {
        const string OverlayKey = "lunaquest.desktop";
        const string DashboardKey = "lunaquest.desktop.dashboard";
        const string CursorKey = "lunaquest.cursor";
        const int MaxWidth = 2560;          // mode simple (sans capture par la carte graphique) : image réduite au-delà du 1440p
        const float WidthMeters = 2.6f;     // mode simple : grand écran, le texte doit couvrir assez de pixels du casque pour rester lisible
        const float DistanceMeters = 1.4f;
        const float Curvature = 0.15f;
        // Écrans multiples : disposés en arc autour de soi, à 2,4 m de large pour 2560 pixels (moins si l'arc devient trop grand).
        const float ArcRadius = 1.5f, MetersPerPixel = 2.4f / 2560, MaxArc = 2.6f, ArcGap = 0.04f;
        const int DoublePressMs = 450;

        [DllImport("user32.dll")]
        static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")]
        static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")]
        static extern bool GetCursorInfo(ref CURSORINFO info);
        [DllImport("user32.dll")]
        static extern IntPtr MonitorFromPoint(POINT p, uint flags);
        [DllImport("user32.dll")]
        static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
        struct POINT { public int X, Y; }
        struct CURSORINFO { public int Size, Flags; public IntPtr Cursor; public POINT Position; }
        struct MONITORINFO { public int Size, L, T, R, B, WL, WT, WR, WB, Flags; }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetDllDirectory(string path);
        [DllImport("user32.dll")]
        static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")]
        static extern void mouse_event(uint flags, int dx, int dy, int data, UIntPtr extra);
        const uint LeftDown = 0x02, LeftUp = 0x04, RightDown = 0x08, RightUp = 0x10, MiddleDown = 0x20, MiddleUp = 0x40, Wheel = 0x0800;

        readonly string appDir;
        readonly Action<string> log;
        Thread thread;
        volatile bool running;

        // Ce que LunaQuest demande au lien : l'écran PC, l'aperçu des trackers, ou les deux.
        public volatile bool ScreenEnabled;
        public volatile bool MonitorEnabled;
        // Dernier relevé des appareils SteamVR (null tant que SteamVR n'est pas joint).
        public static volatile VrDevice[] Devices;
        DateTime lastSample = DateTime.MinValue;

        // Un panneau par écran (ou un seul en mode simple, Mon == null).
        class Panel
        {
            public GpuScreens.Monitor Mon;
            public ulong Handle;
            public float Width;                 // mètres
            public V3 LocalPos, LocalZ;          // position et orientation par rapport à soi (repère « devant moi »)
            public HmdMatrix34_t World;
            public string Key { get { return Mon != null ? Mon.Name : "simple"; } }
        }
        readonly List<Panel> panels = new List<Panel>();
        GpuScreens gpu;
        bool gpuWarned;
        ulong dashboard, thumbnail, cursor;
        bool visible;
        HmdMatrix34_t showAnchor;
        // Survol du laser (pour savoir quel écran attraper) et écran tenu au grip.
        Panel hoverPanel, grabbed;
        uint hoverDevice;
        DateTime hoverAt = DateTime.MinValue;
        int grabHand;
        HmdMatrix34_t grabOffset;
        bool gripDownL, gripDownR;
        DateTime lastToggle = DateTime.MinValue, lastMenuPress = DateTime.MinValue, dashboardOpened = DateTime.MinValue;
        // Avec ALVR, le bouton menu gauche est réservé au tableau de bord SteamVR : un double appui l'ouvre puis le referme
        // aussitôt. On reconnaît ce « ouvert puis refermé » rapide comme un double appui.
        const int DashboardFlickMs = 900;
        Bitmap frame;
        byte[] pixels;

        // Perfs et alertes : petites fenêtres qui suivent la tête.
        const string PerfKey = "lunaquest.perf", AlertKey = "lunaquest.alert";
        ulong perf, alert;
        bool perfVisible;
        DateTime perfDrawn = DateTime.MinValue, alertUntil = DateTime.MinValue, lastCombo = DateTime.MinValue;
        volatile string pendingAlert;
        // Raccourci des deux joysticks : actions SteamVR Input propres à LunaQuest (lues même pendant un jeu).
        ulong actionSet, actLeftStick, actRightStick, actLeftGrip, actRightGrip, actLeftMove, actRightMove;
        bool inputReady, inputWarned, leftDown, rightDown;

        const string ActionManifest = @"{
  ""default_bindings"": [ { ""controller_type"": ""oculus_touch"", ""binding_url"": ""bindings_oculus_touch.json"" } ],
  ""actions"": [
    { ""name"": ""/actions/lunaquest/in/left_stick"", ""type"": ""boolean"", ""requirement"": ""optional"" },
    { ""name"": ""/actions/lunaquest/in/right_stick"", ""type"": ""boolean"", ""requirement"": ""optional"" },
    { ""name"": ""/actions/lunaquest/in/left_grip"", ""type"": ""boolean"", ""requirement"": ""optional"" },
    { ""name"": ""/actions/lunaquest/in/right_grip"", ""type"": ""boolean"", ""requirement"": ""optional"" },
    { ""name"": ""/actions/lunaquest/in/left_move"", ""type"": ""vector2"", ""requirement"": ""optional"" },
    { ""name"": ""/actions/lunaquest/in/right_move"", ""type"": ""vector2"", ""requirement"": ""optional"" }
  ],
  ""action_sets"": [ { ""name"": ""/actions/lunaquest"", ""usage"": ""leftright"" } ],
  ""localization"": [ { ""language_tag"": ""fr_FR"", ""/actions/lunaquest"": ""LunaQuest"",
    ""/actions/lunaquest/in/left_stick"": ""Joystick gauche (perfs)"", ""/actions/lunaquest/in/right_stick"": ""Joystick droit (perfs)"",
    ""/actions/lunaquest/in/left_grip"": ""Grip gauche (attraper un écran)"", ""/actions/lunaquest/in/right_grip"": ""Grip droit (attraper un écran)"",
    ""/actions/lunaquest/in/left_move"": ""Joystick gauche (écran tenu)"", ""/actions/lunaquest/in/right_move"": ""Joystick droit (écran tenu)"" } ]
}";
        const string TouchBindings = @"{
  ""controller_type"": ""oculus_touch"",
  ""bindings"": { ""/actions/lunaquest"": { ""sources"": [
    { ""path"": ""/user/hand/left/input/joystick"", ""mode"": ""button"", ""inputs"": { ""click"": { ""output"": ""/actions/lunaquest/in/left_stick"" } } },
    { ""path"": ""/user/hand/right/input/joystick"", ""mode"": ""button"", ""inputs"": { ""click"": { ""output"": ""/actions/lunaquest/in/right_stick"" } } },
    { ""path"": ""/user/hand/left/input/joystick"", ""mode"": ""joystick"", ""inputs"": { ""position"": { ""output"": ""/actions/lunaquest/in/left_move"" } } },
    { ""path"": ""/user/hand/right/input/joystick"", ""mode"": ""joystick"", ""inputs"": { ""position"": { ""output"": ""/actions/lunaquest/in/right_move"" } } },
    { ""path"": ""/user/hand/left/input/grip"", ""mode"": ""button"", ""inputs"": { ""click"": { ""output"": ""/actions/lunaquest/in/left_grip"" } } },
    { ""path"": ""/user/hand/right/input/grip"", ""mode"": ""button"", ""inputs"": { ""click"": { ""output"": ""/actions/lunaquest/in/right_grip"" } } }
  ] } }
}";

        // Affiche un message quelques secondes dans le casque (appelable depuis n'importe quel fil).
        public void Flash(string text) { pendingAlert = text; }

        public DesktopViewer(string appDir, Action<string> log)
        {
            this.appDir = appDir;
            this.log = log;
        }

        public bool IsRunning { get { return running; } }

        public void Start()
        {
            if (running) return;
            running = true;
            thread = new Thread(Loop) { IsBackground = true, Name = "LunaQuest écran PC" };
            thread.Start();
        }

        public void Stop()
        {
            running = false;
            if (thread != null && thread != Thread.CurrentThread) thread.Join(3000);
            thread = null;
        }

        // ---------------------------------------------------------------- Boucle principale

        void Loop()
        {
            if (!LoadOpenVr()) { running = false; return; }
            // Ce fil travaille en vrais pixels (souris, positions des écrans), même si Windows agrandit l'affichage à 125 % ou 150 %.
            try { if (SetThreadDpiAwarenessContext(new IntPtr(-4)) == IntPtr.Zero) SetThreadDpiAwarenessContext(new IntPtr(-3)); } catch { }
            try { LoopSessions(); }
            finally { if (gpu != null) { gpu.Dispose(); gpu = null; } }
        }

        void LoopSessions()
        {
            bool waitingLogged = false;
            int refused = 0;
            while (running)
            {
                if (Process.GetProcessesByName("vrserver").Length == 0)
                {
                    Devices = null;
                    if (!waitingLogged && ScreenEnabled) { log("Écran PC : en attente de SteamVR…"); waitingLogged = true; }
                    Thread.Sleep(2000);
                    continue;
                }
                waitingLogged = false;
                // On attend un casque connecté et stable : s'enregistrer pendant que SteamVR démarre ou redémarre
                // peut bloquer le jeu lancé au même moment.
                if (!WaitForStableHmd()) continue;
                var err = EVRInitError.None;
                OpenVR.Init(ref err, EVRApplicationType.VRApplication_Overlay);
                // SteamVR ouvert sans casque : inutile d'insister toutes les 3 secondes.
                if (err != EVRInitError.None) { Thread.Sleep(Math.Min(3000 * ++refused, 15000)); continue; }
                refused = 0;
                try
                {
                    SetupInput();
                    if (!ScreenEnabled || CreateOverlays())
                    {
                        if (ScreenEnabled) log("Écran PC prêt : double appui sur le bouton menu gauche pour l'afficher.");
                        RunSession();
                    }
                }
                catch (Exception e) { log("Écran PC : erreur " + e.Message); Thread.Sleep(2000); }
                finally
                {
                    visible = perfVisible = false;
                    panels.Clear();
                    hoverPanel = grabbed = null;
                    if (gpu != null) gpu.Pause();
                    dashboard = thumbnail = cursor = perf = alert = 0;
                    alertUntil = DateTime.MinValue;
                    Devices = null;
                    try { OpenVR.Shutdown(); } catch { }
                }
            }
        }

        bool WaitForStableHmd()
        {
            int stableSeconds = 0;
            while (running && Process.GetProcessesByName("vrserver").Length > 0)
            {
                stableSeconds = OpenVR.IsHmdPresent() ? stableSeconds + 1 : 0;
                if (stableSeconds >= (ScreenEnabled ? 10 : 4)) return true;
                Thread.Sleep(1000);
            }
            return false;
        }

        bool LoadOpenVr()
        {
            // La bibliothèque openvr_api.dll est fournie avec SteamVR : on l'utilise directement.
            try
            {
                string vrpath = Environment.ExpandEnvironmentVariables(@"%LocalAppData%\openvr\openvrpaths.vrpath");
                var root = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(vrpath)) as Dictionary<string, object>;
                object runtimes;
                if (root != null && root.TryGetValue("runtime", out runtimes) && runtimes is object[])
                    foreach (var r in (object[])runtimes)
                    {
                        string bin = Path.Combine(r as string ?? "", @"bin\win64");
                        if (File.Exists(Path.Combine(bin, "openvr_api.dll"))) { SetDllDirectory(bin); return true; }
                    }
            }
            catch { }
            log("Écran PC : SteamVR introuvable (openvr_api.dll).");
            return false;
        }

        bool CreateOverlays()
        {
            var ov = OpenVR.Overlay;
            if (ov == null) return false;
            // Capture par la carte graphique, sur celle qu'utilise SteamVR (les images doivent y rester).
            if (gpu == null)
            {
                int adapter = 0;
                try { OpenVR.System.GetDXGIOutputInfo(ref adapter); } catch { }
                string error;
                gpu = GpuScreens.Open(adapter, out error);
                if (gpu == null && !gpuWarned) { log("Écran PC : capture rapide indisponible (" + error + "), affichage simple de l'écran principal."); gpuWarned = true; }
                if (gpu != null && !gpuWarned)
                {
                    log("Écrans PC : " + gpu.Monitors.Count + " écran(s) en capture rapide. Vise un écran et serre le grip pour le déplacer.");
                    gpuWarned = true;
                }
            }
            panels.Clear();
            if (gpu != null)
                for (int i = 0; i < gpu.Monitors.Count; i++)
                {
                    var p = new Panel { Mon = gpu.Monitors[i] };
                    if (!CreatePanel(p, OverlayKey + "." + (i + 1), "LunaQuest – Écran " + (i + 1))) return false;
                    panels.Add(p);
                }
            else
            {
                var p = new Panel { Width = WidthMeters };
                if (!CreatePanel(p, OverlayKey, "LunaQuest – Écran PC")) return false;
                ov.SetOverlayCurvature(p.Handle, Curvature);
                panels.Add(p);
            }
            DefaultLayout();
            LoadLayout();

            // Curseur de la souris : absent de la capture, on l'affiche par-dessus l'écran où il se trouve.
            if (gpu != null)
            {
                ov.FindOverlay(CursorKey, ref cursor);
                if (cursor == OpenVR.k_ulOverlayHandleInvalid && ov.CreateOverlay(CursorKey, "LunaQuest – Curseur", ref cursor) != EVROverlayError.None) cursor = 0;
                if (cursor != 0)
                {
                    ov.SetOverlaySortOrder(cursor, 3);
                    using (var bmp = RenderCursor()) Upload(cursor, bmp, true);
                    ov.HideOverlay(cursor);
                }
            }

            // Entrée « Écran PC » dans le tableau de bord SteamVR, en secours (écran principal).
            if (ov.CreateDashboardOverlay(DashboardKey, "Écran PC", ref dashboard, ref thumbnail) == EVROverlayError.None)
            {
                ov.SetOverlayWidthInMeters(dashboard, 2.5f);
                ov.SetOverlayInputMethod(dashboard, VROverlayInputMethod.Mouse);
                ov.SetOverlayFlag(dashboard, VROverlayFlags.SendVRDiscreteScrollEvents, true);
                using (var icon = new Bitmap(96, 96))
                {
                    using (var g = Graphics.FromImage(icon))
                    {
                        Theme.Smooth(g);
                        g.Clear(Theme.NightTop);
                        SpaceArt.Moon(g, new PointF(48, 48), 26);
                    }
                    Upload(thumbnail, icon);
                }
            }
            return true;
        }

        bool CreatePanel(Panel p, string key, string name)
        {
            var ov = OpenVR.Overlay;
            ov.FindOverlay(key, ref p.Handle);
            if (p.Handle == OpenVR.k_ulOverlayHandleInvalid)
            {
                var e = ov.CreateOverlay(key, name, ref p.Handle);
                if (e != EVROverlayError.None) { log("Écran PC : création impossible (" + e + ")."); return false; }
            }
            ov.SetOverlaySortOrder(p.Handle, 1);
            // Pointeur laser : on vise avec la manette, la gâchette clique, le joystick fait défiler.
            ov.SetOverlayInputMethod(p.Handle, VROverlayInputMethod.Mouse);
            ov.SetOverlayFlag(p.Handle, VROverlayFlags.MakeOverlaysInteractiveIfVisible, true);
            ov.SetOverlayFlag(p.Handle, VROverlayFlags.SendVRDiscreteScrollEvents, true);
            ov.HideOverlay(p.Handle);
            return true;
        }

        void DestroyOverlays()
        {
            var ov = OpenVR.Overlay;
            foreach (var p in panels) ov.DestroyOverlay(p.Handle);
            panels.Clear();
            if (cursor != 0) ov.DestroyOverlay(cursor);
            if (dashboard != 0) ov.DestroyOverlay(dashboard);
            dashboard = thumbnail = cursor = 0;
            visible = cursorShown = false;
            hoverPanel = grabbed = null;
            if (gpu != null) gpu.Pause();
        }

        void RunSession()
        {
            var ev = new VREvent_t();
            uint evSize = (uint)Marshal.SizeOf(typeof(VREvent_t));
            var sw = new Stopwatch();
            var clock = Stopwatch.StartNew();
            double lastTick = 0;

            while (running)
            {
                sw.Restart();
                double tick = clock.Elapsed.TotalSeconds;
                float dt = (float)Math.Min(0.1, tick - lastTick);
                lastTick = tick;
                while (OpenVR.System.PollNextEvent(ref ev, evSize))
                {
                    var type = (EVREventType)ev.eventType;
                    if (type == EVREventType.VREvent_Quit)
                    {
                        OpenVR.System.AcknowledgeQuit_Exiting();
                        return;
                    }
                    if (type == EVREventType.VREvent_DashboardActivated) dashboardOpened = DateTime.UtcNow;
                    if (type == EVREventType.VREvent_DashboardDeactivated)
                    {
                        if ((DateTime.UtcNow - dashboardOpened).TotalMilliseconds < DashboardFlickMs && ScreenEnabled) Toggle();
                        dashboardOpened = DateTime.MinValue;
                    }
                    // Casques où le bouton menu gauche n'est pas réservé au tableau de bord : double appui brut.
                    if (type == EVREventType.VREvent_ButtonPress && ev.data.controller.button == (uint)EVRButtonId.k_EButton_ApplicationMenu
                        && ev.trackedDeviceIndex == OpenVR.System.GetTrackedDeviceIndexForControllerRole(ETrackedControllerRole.LeftHand))
                    {
                        var now = DateTime.UtcNow;
                        if ((now - lastMenuPress).TotalMilliseconds < DoublePressMs) { if (ScreenEnabled) Toggle(); lastMenuPress = DateTime.MinValue; }
                        else lastMenuPress = now;
                    }
                }

                // L'écran PC peut être activé ou coupé pendant que le lien tourne.
                if (ScreenEnabled && panels.Count == 0 && !CreateOverlays()) ScreenEnabled = false;
                if (!ScreenEnabled && panels.Count != 0) DestroyOverlays();
                // Relevé rapide pour l'aperçu de la page Corps, lent (batteries) le reste du temps.
                double sinceSample = (DateTime.UtcNow - lastSample).TotalMilliseconds;
                if ((MonitorEnabled && sinceSample >= 30) || sinceSample >= 3000) { lastSample = DateTime.UtcNow; SampleDevices(); }
                PollInput(dt);
                UpdateHud();

                var ov = OpenVR.Overlay;
                if (visible) foreach (var p in panels) PumpMouse(p.Handle, p, ref ev, evSize);
                bool dashVisible = dashboard != 0 && ov.IsOverlayVisible(dashboard);
                if (dashVisible) PumpMouse(dashboard, PrimaryPanel(), ref ev, evSize);
                if (visible || dashVisible) RefreshImages(dashVisible);
                if (visible) UpdateCursor();
                else if (!dashVisible && gpu != null) gpu.Pause();

                // Capture par la carte graphique : jusqu'à ~120 images par seconde ; mode simple : 30.
                int period = MonitorEnabled ? 15 : visible || dashVisible ? (gpu != null ? 8 : 33) : 30;
                int wait = period - (int)sw.ElapsedMilliseconds;
                if (wait > 0) Thread.Sleep(wait);
            }
            foreach (var p in panels) OpenVR.Overlay.HideOverlay(p.Handle);
            if (cursor != 0) OpenVR.Overlay.HideOverlay(cursor);
        }

        // ---------------------------------------------------------------- Perfs et alertes dans le casque

        void SetupInput()
        {
            inputReady = false;
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LunaQuest", "input");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "actions.json"), ActionManifest);
                File.WriteAllText(Path.Combine(dir, "bindings_oculus_touch.json"), TouchBindings);
                var input = OpenVR.Input;
                if (input != null && input.SetActionManifestPath(Path.Combine(dir, "actions.json")) == EVRInputError.None)
                {
                    input.GetActionSetHandle("/actions/lunaquest", ref actionSet);
                    input.GetActionHandle("/actions/lunaquest/in/left_stick", ref actLeftStick);
                    input.GetActionHandle("/actions/lunaquest/in/right_stick", ref actRightStick);
                    input.GetActionHandle("/actions/lunaquest/in/left_grip", ref actLeftGrip);
                    input.GetActionHandle("/actions/lunaquest/in/right_grip", ref actRightGrip);
                    input.GetActionHandle("/actions/lunaquest/in/left_move", ref actLeftMove);
                    input.GetActionHandle("/actions/lunaquest/in/right_move", ref actRightMove);
                    inputReady = actionSet != 0 && actLeftStick != 0 && actRightStick != 0;
                }
            }
            catch { }
            if (!inputReady && !inputWarned) { log("Perfs dans le casque : raccourci des joysticks indisponible."); inputWarned = true; }
        }

        bool Digital(ulong action)
        {
            if (action == 0) return false;
            var data = new InputDigitalActionData_t();
            return OpenVR.Input.GetDigitalActionData(action, ref data, (uint)Marshal.SizeOf(typeof(InputDigitalActionData_t)), 0) == EVRInputError.None && data.bState;
        }

        V3 Analog(ulong action)
        {
            if (action == 0) return new V3();
            var data = new InputAnalogActionData_t();
            if (OpenVR.Input.GetAnalogActionData(action, ref data, (uint)Marshal.SizeOf(typeof(InputAnalogActionData_t)), 0) != EVRInputError.None || !data.bActive) return new V3();
            return new V3(data.x, data.y, 0);
        }

        void PollInput(float dt)
        {
            if (!inputReady) return;
            var sets = new[] { new VRActiveActionSet_t { ulActionSet = actionSet } };
            if (OpenVR.Input.UpdateActionState(sets, (uint)Marshal.SizeOf(typeof(VRActiveActionSet_t))) != EVRInputError.None) return;

            // Les deux joysticks enfoncés ensemble (le second dans la foulée du premier) : perfs affichées ou masquées.
            bool l = Digital(actLeftStick), r = Digital(actRightStick);
            bool pressedNow = (l && !leftDown) || (r && !rightDown);
            leftDown = l;
            rightDown = r;
            if (l && r && pressedNow && (DateTime.UtcNow - lastCombo).TotalMilliseconds > 600)
            {
                lastCombo = DateTime.UtcNow;
                TogglePerf();
            }

            // Grip en visant un écran : on l'attrape ; il suit la manette tant que le grip reste serré.
            bool gl = Digital(actLeftGrip), gr = Digital(actRightGrip);
            if (visible && grabbed == null)
            {
                if (gl && !gripDownL) TryGrab(0);
                else if (gr && !gripDownR) TryGrab(1);
            }
            gripDownL = gl;
            gripDownR = gr;
            if (grabbed != null)
            {
                if (!(grabHand == 0 ? gl : gr) || !visible) EndGrab();
                else MoveGrab(dt, Analog(grabHand == 0 ? actLeftMove : actRightMove));
            }
        }

        // Petite fenêtre accrochée à la tête : x à droite, y en haut, z vers l'arrière (mètres).
        ulong EnsureHud(ref ulong handle, string key, string name, float width, float x, float y, float z)
        {
            if (handle != 0) return handle;
            var ov = OpenVR.Overlay;
            if (ov == null || ov.CreateOverlay(key, name, ref handle) != EVROverlayError.None) { handle = 0; return 0; }
            ov.SetOverlayWidthInMeters(handle, width);
            var t = new HmdMatrix34_t { m0 = 1, m5 = 1, m10 = 1, m3 = x, m7 = y, m11 = z };
            ov.SetOverlayTransformTrackedDeviceRelative(handle, OpenVR.k_unTrackedDeviceIndex_Hmd, ref t);
            return handle;
        }

        void TogglePerf()
        {
            perfVisible = !perfVisible;
            if (perfVisible)
            {
                if (EnsureHud(ref perf, PerfKey, "LunaQuest – Perfs", 0.3f, -0.16f, -0.12f, -0.75f) == 0) { perfVisible = false; return; }
                DrawPerf();
                OpenVR.Overlay.ShowOverlay(perf);
            }
            else if (perf != 0) OpenVR.Overlay.HideOverlay(perf);
        }

        void UpdateHud()
        {
            if (perfVisible && (DateTime.UtcNow - perfDrawn).TotalMilliseconds >= 500) DrawPerf();
            string message = pendingAlert;
            if (message != null)
            {
                pendingAlert = null;
                if (EnsureHud(ref alert, AlertKey, "LunaQuest – Alerte", 0.36f, 0f, 0.1f, -0.8f) != 0)
                {
                    using (var bmp = RenderAlert(message)) Upload(alert, bmp, true);
                    OpenVR.Overlay.ShowOverlay(alert);
                    alertUntil = DateTime.UtcNow.AddSeconds(6);
                }
            }
            if (alert != 0 && alertUntil != DateTime.MinValue && DateTime.UtcNow > alertUntil)
            {
                OpenVR.Overlay.HideOverlay(alert);
                alertUntil = DateTime.MinValue;
            }
        }

        void DrawPerf()
        {
            perfDrawn = DateTime.UtcNow;
            using (var bmp = RenderPerf(AlvrLink.Latest)) Upload(perf, bmp, true);
        }

        // Police des panneaux : avec les caractères chinois ou japonais si besoin.
        static string HudFont { get { return Lang.Code == "zh" ? "Microsoft YaHei UI" : Lang.Code == "ja" ? "Yu Gothic UI" : "Segoe UI"; } }

        static Bitmap HudPanel(int w, int h, Color edge, out Graphics g)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            using (var path = Theme.Round(new RectangleF(2, 2, w - 4, h - 4), 24))
            {
                using (var b = new SolidBrush(Color.FromArgb(225, 6, 8, 24))) g.FillPath(b, path);
                using (var pen = new Pen(Color.FromArgb(200, edge), 3f)) g.DrawPath(pen, path);
            }
            return bmp;
        }

        static Bitmap RenderPerf(AlvrStats s)
        {
            Graphics g;
            var bmp = HudPanel(600, 330, Theme.Electric, out g);
            using (g)
            using (var title = new Font(HudFont, 24, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var label = new Font(HudFont, 26, GraphicsUnit.Pixel))
            using (var value = new Font(HudFont, 30, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var small = new Font(HudFont, 20, GraphicsUnit.Pixel))
            using (var soft = new SolidBrush(Theme.Soft))
            using (var dim = new SolidBrush(Theme.Dim))
            {
                using (var b = new SolidBrush(Theme.MapleSoft)) g.DrawString(Lang.T("LUNAQUEST · PERFS"), title, b, 28, 20);
                if (s == null)
                {
                    g.DrawString(Lang.T("En attente du flux d'ALVR…"), label, soft, 28, 140);
                }
                else
                {
                    Action<int, string, string, Color> row = (y, name, text, color) =>
                    {
                        g.DrawString(Lang.T(name), label, soft, 28, y);
                        using (var b = new SolidBrush(color)) g.DrawString(text, value, b, 230, y - 3);
                    };
                    row(70, "Images/s", s.ClientFps.ToString("0") + " / " + s.ServerFps.ToString("0"),
                        s.ServerFps > 0 && s.ClientFps < s.ServerFps * 0.95f ? Theme.Orange : Theme.Green);
                    row(118, "Latence", s.LatencyMs.ToString("0") + " ms",
                        s.LatencyMs < 60 ? Theme.Green : s.LatencyMs < 90 ? Theme.Orange : Theme.Maple);
                    g.DrawString(Lang.T("réseau ") + s.NetworkMs.ToString("0") + Lang.T(" · encodage ") + s.EncodeMs.ToString("0") + Lang.T(" · décodage ") + s.DecodeMs.ToString("0") + " ms",
                        small, dim, 230, 158);
                    row(196, "Débit", s.Mbps.ToString("0") + " Mbit/s", Theme.Text);
                    row(244, "Pertes", s.LostPerSec + " /s", s.LostPerSec == 0 ? Theme.Green : Theme.Maple);
                }
                g.DrawString(Lang.T("Les deux joysticks enfoncés : masquer"), small, dim, 28, 292);
            }
            return bmp;
        }

        static Bitmap RenderAlert(string text)
        {
            Graphics g;
            var bmp = HudPanel(720, 150, Theme.Maple, out g);
            using (g)
            using (var title = new Font(HudFont, 24, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var body = new Font(HudFont, 28, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var red = new SolidBrush(Theme.MapleSoft))
            using (var white = new SolidBrush(Theme.Text))
            {
                g.DrawString("LUNAQUEST", title, red, 28, 18);
                g.DrawString(Lang.T(text), body, white, new RectangleF(28, 56, 664, 84));
            }
            return bmp;
        }

        // ---------------------------------------------------------------- Relevé des appareils

        void SampleDevices()
        {
            var sys = OpenVR.System;
            if (sys == null) return;
            var poses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
            sys.GetDeviceToAbsoluteTrackingPose(ETrackingUniverseOrigin.TrackingUniverseStanding, 0, poses);
            var list = new List<VrDevice>();
            for (uint i = 0; i < OpenVR.k_unMaxTrackedDeviceCount; i++)
            {
                var cls = sys.GetTrackedDeviceClass(i);
                if (cls == ETrackedDeviceClass.Invalid) continue;
                var d = new VrDevice { Index = i, Class = cls };
                d.Serial = GetString(sys, i, ETrackedDeviceProperty.Prop_SerialNumber_String);
                d.System = GetString(sys, i, ETrackedDeviceProperty.Prop_TrackingSystemName_String);
                d.Type = GetString(sys, i, ETrackedDeviceProperty.Prop_RegisteredDeviceType_String);
                d.ControllerType = GetString(sys, i, ETrackedDeviceProperty.Prop_ControllerType_String);
                d.Connected = sys.IsTrackedDeviceConnected(i);
                d.Tracking = poses[i].bPoseIsValid && poses[i].eTrackingResult == ETrackingResult.Running_OK;
                d.Role = cls == ETrackedDeviceClass.Controller ? sys.GetControllerRoleForTrackedDeviceIndex(i) : ETrackedControllerRole.Invalid;
                var err = ETrackedPropertyError.TrackedProp_Success;
                if (sys.GetBoolTrackedDeviceProperty(i, ETrackedDeviceProperty.Prop_DeviceProvidesBatteryStatus_Bool, ref err))
                {
                    d.Battery = sys.GetFloatTrackedDeviceProperty(i, ETrackedDeviceProperty.Prop_DeviceBatteryPercentage_Float, ref err);
                    d.Charging = sys.GetBoolTrackedDeviceProperty(i, ETrackedDeviceProperty.Prop_DeviceIsCharging_Bool, ref err);
                }
                var m = poses[i].mDeviceToAbsoluteTracking;
                d.X = m.m3; d.Y = m.m7; d.Z = m.m11;
                if (cls == ETrackedDeviceClass.HMD) { d.ForwardX = -m.m2; d.ForwardZ = -m.m10; }
                list.Add(d);
            }
            Devices = list.ToArray();
        }

        static string GetString(CVRSystem sys, uint index, ETrackedDeviceProperty prop)
        {
            var err = ETrackedPropertyError.TrackedProp_Success;
            var sb = new StringBuilder(128);
            sys.GetStringTrackedDeviceProperty(index, prop, sb, (uint)sb.Capacity, ref err);
            return err == ETrackedPropertyError.TrackedProp_Success ? sb.ToString() : "";
        }

        // ---------------------------------------------------------------- Souris

        // Le laser SteamVR envoie des positions dans l'image (origine en bas à gauche) : on déplace la vraie souris de Windows.
        void PumpMouse(ulong handle, Panel target, ref VREvent_t ev, uint size)
        {
            while (OpenVR.Overlay.PollNextOverlayEvent(handle, ref ev, size))
            {
                var type = (EVREventType)ev.eventType;
                if (type == EVREventType.VREvent_MouseMove && handle != dashboard)
                {
                    // Écran visé, pour l'attraper au grip.
                    hoverPanel = target;
                    hoverDevice = ev.trackedDeviceIndex;
                    hoverAt = DateTime.UtcNow;
                }
                if (grabbed != null) continue;
                if (type == EVREventType.VREvent_MouseMove || type == EVREventType.VREvent_MouseButtonDown || type == EVREventType.VREvent_MouseButtonUp)
                    MoveCursor(target, ev.data.mouse.x, ev.data.mouse.y);
                if (type == EVREventType.VREvent_MouseButtonDown || type == EVREventType.VREvent_MouseButtonUp)
                {
                    bool down = type == EVREventType.VREvent_MouseButtonDown;
                    var button = (EVRMouseButton)ev.data.mouse.button;
                    if (button == EVRMouseButton.Left) mouse_event(down ? LeftDown : LeftUp, 0, 0, 0, UIntPtr.Zero);
                    else if (button == EVRMouseButton.Right) mouse_event(down ? RightDown : RightUp, 0, 0, 0, UIntPtr.Zero);
                    else if (button == EVRMouseButton.Middle) mouse_event(down ? MiddleDown : MiddleUp, 0, 0, 0, UIntPtr.Zero);
                }
                if (type == EVREventType.VREvent_ScrollDiscrete && ev.data.scroll.ydelta != 0)
                    mouse_event(Wheel, 0, 0, (int)(ev.data.scroll.ydelta * 120), UIntPtr.Zero);
            }
        }

        void MoveCursor(Panel p, float x, float y)
        {
            int left, top, w, h, tw, th;
            if (p != null && p.Mon != null)
            {
                left = p.Mon.Left; top = p.Mon.Top; w = p.Mon.Width; h = p.Mon.Height; tw = p.Mon.TexWidth; th = p.Mon.TexHeight;
            }
            else
            {
                var f = frame;
                if (f == null) return;
                Rectangle src = PrimaryBounds();
                left = src.X; top = src.Y; w = src.Width; h = src.Height; tw = f.Width; th = f.Height;
            }
            if (tw <= 0 || th <= 0) return;
            int sx = left + (int)(x / tw * w);
            int sy = top + (int)((th - y) / th * h);
            SetCursorPos(Math.Max(left, Math.Min(left + w - 1, sx)), Math.Max(top, Math.Min(top + h - 1, sy)));
        }

        static Rectangle PrimaryBounds()
        {
            var info = new MONITORINFO { Size = Marshal.SizeOf(typeof(MONITORINFO)) };
            if (GetMonitorInfo(MonitorFromPoint(new POINT(), 1), ref info)) return Rectangle.FromLTRB(info.L, info.T, info.R, info.B);
            return Screen.PrimaryScreen.Bounds;
        }

        Panel PrimaryPanel()
        {
            foreach (var p in panels) if (p.Mon == null || p.Mon.Primary) return p;
            return panels.Count > 0 ? panels[0] : null;
        }

        // Le curseur suit la souris de Windows, sur l'écran où elle se trouve.
        bool cursorShown;
        void UpdateCursor()
        {
            if (cursor == 0) return;
            var ci = new CURSORINFO { Size = Marshal.SizeOf(typeof(CURSORINFO)) };
            Panel on = null;
            if (GetCursorInfo(ref ci) && (ci.Flags & 1) != 0)
                foreach (var p in panels)
                    if (p.Mon != null && ci.Position.X >= p.Mon.Left && ci.Position.X < p.Mon.Left + p.Mon.Width
                        && ci.Position.Y >= p.Mon.Top && ci.Position.Y < p.Mon.Top + p.Mon.Height) on = p;
            var ov = OpenVR.Overlay;
            if (on == null)
            {
                if (cursorShown) { ov.HideOverlay(cursor); cursorShown = false; }
                return;
            }
            float u = (ci.Position.X - on.Mon.Left + 0.5f) / on.Mon.Width, v = (ci.Position.Y - on.Mon.Top + 0.5f) / on.Mon.Height;
            float height = on.Width * on.Mon.Height / on.Mon.Width;
            float size = on.Width * 40f / on.Mon.Width;    // l'image du curseur couvre 40 pixels de l'écran
            // La pointe de la flèche est en haut à gauche de l'image : on décale le centre en conséquence.
            var local = new V3((u - 0.5f) * on.Width + size / 2, (0.5f - v) * height - size / 2, 0.004f);
            var m = Mat.Make(Mat.AxisX(on.World), Mat.AxisY(on.World), Mat.AxisZ(on.World), Mat.Apply(on.World, local));
            ov.SetOverlayWidthInMeters(cursor, size);
            ov.SetOverlayTransformAbsolute(cursor, ETrackingUniverseOrigin.TrackingUniverseStanding, ref m);
            if (!cursorShown) { ov.ShowOverlay(cursor); cursorShown = true; }
        }

        static Bitmap RenderCursor()
        {
            var bmp = new Bitmap(64, 64, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var arrow = new[] { new PointF(2, 2), new PointF(2, 46), new PointF(14, 34), new PointF(24, 54), new PointF(32, 50), new PointF(22, 32), new PointF(36, 32) };
                using (var b = new SolidBrush(Color.White)) using (var pen = new Pen(Color.Black, 3f))
                {
                    g.FillPolygon(b, arrow);
                    g.DrawPolygon(pen, arrow);
                }
            }
            return bmp;
        }

        // ---------------------------------------------------------------- Affichage

        void Toggle()
        {
            if (panels.Count == 0 || OpenVR.Overlay == null) return;
            var now = DateTime.UtcNow;
            if ((now - lastToggle).TotalMilliseconds < 300) return; // évite un double déclenchement par les deux méthodes
            lastToggle = now;
            visible = !visible;
            var ov = OpenVR.Overlay;
            if (visible)
            {
                // Les écrans réapparaissent devant soi, dans la disposition choisie.
                showAnchor = HeadAnchor();
                foreach (var p in panels) PlacePanel(p);
                if (gpu != null)
                {
                    gpu.Update();
                    foreach (var p in panels)
                        if (p.Mon.Texture != IntPtr.Zero) { SetTexture(p.Handle, p.Mon); p.Mon.Fresh = false; }
                }
                else
                {
                    Capture();
                    Upload(panels[0].Handle, frame);
                }
                foreach (var p in panels) ov.ShowOverlay(p.Handle);
            }
            else
            {
                if (grabbed != null) EndGrab();
                foreach (var p in panels) ov.HideOverlay(p.Handle);
                if (cursor != 0) ov.HideOverlay(cursor);
                cursorShown = false;
            }
        }

        // Envoie les nouvelles images : textures de la carte graphique, ou capture simple de l'écran principal.
        void RefreshImages(bool dashVisible)
        {
            if (gpu != null)
            {
                gpu.Update();
                var primary = PrimaryPanel();
                foreach (var p in panels)
                {
                    if (p.Mon.Texture == IntPtr.Zero) continue;
                    if (visible && p.Mon.Fresh) SetTexture(p.Handle, p.Mon);
                    if (dashVisible && p == primary) SetTexture(dashboard, p.Mon);
                    p.Mon.Fresh = false;
                }
                return;
            }
            Capture();
            if (visible) Upload(panels[0].Handle, frame);
            if (dashVisible) Upload(dashboard, frame);
        }

        static void SetTexture(ulong handle, GpuScreens.Monitor m)
        {
            var t = new Texture_t { handle = m.Texture, eType = ETextureType.DirectX, eColorSpace = EColorSpace.Auto };
            OpenVR.Overlay.SetOverlayTexture(handle, ref t);
            // Les positions du laser sont exprimées en pixels de cette image.
            var scale = new HmdVector2_t { v0 = m.TexWidth, v1 = m.TexHeight };
            OpenVR.Overlay.SetOverlayMouseScale(handle, ref scale);
        }

        // ---------------------------------------------------------------- Disposition des écrans

        static readonly V3 Up = new V3(0, 1, 0);

        HmdMatrix34_t HeadPose()
        {
            var poses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
            OpenVR.System.GetDeviceToAbsoluteTrackingPose(ETrackingUniverseOrigin.TrackingUniverseStanding, 0, poses);
            return poses[OpenVR.k_unTrackedDeviceIndex_Hmd].mDeviceToAbsoluteTracking;
        }

        // Repère « devant moi » : à la position de la tête, tourné comme le regard mais toujours droit (axe Z vers l'arrière).
        HmdMatrix34_t HeadAnchor()
        {
            var m = HeadPose();
            var back = new V3(m.m2, 0, m.m10);
            if (back.Length < 0.001f) back = new V3(0, 0, 1);
            return Upright(back, Mat.Pos(m));
        }

        // Orientation sans roulis : l'écran peut s'incliner vers soi, mais ses bords restent horizontaux.
        static HmdMatrix34_t Upright(V3 z, V3 position)
        {
            z = z.Normalized;
            var x = V3.Cross(Up, z);
            x = x.Length < 0.05f ? new V3(1, 0, 0) : x.Normalized;
            return Mat.Make(x, V3.Cross(z, x), z, position);
        }

        void PlacePanel(Panel p)
        {
            p.World = Upright(Mat.Rotate(showAnchor, p.LocalZ), Mat.Apply(showAnchor, p.LocalPos));
            OpenVR.Overlay.SetOverlayWidthInMeters(p.Handle, p.Width);
            OpenVR.Overlay.SetOverlayTransformAbsolute(p.Handle, ETrackingUniverseOrigin.TrackingUniverseStanding, ref p.World);
        }

        // Par défaut : les écrans en arc autour de soi, dans l'ordre et à la hauteur du bureau Windows, le principal en face.
        void DefaultLayout()
        {
            if (panels.Count == 1 && panels[0].Mon == null)
            {
                panels[0].LocalPos = new V3(0, -0.1f, -DistanceMeters);
                panels[0].LocalZ = new V3(0, 0, 1);
                return;
            }
            long totalPx = 0;
            foreach (var p in panels) totalPx += p.Mon.Width;
            float k = Math.Min(MetersPerPixel, MaxArc * ArcRadius / Math.Max(1, totalPx));
            // L'arc est centré devant soi ; la hauteur suit celle de l'écran principal.
            var primary = PrimaryPanel();
            int minX = int.MaxValue, maxX = int.MinValue;
            foreach (var p in panels) { minX = Math.Min(minX, p.Mon.Left); maxX = Math.Max(maxX, p.Mon.Left + p.Mon.Width); }
            float pcx = (minX + maxX) / 2f, pcy = primary.Mon.Top + primary.Mon.Height / 2f;
            for (int i = 0; i < panels.Count; i++)
            {
                var p = panels[i];
                p.Width = k * p.Mon.Width;
                float angle = k * (p.Mon.Left + p.Mon.Width / 2f - pcx) / ArcRadius + ArcGap * (i - (panels.Count - 1) / 2f);
                float y = -0.1f - k * (p.Mon.Top + p.Mon.Height / 2f - pcy);
                p.LocalPos = new V3(ArcRadius * (float)Math.Sin(angle), y, -ArcRadius * (float)Math.Cos(angle));
                p.LocalZ = new V3(-(float)Math.Sin(angle), 0, (float)Math.Cos(angle));
            }
        }

        static string LayoutPath { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LunaQuest", "screens.txt"); } }

        // Remet les écrans en arc (appelable depuis LunaQuest) : la disposition enregistrée est oubliée.
        public static void ResetLayout() { try { File.Delete(LayoutPath); } catch { } }

        void LoadLayout()
        {
            try
            {
                if (!File.Exists(LayoutPath)) return;
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                foreach (string line in File.ReadAllLines(LayoutPath))
                {
                    var parts = line.Split('\t');
                    if (parts.Length != 8) continue;
                    var p = panels.Find(x => x.Key == parts[0]);
                    if (p == null) continue;
                    var n = new float[7];
                    for (int i = 0; i < 7; i++) n[i] = float.Parse(parts[i + 1], ci);
                    p.LocalPos = new V3(n[0], n[1], n[2]);
                    p.LocalZ = new V3(n[3], n[4], n[5]);
                    p.Width = Math.Max(0.3f, Math.Min(10f, n[6]));
                }
            }
            catch { }
        }

        void SaveLayout()
        {
            try
            {
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                var lines = new List<string>();
                foreach (var p in panels)
                    lines.Add(string.Join("\t", new[] { p.Key,
                        p.LocalPos.X.ToString("R", ci), p.LocalPos.Y.ToString("R", ci), p.LocalPos.Z.ToString("R", ci),
                        p.LocalZ.X.ToString("R", ci), p.LocalZ.Y.ToString("R", ci), p.LocalZ.Z.ToString("R", ci), p.Width.ToString("R", ci) }));
                Directory.CreateDirectory(Path.GetDirectoryName(LayoutPath));
                File.WriteAllLines(LayoutPath, lines);
            }
            catch { }
        }

        // ---------------------------------------------------------------- Attraper un écran

        void TryGrab(int hand)
        {
            if (hoverPanel == null || (DateTime.UtcNow - hoverAt).TotalMilliseconds > 250) return;
            var sys = OpenVR.System;
            uint left = sys.GetTrackedDeviceIndexForControllerRole(ETrackedControllerRole.LeftHand);
            uint right = sys.GetTrackedDeviceIndexForControllerRole(ETrackedControllerRole.RightHand);
            uint device = hand == 0 ? left : right;
            if (device == OpenVR.k_unTrackedDeviceIndexInvalid) return;
            // L'écran doit être visé par la main qui serre le grip.
            if ((hoverDevice == left || hoverDevice == right) && hoverDevice != device) return;
            HmdMatrix34_t controller;
            if (!ControllerPose(device, out controller)) return;
            grabbed = hoverPanel;
            grabHand = hand;
            grabOffset = Mat.Multiply(Mat.Inverse(controller), grabbed.World);
            if (cursor != 0) { OpenVR.Overlay.HideOverlay(cursor); cursorShown = false; }
        }

        bool ControllerPose(uint device, out HmdMatrix34_t pose)
        {
            var poses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
            OpenVR.System.GetDeviceToAbsoluteTrackingPose(ETrackingUniverseOrigin.TrackingUniverseStanding, 0, poses);
            pose = poses[device].mDeviceToAbsoluteTracking;
            return poses[device].bPoseIsValid;
        }

        // Le joystick de la main qui tient l'écran : haut/bas pour l'éloigner ou l'approcher, gauche/droite pour le rétrécir ou l'agrandir.
        void MoveGrab(float dt, V3 stick)
        {
            uint device = OpenVR.System.GetTrackedDeviceIndexForControllerRole(grabHand == 0 ? ETrackedControllerRole.LeftHand : ETrackedControllerRole.RightHand);
            HmdMatrix34_t controller;
            if (device == OpenVR.k_unTrackedDeviceIndexInvalid || !ControllerPose(device, out controller)) return;
            const float dead = 0.25f;
            if (Math.Abs(stick.Y) > dead)
            {
                var t = Mat.Pos(grabOffset);
                float length = t.Length;
                if (length > 0.01f)
                {
                    float wanted = Math.Max(0.25f, Math.Min(8f, length * (1 + stick.Y * 1.5f * dt)));
                    t = t * (wanted / length);
                    grabOffset.m3 = t.X; grabOffset.m7 = t.Y; grabOffset.m11 = t.Z;
                }
            }
            if (Math.Abs(stick.X) > dead)
            {
                grabbed.Width = Math.Max(0.3f, Math.Min(10f, grabbed.Width * (1 + stick.X * 1.2f * dt)));
                OpenVR.Overlay.SetOverlayWidthInMeters(grabbed.Handle, grabbed.Width);
            }
            var world = Mat.Multiply(controller, grabOffset);
            grabbed.World = Upright(Mat.AxisZ(world), Mat.Pos(world));
            OpenVR.Overlay.SetOverlayTransformAbsolute(grabbed.Handle, ETrackingUniverseOrigin.TrackingUniverseStanding, ref grabbed.World);
        }

        // Écran lâché : sa place est retenue par rapport à soi, pour les prochaines fois.
        void EndGrab()
        {
            var p = grabbed;
            grabbed = null;
            if (p == null) return;
            var inv = Mat.Inverse(showAnchor);
            p.LocalPos = Mat.Apply(inv, Mat.Pos(p.World));
            p.LocalZ = Mat.Rotate(inv, Mat.AxisZ(p.World));
            SaveLayout();
        }

        // Mode simple : capture de l'écran principal par le processeur.
        void Capture()
        {
            Rectangle src = PrimaryBounds();
            int w = Math.Min(src.Width, MaxWidth);
            int h = src.Height * w / src.Width;
            if (frame == null || frame.Width != w || frame.Height != h)
            {
                if (frame != null) frame.Dispose();
                frame = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            }
            using (var g = Graphics.FromImage(frame))
            {
                if (w == src.Width) g.CopyFromScreen(src.Location, Point.Empty, src.Size);
                else
                    using (var full = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb))
                    {
                        using (var fg = Graphics.FromImage(full)) fg.CopyFromScreen(src.Location, Point.Empty, src.Size);
                        g.InterpolationMode = InterpolationMode.Bilinear;
                        g.DrawImage(full, 0, 0, w, h);
                    }
                // Le curseur n'apparaît pas dans la capture : on le dessine nous-mêmes.
                POINT p;
                GetCursorPos(out p);
                float k = (float)w / src.Width;
                var c = new PointF((p.X - src.X) * k, (p.Y - src.Y) * k);
                using (var b = new SolidBrush(Color.White)) using (var pen = new Pen(Color.Black, 1.5f))
                {
                    var arrow = new[] { c, new PointF(c.X, c.Y + 22), new PointF(c.X + 6, c.Y + 16), new PointF(c.X + 11, c.Y + 26), new PointF(c.X + 15, c.Y + 24), new PointF(c.X + 10, c.Y + 15), new PointF(c.X + 17, c.Y + 15) };
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.FillPolygon(b, arrow);
                    g.DrawPolygon(pen, arrow);
                }
            }
        }

        // Envoie une image à SteamVR (qui attend du RGBA, alors que Windows fournit du BGRA).
        // keepAlpha : garde la transparence (coins arrondis des perfs et alertes).
        void Upload(ulong handle, Bitmap bmp, bool keepAlpha = false)
        {
            if (handle == 0 || bmp == null) return;
            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
            var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int size = bmp.Width * bmp.Height * 4;
                if (pixels == null || pixels.Length < size) pixels = new byte[size];
                for (int y = 0; y < bmp.Height; y++)
                    Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * bmp.Width * 4, bmp.Width * 4);
                for (int i = 0; i < size; i += 4)
                {
                    byte bl = pixels[i];
                    pixels[i] = pixels[i + 2];
                    pixels[i + 2] = bl;
                    if (!keepAlpha) pixels[i + 3] = 255;
                }
                var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
                try { OpenVR.Overlay.SetOverlayRaw(handle, pin.AddrOfPinnedObject(), (uint)bmp.Width, (uint)bmp.Height, 4); }
                finally { pin.Free(); }
                // Les positions du laser sont exprimées en pixels de cette image.
                var scale = new HmdVector2_t { v0 = bmp.Width, v1 = bmp.Height };
                OpenVR.Overlay.SetOverlayMouseScale(handle, ref scale);
            }
            finally { bmp.UnlockBits(data); }
        }
    }
}

namespace LunaQuest
{
    // Un appareil SteamVR relevé par le lien : identité, suivi, batterie et position (mètres, repère debout).
    class VrDevice
    {
        public uint Index;
        public ETrackedDeviceClass Class;
        public ETrackedControllerRole Role;
        public string Serial = "", System = "", Type = "", ControllerType = "";
        public bool Connected, Tracking, Charging;
        public float Battery = -1;
        public float X, Y, Z, ForwardX, ForwardZ;

        public bool IsVirtualTracker { get { return System.StartsWith("ALVR", StringComparison.OrdinalIgnoreCase) && Class == ETrackedDeviceClass.GenericTracker; } }

        static readonly Dictionary<string, string> Joints = new Dictionary<string, string>
        {
            { "chest", "Torse" }, { "waist", "Hanches" }, { "left_elbow", "Coude gauche" }, { "right_elbow", "Coude droit" },
            { "left_knee", "Genou gauche" }, { "right_knee", "Genou droit" }, { "left_foot", "Pied gauche" }, { "right_foot", "Pied droit" }
        };

        public string Label
        {
            get
            {
                switch (Class)
                {
                    case ETrackedDeviceClass.HMD: return "Casque";
                    case ETrackedDeviceClass.Controller:
                        return Role == ETrackedControllerRole.LeftHand ? "Manette gauche" : Role == ETrackedControllerRole.RightHand ? "Manette droite" : "Manette";
                    case ETrackedDeviceClass.TrackingReference: return "Base " + Serial;
                    case ETrackedDeviceClass.GenericTracker:
                        if (IsVirtualTracker)
                        {
                            string joint = Type.Substring(Type.LastIndexOf('/') + 1);
                            string name;
                            return (Joints.TryGetValue(joint, out name) ? name : joint) + " (virtuel)";
                        }
                        return "Tracker " + Serial;
                    default: return Serial;
                }
            }
        }
    }
}

namespace LunaQuest
{
    // Petit vecteur 3D (mètres), pour placer les écrans.
    struct V3
    {
        public float X, Y, Z;
        public V3(float x, float y, float z) { X = x; Y = y; Z = z; }
        public static V3 operator +(V3 a, V3 b) { return new V3(a.X + b.X, a.Y + b.Y, a.Z + b.Z); }
        public static V3 operator -(V3 a, V3 b) { return new V3(a.X - b.X, a.Y - b.Y, a.Z - b.Z); }
        public static V3 operator *(V3 a, float k) { return new V3(a.X * k, a.Y * k, a.Z * k); }
        public static float Dot(V3 a, V3 b) { return a.X * b.X + a.Y * b.Y + a.Z * b.Z; }
        public static V3 Cross(V3 a, V3 b) { return new V3(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X); }
        public float Length { get { return (float)Math.Sqrt(Dot(this, this)); } }
        public V3 Normalized { get { float l = Length; return l < 1e-6f ? new V3(0, 0, 1) : this * (1 / l); } }
    }

    // Matrices de position SteamVR (rotation 3×3 + translation) : colonnes = axes X, Y, Z et position.
    static class Mat
    {
        public static V3 Pos(Valve.VR.HmdMatrix34_t m) { return new V3(m.m3, m.m7, m.m11); }
        public static V3 AxisX(Valve.VR.HmdMatrix34_t m) { return new V3(m.m0, m.m4, m.m8); }
        public static V3 AxisY(Valve.VR.HmdMatrix34_t m) { return new V3(m.m1, m.m5, m.m9); }
        public static V3 AxisZ(Valve.VR.HmdMatrix34_t m) { return new V3(m.m2, m.m6, m.m10); }

        public static Valve.VR.HmdMatrix34_t Make(V3 x, V3 y, V3 z, V3 p)
        {
            return new Valve.VR.HmdMatrix34_t
            {
                m0 = x.X, m1 = y.X, m2 = z.X, m3 = p.X,
                m4 = x.Y, m5 = y.Y, m6 = z.Y, m7 = p.Y,
                m8 = x.Z, m9 = y.Z, m10 = z.Z, m11 = p.Z
            };
        }

        public static V3 Rotate(Valve.VR.HmdMatrix34_t m, V3 v) { return AxisX(m) * v.X + AxisY(m) * v.Y + AxisZ(m) * v.Z; }
        public static V3 Apply(Valve.VR.HmdMatrix34_t m, V3 v) { return Rotate(m, v) + Pos(m); }

        public static Valve.VR.HmdMatrix34_t Multiply(Valve.VR.HmdMatrix34_t a, Valve.VR.HmdMatrix34_t b)
        {
            return Make(Rotate(a, AxisX(b)), Rotate(a, AxisY(b)), Rotate(a, AxisZ(b)), Apply(a, Pos(b)));
        }

        // Inverse d'une position rigide : rotation transposée, translation ramenée.
        public static Valve.VR.HmdMatrix34_t Inverse(Valve.VR.HmdMatrix34_t m)
        {
            V3 x = AxisX(m), y = AxisY(m), z = AxisZ(m), p = Pos(m);
            var rx = new V3(x.X, y.X, z.X);
            var ry = new V3(x.Y, y.Y, z.Y);
            var rz = new V3(x.Z, y.Z, z.Z);
            var t = new V3(-V3.Dot(x, p), -V3.Dot(y, p), -V3.Dot(z, p));
            return Make(rx, ry, rz, t);
        }
    }
}
