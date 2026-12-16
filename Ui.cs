using System;
using System.Collections.Generic;
using System.Linq;
using Audio;
using TMPro;
using UI.MainMenuScripts;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Localization.Components;
using UnityEngine.UI;

namespace DinoCoop
{
    // The co-op window, the messages on top of the screen and the entry in the game's menu, built from the game's own art.
    // A real canvas, so the game itself knows when the mouse is over it and ignores clicks there.
    static class Ui
    {
        static readonly Color Light = Hex(0xE9DCBF), Accent = Hex(0xCA9471), Muted = Hex(0xABA291), Warning = Hex(0xF2B84B);
        static readonly string[] TabNames = { "Game", "Partner may", "Settings" };
        static readonly KeyCode[] Keys = Enumerable.Range((int)KeyCode.F1, 12).Select(k => (KeyCode)k).ToArray();

        static readonly Dictionary<string, Sprite> _sprites = new Dictionary<string, Sprite>();
        static TMP_FontAsset _title, _button, _text;
        static GameObject _root, _window, _banner, _status;
        static CanvasScaler _scaler;
        static TMP_Text _bannerText, _hint;
        static MainMenuButton _menuButton;
        static int _tab;
        static float _nextRefresh, _toastUntil, _nextDenied;
        static string _toast;
        static readonly List<Action> _refresh = new List<Action>();

        public static bool Open => _window != null && _window.activeSelf;

        static Color Hex(int rgb) => new Color32((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, 255);

        public static void Toast(string message)
        {
            _toast = message;
            _toastUntil = Time.realtimeSinceStartup + 5f;
            _nextRefresh = 0;
        }

        // The host did not allow this order. Not on every click.
        public static void Denied(Right right)
        {
            if (Time.realtimeSinceStartup < _nextDenied) return;
            _nextDenied = Time.realtimeSinceStartup + 3f;
            Sound(UIAudioEvent.DisabledClick);
            Toast("The host does not allow this: " + Settings.RightList.First(r => r.right == right).name.ToLowerInvariant());
        }

        public static void Update()
        {
            if (_root == null && !Build()) return;
            AddMenuButton();
            if (Input.GetKeyDown(Settings.MenuKey.Value)) Show(!Open);
            else if (Open && Input.GetKeyDown(KeyCode.Escape)) Show(false);
            if (Time.realtimeSinceStartup < _nextRefresh) return;
            Refresh();
        }

        public static void Show(bool open)
        {
            if (_window == null || open == Open) return;
            _window.SetActive(open);
            Sound(open ? UIAudioEvent.Click : UIAudioEvent.CloseClick);
            // the game's menu hears the Escape key only while it is selected, and clicking in here deselects it
            var menu = MainMenu.Instance;
            if (EventSystem.current != null) EventSystem.current.SetSelectedGameObject(!open && menu != null && menu.Active ? menu.gameObject : null);
            Refresh();
        }

        static void Refresh()
        {
            _nextRefresh = Time.realtimeSinceStartup + 0.2f;
            _scaler.referenceResolution = new Vector2(3840, 2160) * 100f / Settings.Scale.Value;
            foreach (var r in _refresh) r();
        }

        // ---------- what it says ----------

        static bool Alone => !Session.Active && !Session.Armed && !Transfer.Busy;

        static string BannerText()
        {
            float now = Time.realtimeSinceStartup;
            if (Session.Active && Session.Desync != null)
                return Net.IsHost ? "The two games no longer match. Press " + Settings.MenuKey.Value + " to resync" : "The two games no longer match. The host can resync them";
            if (Session.Active && Session.WaitingSince > 0 && now - Session.WaitingSince > 1f) return $"Waiting for {Net.PeerName}... {now - Session.WaitingSince:F0} s";
            if (Transfer.Busy) return Transfer.Progress > 0 ? $"{Session.Message} {Transfer.Progress:P0}" : Session.Message;
            if (Session.Armed) return Session.Message;
            return now < _toastUntil ? _toast : null;
        }

        static string StatusLine() => !Session.Active || !Settings.StatusLine.Value ? null
            : $"Co-op   {Net.PeerName}   ping {(Net.Ping < 0 ? "?" : Net.Ping.ToString())} ms   {Session.TickRate} ticks/s";

        static string GameText()
        {
            if (!Net.TryInit()) return "Waiting for Steam...";
            if (Transfer.Busy || Session.Armed) return BannerText();
            if (Session.Active)
                return $"Playing with {Net.PeerName}\n{Session.TickRate} ticks per second, orders run after {Session.Delay * 1000 / Session.TickRate} ms"
                    + (Session.Desync != null ? $"\n<color=#F2B84B>{Session.Desync}: the two games no longer match</color>" : "");
            string last = Session.Message == "" ? "" : "\n" + Session.Message;
            if (Net.Lobby == Steamworks.CSteamID.Nil)
                return "Share one kingdom with a friend.\nTo join somebody, accept their Steam invite."
                    + (Net.Status == "Not in a lobby" ? "" : "\n" + Net.Status) + last;
            if (!Net.IsHost) return $"Connected to {Net.PeerName}.\nTheir game loads here by itself when they start." + last;
            if (!Net.Ready) return Net.Status + last;
            return $"{Net.PeerName} is here.\n{Session.CanHost() ?? "Ready to start"}" + (Session.Message == Session.CanHost() ? "" : last);
        }

        // ---------- building blocks ----------

        static Sprite Art(string name) => _sprites.TryGetValue(name, out var s) ? s : null;

        static void Sound(UIAudioEvent e)
        {
            try { AudioManager.PlayUISound(e); }
            catch (NullReferenceException) { } // the game has no sound yet
        }

        static GameObject New(string name, Transform parent)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            return go;
        }

