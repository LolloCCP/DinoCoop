using System.Collections.Generic;
using System.Reflection;
using Audio;
using Components;
using Components.RawComponents;
using Components.SingletonComponents;
using HarmonyLib;
using ScriptableObjectDefinitions;
using Systems;
using Systems.DrawSystems;
using Systems.GameStateSystems;
using Systems.InputSystems;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using Utility.EnumsStorage;

namespace DinoCoop
{
    // What one player sees and hears must not touch the units: adding or removing any component moves a unit in memory
    // and so changes the order units are simulated in. The game tags units for the mouse hovering over them, for
    // visible health bars and for audible work sounds. In co-op those tags are the same on both PCs, and what this
    // PC's player sees is drawn on top without tags.
    static class View
    {
        static Entity _hovered;
        static float _hoveredHealth;
        static bool _toggled, _pressed, _all;
        static EntityQuery _health, _progress, _settings;

        public static void Reset(World world)
        {
            _hovered = Entity.Null;
            _toggled = _pressed = _all = false;
            var bars = world.GetExistingSystem<BarDrawSystem>();
            bars._barsShowed = bars._damageShowed = bars._isDirectedControlProcessed = false;
        }

        public static MainSettings Settings(EntityManager em)
        {
            if (_settings == default) _settings = em.CreateEntityQuery(ComponentType.ReadOnly<DefaultSettingsSingleton>());
            return _settings.IsEmptyIgnoreFilter ? null : em.GetComponentObject<DefaultSettingsSingleton>(_settings.GetSingletonEntity()).сommonConfiguration.currentMainSettings.data;
        }

        public static void BeginTick() => _pressed = false;

        public static void BarKey(EntityManager em, int param)
        {
            if (param == (int)HealthBarCommandType.Press) _pressed = true;
            else if (Settings(em).barsShowMode == BarShowMode.ToggleShow) _toggled = !_toggled;
        }

        public static Entity Hover(EntityManager em, Entity before, Entity now)
        {
            if (now != Entity.Null && (!em.Exists(now) || Fogged(em, now))) now = Entity.Null;
            if (before == now) return now;
            Highlight(em, before, false);
            Highlight(em, now, true);
            return _hovered = now;
        }

        static bool Fogged(EntityManager em, Entity e) => em.HasComponent<HideUnitInFog>(e) && em.GetComponentData<HideUnitInFog>(e).Value > 0f;

        static void Highlight(EntityManager em, Entity e, bool on)
        {
            if (e == Entity.Null || !em.Exists(e)) return;
            if (em.HasComponent<Selectable>(e))
            {
                var s = em.GetComponentData<Selectable>(e).weakSelectable;
                if (em.Exists(s) && em.HasComponent<SelectableState>(s)) em.SetComponentData(s, new SelectableState { State = on ? 1f : 0f });
            }
            if (!on) HoverBars(em, e, false);
        }

        // Pointing at something shows its health, or how much wood or stone is left.
        static void HoverBars(EntityManager em, Entity e, bool on)
        {
            if (em.HasComponent<HealthBarReference>(e))
                SetBar(em, em.GetComponentData<HealthBarReference>(e).Bar, on || _toggled || Settings(em).alwaysEnableDamagedBars && em.HasComponent<HealthBarShowed>(e));
            if (em.HasComponent<ProgressBarReference>(e) && (em.HasComponent<ResourceSource>(e) || em.HasComponent<BerryBush>(e)))
                SetBar(em, em.GetComponentData<ProgressBarReference>(e).Bar, on || _toggled || em.HasComponent<ProgressBarShowed>(e));
        }

        static void SetBar(EntityManager em, Entity bar, bool on)
        {
            if (em.Exists(bar) && em.HasComponent<BarShowState>(bar)) em.SetComponentData(bar, new BarShowState { Value = on ? 1f : 0f });
        }

        // After the simulation, which shows the bars of damaged units only.
        public static void Display(EntityManager em)
        {
            if (GameState.CommonState.inWinOrLoseProcess || GameState.IsDirectControl) return;
            var mine = Settings(em);
            bool show = mine.barsShowMode == BarShowMode.ToggleShow ? _toggled : _pressed;
            bool all = show || !mine.alwaysEnableDamagedBars;
            if (all != _all || all && Session.Tick % 4 == 0) AllBars(em, show, mine.alwaysEnableDamagedBars);
            _all = all;

            if (_hovered == Entity.Null) return;
            if (!em.Exists(_hovered)) { _hovered = Entity.Null; return; }
            if (em.HasComponent<Dead>(_hovered) || em.HasComponent<DelayedDestroy>(_hovered)) return;
            HoverBars(em, _hovered, true);
            float hp = em.HasComponent<Health>(_hovered) ? em.GetComponentData<Health>(_hovered).currentHealth : 0;
            if (hp != _hoveredHealth) GameStateUpdateTasksUtility.GetArchetypeStorage().UpdateGameState(em, GameStateUpdateTaskType.Ray); // refresh the info panel
            _hoveredHealth = hp;
        }

