using System.Collections.Generic;
using System.IO;
using System.Linq;
using Components;
using Components.RawComponents;
using Systems.GameStateSystems.InputHandle;
using Unity.Entities;
using UnityEngine;
using Utility.EnumsStorage;

namespace DinoCoop
{
    // Single-PC test: create BepInEx\config\dinocoop-selftest.txt with lines "save=<name>", "ticks=<n>", "label=<x>".
    // Loads the save, runs lockstep against a scripted partner, logs the desync hashes and quits.
    // Two runs from the same save must log identical hashes, otherwise the simulation isn't deterministic.
    // "warm=<seconds>" first plays that long without co-op and then reloads, like a real host; without it the run
    // is like a partner joining from the menu. "detail=<n>" hashes every component type during n ticks from "detailfrom=<tick>" (0).
    // "rows=<Type>,<Type>" also lists the raw values of those components.
    // "noise=1" moves the camera and the cursor around and keeps creating and destroying entities only this PC has, like its panels do, and saves once. "fast=1" runs unthrottled.
    // "army=1": both players send all troops somewhere every 600 ticks. "me=0" sees the same game as the host (1: as the partner).
    // "drift=1" pretends the partner's entity numbers are off now and then. "numbers=1" lists which system creates which entities.
    // "rate=<n>" sets the ticks per second. "speed=1" plays at the game's top speed and the partner does nothing else.
    // "trace=<n>" logs which components each system changed in the first n frames after the save's units appear.
    // "link=host" and "link=partner" in two copies of the game on one PC: a real session over a local socket, "linkdelay=<ms>" one way.
    // "rounds=2" for the host: the partner quits and joins again with a fresh game.
    // "breakat=<tick>" (in both) hurts a unit on the partner's side only: the games must notice and reload. "shots=<folder>" clicks through the window and takes pictures.
    // "profile=1" logs what each system costs. "vanilla=1" never starts co-op: how fast is the game without it.
    public static class SelfTest
    {
        static string _save, _label = "run", _out;
        static int _ticks = 900;
        static bool _loading;
        static float _warm, _warmUntil;
        static int _detail, _detailFrom;
        static readonly HashSet<string> _rows = new HashSet<string>();
        static bool _profile;
        static int _trace;
        public static int Me = 1;
        static bool _noise, _fast, _drift, _army, _vanilla;
        static int _vanillaFrom;
        public static System.Text.StringBuilder Numbers;
        static int _rate = 60, _speed;
        static readonly System.Random _dice = new System.Random();
        static readonly List<Entity> _local = new List<Entity>();
        static readonly System.Diagnostics.Stopwatch _clock = new System.Diagnostics.Stopwatch();
        static readonly Dictionary<System.Type, long> _cost = new Dictionary<System.Type, long>();

        static string ConfigPath => Path.Combine(BepInEx.Paths.ConfigPath, "dinocoop-selftest.txt");

        public static bool Enabled => _out != null;

        static string _link, _shots;
        static int _linkDelay, _breakAt, _rounds = 1;
        static bool _touring, _menuToured, _gameToured;
        static float _startAt = -1, _overSince = -1;
        static uint _firstSeed;

        static void Check(bool ok, string what) => Log((ok ? "ok: " : "FAILED: ") + what);

