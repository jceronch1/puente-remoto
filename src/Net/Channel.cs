// Canal cifrado con prioridades. Los mensajes grandes se trocean para que un clic nunca espere detras de un
// archivo o de un fotograma. Cada trozo va cifrado y autenticado con AES-256-GCM y un contador que impide repetirlos.
//
//   trozo = longitud (4 bytes) + cifrado { via | ultimo, datos } + etiqueta (16 bytes)
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Threading;

namespace Puente.Net
{
    /// <summary>Vias, de mas a menos urgente.</summary>
    public static class Lane
    {
        public const int Control = 0, Audio = 1, Video = 2, Clipboard = 3, Files = 4, Count = 5;
    }

    public sealed unsafe class Channel : IDisposable
    {
        const int MaxFragment = 32 * 1024;
        const int SmallBatch = 16 * 1024;
        const int Overhead = 4 + 1 + AesGcm.TagSize;
        static readonly int[] maxMessage = { 4 << 20, 1 << 20, 64 << 20, 80 << 20, 4 << 20 };

        sealed class Outgoing { public Packet P; public int Offset; public Action Starting; public bool Latest; }

        readonly Socket socket;
        readonly AesGcm sendCipher, receiveCipher;
        readonly object gate = new object();
        readonly Queue<Outgoing>[] queues = new Queue<Outgoing>[Lane.Count];
        readonly long[] queued = new long[Lane.Count];
        readonly Outgoing[] newest = new Outgoing[Lane.Count];
        Action<Packet> onMessage;
        Action<string> onClosed;
        Thread sender, receiver;
        ulong sendCounter, receiveCounter;
        bool closed, sending;
        string reason;
        int closeRaised;
        long sent, received;
        double lastReceive = Clock.Ms;

        public string Remote { get; private set; }
        public long BytesSent { get { return Interlocked.Read(ref sent); } }
        public long BytesReceived { get { return Interlocked.Read(ref received); } }
        /// <summary>Momento de la ultima recepcion, para detectar conexiones muertas.</summary>
        public double LastReceive { get { return Volatile.Read(ref lastReceive); } }
        public bool Closed { get { lock (gate) return closed; } }

        public Channel(Socket socket, byte[] sendKey, byte[] receiveKey)
        {
            this.socket = socket;
            sendCipher = new AesGcm(sendKey); receiveCipher = new AesGcm(receiveKey);
            for (int i = 0; i < queues.Length; i++) queues[i] = new Queue<Outgoing>();
            socket.NoDelay = true;
            socket.SendTimeout = 0; socket.ReceiveTimeout = 0;
            try { Remote = socket.RemoteEndPoint.ToString(); } catch (SocketException) { Remote = "?"; }
        }

        /// <summary>
        /// Arranca los hilos. onMessage se llama en el hilo de recepcion; onClosed, una sola vez, con el motivo
        /// (null si se cerro desde este lado).
        /// </summary>
        public void Start(string name, Action<Packet> onMessage, Action<string> onClosed)
        {
            this.onMessage = onMessage; this.onClosed = onClosed;
            sender = Util.Start(name + " envío", ThreadPriority.AboveNormal, SendLoop);
            receiver = Util.Start(name + " recepción", ThreadPriority.AboveNormal, ReceiveLoop);
        }

        // ------------------------------------------------------------ envio

        public void Send(int lane, Packet p) { Send(lane, p, null); }

        /// <summary>Pone un mensaje en cola; el canal se queda con el. starting se llama justo antes de salir a la red.</summary>
        public void Send(int lane, Packet p, Action starting)
        {
            lock (gate)
            {
                if (closed) { p.Dispose(); return; }
                var o = new Outgoing(); o.P = p; o.Starting = starting;
                Enqueue(lane, o);
            }
        }

        void Enqueue(int lane, Outgoing o)
        {
            queues[lane].Enqueue(o);
            newest[lane] = o;
            queued[lane] += o.P.Size;
            Monitor.PulseAll(gate);
        }

