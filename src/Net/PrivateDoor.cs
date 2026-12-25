// De Puente a Puente dentro de una red privada de Tailscale, donde los dos equipos ya se ven y no hace falta buscarse. Se usa UDP,
// con el mismo enlace que por Internet (UdpLink.cs). Sirve igual con el Tailscale de Puente que con el instalado en Windows,
// tambien si cada equipo tiene uno distinto.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Puente.Net
{
    /// <summary>El lado que admite conexiones, en un puerto que tambien puede servir para otras cosas.</summary>
    sealed class PrivateDoor : IDisposable
    {
        sealed class Pending { public ulong Own, Other; public Ep From; public double At; }
        const int MaxPending = 32, MaxLinks = 32;
        // No es un secreto: solo distingue estos saludos de cualquier otra cosa. Quien entra lo demuestra despues, dentro.
        static readonly byte[] mark = Encoding.ASCII.GetBytes("puente/red privada/1");

        readonly Datagrams net; readonly Action<Socket, IPAddress> arrived;
        readonly Dictionary<ulong, UdpLink> links = new Dictionary<ulong, UdpLink>(); readonly List<Pending> pending = new List<Pending>(); bool closed;

        public PrivateDoor(Datagrams net, Action<Socket, IPAddress> arrived) { this.net = net; this.arrived = arrived; }

        /// <summary>Falso si lo que ha llegado no es para una conexion.</summary>
        public bool Receive(Ep from, byte[] b, int size)
        {
            int kind; ulong theirs, mine; Pending p;
            if (Doorway.Read(mark, b, size, out kind, out theirs, out mine))
            {
                if (kind != Doorway.Call) return true;
                lock (links)
                {
                    double now = Clock.Ms; pending.RemoveAll(x => now - x.At > 20000);
                    if (closed || links.Count >= MaxLinks) return true;
                    p = pending.Find(x => x.Other == theirs && x.From.Equals(from));
                    if (p == null) { if (pending.Count >= MaxPending) pending.RemoveAt(0); p = new Pending { Own = Doorway.NewId(), Other = theirs, From = from }; pending.Add(p); }
                    p.At = now;
                }
                net.Send(from, Doorway.Greeting(mark, Doorway.Answer, p.Own, theirs), Doorway.Size);
                return true;
            }
            if (size < 9 || b[0] < UdpLink.Data || b[0] > UdpLink.End) return false;
            ulong id = UdpLink.Id(b, 1); UdpLink l;
            lock (links)
            {
                p = null;
                if (!links.TryGetValue(id, out l))
                {
                    // Lo primero que llega por una conexion ya respondida: hay camino en los dos sentidos.
                    p = pending.Find(x => x.Own == id && x.From.Equals(from)); if (p == null || closed) return false;
                    pending.Remove(p); links[id] = l = new UdpLink(net, p.Own, p.Other, from);
                    l.Finished = delegate { Log.Info("Fin de la conexión por Tailscale: " + l); lock (links) links.Remove(id); };
                }
            }
            if (l.Remote.Equals(from)) l.Receive(b, size);
            if (p != null) ThreadPool.QueueUserWorkItem(delegate { try { arrived(l.Bridge(), from.Address); } catch (SocketException) { l.Dispose(); } });
            return true;
        }

        public void Dispose() { List<UdpLink> all; lock (links) { closed = true; all = new List<UdpLink>(links.Values); } foreach (UdpLink l in all) l.Dispose(); }

        /// <summary>
        /// Llama al Puente que haya en esa direccion. Null si no contesta a tiempo o se deja de querer. El puerto por el que se llama
        /// queda para la conexion, y se cierra con ella.
        /// </summary>
        public static UdpLink Call(Datagrams net, Ep to, int timeoutMs, Func<bool> cancelled)
        {
            ulong own = Doorway.NewId(); UdpLink link = null; bool over = false; object gate = new object();
            net.Received = delegate(Ep from, byte[] b, int size)
            {
                int kind; ulong theirs, mine; UdpLink l = link;
                if (l == null && !over && from.Equals(to) && Doorway.Read(mark, b, size, out kind, out theirs, out mine) && kind == Doorway.Answer && mine == own)
                    lock (gate) { if (link == null && !over) { l = new UdpLink(net, own, theirs, to); l.Finished = delegate { Log.Info("Fin de la conexión por Tailscale: " + l); net.Dispose(); }; link = l; } Monitor.PulseAll(gate); }
                if (l != null && size >= 9 && b[0] >= UdpLink.Data && b[0] <= UdpLink.End && from.Equals(to) && UdpLink.Id(b, 1) == own) l.Receive(b, size);
            };
            byte[] call = Doorway.Greeting(mark, Doorway.Call, own, 0); double limit = Clock.Ms + timeoutMs;
            lock (gate)
                for (int i = 0; link == null; i++)
                {
                    if (Clock.Ms >= limit || (cancelled != null && cancelled())) { over = true; net.Dispose(); return null; }
                    net.Send(to, call, call.Length); Monitor.Wait(gate, i < 10 ? 150 : 400);
                }
            return link;
        }
    }
}