        static Image Picture(GameObject go, string sprite, bool sliced = true)
        {
            var i = go.AddComponent<Image>();
            i.sprite = Art(sprite);
            if (i.sprite == null) i.color = new Color(0.15f, 0.14f, 0.13f, 0.95f); // renamed by a game update: still usable
            i.type = sliced ? Image.Type.Sliced : Image.Type.Simple;
            return i;
        }

        static void Size(GameObject go, float width, float height)
        {
            var l = go.AddComponent<LayoutElement>();
            if (width > 0) l.preferredWidth = l.minWidth = width;
            if (height > 0) l.preferredHeight = l.minHeight = height;
        }

        static TMP_Text Text(string name, Transform parent, TMP_FontAsset font, float size, Color color, TextAlignmentOptions align, bool caps)
        {
            var t = New(name, parent).AddComponent<TextMeshProUGUI>();
            t.font = font;
            t.fontSize = size;
            t.color = color;
            t.alignment = align;
            t.raycastTarget = false;
            if (caps) t.fontStyle = FontStyles.UpperCase;
            return t;
        }

        static Button Clickable(GameObject go, Action click)
        {
            var b = go.AddComponent<Button>();
            b.navigation = new Navigation { mode = Navigation.Mode.None };
            var c = b.colors;
            c.normalColor = new Color(0.88f, 0.88f, 0.88f);
            c.highlightedColor = Color.white;
            c.pressedColor = new Color(0.7f, 0.7f, 0.7f);
            b.colors = c;
            b.onClick.AddListener(() => { Sound(UIAudioEvent.Click); click(); Refresh(); });
            return b;
        }

        static void VisibleIf(GameObject go, Func<bool> when) => _refresh.Add(() => { if (go.activeSelf != when()) go.SetActive(!go.activeSelf); });

        static void Stack(GameObject go, float spacing)
        {
            var v = go.AddComponent<VerticalLayoutGroup>();
            v.spacing = spacing;
            v.childAlignment = TextAnchor.UpperCenter;
            v.childControlWidth = v.childControlHeight = true;
            v.childForceExpandWidth = v.childForceExpandHeight = false;
        }

        static HorizontalLayoutGroup Line(GameObject go, float spacing)
        {
            var h = go.AddComponent<HorizontalLayoutGroup>();
            h.spacing = spacing;
            h.childAlignment = TextAnchor.MiddleCenter;
            h.childControlWidth = h.childControlHeight = true;
            h.childForceExpandWidth = h.childForceExpandHeight = false;
            return h;
        }

        static void BigButton(Transform parent, Func<string> label, Func<bool> when, Action click)
        {
            var go = New(label(), parent);
            Picture(go, "enter_button");
            Size(go, 760, 80);
            Line(go, 0);
            Clickable(go, click);
            var t = Text("Text", go.transform, _button, 38, Light, TextAlignmentOptions.Center, true);
            _refresh.Add(() => t.text = label());
            VisibleIf(go, when);
        }