        // Uses the window like a player would.
        static System.Collections.IEnumerator Tour(string where)
        {
            _touring = true;
            var pause = new WaitForSecondsRealtime(0.6f);
            void Shot(string name) => ScreenCapture.CaptureScreenshot(Path.Combine(_shots, $"{_label}-{where}-{name}.png"));
            if (where == "ingame") Ui.Denied(Right.Time);
            if (where == "ingame") LookAtTown(Session.World.EntityManager); // the save may look at the edge of the map
            yield return pause;
            Shot("plain");
            yield return pause;
            if (where == "menu") Check(Ui.Click("menu") && Ui.Open, "the menu entry opens the window");
            else
            {
                UI.MainMenuScripts.MainMenu.Instance.ShowAsInitialState();
                yield return pause;
                Shot("pausemenu");
                yield return pause;
                Check(Ui.Click("menu") && Ui.Open, "the pause menu entry opens the window");
            }
            yield return pause;
            Shot("game");
            yield return pause;
            Check(Ui.Click("Window/Tabs/Partner may"), "permissions tab");
            yield return pause;
            var rights = Settings.Rights;
            bool mayChange = Net.IsHost || !Net.Ready;
            Check(Ui.Click("Window/Page Partner may/Build/Next") && Settings.Rights == (mayChange ? rights ^ Right.Build : rights), "permission " + (mayChange ? "changes" : "is the host's"));
            Ui.Point("Window/Page Partner may/Build");
            yield return pause;
            Shot("rights");
            yield return pause;
            Ui.Click("Window/Page Partner may/Build/Previous");
            Check(Settings.Rights == rights, "permission back");
            Check(Ui.Click("Window/Tabs/Settings"), "settings tab");
            yield return pause;
            int rate = Settings.Rate.Value;
            Check(Ui.Click("Window/Page Settings/Ticks per second/Previous") && Settings.Rate.Value != rate, "rate changes");
            Check(Ui.Click("Window/Page Settings/Ticks per second/Next") && Settings.Rate.Value == rate, "rate back");
            Check(Ui.Click("Window/Page Settings/Window size/Next") && Settings.Scale.Value == 110, "window grows");
            yield return pause;
            Shot("settings");
            yield return pause;
            Check(Ui.Click("Window/Page Settings/Window size/Previous") && Settings.Scale.Value == 100, "window shrinks");
            Ui.Click("Window/Tabs/Game");
            yield return pause;
            Check(Ui.Click("Window/Close") && !Ui.Open, "close button");
            if (where == "ingame") UI.MainMenuScripts.MainMenu.Instance.Hide();
            _touring = false;
        }

        // A test session between two games: what their players do.
        static void LinkUpdate()
        {
            float now = Time.realtimeSinceStartup;
            if (Session.Active && _firstSeed == 0) _firstSeed = Session.Seed;
            if (_firstSeed != 0 && !Session.Active && !Session.Armed && !Transfer.Busy)
            {
                if (_overSince < 0) _overSince = now;
                if (now - _overSince < 5f) return;
                if (--_rounds > 0) { Log($"over: {Session.Message}, waiting for the partner to come back"); _firstSeed = 0; _overSince = _startAt = -1; return; }
                Log($"DONE over: {Session.Message}, still in game {Session.InGame()}");
                Quit();
            }
            if (_link != "host" || Session.Active || Session.Armed || Transfer.Busy || _firstSeed != 0 || !Session.InGame() || Session.CanHost() != null) return;
            if (_startAt < 0) _startAt = now + 5f;
            if (now > _startAt - 1f) Ui.Show(true);
            if (now < _startAt) return;
            _startAt = now + 30f;
            Check(Ui.Click("Window/Page Game/Start co-op") && Transfer.Busy, $"start button, ping {Net.Ping}");
            Ui.Show(false);
        }

        // The two players of a test session.
        public static void LinkScript(EntityManager em, int tick, TickInput mine)
        {
            mine.Cmds.Clear(); // not what somebody does with the mouse meanwhile
            TickInput t;
            if (Net.IsHost) t = PartnerInput(tick, 0);
            else
            {
                ExtraInput(tick, t = new TickInput());
                if (tick == 700) t.Cmds.Add(new Cmd { Type = (int)SystemCommandType.TimeControl, Param = (int)TimeScaleTaskType.ThirdSpeed }); // not allowed
            }
            if (Net.IsHost && tick == 850) Settings.Toggle(Right.Army); // the partner's order at 1010 comes too late
            mine.Cmds.AddRange(t.Cmds);
            if (t.Cmds.Count > 0) mine.Snap.groundPosition = t.Snap.groundPosition;
            if (Net.IsHost || tick != _breakAt || _breakAt == 0 || Session.Seed != _firstSeed) return;
            using (var q = em.CreateEntityQuery(ComponentType.ReadWrite<Health>(), ComponentType.ReadOnly<UnitSearchFilterState>()))
            using (var es = q.ToEntityArray(Unity.Collections.Allocator.Temp))
            {
                var h = em.GetComponentData<Health>(es[0]);
                h.currentHealth -= 1;
                em.SetComponentData(es[0], h);
                Log($"tick {tick} one unit hurt on this side only");
            }
        }

