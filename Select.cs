using System.Collections.Generic;
using Components;
using Components.RawComponents;
using HarmonyLib;
using Systems;
using Systems.GameStateSystems;
using Systems.GameStateSystems.InputHandle;
using UI.New;
using Unity.Collections;
using Unity.Entities;

namespace DinoCoop
{
    // Each player has their own selection. During the simulation the world holds the selection of the player
    // whose commands run this tick (swapped in at the lockstep step, the same on both PCs), so a partner's click
    // only changes the partner's selection. This PC's UI and selection circles always show its own selection.
    static class Select
    {
        static readonly HashSet<Entity>[] _sel = { new HashSet<Entity>(), new HashSet<Entity>() };
        static readonly HashSet<Entity> _cur = new HashSet<Entity>();
        static readonly List<Entity> _add = new List<Entity>(), _rem = new List<Entity>();
        static int _world = -1;   // whose selection the world holds
        static int _exec = -1;    // whose commands run this tick, -1 none
        static int _dragger = -1; // who is in the middle of a box selection
        static bool _ui;
        static EntityQuery _q;
        static EntityManager _em;

        static readonly int PreSelect = (int)SystemCommandType.BoundPreSelect;

        public static int Count(int player) => _sel[player].Count;

        public static void Reset()
        {
            _world = _exec = _dragger = -1;
            _ui = false;
            foreach (var s in _sel) s.Clear();
        }

        // Lockstep step, identical on both PCs.
        public static void Exec(EntityManager em, int p, List<Cmd> cmds)
        {
            if (_world < 0) { Capture(em, _sel[0]); _sel[1].UnionWith(_sel[0]); _world = 0; } // both start with the save's selection
            _exec = cmds.Count > 0 ? p : -1;
            if (_exec < 0) return;
            bool pre = false;
            foreach (var c in cmds) if (c.Type == PreSelect) { pre = true; break; }
            if (pre) _dragger = p;
            else if (_dragger == p) _dragger = -1; // released (BoundSelect) or gave up
            if (p != _world) SwapWorld(em, p);
        }

        // Co-op ended: this PC keeps its own selection.
        public static void End(EntityManager em)
        {
            if (_world >= 0 && _world != Session.Me) SwapWorld(em, Session.Me);
            Reset();
        }

        static void SwapWorld(EntityManager em, int p)
        {
            Capture(em, _sel[_world]);
            Apply(em, _sel[_world], _sel[p]);
            _world = p;
        }

        // GameStateUpdateHandler fills the UI (panels, what a right click means) from the selection: give it ours.
        // Selecting moves units in memory and so changes the order they are simulated in: both PCs swap to the other
        // selection and back every tick, and only differ in when the UI looks, before or in between.
        public static void UiBegin(EntityManager em)
        {
            _ui = Session.Active && _world >= 0;
            if (_ui && _world != Session.Me) ToOther(em);
        }

        public static void UiEnd(EntityManager em)
        {
            if (!_ui) return;
            _ui = false;
            if (_world == Session.Me) ToOther(em);
            Capture(em, _cur);
            Apply(em, _cur, _sel[_world]);
        }

        static void ToOther(EntityManager em)
        {
            Capture(em, _sel[_world]);
            Apply(em, _sel[_world], _sel[1 - _world]);
        }

        // After the simulation: selection circles show this PC's selection (render-only values, no sim effect).
        public static void Display(EntityManager em)
        {
            if (!Session.Active || _world < 0 || _world == Session.Me) return;
            var world = _sel[_world];
            var mine = _sel[Session.Me];
            Capture(em, world);
            foreach (var e in world) if (!mine.Contains(e)) Show(em, e, false);
            foreach (var e in mine) if (!world.Contains(e)) Show(em, e, true);
        }

        // A box selection in progress survives ticks where only the other player's commands run.
        // shortcut: both players box-selecting at the same moment still share one preselection; give each its own if that matters
        public static bool KeepPreselection => Session.Active && _dragger >= 0 && _exec != _dragger;
        public static bool MyFrame => !Session.Active || _exec == Session.Me;
        public static bool MayHideFrame => !Session.Active || _dragger != Session.Me;

        static void Capture(EntityManager em, HashSet<Entity> into)
        {
            if (_q == default) _q = em.CreateEntityQuery(ComponentType.ReadOnly<Selected>());
            into.Clear();
            using (var a = _q.ToEntityArray(Allocator.Temp))
                foreach (var e in a) into.Add(e);
        }

        // The world holds `have`; make it hold `want` with the fewest component changes.
        static void Apply(EntityManager em, HashSet<Entity> have, HashSet<Entity> want)
        {
            _em = em;
            want.RemoveWhere(Invalid); // died or was destroyed while parked
            _rem.Clear();
            _add.Clear();
            foreach (var e in have) if (!want.Contains(e)) _rem.Add(e);
            foreach (var e in want) if (!have.Contains(e)) _add.Add(e);
            Change(em, _rem, false);
            Change(em, _add, true);
        }

        static readonly System.Predicate<Entity> Invalid = e => !_em.Exists(e) || !_em.HasComponent<Selectable>(e) || _em.HasComponent<Dead>(e);

        static void Change(EntityManager em, List<Entity> list, bool on)
        {
            if (list.Count == 0) return;
            using (var a = new NativeArray<Entity>(list.ToArray(), Allocator.Temp))
                if (on) em.AddComponent<Selected>(a);
                else em.RemoveComponent<Selected>(a);
            foreach (var e in list) Show(em, e, on);
        }

        static void Show(EntityManager em, Entity e, bool on)
        {
            if (!em.Exists(e) || !em.HasComponent<Selectable>(e)) return;
            var s = em.GetComponentData<Selectable>(e).selectionEntity;
            if (em.Exists(s) && em.HasComponent<SelectableState>(s))
                em.SetComponentData(s, on ? SelectableState.Selected : SelectableState.Deselected);
        }
    }

    [HarmonyPatch(typeof(ObjectSelectionSystem.PreSelectionResolveJob), "ScheduleDiscardParallel")]
    static class KeepPreselectionPatch
    {
        static bool Prefix() => !Select.KeepPreselection;
    }

    // The box-selection frame is this PC's own: never drawn from the partner's drag, never hidden mid-drag.
    [HarmonyPatch(typeof(UIViewManager))]
    static class SelectionFramePatch
    {
        [HarmonyPrefix, HarmonyPatch("ShowSelectionFrame")]
        static bool Show() => Select.MyFrame;

        [HarmonyPrefix, HarmonyPatch("HideSelectionFrame")]
        static bool Hide() => Select.MayHideFrame;
    }

    // On Update, not OnUpdateSimulation: the latter is skipped on ticks where this PC's UI has nothing to refresh.
    [HarmonyPatch(typeof(SystemBase), nameof(SystemBase.Update))]
    static class SelectionUiPatch
    {
        static void Prefix(SystemBase __instance) { if (__instance is GameStateUpdateHandler) Select.UiBegin(__instance.EntityManager); }
        static void Finalizer(SystemBase __instance) { if (__instance is GameStateUpdateHandler) Select.UiEnd(__instance.EntityManager); }
    }
}
