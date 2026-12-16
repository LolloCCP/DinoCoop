using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace DinoCoop
{
    [BepInPlugin("lollo.dino.coop", "DINO Co-op", Version)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Version = "1.1.0";
        public static ManualLogSource Log;

        void Awake()
        {
            Log = Logger;
            Settings.Init(Config);
            Proto.Init();
            SelfTest.Init();
            new Harmony("lollo.dino.coop").PatchAll();
            // DINO destroys BepInEx's manager object after startup, so run on our own hidden, persistent one
            var go = new GameObject("DinoCoop") { hideFlags = HideFlags.HideAndDontSave };
            DontDestroyOnLoad(go);
            go.AddComponent<Runner>();
            Log.LogInfo("DINO Co-op " + Version + " loaded - press " + Settings.MenuKey.Value);
        }
    }

    public class Runner : MonoBehaviour
    {
        public static Runner Instance;
        float _lastResync = -1000f;

        void Awake() => Instance = this;

        void Start() => Plugin.Log.LogInfo("Co-op runner started");

        void Update()
        {
            if (Session.World != null && !Session.InGame()) SystemStatePatch.Capture(Session.World);
            if (Session.Active && !Session.InGame()) Session.Stop("left the mission", notify: true);
            if (Session.Armed && Time.realtimeSinceStartup - Session.ArmedSince > 180f) Session.Stop("the shared save did not load", notify: true);
            SelfTest.Update();
            if (!Net.TryInit()) return;
            Net.Pump();
            Transfer.Update();
            // not over and over: games that keep splitting need a human
            float now = Time.realtimeSinceStartup;
            if (Net.IsHost && Session.Active && Session.Desync != null && Settings.AutoResync.Value && now - Session.DesyncAt > 1f && now - _lastResync > 60f)
            {
                _lastResync = now;
                Transfer.HostStart();
            }
            // the first ticks wait for the slower PC to receive and load the save
            float timeout = Session.Tick < 10 ? 180f : 30f;
            if (Session.Active && Session.WaitingSince > 0 && Time.realtimeSinceStartup - Session.WaitingSince > timeout)
                Session.Stop($"partner not responding for {timeout:F0} s");
        }

        void LateUpdate() => Ui.Update(); // apart from the above: a problem in here must not stop the session

        void OnApplicationQuit()
        {
            Session.Stop("quit", notify: true);
            Net.Leave();
        }
    }
}