        static void Quit()
        {
            if (Link.On) Transfer.DeleteSave();
            File.Delete(ConfigPath);
            Application.Quit();
        }

        public static void Init()
        {
            if (!File.Exists(ConfigPath)) return;
            foreach (var line in File.ReadAllLines(ConfigPath))
            {
                var kv = line.Split(new[] { '=' }, 2);
                if (kv.Length != 2) continue;
                switch (kv[0].Trim())
                {
                    case "save": _save = kv[1].Trim(); break;
                    case "ticks": int.TryParse(kv[1], out _ticks); break;
                    case "warm": float.TryParse(kv[1], out _warm); break;
                    case "detail": int.TryParse(kv[1], out _detail); break;
                    case "rows": _rows.UnionWith(kv[1].Trim().Split(',')); break;
                    case "rate": int.TryParse(kv[1], out _rate); break;
                    case "speed": int.TryParse(kv[1], out _speed); break;
                    case "detailfrom": int.TryParse(kv[1], out _detailFrom); break;
                    case "numbers": Numbers = new System.Text.StringBuilder(); break;
                    case "me": Me = int.Parse(kv[1]); break;
                    case "army": _army = kv[1].Trim() == "1"; break;
                    case "drift": _drift = kv[1].Trim() == "1"; break;
                    case "noise": _noise = kv[1].Trim() == "1"; break;
                    case "vanilla": _vanilla = kv[1].Trim() == "1"; break;
                    case "fast": _fast = kv[1].Trim() == "1"; break;
                    case "trace": int.TryParse(kv[1], out _trace); break;
                    case "profile": _profile = kv[1].Trim() == "1"; break;
                    case "link": _link = kv[1].Trim(); break;
                    case "linkdelay": int.TryParse(kv[1], out _linkDelay); break;
                    case "rounds": int.TryParse(kv[1], out _rounds); break;
                    case "breakat": int.TryParse(kv[1], out _breakAt); break;
                    case "shots": _shots = kv[1].Trim(); break;
                    case "label": _label = kv[1].Trim(); break;
                }
            }
            foreach (var ext in new[] { ".detail", ".rows", ".trace", ".arch" }) File.Delete(Path.Combine(BepInEx.Paths.BepInExRootPath, $"dinocoop-selftest-{_label}.log" + ext));
            _out = Path.Combine(BepInEx.Paths.BepInExRootPath, $"dinocoop-selftest-{_label}.log");
            File.WriteAllText(_out, $"selftest save={_save} ticks={_ticks}\n");
            if (_trace > 0) new HarmonyLib.Harmony("lollo.dino.coop.trace").Patch(HarmonyLib.AccessTools.Method(typeof(SystemBase), "Update"),
                postfix: new HarmonyLib.HarmonyMethod(typeof(SelfTest), nameof(TraceSystem)));
            Application.runInBackground = true; // keep ticking if the window loses focus
            Settings.AutoResync.ConfigFile.SaveOnConfigSet = false; // what is tried here is not the player's choice
            if (_breakAt > 0) Settings.AutoResync.Value = true;
            if (_link != null) Link.Start(_link == "host", _linkDelay);
            else Session.Loopback = true;
            Check(Session.DelayFor(0, 30, 60) == 4 && Session.DelayFor(0, 200, 60) == 9 && Session.DelayFor(100, 200, 60) == 6 && Session.DelayFor(0, -1, 20) == 3, "input delay");
            Check(Settings.Allowed((int)SystemCommandType.UnitMove, Right.Army) && !Settings.Allowed((int)SystemCommandType.UnitMove, Right.All & ~Right.Army)
                && Settings.Allowed((int)SystemCommandType.DeselectAll, Right.None) && Settings.Allowed((int)SystemCommandType.UnitTotalSelect, Right.None), "permissions");
            if (Session.Pace(6, 60) != 57 || Session.Pace(2, 60) != 60 || Session.Pace(-6, 60) != 60) Log("FAILED: pace");
        }

