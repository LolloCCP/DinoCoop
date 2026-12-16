using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Components;
using Components.Commands;
using HarmonyLib;
using Systems;
using Systems.ConstructionSystems;
using Systems.GameStateSystems;
using Systems.GameStateSystems.InputHandle;
using Systems.InputSystems;
using Systems.MissionEventsSystems;
using Systems.UnitDirectControl;
using Unity.Collections;
using Unity.Entities;
using Unity.Transforms;
using UnityEngine;

namespace DinoCoop
{
    enum Route { Replicate, Local, Drop }

    static class Commands
    {
        // Only move this PC's camera or open this PC's panels: never sent.
        static readonly HashSet<int> _local = Ids(
            "CameraUpdate", "CameraSaveSlot", "CameraLoadSlot", "CameraNextEvent", "CameraTownHallFocus",
            "CameraSquadFocus", "CameraNorth", "CameraFollowUnit", "ToggleMainMenu",
            "ToggleStatisticPanel", "ToggleResearchPanel", "ToggleMissionPanel", "ToggleFormationOrderPanel",
            "ToggleMarketPanel", "ClickUIMinimap", "MissionPanelInfoToggle", "ToggleUI", "GridButtonShowPressed",
            "HideConfirm", "ClickUIIndicatorLeft", "ClickUIIndicatorRight", "SelectConstructionCategory");

        static readonly int FastSaveLoad = (int)SystemCommandType.FastSaveLoad;
        static readonly int TimeControl = (int)SystemCommandType.TimeControl;

        public static HashSet<int> Ids(params string[] names)
        {
            var set = new HashSet<int>();
            foreach (var n in names)
                if (Enum.IsDefined(typeof(SystemCommandType), n)) set.Add((int)Enum.Parse(typeof(SystemCommandType), n));
                else Plugin.Log.LogWarning("Unknown command (game updated?): " + n);
            return set;
        }

        public static Route Classify(int type, int param)
        {
            if (type == FastSaveLoad) return Route.Drop; // quick-load would fork the two games
            // menus pausing the game is per-PC UI state; real pause/speed changes are replicated
            if (type == TimeControl && param == (int)Utility.EnumsStorage.TimeScaleTaskType.ToggleWindow) return Route.Drop;
            return _local.Contains(type) ? Route.Local : Route.Replicate;
        }
    }

    // Lockstep gate: whole frames of simulation run or are skipped together.
    [HarmonyPatch(typeof(ComponentSystemGroup), "OnUpdate")]
    static class GatePatch
    {
        static bool Prefix(ComponentSystemGroup __instance)
        {
            if (__instance is InitializationSystemGroup && __instance.World == Session.World)
            {
                bool run = Session.BeginFrame();
                Jobs.Serial = Session.Active || Session.Armed;
                return run;
            }
            if (__instance is SimulationSystemGroup && __instance.World == Session.World)
            {
                if (Session.Armed) Session.Reseed(0);
                Jobs.Serial = Session.Active || Session.Armed;
                return !Session.Active || Session.FrameRuns;
            }
            return true;
        }

        static void Postfix(ComponentSystemGroup __instance)
        {
            if (__instance is InitializationSystemGroup || __instance is SimulationSystemGroup) Jobs.Serial = false;
            if (__instance is SimulationSystemGroup && __instance.World == Session.World && Session.Active && Session.FrameRuns)
            {
                Select.Display(__instance.EntityManager);
                View.Display(__instance.EntityManager);
            }
        }
    }

    // These change the game but run in the drawing phase, which goes on while this PC waits for its partner:
    // only on simulated frames.
    [HarmonyPatch]
    static class DrawPhaseSimPatch
    {
        static IEnumerable<MethodBase> TargetMethods() => new[]
        {
            AccessTools.Method(typeof(BuildingModifiersSystem), "OnUpdateSimulation"),
            AccessTools.Method(typeof(FogOfWarModifySystem), "OnUpdateSimulation"),
            AccessTools.Method(typeof(Systems.WeatherSystems.WindSystem), "OnUpdateSimulation")
                ?? AccessTools.Method(typeof(Systems.WeatherSystems.WindSystem), "OnUpdate"),
        };

        static bool Prefix() => !Session.Active || Session.FrameRuns;
    }

    // The shared save starts by itself: "press any key" on each PC left the other one waiting.
    [HarmonyPatch(typeof(UI.LoadingProgressBar), "Update")]
    static class AutoStartPatch
    {
        static void Postfix(UI.LoadingProgressBar __instance)
        {
            var start = __instance._startAction;
            if (start == null || !(Session.Armed || SelfTest.Enabled)) return;
            __instance._startAction = null;
            start();
        }
    }