        // Like a line in the game's options: name, arrow, value, arrow.
        static void Option(Transform parent, string name, string hint, Func<string> value, Action<int> step, Func<bool> editable = null)
        {
            var row = New(name, parent);
            Size(row, 1240, 56);
            Line(row, 24);
            var area = row.AddComponent<Image>(); // something to hover over
            area.color = Color.clear;
            var over = row.AddComponent<Hover>();
            var label = Text("Name", row.transform, _title, 38, Muted, TextAlignmentOptions.Right, true);
            label.text = name;
            Size(label.gameObject, 680, 56);
            over.Changed = on =>
            {
                label.color = on ? Light : Muted;
                _hint.text = on ? hint : "";
            };
            var left = Arrow(row.transform, "Previous", false, () => step(-1));
            var shown = Text("Value", row.transform, _title, 38, Accent, TextAlignmentOptions.Center, true);
            Size(shown.gameObject, 360, 56);
            var right = Arrow(row.transform, "Next", true, () => step(1));
            _refresh.Add(() =>
            {
                shown.text = value();
                bool can = editable == null || editable();
                foreach (var b in new[] { left, right }) { b.interactable = can; b.targetGraphic.enabled = can; }
            });
        }

        static Button Arrow(Transform parent, string name, bool right, Action click)
        {
            var go = New(name, parent);
            Size(go, 60, 56);
            var area = go.AddComponent<Image>();
            area.color = Color.clear; // a bigger target than the arrow itself
            var b = Clickable(go, click);
            var pic = New("Arrow", go.transform);
            var i = Picture(pic, "Arrow_select", false);
            i.raycastTarget = false;
            i.rectTransform.sizeDelta = new Vector2(24, 40);
            pic.transform.localScale = new Vector3(right ? -1 : 1, 1, 1);
            b.targetGraphic = i;
            return b;
        }

        static void Choice<T>(Transform parent, string name, string hint, BepInEx.Configuration.ConfigEntry<T> entry, T[] values, Func<T, string> show) =>
            Option(parent, name, hint, () => show(entry.Value), by =>
            {
                int at = Array.IndexOf(values, entry.Value) + by;
                entry.Value = values[(at + values.Length) % values.Length];
            });

        static void YesNo(Transform parent, string name, string hint, BepInEx.Configuration.ConfigEntry<bool> entry) =>
            Option(parent, name, hint, () => entry.Value ? "Yes" : "No", _ => entry.Value = !entry.Value);

        static void Note(Transform parent, Func<string> text)
        {
            var t = Text("Note", parent, _text, 30, Muted, TextAlignmentOptions.Center, false);
            Size(t.gameObject, 1240, 0);
            _refresh.Add(() => t.text = text());
        }

        // ---------- the window ----------

        static bool Build()
        {
            if (MainMenu.Instance == null) return false; // brings the art with it
            foreach (var s in Resources.FindObjectsOfTypeAll<Sprite>()) _sprites[s.name] = s;
            var fonts = Resources.FindObjectsOfTypeAll<TMP_FontAsset>();
            TMP_FontAsset Font(string name) => fonts.FirstOrDefault(f => f.name == name) ?? TMP_Settings.defaultFontAsset;
            _title = Font("EBGaramond");
            _button = Font("EBGaramondShadow");
            _text = Font("Rubik-Regular");
            foreach (var n in new[] { "mission_rectangle", "enter_button", "But_close", "Arrow_select", "Line_decor_296", "dark_tab_m" })
                if (Art(n) == null) Plugin.Log.LogWarning("Missing art (game updated?): " + n);
            _refresh.Clear();

            _root = new GameObject("DinoCoop UI", typeof(RectTransform));
            UnityEngine.Object.DontDestroyOnLoad(_root);
            var canvas = _root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 1000;
            _scaler = _root.AddComponent<CanvasScaler>();
            _scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            _scaler.matchWidthOrHeight = 1;
            _root.AddComponent<GraphicRaycaster>();

            _status = New("Status", _root.transform);
            Place(_status, new Vector2(0, 1), new Vector2(30, -12));
            var status = Text("Text", _status.transform, _text, 26, Muted, TextAlignmentOptions.TopLeft, false);
            status.rectTransform.pivot = status.rectTransform.anchorMin = status.rectTransform.anchorMax = new Vector2(0, 1);
            status.rectTransform.sizeDelta = new Vector2(1400, 40);
            _refresh.Add(() => status.text = StatusLine() ?? "");

            BuildWindow();

            _banner = New("Banner", _root.transform);
            Place(_banner, new Vector2(0.5f, 1), new Vector2(0, -230));
            var back = Picture(_banner, "dark_tab_m");
            back.raycastTarget = false;
            Line(_banner, 0).padding = new RectOffset(110, 110, 32, 32);
            Fit(_banner, true);
            _bannerText = Text("Text", _banner.transform, _text, 36, Warning, TextAlignmentOptions.Center, false);
            _refresh.Add(() =>
            {
                string s = BannerText();
                if (!string.IsNullOrEmpty(s)) _bannerText.text = s;
            });
            VisibleIf(_banner, () => !string.IsNullOrEmpty(BannerText()));

            Refresh();
            return true;
        }