        static void AllBars(EntityManager em, bool show, bool damaged)
        {
            if (_health == default)
            {
                _health = em.CreateEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<HealthBarReference>() },
                    None = new[] { ComponentType.ReadOnly<Exploded>(), ComponentType.ReadOnly<IsInside>(), ComponentType.ReadOnly<Dead>(), ComponentType.ReadOnly<DelayedDestroy>(), ComponentType.ReadOnly<WaveUnitDisabled>() },
                });
                _progress = em.CreateEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<ProgressBarReference>() },
                    Any = new[] { ComponentType.ReadOnly<ResourceSource>(), ComponentType.ReadOnly<BerryBush>() },
                    None = new[] { ComponentType.ReadOnly<Progress>() },
                });
            }
            using (var es = _health.ToEntityArray(Allocator.Temp))
            using (var bars = _health.ToComponentDataArray<HealthBarReference>(Allocator.Temp))
                for (int i = 0; i < es.Length; i++)
                    SetBar(em, bars[i].Bar, show ? !Fogged(em, es[i]) : damaged && em.HasComponent<HealthBarShowed>(es[i]));
            using (var es = _progress.ToEntityArray(Allocator.Temp))
            using (var bars = _progress.ToComponentDataArray<ProgressBarReference>(Allocator.Temp))
                for (int i = 0; i < es.Length; i++)
                    SetBar(em, bars[i].Bar, show || em.HasComponent<ProgressBarShowed>(es[i]));
        }
    }

    [HarmonyPatch(typeof(PlayerInputSystem.UpdateWeakSelectionJob), "Run")]
    static class HoverPatch
    {
        static bool Prefix(PlayerInputSystem systemOld, Entity rayObject)
        {
            if (!Session.Active) return !Session.Armed;
            var hovered = systemOld._hoveredEntity;
            hovered.Value = View.Hover(systemOld.EntityManager, hovered.Value, GameState.CommonState.inWinOrLoseProcess ? Entity.Null : rayObject);
            return false;
        }
    }

    // These tag damaged units depending on this player's options: same options for everybody here.
    [HarmonyPatch]
    static class BarSettingsPatch
    {
        static IEnumerable<MethodBase> TargetMethods() => new MethodBase[]
        {
            AccessTools.Method(typeof(BarDrawSystem), "OnUpdateSimulation"),
            AccessTools.Method(typeof(HealthTrackSystem), "OnUpdateSimulation"),
            AccessTools.Method(typeof(EnemiesSpawnerSystem), "OnUpdateSimulation"),
            AccessTools.Method(typeof(GameWorldLoaderSystem), "OnUpdate"),
        };

        static void Prefix(SystemBase __instance, out (MainSettings data, bool damaged, BarShowMode mode) __state)
        {
            __state = default;
            if (!Session.Active && !Session.Armed) return;
            var s = View.Settings(__instance.EntityManager);
            if (s == null) return;
            __state = (s, s.alwaysEnableDamagedBars, s.barsShowMode);
            s.alwaysEnableDamagedBars = true;
            s.barsShowMode = BarShowMode.ToggleShow;
        }

        static void Finalizer((MainSettings data, bool damaged, BarShowMode mode) __state)
        {
            if (__state.data == null) return;
            __state.data.alwaysEnableDamagedBars = __state.damaged;
            __state.data.barsShowMode = __state.mode;
        }
    }

    [HarmonyPatch(typeof(AudioBridge))]
    static class WorkSoundPatch
    {
        static EntityQuery _working;

        // The game tags builders and woodcutters near the camera: tag them everywhere, play only the near ones.
        [HarmonyPrefix, HarmonyPatch("AudioBridge_LambdaJob_26_Execute")]
        static void Tag(AudioBridge __instance, ref CurrentSettingsSingleton settings, ref float3 cameraGroundPosition)
        {
            if (!Session.Active) return;
            var em = __instance.EntityManager;
            using (var es = __instance.AudioBridge_LambdaJob_26_Query.ToEntityArray(Allocator.Temp))
                foreach (var e in es)
                    if (em.HasComponent<Builder>(e) || em.HasComponent<Woodcutter>(e)) __instance.ChangeCommandBuffer.AddComponent<PlayingAudioSource>(e);
            if (Session.Tick % 30 != 0) return;

            // the camera may have come to somebody who was already working
            if (_working == default) _working = em.CreateEntityQuery(ComponentType.ReadOnly<PlayingAudioSource>(), ComponentType.ReadOnly<PotentialAudioSource>(), ComponentType.ReadOnly<WorkerProcess>(), ComponentType.ReadOnly<Translation>());
            int started = 0;
            using (var es = _working.ToEntityArray(Allocator.Temp))
            using (var pos = _working.ToComponentDataArray<Translation>(Allocator.Temp))
                for (int i = 0; i < es.Length && started < 15; i++)
                {
                    if (math.distancesq(pos[i].Value, cameraGroundPosition) > settings.globalSettings.data.soundSettings.soundSearchRadius || __instance._manager._emittersByEntityMap.ContainsKey(es[i])) continue;
                    if (em.HasComponent<Builder>(es[i])) __instance._manager.Set3dEventEmitter(pos[i].Value, es[i], "event:/SFX/Unit_sfx/citizen_build");
                    else if (em.HasComponent<Woodcutter>(es[i]))
                    {
                        __instance._manager.Set3dEventEmitter(pos[i].Value, es[i], "event:/SFX/Unit_sfx/citizen_treecutter");
                        __instance._manager.Set3dEventEmitterParameter(es[i], "Citizen_type", em.GetComponentData<Citizen>(es[i]).isMan ? 0 : 1);
                    }
                    else continue;
                    started++;
                }
        }

        // Removes the tags of mission sounds when this PC's sound card is done with them.
        // shortcut: in co-op they stay until the object is gone; its sound can still be started again
        [HarmonyPrefix, HarmonyPatch("AudioBridge_LambdaJob_31_Execute")]
        static bool KeepTags() => !Session.Active;
    }
}