    // Fixed timestep: both PCs advance identical dt per tick, scaled by the replicated game speed.
    [HarmonyPatch]
    static class WorldTimePatch
    {
        static MethodBase TargetMethod() => AccessTools.Method(AccessTools.TypeByName("Unity.Entities.UpdateWorldTimeSystem"), "OnUpdate");

        static bool Prefix(ComponentSystemBase __instance)
        {
            var w = __instance.World;
            if (Session.Armed)
            {
                // loading takes a different number of frames on each PC: freeze the clock meanwhile
                w.SetTime(new Unity.Core.TimeData(0, 0));
                return false;
            }
            if (!Session.Active) return true;
            float dt = Session.SpeedMultiplier() / Session.TickRate;
            w.SetTime(new Unity.Core.TimeData(w.Time.ElapsedTime + dt, dt));
            return false;
        }
    }

    [HarmonyPatch(typeof(PlayerInputSystem), "OnUpdate")]
    static class LocalInputPatch
    {
        static void Postfix() => Session.LocalInput = PlayerInputSystem.PlayerInputState;
    }

    // The single funnel for player intent. Same steps as the original OnUpdateSimulation, but the
    // commands are split: camera/UI ones run now, everything else goes through lockstep.
    [HarmonyPatch(typeof(UIInputHandler), "OnUpdateSimulation")]
    static class InputHandlerPatch
    {
        static readonly List<Cmd> _send = new List<Cmd>();
        static readonly List<Cmd> _local = new List<Cmd>();

        static bool Prefix(UIInputHandler __instance)
        {
            if (Session.Armed)
            {
                // no player input until lockstep starts on the loaded game's first frame
                __instance.EntityManager.DestroyEntity(__instance._commandTagQuery);
                UIInputHandler.PlayerActionContainer.Clear();
                __instance._systemCommands.Clear();
                return false;
            }
            if (!Session.Active) return true;
            try { return Run(__instance); }
            catch (Exception e)
            {
                Plugin.Log.LogError("Co-op input step failed: " + e);
                Session.Stop("mod error (see log)", notify: true);
                return true;
            }
        }

        static bool Run(UIInputHandler __instance)
        {
            var h = __instance;
            var em = h.EntityManager;
            h._cameraMoveData.Value = default;
            h._warningCallbacks.Clear();
            var ecb = new EntityCommandBuffer(Allocator.TempJob);
            ecb.DestroyEntitiesForEntityQuery(h._commandTagQuery);

            PlayerInputSystem.PlayerInputState = Session.LocalInput;
            Entity ray = Session.LocalInput.rayObject;
            bool rayEnemy = ray != Entity.Null && em.Exists(ray) && em.HasComponent<Translation>(ray) && em.HasComponent<Enemy>(ray);
            bool rayEnemyBuilding = rayEnemy && em.HasComponent<BuildingBase>(ray);
            UIInputHandler.PlayerActionFilterJob.Run(h, rayEnemy);
            UIInputHandler.PlayerActionConvertJob.Run(h, rayEnemy, rayEnemyBuilding);

            _send.Clear();
            _local.Clear();
            View.BeginTick();
            using (var kv = h._systemCommands.GetKeyValueArrays(Allocator.Temp))
                for (int i = 0; i < kv.Length; i++)
                {
                    var c = new Cmd { Type = kv.Keys[i], Param = kv.Values[i] };
                    if (c.Type == (int)SystemCommandType.HealthBar) { View.BarKey(em, c.Param); continue; }
                    switch (Commands.Classify(c.Type, c.Param))
                    {
                        case Route.Replicate:
                            if (Session.Me == 0 || Settings.Allowed(c.Type, Session.Rights)) _send.Add(c);
                            else Ui.Denied(Settings.Needed(c.Type));
                            break;
                        case Route.Local: _local.Add(c); break;
                    }
                }

            // camera / panels: immediately, with this PC's real input
            Produce(h, ecb, _local);

            // the tick's agreed commands, with the issuing player's input snapshot
            Session.StepCommands(em, _send);
            Select.Exec(em, Session.ActivePlayer, Session.ExecCmds);
            PlayerInputSystem.PlayerInputState = Session.Shared;
            if (Session.ExecCmds.Count > 0) Produce(h, ecb, Session.ExecCmds);

            ecb.Playback(em);
            ecb.Dispose();
            UIInputHandler.PlayerActionContainer.Clear();
            h._systemCommands.Clear();
            PlayerInputSystem.PlayerInputState = Session.LocalInput;
            return false;
        }

        static void Produce(UIInputHandler h, EntityCommandBuffer ecb, List<Cmd> cmds)
        {
            h._systemCommands.Clear();
            if (cmds.Count == 0) return;
            foreach (var c in cmds) h._systemCommands.Add(c.Type, c.Param);
            UIInputHandler.SystemCommandProduceJob.Run(h, ecb);
        }
    }

