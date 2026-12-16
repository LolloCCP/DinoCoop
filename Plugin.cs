using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace DinoCoop
{
    [BepInPlugin("lollo.dino.coop", "DINO Co-op", Version)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Version = "1.0.1";
        public static ManualLogSource Log;

        void Awake()
        {
            Log = Logger;
            Proto.Init();
            SelfTest.Init();
            new Harmony("lollo.dino.coop").PatchAll();
            // DINO destroys BepInEx's manager object after startup, so run on our own hidden, persistent one
            var go = new GameObject("DinoCoop") { hideFlags = HideFlags.HideAndDontSave };
            DontDestroyOnLoad(go);
            go.AddComponent<Runner>();
            Log.LogInfo("DINO Co-op " + Version + " loaded - press F8");
        }
    }

    public class Runner : MonoBehaviour
    {
        bool _show = true;
        Rect _win = new Rect(20, 80, 360, 10);
        GUIStyle _banner;

        void Start() => Plugin.Log.LogInfo("Co-op runner started");

        void Update()
        {
            if (Input.GetKeyDown(KeyCode.F8)) _show = !_show;
            if (Session.World != null && !Session.InGame()) SystemStatePatch.Capture(Session.World);
            if (Session.Active && !Session.InGame()) Session.Stop("left the mission", notify: true);
            if (Session.Armed && Time.realtimeSinceStartup - Session.ArmedSince > 180f) Session.Stop("the shared save did not load", notify: true);
            SelfTest.Update();
            if (!Net.TryInit()) return;
            Net.Pump();
            Transfer.Update();
            // the first ticks wait for the slower PC to receive and load the save
            float timeout = Session.Tick < 10 ? 180f : 30f;
            if (Session.Active && Session.WaitingSince > 0 && Time.realtimeSinceStartup - Session.WaitingSince > timeout)
                Session.Stop($"partner not responding for {timeout:F0} s");
        }

        void OnApplicationQuit()
        {
            Session.Stop("quit", notify: true);
            Net.Leave();
        }

        void OnGUI()
        {
            if (_banner == null)
                _banner = new GUIStyle(GUI.skin.label) { fontSize = 15, fontStyle = FontStyle.Bold, wordWrap = true, normal = { textColor = Color.yellow } };
            if (_show) _win = GUILayout.Window(0x0C00, _win, Window, "DINO Co-op " + Plugin.Version + "  (F8)");
            else
            {
                GUILayout.BeginArea(new Rect(20, 80, 360, 120));
                Warnings();
                GUILayout.EndArea();
            }
        }

        // Also shown while the window is hidden.
        void Warnings()
        {
            if (Session.Desync != null) GUILayout.Label(Session.Desync + " - games have diverged (see BepInEx log)", _banner);
            if (Session.Active && Session.WaitingSince > 0 && Time.realtimeSinceStartup - Session.WaitingSince > 1f)
                GUILayout.Label("Waiting for partner...", _banner);
        }

        void Window(int id)
        {
            Warnings();
            GUILayout.Label("Lobby: " + Net.Status);
            if (Proto.PeerVersion != null) GUILayout.Label("Partner mod: " + Proto.PeerVersion);
            if (Session.Message != "") GUILayout.Label(Session.Message);

            if (!Net.TryInit()) { GUILayout.Label("Waiting for Steam..."); GUI.DragWindow(); return; }

            if (Transfer.Busy) GUILayout.Label($"Transferring game... {Transfer.Progress:P0}");
            if (Session.Active) GUILayout.Label($"Tick {Session.Tick}   {Session.TickRate} ticks/s   input delay {Session.Delay}");

            if (Net.Lobby == Steamworks.CSteamID.Nil)
            {
                if (GUILayout.Button("Host co-op (you are the host)")) Net.Host();
                GUILayout.Label("To join a friend: accept their Steam invite.");
            }
            else if (Net.IsHost)
            {
                if (GUILayout.Button("Invite friend (Steam overlay)")) Net.Invite();
                if (Net.Ready && !Transfer.Busy && !Session.Armed)
                {
                    if (!Session.Active) // the rate is part of the simulation: both PCs get it when the game starts
                    {
                        GUILayout.BeginHorizontal();
                        GUILayout.Label("Ticks/s");
                        foreach (int r in new[] { 20, 30, 60 })
                            if (GUILayout.Toggle(Session.TickRate == r, r.ToString(), "Button")) Session.TickRate = r;
                        GUILayout.EndHorizontal();
                    }
                    string label = Session.Desync != null ? "Resync partner to my game" : Session.Active ? "Restart co-op from my game" : "Start co-op with my current game";
                    if (GUILayout.Button(label)) Transfer.HostStart();
                }
                if (Session.Active && GUILayout.Button("Stop co-op")) Session.Stop("stopped by host", notify: true);
                if (GUILayout.Button("Close lobby")) { Session.Stop("host left", notify: true); Net.Leave(); }
            }
            else
            {
                if (!Session.Active && !Session.Armed && !Transfer.Busy)
                    GUILayout.Label("Connected. Waiting for the host to start - their game loads here automatically.");
                if (GUILayout.Button("Disconnect")) { Session.Stop("partner left", notify: true); Net.Leave(); }
            }
            GUI.DragWindow();
        }
    }
}
