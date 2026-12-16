using System.IO;
using Systems.InputSystems;
using Unity.Mathematics;
using UnityEngine;

namespace DinoCoop
{
    public static class Proto
    {
        enum Msg : byte { Hello = 1, FileBegin, FileChunk, Tick, Hash, Stop, Ping, Pong }

        static readonly MemoryStream _ms = new MemoryStream(4096);
        static readonly BinaryWriter _w = new BinaryWriter(_ms);
        public static string PeerVersion;

        public static void Init() => Net.OnMessage = Handle;

        static BinaryWriter Begin(Msg m) { _ms.SetLength(0); _w.Write((byte)m); return _w; }
        static void Flush() { _w.Flush(); Net.Send(_ms.GetBuffer(), (int)_ms.Length); }

        public static void SendHello() { var w = Begin(Msg.Hello); w.Write(Plugin.Version); w.Write(Application.version); Flush(); }
        public static void SendFileBegin(GameStart g, int saveLen, int total) { var w = Begin(Msg.FileBegin); WriteRaw(w, g); w.Write(saveLen); w.Write(total); Flush(); }
        public static void SendPing() { var w = Begin(Msg.Ping); w.Write(System.Diagnostics.Stopwatch.GetTimestamp()); Flush(); }
        static void SendPong(long stamp) { var w = Begin(Msg.Pong); w.Write(stamp); Flush(); }
        public static void SendFileChunk(int offset, byte[] data, int len) { var w = Begin(Msg.FileChunk); w.Write(offset); w.Write(len); w.Write(data, offset, len); Flush(); }
        public static void SendStop(string why) { var w = Begin(Msg.Stop); w.Write(why); Flush(); }
        public static void SendHash(int tick, ulong h) { var w = Begin(Msg.Hash); w.Write(Session.Seed); w.Write(tick); w.Write(h); Flush(); }

        public static void SendTick(int tick, TickInput t)
        {
            var w = Begin(Msg.Tick);
            w.Write(Session.Seed);
            w.Write(tick);
            WriteTick(w, t);
            Flush();
        }

        // Self-test: what the other PC would make of it.
        public static TickInput ThroughWire(TickInput t)
        {
            var ms = new MemoryStream();
            WriteTick(new BinaryWriter(ms), t);
            ms.Position = 0;
            return ReadTick(new BinaryReader(ms));
        }

        static void WriteTick(BinaryWriter w, TickInput t)
        {
            w.Write((ushort)t.Cmds.Count);
            foreach (var c in t.Cmds) { w.Write(c.Type); w.Write(c.Param); }
            WriteRaw(w, t.Snap); // same game build on both PCs, so the struct layout matches
            w.Write(t.Ray.Kind); w.Write(t.Ray.Id); w.Write(t.Ray.Pos.x); w.Write(t.Ray.Pos.y); w.Write(t.Ray.Pos.z);
            var c2 = t.Cam;
            w.Write(c2.Valid);
            w.Write(c2.Pos.x); w.Write(c2.Pos.y); w.Write(c2.Pos.z);
            w.Write(c2.Rot.x); w.Write(c2.Rot.y); w.Write(c2.Rot.z); w.Write(c2.Rot.w);
            w.Write(c2.Fov); w.Write(c2.Aspect); w.Write(c2.W); w.Write(c2.H);
            w.Write(t.NextNumber);
            w.Write(t.Ahead);
        }

        static TickInput ReadTick(BinaryReader r)
        {
            var t = new TickInput();
            int n = r.ReadUInt16();
            for (int i = 0; i < n; i++) t.Cmds.Add(new Cmd { Type = r.ReadInt32(), Param = r.ReadInt32() });
            t.Snap = ReadRaw<PlayerInputState>(r);
            t.Ray = new Target { Kind = r.ReadByte(), Id = r.ReadInt32(), Pos = new float3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()) };
            t.Cam = new CamSnap
            {
                Valid = r.ReadBoolean(),
                Pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
                Rot = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
                Fov = r.ReadSingle(), Aspect = r.ReadSingle(), W = r.ReadInt32(), H = r.ReadInt32(),
            };
            t.NextNumber = r.ReadInt32();
            t.Ahead = r.ReadInt32();
            return t;
        }

        static void Handle(BinaryReader r)
        {
            switch ((Msg)r.ReadByte())
            {
                case Msg.Hello:
                {
                    bool first = PeerVersion == null;
                    PeerVersion = r.ReadString() + " / game " + r.ReadString();
                    if (Net.IsHost || first) SendHello(); // answer so both sides know each other's versions
                    break;
                }
                case Msg.FileBegin:
                    if (Net.IsHost) return; // only the host's game is ever loaded
                    Transfer.OnFileBegin(ReadRaw<GameStart>(r), r.ReadInt32(), r.ReadInt32());
                    break;
                case Msg.FileChunk:
                {
                    if (Net.IsHost) return;
                    int off = r.ReadInt32(), len = r.ReadInt32();
                    Transfer.OnFileChunk(off, r.ReadBytes(len), len);
                    break;
                }
                case Msg.Ping: SendPong(r.ReadInt64()); break;
                case Msg.Pong: Net.OnPong((int)((System.Diagnostics.Stopwatch.GetTimestamp() - r.ReadInt64()) * 1000 / System.Diagnostics.Stopwatch.Frequency)); break;
                case Msg.Stop: Session.Stop("partner: " + r.ReadString()); break;
                // the seed tells late packets of the game before a resync apart
                case Msg.Hash: if (r.ReadUInt32() == Session.Seed) Session.OnRemoteHash(r.ReadInt32(), r.ReadUInt64()); break;
                case Msg.Tick: if (r.ReadUInt32() == Session.Seed) { int tick = r.ReadInt32(); Session.OnRemoteTick(tick, ReadTick(r)); } break;
            }
        }

        static unsafe void WriteRaw<T>(BinaryWriter w, T v) where T : unmanaged
        {
            byte* p = (byte*)&v;
            for (int i = 0; i < sizeof(T); i++) w.Write(p[i]);
        }

        static unsafe T ReadRaw<T>(BinaryReader r) where T : unmanaged
        {
            T v = default;
            byte* p = (byte*)&v;
            for (int i = 0; i < sizeof(T); i++) p[i] = r.ReadByte();
            return v;
        }
    }
}