        static void Place(GameObject go, Vector2 corner, Vector2 at)
        {
            var r = (RectTransform)go.transform;
            r.anchorMin = r.anchorMax = r.pivot = corner;
            r.anchoredPosition = at;
        }

        static void Fit(GameObject go, bool width)
        {
            var f = go.AddComponent<ContentSizeFitter>();
            f.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            if (width) f.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
        }

        static void BuildWindow()
        {
            _window = New("Window", _root.transform);
            Place(_window, new Vector2(0.5f, 1), new Vector2(0, -300));
            ((RectTransform)_window.transform).sizeDelta = new Vector2(1480, 600);
            Picture(_window, "mission_rectangle");
            Stack(_window, 22);
            _window.GetComponent<VerticalLayoutGroup>().padding = new RectOffset(110, 110, 90, 80);
            Fit(_window, false);

            var close = New("Close", _window.transform);
            close.AddComponent<LayoutElement>().ignoreLayout = true;
            Place(close, new Vector2(1, 1), new Vector2(-46, 18)); // on the rod, like the game's other windows
            ((RectTransform)close.transform).sizeDelta = new Vector2(56, 56);
            Picture(close, "But_close", false);
            Clickable(close, () => Show(false));

            Text("Title", _window.transform, _title, 66, Light, TextAlignmentOptions.Center, true).text = "Co-op";

            var tabs = New("Tabs", _window.transform);
            Line(tabs, 40);
            var pages = new GameObject[TabNames.Length];
            for (int n = 0; n < TabNames.Length; n++)
            {
                int tab = n;
                var go = New(TabNames[n], tabs.transform);
                Size(go, 380, 64);
                Line(go, 0);
                go.AddComponent<Image>().color = Color.clear;
                Clickable(go, () => _tab = tab);
                var t = Text("Text", go.transform, _title, 42, Accent, TextAlignmentOptions.Center, true);
                t.text = TabNames[n];
                _refresh.Add(() => t.color = _tab == tab ? Light : Accent);
                var mark = New("Selected", go.transform);
                mark.AddComponent<LayoutElement>().ignoreLayout = true;
                Place(mark, new Vector2(0.5f, 0), Vector2.zero);
                ((RectTransform)mark.transform).sizeDelta = new Vector2(296, 8);
                Picture(mark, "Line_decor_296", false).raycastTarget = false;
                VisibleIf(mark, () => _tab == tab);
                pages[n] = New("Page " + TabNames[n], _window.transform);
                Stack(pages[n], n == 0 ? 18 : 4);
                VisibleIf(pages[n], () => _tab == tab);
            }

            _hint = Text("Hint", _window.transform, _text, 28, Muted, TextAlignmentOptions.Center, false);
            Size(_hint.gameObject, 1240, 40);

            GamePage(pages[0].transform);
            RightsPage(pages[1].transform);
            SettingsPage(pages[2].transform);
            var foot = Text("Version", _window.transform, _text, 22, Muted, TextAlignmentOptions.Center, false);
            _refresh.Add(() => foot.text = $"DINO Co-op {Plugin.Version}   ·   {Settings.MenuKey.Value} opens and closes this window");
            _window.SetActive(false);
        }

        static void GamePage(Transform p)
        {
            var t = Text("Status", p, _text, 34, Light, TextAlignmentOptions.Center, false);
            Size(t.gameObject, 1240, 0);
            _refresh.Add(() => t.text = GameText());
            bool InLobby() => Net.Lobby != Steamworks.CSteamID.Nil;

            BigButton(p, () => "Host co-op", () => !InLobby() && Net.TryInit(), Net.Host);
            BigButton(p, () => "Invite a friend", () => InLobby() && Net.IsHost && !Net.Ready, Net.Invite);
            BigButton(p, () => Session.Desync != null && Session.Active ? "Resync the games" : Session.Active ? "Restart from my game" : "Start co-op",
                () => Net.IsHost && Net.Ready && !Transfer.Busy && !Session.Armed && Session.CanHost() == null, Transfer.HostStart);
            BigButton(p, () => "Stop co-op", () => Net.IsHost && !Alone, () => Session.Stop("stopped by host", notify: true));
            BigButton(p, () => Net.IsHost ? "Close the lobby" : "Leave", InLobby, () =>
            {
                Session.Stop(Net.IsHost ? "host left" : "partner left", notify: true);
                Net.Leave();
            });
        }

