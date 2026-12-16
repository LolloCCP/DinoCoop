using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Components;
using Components.SingletonComponents;
using Systems.InputSystems;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using Utility.EnumsStorage;

namespace DinoCoop
{
    public struct Cmd { public int Type, Param; }

    // Entity reference that survives the trip to the other PC (Entity indices diverge between peers).
    public struct Target { public byte Kind; public int Id; public float3 Pos; } // 0 none, 1 coop id, 2 exact position

    // What both PCs must agree on before the first tick.
    public struct GameStart { public uint Seed; public int Rate, Delay; public Right Rights; }

    public struct CamSnap
    {
        public bool Valid;
        public Vector3 Pos;
        public Quaternion Rot;
        public float Fov, Aspect;
        public int W, H;
    }

    public sealed class TickInput
    {
        public readonly List<Cmd> Cmds = new List<Cmd>();
        public PlayerInputState Snap;
        public Target Ray;
        public CamSnap Cam;
        public int NextNumber;
        public int Ahead; // how many ticks the sender was in front of the last one it had heard of
    }

    // Frame-locked deterministic lockstep: frame k runs only once both players' inputs for tick k are known.
    // Local commands are scheduled Delay ticks ahead so the network round trip is hidden.
    public static class Session
    {
        public static int Delay = 6; // ticks from an order to its execution
        public static Right Rights;  // what the partner may do; changes on the same tick on both PCs
        public const int HashEvery = 30;
        public static int TickRate = 60;
        public static bool Active;
        public static bool Loopback; // self-test: a scripted partner instead of the network
        public static int Tick;
        public static uint Seed;
        public static string Desync;
        public static float DesyncAt;
        public static string Message = "";
        public static float WaitingSince = -1;
        static bool _stallLogged;

        public static PlayerInputState LocalInput; // this PC's real mouse/keyboard
        public static PlayerInputState Shared;     // the input every sim system sees, identical on both PCs
        public static CamSnap SharedCam;
        public static bool CamOverride;            // true on ticks that execute a command batch
        public static bool FrameRuns;

        public static int Me; // set in Arm: cleaning up after co-op still needs it when the lobby is already gone
        static int _activePlayer;
        public static int ActivePlayer => _activePlayer; // whose commands and input the sim used last
        static readonly Dictionary<int, TickInput>[] _in = { new Dictionary<int, TickInput>(), new Dictionary<int, TickInput>() };
        static readonly Queue<TickInput>[] _queue = { new Queue<TickInput>(), new Queue<TickInput>() };
        static readonly Dictionary<int, ulong>[] _hashes = { new Dictionary<int, ulong>(), new Dictionary<int, ulong>() };
        static int _savedFrameRate, _savedVSync;
        static EntityQuery _timeQuery, _runningQuery;

        public static World World => World.DefaultGameObjectInjectionWorld;

        // ---------- start / stop ----------

        public static bool InGame()
        {
            var w = World;
            if (w == null) return false;
            if (_runningQuery == default) _runningQuery = w.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<GameRunningSingleton>());
            return !_runningQuery.IsEmptyIgnoreFilter;
        }

        public static string CanHost()
        {
            if (!Net.IsHost) return "Only the host starts the game";
            if (!Net.Ready) return "No partner in the lobby yet";
            if (Proto.PeerVersion == null) return "Waiting for the partner's mod version";
            if (Proto.PeerVersion != Plugin.Version + " / game " + Application.version) return "Both players need the same mod and game version";
            if (!InGame()) return "Start or load a mission first";
            return null;
        }

        // A shared save is loading: run with frozen time, constant RNG and no player input until the
        // loaded game's first frame, then start lockstep there. Both PCs therefore start identically.
        public static bool Armed;
        public static float ArmedSince;

        // Same starting point on both PCs for this frame, then the simulation may run.
        static bool RunFrame(uint salt)
        {
            var em = World.EntityManager;
            Determinism.BeginFrame(em);
            Reseed(salt);
            return FrameRuns = true;
        }

        // Half the round trip, a frame on each side and some room for jitter; a tenth of a second if the ping is unknown.
        public static int DelayFor(int chosenMs, int ping, int rate)
        {
            int ms = chosenMs > 0 ? chosenMs : ping < 0 ? 100 : Math.Min(ping, 600) / 2 + 25;
            return Math.Max(2, (ms * rate + 999) / 1000 + (chosenMs > 0 ? 0 : 1));
        }