        /// <summary>
        /// Para datos de los que solo importa el ultimo valor (posicion del raton): si el mensaje anterior de la via es
        /// de la misma clase y aun no ha salido, lo sustituye. El orden respecto a los demas se conserva.
        /// </summary>
        public void SendLatest(int lane, Packet p)
        {
            lock (gate)
            {
                if (closed) { p.Dispose(); return; }
                Outgoing last = newest[lane];
                if (last != null && last.Latest && last.Offset == 0 && queues[lane].Count > 0 && last.P.Type == p.Type)
                {
                    queued[lane] += p.Size - last.P.Size;
                    last.P.Dispose(); last.P = p;
                    return;
                }
                var o = new Outgoing(); o.P = p; o.Latest = true;
                Enqueue(lane, o);
            }
        }

        public long Queued(int lane) { lock (gate) return queued[lane]; }

        /// <summary>Espera a que la via tenga menos de limit bytes pendientes. Devuelve falso si el canal se cierra.</summary>
        public bool WaitBelow(int lane, long limit)
        {
            lock (gate)
            {
                while (!closed && queued[lane] >= limit) Monitor.Wait(gate, 1000);
                return !closed;
            }
        }

        /// <summary>Espera a que todo lo pendiente haya salido.</summary>
        public bool Flush(int timeoutMs)
        {
            double limit = Clock.Ms + timeoutMs;
            lock (gate)
                while (!closed)
                {
                    bool empty = !sending;
                    for (int i = 0; i < queues.Length && empty; i++) empty = queues[i].Count == 0;
                    if (empty) return true;
                    int left = (int)(limit - Clock.Ms);
                    if (left <= 0) return false;
                    Monitor.Wait(gate, Math.Min(left, 50));
                }
            return false;
        }

        void SendLoop()
        {
            var buffer = new byte[2 * (MaxFragment + Overhead) + SmallBatch];
            try
            {
                while (true)
                {
                    int filled = 0;
                    // Se agrupan trozos pequenos en un solo envio, pero sin adelantar mucho trabajo de baja prioridad.
                    while (filled == 0 || filled < SmallBatch)
                    {
                        Outgoing o; int lane, n; bool last;
                        lock (gate)
                        {
                            lane = Next();
                            if (lane < 0)
                            {
                                if (filled > 0) break;
                                sending = false; Monitor.PulseAll(gate);
                                while (!closed && (lane = Next()) < 0) Monitor.Wait(gate);
                                if (closed) return;
                                sending = true;
                            }
                            o = queues[lane].Peek();
                            n = Math.Min(MaxFragment, o.P.Size - o.Offset);
                            last = o.Offset + n == o.P.Size;
                            if (last) { queues[lane].Dequeue(); if (newest[lane] == o) newest[lane] = null; }
                            else o.Latest = false;
                            queued[lane] -= n;
                            Monitor.PulseAll(gate);
                        }
                        if (o.Offset == 0 && o.Starting != null) o.Starting();
                        filled += Seal(buffer, filled, lane, last, o.P.Data, o.Offset, n);
                        o.Offset += n;
                        if (last) o.P.Dispose();
                    }
                    Handshake.SendAll(socket, buffer, filled);
                    Interlocked.Add(ref sent, filled);
                }
            }
            catch (Exception e) { Fail(e); }
        }

        int Next()
        {
            for (int i = 0; i < queues.Length; i++) if (queues[i].Count > 0) return i;
            return -1;
        }

        int Seal(byte[] buffer, int at, int lane, bool last, byte[] data, int offset, int count)
        {
            int body = count + 1;
            fixed (byte* b = &buffer[at])
            {
                b[0] = (byte)body; b[1] = (byte)(body >> 8); b[2] = (byte)(body >> 16); b[3] = 0;
                b[4] = (byte)(lane | (last ? 0x80 : 0));
                Buffer.BlockCopy(data, offset, buffer, at + 5, count);
                sendCipher.Encrypt(sendCounter++, b, 4, b + 4, body, b + 4 + body);
            }
            return 4 + body + AesGcm.TagSize;
        }

        // ------------------------------------------------------------ recepcion

