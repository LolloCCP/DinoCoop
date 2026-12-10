using System;
using System.Collections.Generic;
using System.IO;
using Components.RawComponents;
using Components.SingletonComponents;
using Unity.Entities;

namespace DinoCoop
{
    // Host saves its game, streams the save to the client, and both PCs load that same file.
    public static class Transfer
    {
        const string SaveName = "DinoCoop";
        const int Chunk = 60 * 1024;          // fits the 64 KB receive buffer
        const int ChunksPerFrame = 16;

        enum State { Idle, Saving, Sending }
        static State _state;
        static readonly Queue<(int offset, int len)> _outgoing = new Queue<(int, int)>();
        static byte[] _outData, _inData;
        static int _inReceived, _saveLen;
        static uint _seed;
        static int _rate;
        static EntityQuery _saveQuery;

        public static float Progress => _inData != null ? (float)_inReceived / _inData.Length
                                      : _outData != null ? 1f - (float)_outgoing.Count * Chunk / Math.Max(1, _outData.Length) : 0f;
        public static bool Busy => _state != State.Idle || _inData != null;

        static string Path(string suffix) => UI.Profiles.CurrentProfilePath + SaveName + suffix;

        static EntityManager Em => Session.World.EntityManager;

        public static void HostStart()
        {
            var err = Session.CanHost();
            if (err != null) { Session.Message = err; return; }
            Session.Stop("restarting", notify: false);
            var e = Em.CreateEntity(typeof(SaveRequest));
            Em.SetComponentData(e, new SaveRequest { SaveName = SaveName, IsAutoSave = true });
            if (_saveQuery == default) _saveQuery = Em.CreateEntityQuery(ComponentType.ReadOnly<SaveRequest>());
            _state = State.Saving;
            Session.Message = "Saving the game...";
        }

        public static void Update()
        {
            if (_state == State.Saving && _saveQuery.IsEmptyIgnoreFilter)
            {
                // save finished: [len of main file][main file][header .dat]
                byte[] main = File.ReadAllBytes(Path("")), header = File.ReadAllBytes(Path(".dat"));
                _outData = new byte[main.Length + header.Length];
                Buffer.BlockCopy(main, 0, _outData, 0, main.Length);
                Buffer.BlockCopy(header, 0, _outData, main.Length, header.Length);
                _seed = (uint)UnityEngine.Random.Range(1, int.MaxValue);
                _rate = Session.TickRate;
                Proto.SendFileBegin(_seed, _rate, main.Length, _outData.Length);
                for (int off = 0; off < _outData.Length; off += Chunk)
                    _outgoing.Enqueue((off, Math.Min(Chunk, _outData.Length - off)));
                _state = State.Sending;
                Session.Message = $"Sending save ({_outData.Length / 1024} KB)...";
            }
            if (_state == State.Sending)
            {
                for (int i = 0; i < ChunksPerFrame && _outgoing.Count > 0; i++)
                {
                    var (off, len) = _outgoing.Dequeue();
                    Proto.SendFileChunk(off, _outData, len);
                }
                if (_outgoing.Count == 0)
                {
                    _state = State.Idle;
                    _outData = null;
                    LoadShared(_seed, _rate); // the host plays from the same file, not its live state
                }
            }
        }

        public static void OnFileBegin(uint seed, int rate, int saveLen, int total)
        {
            Session.Stop("host is restarting");
            _seed = seed;
            _rate = rate;
            _saveLen = saveLen;
            _inData = new byte[total];
            _inReceived = 0;
            Session.Message = $"Receiving host's game ({total / 1024} KB)...";
        }

        public static void OnFileChunk(int offset, byte[] buf, int len)
        {
            if (_inData == null || offset < 0 || offset + len > _inData.Length) return;
            Buffer.BlockCopy(buf, 0, _inData, offset, len);
            _inReceived += len;
            if (_inReceived < _inData.Length) return;
            Directory.CreateDirectory(UI.Profiles.CurrentProfilePath);
            using (var f = File.Create(Path(""))) f.Write(_inData, 0, _saveLen);
            using (var f = File.Create(Path(".dat"))) f.Write(_inData, _saveLen, _inData.Length - _saveLen);
            _inData = null;
            LoadShared(_seed, _rate);
        }

        static EntityQuery _running;

        static void LoadShared(uint seed, int rate)
        {
            if (_running == default) _running = Em.CreateEntityQuery(ComponentType.ReadOnly<GameRunningSingleton>());
            bool inGame = !_running.IsEmptyIgnoreFilter;
            Session.Arm(seed, rate);
            var e = Em.CreateEntity(typeof(LoadRequest));
            Em.SetComponentData(e, new LoadRequest { NameToLoad = SaveName, FromMenu = !inGame });
        }
    }
}