    // Systems that read the mouse/keyboard state directly as part of the simulation see the shared input.
    [HarmonyPatch]
    static class SharedInputPatch
    {
        static IEnumerable<MethodBase> TargetMethods() => new[]
        {
            typeof(ConstructionSystem), typeof(ArmyTrainingSystem), typeof(ArmyUndeadTrainingSystem),
            typeof(SpellTargetSystem), typeof(UnitDirectControlSystem), typeof(SandboxUnitsSpawnSystem),
        }.Select(t => (MethodBase)AccessTools.Method(t, "OnUpdateSimulation"));

        static void Prefix() { if (Session.Active) PlayerInputSystem.PlayerInputState = Session.Shared; }
        static void Finalizer() { if (Session.Active) PlayerInputSystem.PlayerInputState = Session.LocalInput; }
    }

    // Box/screen selection projects units with the camera: use the issuing player's camera and screen size.
    [HarmonyPatch(typeof(ObjectSelectionSystem), "OnUpdateSimulation")]
    static class SelectionCameraPatch
    {
        public struct Saved { public Camera Cam; public Vector3 Pos; public Quaternion Rot; public float Fov; public Rect Rect; public RenderTexture Target, Screen; }

        static void Prefix(ObjectSelectionSystem __instance, out Saved __state)
        {
            __state = default;
            if (!Session.Active || !Session.CamOverride) return;
            var cam = Session.MainCamera(__instance.EntityManager);
            if (cam != null) __state = Use(cam, Session.SharedCam);
        }

        static void Finalizer(Saved __state) => Restore(__state);

        public static Saved Use(Camera cam, CamSnap s)
        {
            var t = cam.transform;
            var old = new Saved { Cam = cam, Pos = t.position, Rot = t.rotation, Fov = cam.fieldOfView, Rect = cam.rect, Target = cam.targetTexture };
            // Unity cuts a camera's pixel size down to this PC's window: borrow a target of the issuing player's size (never drawn to)
            old.Screen = RenderTexture.GetTemporary(s.W, s.H, 0);
            cam.targetTexture = old.Screen;
            cam.rect = new Rect(0, 0, 1, 1);
            t.SetPositionAndRotation(s.Pos, s.Rot);
            cam.fieldOfView = s.Fov;
            cam.aspect = s.Aspect;
            return old;
        }

        public static void Restore(Saved old)
        {
            var cam = old.Cam;
            if (cam == null) return;
            cam.targetTexture = old.Target;
            cam.rect = old.Rect;
            cam.transform.SetPositionAndRotation(old.Pos, old.Rot);
            cam.fieldOfView = old.Fov;
            cam.ResetAspect();
            RenderTexture.ReleaseTemporary(old.Screen);
        }
    }

    // Simulation timers that use real (unscaled) time get the fixed tick instead.
    [HarmonyPatch]
    static class UnscaledTimePatch
    {
        static readonly MethodInfo Real = AccessTools.PropertyGetter(typeof(Time), nameof(Time.unscaledDeltaTime));
        static readonly MethodInfo Fixed = AccessTools.Method(typeof(Session), nameof(Session.UnscaledDt));

        static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var type in new[] { typeof(InnerMissionEventSystem), typeof(SessionTimeUpdateSystem) })
                foreach (var t in new[] { type }.Concat(type.GetNestedTypes(AccessTools.all)))
                {
                    if (t.ContainsGenericParameters) continue;
                    foreach (var m in t.GetMethods(AccessTools.all | BindingFlags.DeclaredOnly))
                    {
                        if (m.IsAbstract || m.ContainsGenericParameters || m.GetMethodBody() == null) continue;
                        if (PatchProcessor.ReadMethodBody(m).Any(i => i.Value is MethodInfo mi && mi == Real)) yield return m;
                    }
                }
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) =>
            code.Select(i => i.Calls(Real) ? new CodeInstruction(OpCodes.Call, Fixed).MoveLabelsFrom(i) : i);
    }

    // Voice lines roll UnityEngine.Random depending on what this PC hears; keep that out of the sim's stream.
    [HarmonyPatch]
    static class AudioRandomPatch
    {
        static IEnumerable<MethodBase> TargetMethods() =>
            typeof(Audio.AudioManager).GetMethods(AccessTools.all).Where(m => m.Name == "PlayUnit3dAudio" && !m.ContainsGenericParameters);

        static void Prefix(out UnityEngine.Random.State __state) => __state = UnityEngine.Random.state;
        static void Postfix(UnityEngine.Random.State __state) => UnityEngine.Random.state = __state;
    }
}