        public static void Arm(GameStart g)
        {
            Stop("loading shared save");
            Me = Loopback ? SelfTest.Me : Net.IsHost ? 0 : 1;
            Seed = g.Seed;
            TickRate = g.Rate;
            Delay = g.Delay;
            Rights = g.Rights;
            LastExec = 0;
            Tick = 0; // the loading frames are seeded with it
            _remoteTick = Delay;
            _remoteAhead = 0;
            // cleared here, not in Begin: the faster PC's first inputs can arrive while this one still loads
            foreach (var d in _in) d.Clear();
            foreach (var h in _hashes) h.Clear();
            // an in-game PC still has the old game running until the load replaces it
            _sawUnload = !InGame();
            Loading = false;
            Armed = true;
            ArmedSince = Time.realtimeSinceStartup;
            Message = "Loading the host's game...";
        }

        static bool _sawUnload;
        public static bool Loading; // armed, the old game is gone and the shared save is being built

        static void Begin()
        {
            Armed = false;
            _sentRights = Rights;
            Determinism.SplitNumbers(World.EntityManager, Seed);
            Ids.Reset(World.EntityManager);
            Select.Reset();
            foreach (var q in _queue) q.Clear();
            for (int t = 0; t < Delay; t++)
                for (int p = 0; p < 2; p++)
                    _in[p][t] = new TickInput(); // identical empty prefix on both PCs (peers only send t >= Delay)
            Tick = 0;
            _activePlayer = 0;
            Shared = default;
            Desync = null;
            WaitingSince = -1;
            _savedFrameRate = Application.targetFrameRate;
            _savedVSync = QualitySettings.vSyncCount;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = TickRate;
            _paceStart = -1;
            _slowWindows = 0;
            Active = true;
            Message = "";
            Plugin.Log.LogInfo(Jobs.Summary);
            Plugin.Log.LogInfo($"Lockstep started seed={Seed} rate={TickRate} delay={Delay} host={Net.IsHost} partner may={Rights}");
        }

        public static void Stop(string reason, bool notify = false)
        {
            bool busy = Active || Armed || Transfer.Busy;
            Armed = false; // never leave the clock frozen
            Transfer.Cancel();
            if (!busy) return;
            if (notify) Proto.SendStop(reason);
            if (!Active) { Message = "Co-op stopped: " + reason; Plugin.Log.LogInfo(Message); return; }
            try { if (InGame()) Select.End(World.EntityManager); }
            catch (Exception e) { Plugin.Log.LogWarning("Restoring own selection failed: " + e.Message); }
            Active = false;
            Application.targetFrameRate = _savedFrameRate;
            QualitySettings.vSyncCount = _savedVSync;
            PlayerInputSystem.PlayerInputState = LocalInput;
            Message = "Co-op stopped: " + reason;
            Plugin.Log.LogInfo(Message);
        }

        // ---------- per-frame ----------

        // Called at the start of InitializationSystemGroup. false = skip this frame's simulation.
        public static bool BeginFrame()
        {
            CamOverride = false;
            if (Armed)
            {
                bool inGame = InGame();
                if (!inGame) _sawUnload = true;
                if (_sawUnload && inGame) Begin();
                else return RunFrame(0);
            }
            if (!Active) return FrameRuns = true;
            Net.Pump();
            float t0 = Time.realtimeSinceStartup;
            while (!_in[0].ContainsKey(Tick) || !_in[1].ContainsKey(Tick))
            {
                if (Time.realtimeSinceStartup - t0 > 0.02f || !Active)
                {
                    if (WaitingSince < 0) WaitingSince = Time.realtimeSinceStartup;
                    if (!_stallLogged && Time.realtimeSinceStartup - WaitingSince > 3f)
                    {
                        _stallLogged = true;
                        Plugin.Log.LogWarning($"Stalled at tick {Tick}: host input {_in[0].ContainsKey(Tick)}, client input {_in[1].ContainsKey(Tick)}, " +
                                              $"queued host {_in[0].Count} client {_in[1].Count}, peer silent {Time.realtimeSinceStartup - Net.LastRecv:F1}s");
                    }
                    return FrameRuns = false;
                }
                Thread.Sleep(1);
                Net.Pump();
            }
            WaitingSince = -1;
            _stallLogged = false;
            return RunFrame(0x9E3779B9u);
        }

        // MonoBehaviours consume UnityEngine.Random between groups differently on each PC.
        public static void Reseed(uint salt) => UnityEngine.Random.InitState((int)FrameSeed(salt));