        void ReceiveLoop()
        {
            var buffer = new byte[256 * 1024];
            var partial = new Packet[Lane.Count];
            int start = 0, end = 0;
            try
            {
                while (true)
                {
                    // Cabecera
                    while (end - start < 4) Fill(buffer, ref start, ref end, 4);
                    int body = buffer[start] | (buffer[start + 1] << 8) | (buffer[start + 2] << 16) | (buffer[start + 3] << 24);
                    if (body < 1 || body > MaxFragment + 1) throw new InvalidDataException("Trozo no válido");
                    int total = 4 + body + AesGcm.TagSize;
                    while (end - start < total) Fill(buffer, ref start, ref end, total);

                    fixed (byte* b = &buffer[start])
                        if (!receiveCipher.Decrypt(receiveCounter++, b, 4, b + 4, body, b + 4 + body))
                            throw new InvalidDataException("Los datos recibidos no son auténticos");

                    int lane = buffer[start + 4] & 0x7F;
                    bool last = (buffer[start + 4] & 0x80) != 0;
                    if (lane >= Lane.Count) throw new InvalidDataException("Vía no válida");
                    Packet p = partial[lane];
                    if (p == null) p = partial[lane] = new Packet(body);
                    if (p.Size + body > maxMessage[lane]) throw new InvalidDataException("Mensaje demasiado grande");
                    p.Raw(buffer, start + 5, body - 1);
                    start += total;
                    if (start == end) start = end = 0;
                    if (!last) continue;

                    partial[lane] = null;
                    if (p.Size == 0) throw new InvalidDataException("Mensaje vacío");
                    onMessage(p);
                    if (!p.Kept) p.Dispose();
                }
            }
            catch (Exception e) { Fail(e); }
            finally { foreach (Packet p in partial) if (p != null) p.Dispose(); }
        }

        void Fill(byte[] buffer, ref int start, ref int end, int need)
        {
            if (buffer.Length - start < need || (start > 0 && buffer.Length - end < 4096))
            {
                Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
                end -= start; start = 0;
            }
            int n = socket.Receive(buffer, end, buffer.Length - end, SocketFlags.None);
            if (n <= 0) throw new EndOfStreamException("El otro equipo ha cerrado la conexión");
            end += n;
            Interlocked.Add(ref received, n);
            Volatile.Write(ref lastReceive, Clock.Ms);
        }

        // ------------------------------------------------------------ cierre

        void Fail(Exception e)
        {
            string text = e is EndOfStreamException || e is InvalidDataException ? e.Message
                : e is SocketException ? NetText.Describe((SocketException)e) : e.GetType().Name + ": " + e.Message;
            if (!(e is EndOfStreamException) && !(e is SocketException) && !(e is ObjectDisposedException)) Log.Error("Canal", e);
            Shut(text);
        }

        /// <summary>Cierra desde este lado.</summary>
        public void Close() { Shut(null); }

        void Shut(string why)
        {
            lock (gate)
            {
                if (!closed)
                {
                    closed = true; reason = why;
                    foreach (Queue<Outgoing> q in queues) { foreach (Outgoing o in q) if (o.P.Data != null) o.P.Dispose(); q.Clear(); }
                    for (int i = 0; i < queued.Length; i++) queued[i] = 0;
                }
                Monitor.PulseAll(gate);
            }
            try { socket.Shutdown(SocketShutdown.Both); } catch (SocketException) { } catch (ObjectDisposedException) { }
            socket.Close();
            if (Interlocked.Exchange(ref closeRaised, 1) == 0 && onClosed != null) onClosed(reason);
        }

        public void Dispose()
        {
            Close();
            if (sender != null && Thread.CurrentThread != sender && Thread.CurrentThread != receiver) { sender.Join(1000); receiver.Join(1000); }
        }
    }

    public static class NetText
    {
        /// <summary>Explica un error de red en palabras normales.</summary>
        public static string Describe(SocketException e)
        {
            switch (e.SocketErrorCode)
            {
                case SocketError.ConnectionRefused: return "El equipo responde, pero Puente no está abierto en él o usa otro puerto.";
                case SocketError.TimedOut: return "El equipo no responde. Puede estar apagado, en otra red o con el cortafuegos bloqueando Puente.";
                case SocketError.HostNotFound: case SocketError.NoData: case SocketError.TryAgain: return "No se encuentra ningún equipo con ese nombre.";
                case SocketError.NetworkUnreachable: case SocketError.HostUnreachable: return "No hay camino de red hasta ese equipo.";
                case SocketError.ConnectionReset: case SocketError.ConnectionAborted: case SocketError.NetworkReset: return "Se ha cortado la conexión.";
                case SocketError.NetworkDown: return "Este equipo no tiene red.";
                case SocketError.AddressAlreadyInUse: return "Otro programa ya usa ese puerto.";
                default: return e.Message;
            }
        }
    }
}