        public static void Log(string s)
        {
            Plugin.Log.LogInfo("[selftest] " + s);
            File.AppendAllText(_out, s + "\n");
        }

        public static void Update()
        {
            if (!Enabled) return;
            // wait for the main menu (profile loaded) before asking for the save
            if (_link != null) LinkUpdate();
            if (_shots != null && !_menuToured && Time.realtimeSinceStartup > 20f) { _menuToured = true; Runner.Instance.StartCoroutine(Tour("menu")); }
            if (_shots != null && !_gameToured && Session.Active && Session.Tick > 120) { _gameToured = true; Runner.Instance.StartCoroutine(Tour("ingame")); }
            if (!_loading && !_touring && _link != "partner" && Time.realtimeSinceStartup > 20f && Session.World != null)
            {
                _loading = true;
                Log("loading " + _save);
                if (_warm <= 0 && !_vanilla && _link == null) Session.Arm(Start);
                Load(true);
            }
            if (_vanilla && Session.InGame())
            {
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = -1;
                if (_vanillaFrom == 0) _vanillaFrom = Time.frameCount + 200;
                if (_shots != null && Time.frameCount == _vanillaFrom + _ticks / 2) ScreenCapture.CaptureScreenshot(Path.Combine(_shots, _label + "-vanilla.png"));
                if (Time.frameCount == _vanillaFrom) { _clock.Start(); if (_profile) StartProfile(); }
                if (Time.frameCount == _vanillaFrom + _ticks)
                {
                    Log($"DONE vanilla {_clock.Elapsed.TotalMilliseconds / _ticks:F3} ms/frame");
                    LogCosts(_ticks);
                    Quit();
                }
                return;
            }
            if (_warm > 0 && Session.InGame())
            {
                if (_warmUntil == 0) _warmUntil = Time.realtimeSinceStartup + _warm;
                else if (Time.realtimeSinceStartup > _warmUntil)
                {
                    _warm = 0;
                    Log("warmed up, reloading");
                    Session.Arm(Start);
                    Load(false);
                }
            }
            if (Session.Active && !_clock.IsRunning)
            {
                _clock.Start();
                if (_shots == null) CheckCamera(Session.MainCamera(Session.World.EntityManager));
                if (_profile) StartProfile();
            }
            if (_fast && Session.Active) Application.targetFrameRate = -1;
            if (_noise && Session.Active)
            {
                var em = Session.World.EntityManager;
                LookAround(em);
                if (!_saved && Session.Tick >= 700) // like an autosave, which each PC does at its own time
                {
                    _saved = true;
                    em.SetComponentData(em.CreateEntity(typeof(SaveRequest)), new SaveRequest { SaveName = TestSave, IsAutoSave = true });
                }
                for (int n = _dice.Next(6); n > 0; n--) _local.Add(em.CreateEntity());
                while (_local.Count > 40 || _local.Count > 0 && _dice.Next(3) == 0)
                {
                    int i = _dice.Next(_local.Count);
                    em.DestroyEntity(_local[i]);
                    _local.RemoveAt(i);
                }
            }
            if (Session.Active && Session.Tick >= _ticks && !_touring && (_breakAt == 0 || Session.Seed != _firstSeed))
            {
                Log($"DONE tick={Session.Tick} desync={Session.Desync ?? "none"} real {_clock.Elapsed.TotalSeconds:F1}s job threads {Determinism.UsedThreads:X} jobs/tick {Jobs.Inline / Session.Tick} inline {Jobs.Parallel / Session.Tick} parallel");
                if (_profile) File.WriteAllLines(_out + ".jobs", Jobs.OrderFreeNames);
                LogCosts(Session.Tick);
                if (Numbers != null) File.WriteAllText(_out + ".numbers", Numbers.ToString());
                if (_damagedBars != null) View.Settings(Session.World.EntityManager).alwaysEnableDamagedBars = _damagedBars.Value;
                if (_saved)
                {
                    var f = new FileInfo(UI.Profiles.CurrentProfilePath + TestSave);
                    Log($"{(f.Exists && f.Length > 0 ? "ok" : "FAILED")}: saved alone while playing");
                    f.Delete();
                    File.Delete(f.FullName + ".dat");
                }
                Quit();
            }
        }

