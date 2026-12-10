using System.IO;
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
    public static class SelfTest
    {
        static string _save, _label = "run", _out;
        static int _ticks = 900;
        static bool _loading;

        static string ConfigPath => Path.Combine(BepInEx.Paths.ConfigPath, "dinocoop-selftest.txt");

        public static bool Enabled => _save != null;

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
                    case "label": _label = kv[1].Trim(); break;
                }
            }
            _out = Path.Combine(BepInEx.Paths.BepInExRootPath, $"dinocoop-selftest-{_label}.log");
            File.WriteAllText(_out, $"selftest save={_save} ticks={_ticks}\n");
            Application.runInBackground = true; // keep ticking if the window loses focus
            Session.Loopback = true;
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
            if (!_loading && Time.realtimeSinceStartup > 20f && Session.World != null)
            {
                _loading = true;
                Log("loading " + _save);
                Session.Arm(12345u, 30);
                var em = Session.World.EntityManager;
                em.SetComponentData(em.CreateEntity(typeof(LoadRequest)), new LoadRequest { NameToLoad = _save, FromMenu = true });
            }
            if (Session.Active && Session.Tick >= _ticks)
            {
                Log($"DONE tick={Session.Tick} desync={Session.Desync ?? "none"}");
                File.Delete(ConfigPath);
                Application.Quit();
            }
        }

        // The scripted partner: speeds the game up and back down through the replicated command path,
        // and picks up a building and drags its ghost around (ticks 100-200) while this PC stays idle.
        public static TickInput PartnerInput(int tick)
        {
            var t = new TickInput();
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
