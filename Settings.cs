using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using Systems.GameStateSystems.InputHandle;
using UnityEngine;

namespace DinoCoop
{
    // What the host lets the partner do.
    [Flags]
    public enum Right { None = 0, Build = 1, Demolish = 2, Army = 4, Train = 8, Economy = 16, Research = 32, Spells = 64, Time = 128, All = 255 }

    // Saved in BepInEx\config\lollo.dino.coop.cfg, changed in the co-op window.
    static class Settings
    {
        public static ConfigEntry<KeyCode> MenuKey;
        public static ConfigEntry<bool> StatusLine, AutoRate, AutoResync;
        public static ConfigEntry<int> Scale, Rate, DelayMs;
        static readonly Dictionary<Right, ConfigEntry<bool>> _rights = new Dictionary<Right, ConfigEntry<bool>>();

        public static readonly int[] Rates = { 20, 30, 60 }, Delays = { 0, 50, 100, 150, 200, 300 }, Scales = { 80, 90, 100, 110, 125, 150 };

        public static readonly (Right right, string name, string hint)[] RightList =
        {
            (Right.Build, "Build", "Place, upgrade, repair and pause buildings, open gates"),
            (Right.Demolish, "Demolish", "Tear down buildings and disband units"),
            (Right.Army, "Command the army", "Move, attack, use unit abilities and towers"),
            (Right.Train, "Train units", "Queue and cancel training, move rally flags"),
            (Right.Economy, "Manage the economy", "Workers, work areas, resource limits and the market"),
            (Right.Research, "Research", "Start and cancel research"),
            (Right.Spells, "Cast spells", ""),
            (Right.Time, "Pause and game speed", "Affects both players"),
        };

        public static void Init(ConfigFile c)
        {
            MenuKey = c.Bind("Interface", "MenuKey", KeyCode.F8, "Opens the co-op window");
            StatusLine = c.Bind("Interface", "StatusLine", true, "Show ping and speed during co-op (warnings are always shown)");
            Scale = c.Bind("Interface", "Scale", 100, new ConfigDescription("Size of the co-op window in %", new AcceptableValueList<int>(Scales)));
            Rate = c.Bind("Host", "TicksPerSecond", 60, new ConfigDescription("Simulation steps (and frames) per second", new AcceptableValueList<int>(Rates)));
            DelayMs = c.Bind("Host", "InputDelay", 0, new ConfigDescription("Milliseconds between an order and its execution, 0 = from the ping", new AcceptableValueList<int>(Delays)));
            AutoRate = c.Bind("Host", "SlowDownAutomatically", true, "Halve the ticks per second when one of the PCs can't keep up");
            AutoResync = c.Bind("Host", "ResyncAutomatically", false, "Reload both games from the host's when they stop matching");
            foreach (var (right, name, hint) in RightList)
                _rights[right] = c.Bind("Partner may", right.ToString(), right != Right.Time, hint == "" ? name : hint);
        }

        public static Right Rights
        {
            get
            {
                var sum = Right.None;
                foreach (var kv in _rights) if (kv.Value.Value) sum |= kv.Key;
                return sum;
            }
        }

        public static void Toggle(Right r) => _rights[r].Value = !_rights[r].Value;

        static readonly Dictionary<int, Right> _needs = Needs();

        static Dictionary<int, Right> Needs()
        {
            var d = new Dictionary<int, Right>();
            void Add(Right r, params string[] names) { foreach (int id in Commands.Ids(names)) d[id] = r; }

            foreach (var name in Enum.GetNames(typeof(SystemCommandType))) // every order to units starts with "Unit"
                if (name.StartsWith("Unit")) Add(Right.Army, name);
            foreach (var name in new[] { "UnitScreenSelect", "UnitTotalSelect" }) foreach (int id in Commands.Ids(name)) d.Remove(id);
            Add(Right.Army, "HorseDose", "ExplosiveArrowsSkill", "ApplyFormationPreset", "ApplyFormationOrder", "PlayerResurrection", "MassHeal", "PlayerSummon",
                "MeteorCast", "SelectedUndeadToBase", "SelectedUndeadToConvert", "ZombiesToConvert", "TowerActionSwitch", "TowerSwitchPlace", "TowerToTower");
            Add(Right.Build, "ConstructionBuild", "ConstructionSelectBuilding", "FreeConstructionSelectBuilding", "CopyBuildingForConstruction", "ConstructionDraw",
                "UpgradeBuilding", "CancelUpgradeBuilding", "RepairBuilding", "AutoRepairBuilding", "AutoRepair", "BuildPriorityUp", "TogglePauseBuild",
                "GateToggleBuilding", "AllGateOpenClose");
            Add(Right.Demolish, "DestroyBuilding", "UnitDisband", "StartDisband");
            Add(Right.Train, "StartTrain", "CancelTrain", "UnitTrainerFlag", "ApplyUnitTrainerFlag", "MoveUnitTrainerFlag", "CancelUndeadConversion",
                "ToggleBurialAutoConvert", "TogglePlayerResurrectAutoConvert");
            Add(Right.Economy, "ApplyMarketDeal", "ToggleMarketDealRepeatState", "WorkerDistributionLimit", "WorkersRadiusChange", "WorkTargetLinkFlag",
                "ApplyWorkTargetLinkFlag", "ResetWorkTargetLinkFlag", "ResourceRestriction", "TogglePauseSelfProducer");
            Add(Right.Research, "RunResearch", "CloseResearch");
            Add(Right.Spells, "ChangeCastSpellType", "CastSpell");
            Add(Right.Time, "TimeControl");
            return d;
        }

        // None: everybody may.
        public static Right Needed(int command) => _needs.TryGetValue(command, out var r) ? r : Right.None;

        public static bool Allowed(int command, Right rights) => (Needed(command) & ~rights) == 0;
    }
}