        // A partner with a bigger screen: box selection must see their pixels here, and this PC's camera must come back.
        static void CheckCamera(Camera cam)
        {
            int w = cam.pixelWidth, h = cam.pixelHeight, bigW = Screen.width + 640, bigH = Screen.height + 360;
            var before = cam.projectionMatrix;
            var rect = cam.rect;
            cam.pixelRect = new Rect(0, 0, bigW, bigH);
            string plain = $"{cam.pixelWidth}x{cam.pixelHeight}"; // what 1.0.0 got
            cam.rect = rect;
            var old = SelectionCameraPatch.Use(cam, new CamSnap { Pos = cam.transform.position, Rot = cam.transform.rotation, Fov = cam.fieldOfView, Aspect = (float)bigW / bigH, W = bigW, H = bigH });
            bool used = cam.pixelWidth == bigW && cam.pixelHeight == bigH;
            string got = $"{cam.pixelWidth}x{cam.pixelHeight}";
            SelectionCameraPatch.Restore(old);
            bool back = cam.pixelWidth == w && cam.pixelHeight == h && cam.projectionMatrix == before;
            Log($"{(used && back ? "ok" : "FAILED")}: partner camera {bigW}x{bigH} on {w}x{h}: got {got}, pixelRect alone {plain}, restored {back}");
        }

        const string TestSave = "DinoCoopSelfTest";
        static bool _saved;
        static bool? _damagedBars; // the real option, put back at the end