        static void RightsPage(Transform p)
        {
            bool Guest() => Net.Lobby != Steamworks.CSteamID.Nil && !Net.IsHost;
            Right Now() => Guest() ? Session.Rights : Settings.Rights;
            Note(p, () => !Guest() ? "What your partner may do in your games. Changes count at once."
                : Session.Active ? "What the host lets you do" : "The host decides. Shown here once the game has started.");
            foreach (var (right, name, hint) in Settings.RightList)
                Option(p, name, hint, () => Guest() && !Session.Active ? "-" : (Now() & right) != 0 ? "Yes" : "No", _ => Settings.Toggle(right), () => !Guest());
        }

        static void SettingsPage(Transform p)
        {
            Note(p, () => "When you host, from the next start");
            Choice(p, "Ticks per second", "Also the frame rate during co-op. Lower is easier on slow PCs and connections", Settings.Rate, Settings.Rates, v => v.ToString());
            Choice(p, "Input delay", "Time between an order and its execution. Automatic measures the connection", Settings.DelayMs, Settings.Delays, v => v == 0 ? "Automatic" : v + " ms");
            YesNo(p, "Slow down if needed", "Halve the ticks per second when one of the PCs can't keep up", Settings.AutoRate);
            YesNo(p, "Resync automatically", "When the games stop matching, load the host's on both PCs without asking", Settings.AutoResync);
            Note(p, () => "On this PC");
            Choice(p, "Key for this window", "", Settings.MenuKey, Keys, v => v.ToString());
            YesNo(p, "Show ping and speed", "A small line in the corner while playing together", Settings.StatusLine);
            Choice(p, "Window size", "", Settings.Scale, Settings.Scales, v => v + "%");
        }

        // ---------- the entry in the game's menu (the same class is the pause menu) ----------

        static void AddMenuButton()
        {
            var menu = MainMenu.Instance;
            if (_menuButton != null || menu == null || menu.inMapEditor || menu.optionsButton == null) return;
            var options = menu.optionsButton;
            _menuButton = UnityEngine.Object.Instantiate(options, options.transform.parent);
            _menuButton.name = "Co-op";
            _menuButton.transform.SetSiblingIndex(options.transform.GetSiblingIndex());
            foreach (var l in _menuButton.GetComponentsInChildren<LocalizeStringEvent>(true)) UnityEngine.Object.DestroyImmediate(l);
            _menuButton.GetComponentInChildren<TMP_Text>(true).text = "Co-op";
            var b = _menuButton.GetComponent<Button>();
            b.onClick = new Button.ButtonClickedEvent(); // the copy would open the options
            b.onClick.AddListener(() => Show(true));
            _menuButton.Init();
            _menuButton.Deselect();
        }

        // ---------- self-test ----------

        public static void Point(string path) =>
            ExecuteEvents.Execute(_root.transform.Find(path).gameObject, new PointerEventData(EventSystem.current), ExecuteEvents.pointerEnterHandler);

        // Clicks like the mouse would: only works if nothing covers the button. Path: "Window/Tabs/Settings".
        public static bool Click(string path)
        {
            var t = path == "menu" ? _menuButton?.transform : _root?.transform.Find(path);
            if (t == null || !t.gameObject.activeInHierarchy) return false;
            Canvas.ForceUpdateCanvases();
            var corners = new Vector3[4];
            ((RectTransform)t).GetWorldCorners(corners);
            var data = new PointerEventData(EventSystem.current) { position = (corners[0] + corners[2]) / 2 };
            var hits = new List<RaycastResult>();
            EventSystem.current.RaycastAll(data, hits);
            var hit = hits.Count == 0 ? null : ExecuteEvents.GetEventHandler<IPointerClickHandler>(hits[0].gameObject);
            if (hit != t.gameObject) return false;
            return ExecuteEvents.Execute(hit, data, ExecuteEvents.pointerClickHandler);
        }
    }

    sealed class Hover : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        public Action<bool> Changed;
        public void OnPointerEnter(PointerEventData e) => Changed(true);
        public void OnPointerExit(PointerEventData e) { if (e.fullyExited) Changed(false); }
        void OnDisable() => Changed?.Invoke(false);
    }
}
