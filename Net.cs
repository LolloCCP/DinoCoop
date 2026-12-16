using System;
using System.Collections.Generic;
using System.IO;
using Steamworks;

namespace DinoCoop
{
    // Steam friends-only lobby for matchmaking + Steam P2P (relayed, NAT-safe) for traffic.
    public static class Net
    {
        public const int Channel = 7;
        public static CSteamID Lobby = CSteamID.Nil;
        public static CSteamID Peer = CSteamID.Nil;
        public static bool IsHost;
        public static bool Ready => Peer != CSteamID.Nil;
        public static string Status = "Not in a lobby";
        public static float LastRecv;
        public static Action<BinaryReader> OnMessage;

        static bool _init;
        static Callback<LobbyCreated_t> _created;
        static Callback<GameLobbyJoinRequested_t> _joinReq;
        static Callback<LobbyEnter_t> _entered;
        static Callback<LobbyChatUpdate_t> _chat;
        static Callback<P2PSessionRequest_t> _p2pReq;
        static Callback<GameRichPresenceJoinRequested_t> _rpJoin;
        static readonly byte[] _buf = new byte[64 * 1024];
        static readonly List<int> _pings = new List<int>();
        static float _nextPing;
        static readonly Queue<byte[]> _backlog = new Queue<byte[]>(); // refused by Steam (its send queue is full), in order

        // Round trip in ms: one of the fastest of the last few, so that hiccups (loading screens) do not count. -1: not known yet.
        public static int Ping
        {
            get
            {
                if (_pings.Count == 0) return -1;
                var sorted = new List<int>(_pings);
                sorted.Sort();
                return sorted[sorted.Count / 4];
            }
        }

        public static void OnPong(int ms)
        {
            if (_pings.Count == 9) _pings.RemoveAt(0);
            _pings.Add(ms);
        }

        public static string PeerName => !Ready || Link.On ? "partner" : SteamFriends.GetFriendPersonaName(Peer);

        // Steam is initialized by the game itself; wait until it is.
        public static bool TryInit()
        {
            if (_init || Link.On) return true;
            try { SteamUser.GetSteamID(); }
            catch { return false; }
            _created = Callback<LobbyCreated_t>.Create(OnCreated);
            // invite clicked while the game runs
            _joinReq = Callback<GameLobbyJoinRequested_t>.Create(r => Join(r.m_steamIDLobby, "invite"));
            // "Join Game" from the friends list, via the host's rich presence
            _rpJoin = Callback<GameRichPresenceJoinRequested_t>.Create(r => JoinFromConnect(r.m_rgchConnect, "friends list"));
            _entered = Callback<LobbyEnter_t>.Create(OnEntered);
            _chat = Callback<LobbyChatUpdate_t>.Create(OnChat);
            _p2pReq = Callback<P2PSessionRequest_t>.Create(r =>
            {
                if (r.m_steamIDRemote == Peer || IsLobbyMember(r.m_steamIDRemote))
                    SteamNetworking.AcceptP2PSessionWithUser(r.m_steamIDRemote);
            });
            _init = true;
            // launched from an invite while the game was closed: Steam adds "+connect_lobby <id>"
            var args = string.Join(" ", Environment.GetCommandLineArgs());
            Plugin.Log.LogInfo("Command line: " + args);
            JoinFromConnect(args, "launch argument");
            return true;
        }

        static void JoinFromConnect(string connect, string via)
        {
            var m = System.Text.RegularExpressions.Regex.Match(connect ?? "", @"\+connect_lobby\s+(\d+)");
            if (m.Success) Join(new CSteamID(ulong.Parse(m.Groups[1].Value)), via);
        }

        public static void Join(CSteamID lobby, string via)
        {
            if (lobby == Lobby) return; // the same invite clicked twice
            Plugin.Log.LogInfo($"Joining lobby {lobby} via {via}");
            Session.Stop("joining another lobby", notify: true);
            Leave();
            Status = "Joining...";
            SteamMatchmaking.JoinLobby(lobby);
        }

        public static void Host()
        {
            Leave();
            IsHost = true;
            Status = "Creating lobby...";
            SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, 2);
        }

        public static void Invite()
        {
            if (Lobby != CSteamID.Nil) SteamFriends.ActivateGameOverlayInviteDialog(Lobby);
        }

        public static void Leave()
        {
            if (Link.On) return;
            if (Peer != CSteamID.Nil) SteamNetworking.CloseP2PSessionWithUser(Peer);
            if (Lobby != CSteamID.Nil) SteamMatchmaking.LeaveLobby(Lobby);
            if (IsHost) SteamFriends.ClearRichPresence();
            Lobby = CSteamID.Nil;
            SetPeer(CSteamID.Nil);
            IsHost = false;
            Status = "Not in a lobby";
        }

