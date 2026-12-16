using System;
using System.Collections.Generic;
using Components.RawComponents;
using HarmonyLib;
using Systems.ConstructionSystems;
using Systems.GameStateSystems;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using Utility;
using Utility.EnumsStorage;
using Utility.NativeContainers.UniformContainers;

namespace DinoCoop
{
    // Each player has their own building placement. The game keeps it in ConstructionSystem's fields, so the
    // system runs with the state of the player whose commands execute this tick, and the other player's ghost
    // is hidden from it (Disabled) for that one update only: it stays where its owner left it and is still
    // drawn on both screens. Everything here follows replicated input, so both PCs do the same steps.
    [HarmonyPatch(typeof(ConstructionSystem))]
    static class Build
    {
        sealed class State
        {
            public int ObjectId = -1;
            public int2 LocalPos, LastLocalPos = -9999;
            public int4 Bound;
            public bool DelayDiscard, Free, Allowed, Enough;
            public Entity Ghost, Farm, WorkLink;
            public ConstructionSystem.ConstructionModeType Mode;
            public ConstructionSystem.SectionBuildData Section;
            public NativeUniformFlags<ConstructionCellType, ConstructionCellTypeConverter> Cells;
            public ConstructionSystem.ConstructionDrawTrapsMode Traps;
        }

        static State _parked;  // the player whose state is not in the system right now
        static int _inSys = -1; // whose state the system holds
        static readonly List<Entity>[] _owned = { new List<Entity>(), new List<Entity>() };
        static readonly List<Entity> _hidden = new List<Entity>();
        static EntityQuery _ghosts;
        static bool _skipped;

        // what this PC shows of its own placement, kept while the partner's state runs
        static NativeUniformFlags<ConstructionCellType, ConstructionCellTypeConverter> _overlay;
        static bool _allowed, _showNotAllowed;
        static float _offW, _offL;
        static Vector4 _cursor;

        [HarmonyPrefix, HarmonyPatch("OnUpdateSimulation")]
        static bool Prefix(ConstructionSystem __instance)
        {
            var s = __instance;
            _skipped = false;
            if (!Session.Active) { if (_parked != null) Drop(s); return true; }
            int p = Session.ActivePlayer;
            // Checking every cell around a ghost is the most expensive thing in the game. Nobody did anything: look again
            // only on every fourth tick, in case something else now stands there. The same ticks on both PCs.
            if (p == _inSys && Session.Tick % 4 != 0 && Session.Tick - Session.LastExec > 3 && !s.HasSingleton<Systems.StartDisasterSingleton>()) { _skipped = true; return false; }
            if (_inSys < 0) _inSys = p;
            if (p != _inSys)
            {
                if (_parked == null) Split(s);
                else Exchange(s, _parked);
                _inSys = p;
            }

            var em = s.EntityManager;
            foreach (var e in _owned[1 - p])
                if (em.Exists(e) && !em.HasComponent<Disabled>(e)) _hidden.Add(e);
            if (_hidden.Count > 0)
                using (var arr = new NativeArray<Entity>(_hidden.ToArray(), Allocator.Temp)) em.AddComponent<Disabled>(arr);

            _overlay = GameState.ConstructionOverlayCellType;
            _allowed = GameState.ConstructionAllowed;
            _showNotAllowed = GameState.ShowNotAllowed;
            _offW = Shader.GetGlobalFloat(ConstructionSystem.BuildOffsetW);
            _offL = Shader.GetGlobalFloat(ConstructionSystem.BuildOffsetL);
            _cursor = Shader.GetGlobalVector(ConstructionSystem.CursorWorldPosition);
            return true;
        }

        // a finalizer, not a postfix: the hidden ghosts must come back even if the update threw
        [HarmonyFinalizer, HarmonyPatch("OnUpdateSimulation")]
        static void Finalizer(ConstructionSystem __instance)
        {
            if (!Session.Active || _inSys < 0 || _skipped) return;
            var em = __instance.EntityManager;
            if (_ghosts == default)
                _ghosts = em.CreateEntityQuery(new EntityQueryDesc
                {
                    Any = new[] { ComponentType.ReadOnly<CurrentBuildingForConstruction>(), ComponentType.ReadOnly<CurrentFarmFieldForConstruction>() },
                });
            // the hidden ones are excluded, so every ghost the query finds belongs to the player who just ran
            var mine = _owned[_inSys];
            mine.Clear();
            using (var arr = _ghosts.ToEntityArray(Allocator.Temp)) mine.AddRange(arr);

            if (_hidden.Count > 0)
            {
                _hidden.RemoveAll(e => !em.Exists(e));
                using (var arr = new NativeArray<Entity>(_hidden.ToArray(), Allocator.Temp)) em.RemoveComponent<Disabled>(arr);
                _hidden.Clear();
            }

            // while this PC places a building, its overlay and tree fading follow its own ghost only
            if (_inSys != Session.Me && _parked != null && _parked.ObjectId >= 0)
            {
                GameState.ConstructionOverlayCellType = _overlay;
                GameState.ConstructionAllowed = _allowed;
                GameState.ShowNotAllowed = _showNotAllowed;
                Shader.SetGlobalFloat(ConstructionSystem.BuildOffsetW, _offW);
                Shader.SetGlobalFloat(ConstructionSystem.BuildOffsetL, _offL);
                Shader.SetGlobalVector(ConstructionSystem.CursorWorldPosition, _cursor);
            }
        }

