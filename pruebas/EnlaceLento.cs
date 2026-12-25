// Enlace simulado: reenvia una conexion TCP con el caudal, el retardo y la cola de una conexion a Internet.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Puente.Pruebas
{
    sealed class EnlaceLento : IDisposable
    {
        struct Trozo { public byte[] Data; public double At; }

        readonly int destino;
        readonly TcpListener listener;
        readonly List<Socket> abiertos = new List<Socket>();
        volatile bool cerrado;

        public int Port { get; private set; }
        /// <summary>Megabits por segundo en cada sentido; 0 es sin limite.</summary>
        public double Mbps;
        /// <summary>Retardo en un sentido.</summary>
        public double DelayMs;
        /// <summary>Cola del router, en milisegundos de caudal.</summary>
        public double QueueMs = 250;
        /// <summary>No admite conexiones nuevas (como si el equipo no estuviera).</summary>
        public volatile bool Bloqueado;
        /// <summary>Deja de reenviar datos sin cerrar nada (cable desconectado).</summary>
        public volatile bool Mudo;

        public EnlaceLento(int destino, double mbps, double delayMs, IPAddress at = null)
        {
            this.destino = destino; Mbps = mbps; DelayMs = delayMs;
            listener = new TcpListener(at ?? IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Util.Start("enlace", ThreadPriority.AboveNormal, Aceptar);
        }

        void Aceptar()
        {
            while (!cerrado)
            {
                Socket a;
                try { a = listener.AcceptSocket(); } catch (SocketException) { return; } catch (ObjectDisposedException) { return; }
                if (Bloqueado) { a.Close(); continue; }
                var b = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                // Memorias pequenas: la cola que cuenta es la simulada.
                a.ReceiveBufferSize = b.ReceiveBufferSize = 32768; a.SendBufferSize = b.SendBufferSize = 32768;
                a.NoDelay = b.NoDelay = true;
                try { b.Connect(IPAddress.Loopback, destino); } catch (SocketException) { a.Close(); continue; }
                lock (abiertos) { abiertos.Add(a); abiertos.Add(b); }
                Sentido(a, b); Sentido(b, a);
            }
        }

        void Sentido(Socket de, Socket a)
        {
            var cola = new Queue<Trozo>(); long pendiente = 0; bool fin = false;
            Util.Start("enlace lee", ThreadPriority.AboveNormal, delegate
            {
                double libre = 0;
                try
                {
                    var b = new byte[8192];
                    while (true)
                    {
                        double ritmo = Mbps * 125; // bytes por ms
                        lock (cola) while (pendiente > (ritmo > 0 ? Math.Max(16384, ritmo * QueueMs) : 4 << 20) && !cerrado) Monitor.Wait(cola, 20);
                        int n = de.Receive(b, 0, ritmo > 0 ? Util.Clamp((int)(ritmo * 4), 1400, b.Length) : b.Length, SocketFlags.None);
                        if (n <= 0) break;
                        while (Mudo && !cerrado) Thread.Sleep(20);
                        double ahora = Clock.Ms;
                        libre = Math.Max(libre, ahora) + (ritmo > 0 ? n / ritmo : 0);
                        var t = new Trozo(); t.Data = new byte[n]; Buffer.BlockCopy(b, 0, t.Data, 0, n); t.At = libre + DelayMs;
                        lock (cola) { cola.Enqueue(t); pendiente += n; Monitor.PulseAll(cola); }
                    }
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
                lock (cola) { fin = true; Monitor.PulseAll(cola); }
            });
            Util.Start("enlace escribe", ThreadPriority.AboveNormal, delegate
            {
                try
                {
                    while (true)
                    {
                        Trozo t;
                        lock (cola)
                        {
                            while (cola.Count == 0 && !fin) Monitor.Wait(cola, 100);
                            if (cola.Count == 0) break;
                            t = cola.Peek();
                        }
                        double espera = t.At - Clock.Ms;
                        if (espera >= 1) { Thread.Sleep((int)Math.Min(espera, 50)); continue; }
                        lock (cola) { cola.Dequeue(); pendiente -= t.Data.Length; Monitor.PulseAll(cola); }
                        for (int at = 0; at < t.Data.Length; ) at += a.Send(t.Data, at, t.Data.Length - at, SocketFlags.None);
                    }
                    a.Shutdown(SocketShutdown.Send);
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
            });
        }

        /// <summary>Corta de golpe todo lo que haya abierto.</summary>
        public void Cortar()
        {
            lock (abiertos) { foreach (Socket s in abiertos) { try { s.LingerState = new LingerOption(true, 0); } catch (SocketException) { } catch (ObjectDisposedException) { } s.Close(); } abiertos.Clear(); }
        }

        public void Dispose() { cerrado = true; listener.Stop(); Cortar(); }
    }
}
