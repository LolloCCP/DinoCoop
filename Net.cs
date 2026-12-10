using System;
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
        static readonly byte[] _buf = new byte[64 * 1024];

        // Steam is initialized by the game itself; wait until it is.
        public static bool TryInit()
        {
            if (_init) return true;
            try { SteamUser.GetSteamID(); }
            catch { return false; }
            _created = Callback<LobbyCreated_t>.Create(OnCreated);
            _joinReq = Callback<GameLobbyJoinRequested_t>.Create(r => SteamMatchmaking.JoinLobby(r.m_steamIDLobby));
            _entered = Callback<LobbyEnter_t>.Create(OnEntered);
            _chat = Callback<LobbyChatUpdate_t>.Create(OnChat);
            _p2pReq = Callback<P2PSessionRequest_t>.Create(r =>
            {
                if (r.m_steamIDRemote == Peer || IsLobbyMember(r.m_steamIDRemote))
                    SteamNetworking.AcceptP2PSessionWithUser(r.m_steamIDRemote);
            });
            _init = true;
            // launched from a Steam invite while the game was closed: "+connect_lobby <id>"
            var args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i] == "+connect_lobby" && ulong.TryParse(args[i + 1], out var id))
                    SteamMatchmaking.JoinLobby(new CSteamID(id));
            return true;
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
            if (Peer != CSteamID.Nil) SteamNetworking.CloseP2PSessionWithUser(Peer);
            if (Lobby != CSteamID.Nil) SteamMatchmaking.LeaveLobby(Lobby);
            Lobby = Peer = CSteamID.Nil;
            IsHost = false;
            Status = "Not in a lobby";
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
            Status = "Lobby open - invite a friend";
        }

        static void OnEntered(LobbyEnter_t r)
        {
            Lobby = new CSteamID(r.m_ulSteamIDLobby);
            var owner = SteamMatchmaking.GetLobbyOwner(Lobby);
            if (owner == SteamUser.GetSteamID()) return; // host entering its own lobby
            IsHost = false;
            Peer = owner;
            Status = "Joined " + SteamFriends.GetFriendPersonaName(Peer);
            Proto.SendHello();
        }

        static void OnChat(LobbyChatUpdate_t r)
        {
            if (r.m_ulSteamIDLobby != Lobby.m_SteamID) return;
            var who = new CSteamID(r.m_ulSteamIDUserChanged);
            var change = (EChatMemberStateChange)r.m_rgfChatMemberStateChange;
            if (IsHost && (change & EChatMemberStateChange.k_EChatMemberStateChangeEntered) != 0)
            {
                Peer = who;
                Status = SteamFriends.GetFriendPersonaName(Peer) + " joined";
            }
            else if (who == Peer && (change & EChatMemberStateChange.k_EChatMemberStateChangeEntered) == 0)
            {
                Status = "Partner left the lobby";
                Peer = CSteamID.Nil;
                Session.Stop("partner left");
            }
        }

        public static void Send(byte[] data, int len)
        {
            if (Peer == CSteamID.Nil) return;
            SteamNetworking.SendP2PPacket(Peer, data, (uint)len, EP2PSend.k_EP2PSendReliable, Channel);
        }

        public static void Pump()
        {
            if (!_init) return;
            while (SteamNetworking.IsP2PPacketAvailable(out uint size, Channel))
            {
                if (!SteamNetworking.ReadP2PPacket(_buf, (uint)_buf.Length, out uint read, out CSteamID from, Channel)) break;
                if (from != Peer) continue; // only our partner may drive the simulation
                LastRecv = UnityEngine.Time.realtimeSinceStartup;
                using (var r = new BinaryReader(new MemoryStream(_buf, 0, (int)read)))
                {
                    try { OnMessage?.Invoke(r); }
                    catch (Exception e) { Plugin.Log.LogError("Bad packet: " + e); }
                }
            }
        }
    }
}