        // The game ended or unloaded: the parked state's containers would leak.
        [HarmonyPrefix, HarmonyPatch("OnStopRunning")]
        static void StopRunningPrefix()
        {
            if (_parked != null) Dispose(_parked);
            _parked = null;
            _inSys = -1;
            foreach (var o in _owned) o.Clear();
            _hidden.Clear();
        }

        public static int OwnedCount(int player) => _owned[player].Count;

        public static bool Mine(EntityManager em)
        {
            foreach (var e in _owned[Session.Me]) if (em.Exists(e)) return true;
            return false;
        }

        // First time the second player's state is needed: the current one is parked and the system gets fresh containers.
        static void Split(ConstructionSystem s)
        {
            _parked = new State();
            Exchange(s, _parked);
            s.OnStartRunning(); // allocates new section data and cell flags
            s._drawTrapsMode = new ConstructionSystem.ConstructionDrawTrapsMode(s);
            s._currentLocalPosition = s._space.WorldToLocal(0);
        }

        // Co-op ended: this PC keeps its own placement, the partner's ghost goes away.
        static void Drop(ConstructionSystem s)
        {
            if (_inSys >= 0 && _inSys != Session.Me) Exchange(s, _parked);
            var em = s.EntityManager;
            foreach (var e in _owned[1 - Session.Me]) if (em.Exists(e)) em.DestroyEntity(e);
            GameStateUpdateTasksUtility.UpdateGameState(em, GameStateUpdateTaskType.Overlay);
            StopRunningPrefix();
        }

        static void Dispose(State st)
        {
            st.Section.Dispose();
            if (st.Cells.IsCreated) st.Cells.Dispose();
            st.Traps?.Dispose();
        }

        static void Exchange(ConstructionSystem s, State st)
        {
            (s._buildingObjectId, st.ObjectId) = (st.ObjectId, s._buildingObjectId);
            (s._currentLocalPosition, st.LocalPos) = (st.LocalPos, s._currentLocalPosition);
            (s._lastLocalPos, st.LastLocalPos) = (st.LastLocalPos, s._lastLocalPos);
            (s._currentLocalBound, st.Bound) = (st.Bound, s._currentLocalBound);
            (s._hasDelayDiscardBuild, st.DelayDiscard) = (st.DelayDiscard, s._hasDelayDiscardBuild);
            (s._isFreeConstruction, st.Free) = (st.Free, s._isFreeConstruction);
            (s._constructionEntity, st.Ghost) = (st.Ghost, s._constructionEntity);
            (s._constructionFarmEntity, st.Farm) = (st.Farm, s._constructionFarmEntity);
            (s._workLinkEntity, st.WorkLink) = (st.WorkLink, s._workLinkEntity);
            (s._modeType, st.Mode) = (st.Mode, s._modeType);
            (s._sectionBuildData, st.Section) = (st.Section, s._sectionBuildData);
            (s._cellFlags, st.Cells) = (st.Cells, s._cellFlags);
            (s._drawTrapsMode, st.Traps) = (st.Traps, s._drawTrapsMode);
            bool a = s._constructionIsAllowed.Value, r = s._resourceEnough.Value;
            s._constructionIsAllowed.Value = st.Allowed;
            s._resourceEnough.Value = st.Enough;
            st.Allowed = a;
            st.Enough = r;
        }
    }

    // The UI (cursor, click meaning, build overlay) is in build mode only for this PC's own ghost.
    [HarmonyPatch(typeof(GameStateUpdateHandler))]
    static class BuildUiPatch
    {
        [HarmonyPostfix, HarmonyPatch("OnUpdateSimulation")]
        static void Postfix(GameStateUpdateHandler __instance)
        {
            if (Session.Active) GameState.CommonState.inConstruction = Build.Mine(__instance.EntityManager);
        }

        // Two ghosts with a radius effect at once break the overlay's single-ghost lookup: skip that overlay refresh.
        [HarmonyFinalizer, HarmonyPatch("UpdateOverlay")]
        static Exception Finalizer(Exception __exception) =>
            Session.Active && __exception is InvalidOperationException ? null : __exception;
    }
}
