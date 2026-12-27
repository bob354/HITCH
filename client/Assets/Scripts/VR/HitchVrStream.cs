using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using UnityEngine;

namespace Hitch.VR
{
    /// <summary>
    /// Background TCP NDJSON receiver for HITCH's read-only VR pose bridge (127.0.0.1:18801).
    /// Keeps the latest manifest and latest frame/standby packet separately so scene changes are never dropped.
    /// </summary>
    public sealed class HitchVrStream : MonoBehaviour
    {
        [SerializeField] public string host = "127.0.0.1";
        [SerializeField] public int port = 18801;

        private readonly object gate = new object();
        private volatile bool closing;
        private volatile TcpClient activeSocket;
        private Thread worker;
        private string pendingManifest;
        private string pendingPacket;
        private float lastPacketTime = -10f;

        public bool Connected => Time.realtimeSinceStartup - lastPacketTime < 2.0f;

        public void StartStream()
        {
            if (worker != null) return;
            closing = false;
            worker = new Thread(ReceiveLoop) { IsBackground = true, Name = "HitchVrStream" };
            worker.Start();
        }

        public bool Consume(out string manifestJson, out string packetJson)
        {
            lock (gate)
            {
                manifestJson = pendingManifest;
                packetJson = pendingPacket;
                pendingManifest = null;
                pendingPacket = null;
            }
            if (manifestJson != null || packetJson != null)
            {
                lastPacketTime = Time.realtimeSinceStartup;
                return true;
            }
            return false;
        }

        private void ReceiveLoop()
        {
            while (!closing)
            {
                try
                {
                    using var socket = new TcpClient { ReceiveTimeout = 2500, NoDelay = true };
                    activeSocket = socket;
                    if (closing) return;
                    socket.Connect(host, port);
                    using var reader = new StreamReader(socket.GetStream());
                    while (!closing)
                    {
                        string line = reader.ReadLine();
                        if (line == null) break;
                        if (line.Length == 0) continue;

                        bool isManifest = line.Contains("\"type\":\"manifest\"");
                        lock (gate)
                        {
                            if (isManifest) pendingManifest = line;
                            else pendingPacket = line;
                        }
                    }
                }
                catch (IOException) { }
                catch (SocketException) { }
                catch (ObjectDisposedException) when (closing) { }
                finally
                {
                    activeSocket = null;
                }

                if (!closing) Thread.Sleep(500);
            }
        }

        private void OnDestroy()
        {
            closing = true;
            try { activeSocket?.Close(); } catch { }
        }
    }
}