        static void SetPeer(CSteamID who)
        {
            Peer = who;
            Proto.PeerVersion = null;
            _backlog.Clear();
            _pings.Clear();
        }

        public static void Connected(CSteamID who)
        {
            SetPeer(who);
            Status = PeerName + " joined";
            Proto.SendHello(); // theirs was ignored if it arrived before this
        }

        public static void PeerLeft()
        {
            Status = "Partner left the lobby";
            SetPeer(CSteamID.Nil);
            Session.Stop("partner left");
        }

        static bool IsLobbyMember(CSteamID who)
        {
            if (Lobby == CSteamID.Nil) return false;
            int n = SteamMatchmaking.GetNumLobbyMembers(Lobby);
            for (int i = 0; i < n; i++)
                if (SteamMatchmaking.GetLobbyMemberByIndex(Lobby, i) == who) return true;
            return false;
        }

        static void OnCreated(LobbyCreated_t r)
        {
            if (r.m_eResult != EResult.k_EResultOK) { Status = "Lobby creation failed: " + r.m_eResult; IsHost = false; return; }
            Lobby = new CSteamID(r.m_ulSteamIDLobby);
            SteamMatchmaking.SetLobbyData(Lobby, "dinocoop", Plugin.Version);
            SteamFriends.SetRichPresence("connect", "+connect_lobby " + Lobby.m_SteamID);
            Plugin.Log.LogInfo("Lobby created " + Lobby);
            Status = "Lobby open - invite a friend";
        }

        static void OnEntered(LobbyEnter_t r)
        {
            var resp = (EChatRoomEnterResponse)r.m_EChatRoomEnterResponse;
            Plugin.Log.LogInfo($"Lobby enter {r.m_ulSteamIDLobby}: {resp}");
            if (resp != EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                Status = "Could not join: " + resp.ToString().Replace("k_EChatRoomEnterResponse", "");
                return;
            }
            Lobby = new CSteamID(r.m_ulSteamIDLobby);
            var owner = SteamMatchmaking.GetLobbyOwner(Lobby);
            if (owner == SteamUser.GetSteamID()) return; // host entering its own lobby
            IsHost = false;
            SetPeer(owner);
            Status = "Joined " + SteamFriends.GetFriendPersonaName(Peer);
            Proto.SendHello();
        }

        static void OnChat(LobbyChatUpdate_t r)
        {
            if (r.m_ulSteamIDLobby != Lobby.m_SteamID) return;
            var who = new CSteamID(r.m_ulSteamIDUserChanged);
            var change = (EChatMemberStateChange)r.m_rgfChatMemberStateChange;
            if (IsHost && (change & EChatMemberStateChange.k_EChatMemberStateChangeEntered) != 0)
                Connected(who);
            else if (who == Peer && (change & EChatMemberStateChange.k_EChatMemberStateChangeEntered) == 0)
                PeerLeft();
        }

        public static void Send(byte[] data, int len)
        {
            if (Peer == CSteamID.Nil) return;
            if (_backlog.Count == 0 && SendNow(data, len)) return;
            var copy = new byte[len];
            Buffer.BlockCopy(data, 0, copy, 0, len);
            _backlog.Enqueue(copy);
        }

        static bool SendNow(byte[] data, int len)
        {
            if (!Link.On) return SteamNetworking.SendP2PPacket(Peer, data, (uint)len, EP2PSend.k_EP2PSendReliable, Channel);
            Link.Send(data, len);
            return true;
        }

        public static void Dispatch(byte[] data, int len)
        {
            LastRecv = UnityEngine.Time.realtimeSinceStartup;
            using (var r = new BinaryReader(new MemoryStream(data, 0, len)))
                try { OnMessage?.Invoke(r); }
                catch (Exception e) { Plugin.Log.LogError("Bad packet: " + e); }
        }

        public static void Pump()
        {
            if (Ready && UnityEngine.Time.realtimeSinceStartup >= _nextPing)
            {
                _nextPing = UnityEngine.Time.realtimeSinceStartup + 1f;
                Proto.SendPing();
            }
            if (Link.On) { Link.Pump(); return; }
            if (!_init) return;
            while (_backlog.Count > 0 && SendNow(_backlog.Peek(), _backlog.Peek().Length)) _backlog.Dequeue();
            while (SteamNetworking.IsP2PPacketAvailable(out uint size, Channel))
            {
                if (!SteamNetworking.ReadP2PPacket(_buf, (uint)_buf.Length, out uint read, out CSteamID from, Channel)) break;
                if (from != Peer) continue; // only our partner may drive the simulation
                Dispatch(_buf, (int)read);
            }
        }
    }
}
