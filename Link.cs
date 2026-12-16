using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Steamworks;

namespace DinoCoop
{
    // Self-test only: two games on the same PC talk over a local socket instead of Steam, with a pretended network delay.
    static class Link
    {
        const int Port = 47407;
        public static bool On;
        static NetworkStream _stream;
        static int _delayMs;
        static readonly ConcurrentQueue<(long due, byte[] data)> _in = new ConcurrentQueue<(long, byte[])>();

        static long Now => System.Diagnostics.Stopwatch.GetTimestamp() * 1000 / System.Diagnostics.Stopwatch.Frequency;

        public static void Start(bool host, int delayMs)
        {
            On = true;
            _delayMs = delayMs;
            Net.Lobby = new CSteamID(1);
            Net.IsHost = host;
            new Thread(() => Run(host)) { IsBackground = true }.Start();
        }

        static void Run(bool host)
        {
            try
            {
                if (host)
                {
                    var l = new TcpListener(IPAddress.Loopback, Port);
                    l.Start();
                    while (true) Talk(l.AcceptTcpClient()); // the partner may come back
                }
                while (true)
                    try { Talk(new TcpClient("127.0.0.1", Port)); return; }
                    catch (SocketException) { Thread.Sleep(500); }
            }
            catch (Exception e) { Plugin.Log.LogInfo("Test link closed: " + e.Message); }
        }

        static void Talk(TcpClient c)
        {
            try
            {
                c.NoDelay = true;
                _stream = c.GetStream();
                var r = new BinaryReader(_stream);
                var dice = new Random(1);
                long last = 0;
                _in.Enqueue((0, null)); // connected
                while (true)
                {
                    var data = r.ReadBytes(r.ReadInt32());
                    last = Math.Max(last, Now + _delayMs + dice.Next(_delayMs / 4 + 1)); // jitter, but in order like Steam
                    _in.Enqueue((last, data));
                }
            }
            catch (IOException) { _in.Enqueue((0, new byte[0])); }
        }

        public static void Send(byte[] data, int len)
        {
            try { _stream.Write(BitConverter.GetBytes(len), 0, 4); _stream.Write(data, 0, len); }
            catch (IOException) { } // the other game has quit
        }

        public static void Pump()
        {
            while (_in.TryPeek(out var m) && m.due <= Now)
            {
                _in.TryDequeue(out _);
                if (m.data == null) Net.Connected(new CSteamID(2));
                else if (m.data.Length == 0) Net.PeerLeft();
                else Net.Dispatch(m.data, m.data.Length);
            }
        }
    }
}