        public static uint FrameSeed(uint salt) => Seed ^ salt ^ ((uint)Tick * 2654435761u);

        public static float SpeedMultiplier()
        {
            var w = World;
            if (w == null) return 1f;
            if (_timeQuery == default) _timeQuery = w.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<CurrentSessionTimeSingleton>());
            if (_timeQuery.IsEmptyIgnoreFilter) return 1f;
            switch (_timeQuery.GetSingleton<CurrentSessionTimeSingleton>().timeSpeed)
            {
                case TimeSpeed.FirstSpeed: return 1f;
                case TimeSpeed.SecondSpeed: return 2f;
                case TimeSpeed.ThirdSpeed: return 4f;
                default: return 0f;
            }
        }

        public static float UnscaledDt() => Active ? 1f / TickRate : Armed ? 0f : Time.unscaledDeltaTime;

        // Called from the UIInputHandler replacement: send this PC's commands, pick what runs this tick.
        public static void StepCommands(EntityManager em, List<Cmd> localCmds)
        {
            Ids.Update(em, Tick);
            if (Loopback) SelfTest.Detail(em, Tick);
            if (SelfTest.Numbers != null) Determinism.LogStrays(em);
            if (Tick % HashEvery == 0)
            {
                ulong h = Ids.Hash(em);
                string line = $"tick {Tick} hash {h:X16} units {Ids.Count} speed {SpeedMultiplier()} elapsed {em.World.Time.ElapsedTime:F3} next {Determinism.NextShared}";
                if (SelfTest.Enabled) SelfTest.Log(line);
                if (!Loopback)
                {
                    Plugin.Log.LogInfo(line); // compare with the partner's log to see where the games diverge
                    RecordHash(Me, Tick, h);
                    Proto.SendHash(Tick, h);
                }
            }

            var mine = new TickInput { Snap = LocalInput, Ray = Ids.ToTarget(em, LocalInput.rayObject), Cam = CaptureCamera(em), NextNumber = Determinism.NextShared, Ahead = Ahead };
            mine.Cmds.AddRange(localCmds);
            if (Link.On) SelfTest.LinkScript(em, Tick, mine);
            if (Net.IsHost && Settings.Rights != _sentRights) mine.Cmds.Add(new Cmd { Type = SetRights, Param = (int)(_sentRights = Settings.Rights) });
            if (Net.IsHost && Settings.AutoRate.Value && TooSlow()) mine.Cmds.Add(new Cmd { Type = SetRate, Param = TickRate / 2 });
            if (Loopback) // the same two players whichever of them this PC is
            {
                mine = new TickInput { NextNumber = mine.NextNumber }; // not this PC's mouse: two runs could not match
                SelfTest.ExtraInput(Tick + Delay, mine);
                _in[1][Tick + Delay] = Proto.ThroughWire(mine);
                _in[0][Tick + Delay] = Proto.ThroughWire(SelfTest.PartnerInput(Tick + Delay, mine.NextNumber));
            }
            else
            {
                _in[Me][Tick + Delay] = mine;
                Proto.SendTick(Tick + Delay, mine);
                if (Tick % 15 == 0) Application.targetFrameRate = Pace(Ahead - _remoteAhead, TickRate);
            }

            var a = _in[0][Tick];
            var b = _in[1][Tick];
            _in[0].Remove(Tick);
            _in[1].Remove(Tick);
            Determinism.AlignNumbers(a.NextNumber, b.NextNumber);
            int rate = a.Cmds.FindIndex(c => c.Type == SetRate); // only the host's count; same tick on both PCs
            if (rate >= 0)
            {
                TickRate = a.Cmds[rate].Param;
                a.Cmds.RemoveAt(rate);
                Application.targetFrameRate = TickRate;
                Plugin.Log.LogInfo($"Tick {Tick}: now {TickRate} ticks/s, one of the PCs can't keep up");
            }
            int rights = a.Cmds.FindIndex(c => c.Type == SetRights);
            if (rights >= 0)
            {
                Rights = (Right)a.Cmds[rights].Param;
                a.Cmds.RemoveAt(rights);
                Plugin.Log.LogInfo($"Tick {Tick}: partner may {Rights}");
                if (Me == 1) Ui.Toast("The host changed what you may do");
            }
            int refused = b.Cmds.RemoveAll(NotForPartner); // checked on both PCs, whatever the partner's mod sends
            if (refused > 0) Plugin.Log.LogInfo($"Tick {Tick}: {refused} order(s) of the partner refused");
            if (a.Cmds.Count > 0) _queue[0].Enqueue(a);
            if (b.Cmds.Count > 0) _queue[1].Enqueue(b);

            // One player's batch per tick: selection and input state are a single shared resource.
            int p = _queue[0].Count > 0 && _queue[1].Count > 0 ? (Tick & 1) : _queue[0].Count > 0 ? 0 : _queue[1].Count > 0 ? 1 : -1;
            TickInput exec = p >= 0 ? _queue[p].Dequeue() : null;
            if (p >= 0) { _activePlayer = p; LastExec = Tick; }
            var src = exec ?? (_activePlayer == 0 ? a : b);

            Shared = src.Snap;
            Shared.rayObject = Ids.Resolve(em, src.Ray);
            SharedCam = src.Cam;
            CamOverride = exec != null && src.Cam.Valid;
            ExecCmds = exec != null ? exec.Cmds : NoCmds;
            Reseed(0x85EBCA6Bu);
            Tick++;
        }

        const int SetRate = -1, SetRights = -2; // commands of ours, next to the game's own types
        static Right _sentRights;
        static readonly Predicate<Cmd> NotForPartner = c => c.Type < 0 || !Settings.Allowed(c.Type, Rights);
        public static int LastExec; // the last tick that ran somebody's commands
        static float _paceStart;
        static int _paceTick, _slowWindows;

        // Lockstep runs at the speed of the slower PC. Below 80% for 15 s, halve the rate instead of playing in slow motion.
        static bool TooSlow()
        {
            float now = Time.realtimeSinceStartup;
            if (_paceStart >= 0 && now - _paceStart < 5f) return false;
            bool slow = _paceStart >= 0 && Tick - _paceTick < (now - _paceStart) * TickRate * 0.8f;
            _slowWindows = slow ? _slowWindows + 1 : 0;
            _paceStart = now;
            _paceTick = Tick;
            if (_slowWindows < 3 || TickRate <= 30) return false;
            _slowWindows = 0;
            return true;
        }

        static int _remoteTick, _remoteAhead;
        static int Ahead => Tick - (_remoteTick - Delay);

        // The PC that started first would wait for the other's packets on every single frame, which stutters: let it run
        // 5% slower until both are level. Each side's number includes the same network delay, so the difference does not.
        public static int Pace(int twiceAhead, int rate) => twiceAhead > 2 ? rate - rate / 20 : rate;

        static readonly List<Cmd> NoCmds = new List<Cmd>();
        public static List<Cmd> ExecCmds = NoCmds;

        public static void OnRemoteTick(int tick, TickInput input)
        {
            _remoteTick = tick;
            _remoteAhead = input.Ahead;
            if (Armed) { _in[1 - Me][tick] = input; return; } // keep it until our own load finishes
            if (!Active || tick < Tick) return;
            _in[1 - Me][tick] = input;
        }

        public static void RecordHash(int player, int tick, ulong h)
        {
            _hashes[player][tick] = h;
            if (_hashes[0].TryGetValue(tick, out var h0) && _hashes[1].TryGetValue(tick, out var h1))
            {
                _hashes[0].Remove(tick);
                _hashes[1].Remove(tick);
                if (h0 != h1 && Desync == null)
                {
                    Desync = $"DESYNC at tick {tick}";
                    DesyncAt = Time.realtimeSinceStartup;
                    Plugin.Log.LogError($"{Desync}: host {h0:X16} client {h1:X16}");
                }
            }
        }

        public static void OnRemoteHash(int tick, ulong h) => RecordHash(1 - Me, tick, h);

        static EntityQuery _camQuery;

        public static Camera MainCamera(EntityManager em)
        {
            if (_camQuery == default) _camQuery = em.CreateEntityQuery(ComponentType.ReadOnly<MainCameraRoot>());
            if (_camQuery.IsEmptyIgnoreFilter) return null;
            var root = _camQuery.GetSingleton<MainCameraRoot>();
            return root.camera == Entity.Null ? null : em.GetComponentObject<Camera>(root.camera);
        }

        static CamSnap CaptureCamera(EntityManager em)
        {
            var c = MainCamera(em);
            if (c == null) return default;
            var t = c.transform;
            return new CamSnap { Valid = true, Pos = t.position, Rot = t.rotation, Fov = c.fieldOfView, Aspect = c.aspect, W = c.pixelWidth, H = c.pixelHeight };
        }
    }
}