        static void LookAtTown(EntityManager em)
        {
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<BuildingBase>(), ComponentType.ReadOnly<Selectable>(), ComponentType.ReadOnly<Unity.Transforms.Translation>(), ComponentType.ReadOnly<Health>(), ComponentType.Exclude<Enemy>()))
            using (var at = q.ToComponentDataArray<Unity.Transforms.Translation>(Unity.Collections.Allocator.Temp))
                if (at.Length > 0)
                    em.SetComponentData(em.CreateEntity(typeof(Components.Commands.CameraInstantMoveToPositionCommandData)),
                        new Components.Commands.CameraInstantMoveToPositionCommandData { position = at[at.Length / 2].Value });
        }

        // This PC's player looks elsewhere and points at things.
        static void LookAround(EntityManager em)
        {
            if (Session.Tick < 30) return;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<Components.Selectable>(), ComponentType.ReadOnly<Unity.Transforms.Translation>(), ComponentType.ReadOnly<Components.Health>()))
            using (var es = q.ToEntityArray(Unity.Collections.Allocator.Temp))
            {
                if (es.Length == 0) return;
                var mine = View.Settings(em);
                if (_damagedBars == null) _damagedBars = mine.alwaysEnableDamagedBars;
                if (_dice.Next(50) == 0) mine.alwaysEnableDamagedBars = !mine.alwaysEnableDamagedBars;
                if (_dice.Next(50) == 0) View.BarKey(em, _dice.Next(2));
                var e = es[_dice.Next(es.Length)];
                if (_dice.Next(30) == 0)
                    em.SetComponentData(em.CreateEntity(typeof(Components.Commands.CameraInstantMoveToPositionCommandData)),
                        new Components.Commands.CameraInstantMoveToPositionCommandData { position = em.GetComponentData<Unity.Transforms.Translation>(e).Value });
                var ecb = new EntityCommandBuffer(Unity.Collections.Allocator.TempJob);
                Systems.InputSystems.PlayerInputSystem.UpdateWeakSelectionJob.Run(em.World.GetExistingSystem<Systems.InputSystems.PlayerInputSystem>(), e, ecb);
                ecb.Playback(em);
                ecb.Dispose();
            }
        }

        static GameStart Start => new GameStart { Seed = 12345u, Rate = _rate, Delay = Session.DelayFor(100, 0, _rate), Rights = Right.All };

        static void Load(bool fromMenu)
        {
            var em = Session.World.EntityManager;
            em.SetComponentData(em.CreateEntity(typeof(LoadRequest)), new LoadRequest { NameToLoad = _save, FromMenu = fromMenu });
        }

        public static void Detail(EntityManager em, int tick)
        {
            if (tick < _detailFrom || tick >= _detailFrom + _detail) return;
            var sb = new System.Text.StringBuilder();
            var rows = new System.Text.StringBuilder();
            Determinism.Dump(em, tick, sb, _rows, rows);
            if (rows.Length > 0) File.AppendAllText(_out + ".rows", rows.ToString());
            File.AppendAllText(_out + ".detail", sb.ToString());
        }

        static int _traceFrame, _traceFrames;
        static Dictionary<string, string> _last = new Dictionary<string, string>();

        static void TraceSystem(SystemBase __instance)
        {
            if (_traceFrames > _trace || !(Session.Armed && Session.Loading || Session.Active) || __instance.World != Session.World) return;
            var em = __instance.EntityManager;
            if (_traceFrames == 0)
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<Health>(), ComponentType.ReadOnly<UnitSearchFilterState>()))
                    if (q.CalculateEntityCount() < 50) return;
            if (Time.frameCount != _traceFrame) { _traceFrame = Time.frameCount; if (++_traceFrames > _trace) return; }
            em.CompleteAllJobs();
            var sb = new System.Text.StringBuilder();
            if (__instance is Systems.GameWorldLoaderSystem)
            {
                Determinism.Composition(em, _traceFrames.ToString(), sb);
                File.AppendAllText(_out + ".arch", sb.ToString());
                sb.Clear();
            }
            Determinism.Dump(em, _traceFrames, sb, new HashSet<string>(), null);
            sb.Append("0 =unit-chunks 0 ").Append(Determinism.Chunks(em, ComponentType.ReadOnly<Unity.Transforms.Translation>(), ComponentType.ReadOnly<Health>()).Replace(' ', ',')).Append('\n');
            sb.Append("0 =obstacle-chunks 0 ").Append(Determinism.Chunks(em, ComponentType.ReadOnly<NavigationObstacleBase>(), ComponentType.ReadOnly<Unity.Transforms.LocalToWorld>()).Replace(' ', ',')).Append('\n');
            var now = new Dictionary<string, string>();
            var log = new System.Text.StringBuilder();
            foreach (var line in sb.ToString().Split('\n'))
            {
                int a = line.IndexOf(' '), b = line.LastIndexOf(' ');
                if (b <= a) continue;
                b = line.LastIndexOf(' ', b - 1);
                string k = line.Substring(a + 1, b - a - 1), v = line.Substring(b + 1);
                now[k] = v;
                if (!_last.TryGetValue(k, out var old) || old != v)
                    log.Append(_traceFrames).Append('|').Append(__instance.GetType().Name).Append('|').Append(k).Append('|').Append(v).Append('\n');
            }
            _last = now;
            File.AppendAllText(_out + ".trace", $"{_traceFrames}|{__instance.GetType().Name}|ran|{(Session.Active ? "active" : "armed")}\n" + log);
        }

        static void StartProfile()
        {
            var h = new HarmonyLib.Harmony("lollo.dino.coop.profile");
            foreach (var t in new[] { typeof(SystemBase), typeof(ComponentSystem) })
                h.Patch(HarmonyLib.AccessTools.Method(t, "Update"), new HarmonyLib.HarmonyMethod(typeof(SelfTest), nameof(CostBegin)),
                    new HarmonyLib.HarmonyMethod(typeof(SelfTest), nameof(CostEnd)));
        }

        public static long Overhead; // the mod's own work around every system

        static void LogCosts(int ticks)
        {
            if (!_profile) return;
            double ms = 1000.0 / System.Diagnostics.Stopwatch.Frequency / ticks;
            Log($"cost {Overhead * ms:F3} ms/tick (mod overhead around systems)");
            foreach (var kv in _cost.OrderByDescending(k => k.Value).Take(45)) Log($"cost {kv.Value * ms:F3} ms/tick {kv.Key.Name}");
        }

        static void CostBegin(out long __state) => __state = System.Diagnostics.Stopwatch.GetTimestamp();

        static void CostEnd(ComponentSystemBase __instance, long __state)
        {
            _cost.TryGetValue(__instance.GetType(), out long sum);
            _cost[__instance.GetType()] = sum + System.Diagnostics.Stopwatch.GetTimestamp() - __state;
        }

        // The scripted partner: speeds the game up and back down through the replicated command path,
        // and picks up a building and drags its ghost around (ticks 100-200) while this PC stays idle.
        // Player 1's own orders, between player 0's.
        public static void ExtraInput(int tick, TickInput t)
        {
            if (!_army || tick < 60) return;
            int type = tick % 600 == 300 ? (int)SystemCommandType.DeselectAll : tick % 600 == 400 ? (int)SystemCommandType.UnitTotalSelect : tick % 600 == 410 ? (int)SystemCommandType.UnitMove : -1;
            if (type < 0) return;
            t.Cmds.Add(new Cmd { Type = type });
            if (type == (int)SystemCommandType.UnitMove) t.Snap.groundPosition = new Unity.Mathematics.float2(0, tick / 600 % 4 * 30 - 45);
        }

        public static TickInput PartnerInput(int tick, int nextNumber)
        {
            var t = new TickInput { NextNumber = nextNumber + (_drift && tick % 1000 == 500 ? 1 : 0) };
            if (_speed > 0 && tick == 20) t.Cmds.Add(new Cmd { Type = (int)SystemCommandType.TimeControl, Param = (int)TimeScaleTaskType.ThirdSpeed });
            if (_army && tick >= 60 && tick % 600 == 0) t.Cmds.Add(new Cmd { Type = (int)SystemCommandType.UnitTotalSelect });
            if (_army && tick >= 60 && tick % 600 == 10)
            {
                int n = tick / 600;
                t.Snap.groundPosition = new Unity.Mathematics.float2(n % 3 * 60 - 60, n % 5 * 40 - 80);
                t.Cmds.Add(new Cmd { Type = (int)SystemCommandType.UnitMoveAttack });
                Log($"tick {tick} army order to {t.Snap.groundPosition}, selected {Select.Count(0)} / {Select.Count(1)}");
            }
            if (_speed > 0) return t;
            if (tick == 300) t.Cmds.Add(new Cmd { Type = (int)SystemCommandType.TimeControl, Param = (int)TimeScaleTaskType.SecondSpeed });
            if (tick == 600) t.Cmds.Add(new Cmd { Type = (int)SystemCommandType.TimeControl, Param = (int)TimeScaleTaskType.FirstSpeed });
            if (tick == 100 && (_building = PickBuilding()) >= 0)
                t.Cmds.Add(new Cmd { Type = (int)SystemCommandType.ConstructionSelectBuilding, Param = _building });
            if (_building >= 0 && tick > 100 && tick <= 200 && tick % 10 == 0)
            {
                t.Snap.groundPosition = new Unity.Mathematics.float2(tick - 150, 20);
                t.Cmds.Add(new Cmd { Type = (int)SystemCommandType.ConstructionMove });
            }
            if (tick == 150 || tick == 210) Log($"tick {tick} ghosts mine {Build.OwnedCount(Session.Me)} partner {Build.OwnedCount(1 - Session.Me)}");
            return t;
        }

        static int _building = -1;

        // a plain building: not a farm, wall, trap or placement-restricted one
        static int PickBuilding()
        {
            var em = Session.World.EntityManager;
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<Components.SingletonComponents.PrefabsMapSingleton>());
            var map = em.GetComponentObject<Components.SingletonComponents.PrefabsMapSingleton>(q.GetSingletonEntity()).prefabsMap;
            using (var keys = map.GetKeyArray(Unity.Collections.Allocator.Temp))
            {
                var sorted = keys.ToArray();
                System.Array.Sort(sorted);
                foreach (int k in sorted)
                {
                    var e = map[k];
                    if (em.HasComponent<BuildingBase>(e) && em.HasComponent<PriceBase>(e) && !em.HasComponent<Farm>(e) &&
                        !em.HasComponent<SectionBuilding>(e) && !em.HasComponent<TrapTag>(e) && !em.HasComponent<WallMerge>(e) &&
                        !em.GetComponentData<BuildingBase>(e).value.Value.HasPlacementRestriction)
                    {
                        Log("partner builds object " + k);
                        return k;
                    }
                }
            }
            Log("no plain building found");
            return -1;
        }
    }
}
