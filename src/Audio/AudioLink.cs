// Sonido del equipo remoto: envio desde el equipo controlado y reproduccion en el visor.
using System;
using System.Runtime.InteropServices;
using System.Threading;
using Puente.Host;
using Puente.Native;
using Puente.Net;

namespace Puente.Audio
{
    /// <summary>Captura lo que suena y lo envia: sin comprimir en red rapida, AAC en las demas.</summary>
    public sealed class AudioSender : IDisposable
    {
        const int Frames = 1024, BlockBytes = Frames * 4;
        readonly Channel channel;
        readonly LinkMeter link;
        readonly Thread thread;
        volatile bool stopping;

        public AudioSender(Channel channel, LinkMeter link)
        {
            this.channel = channel; this.link = link;
            thread = Util.Start("Audio", ThreadPriority.AboveNormal, Run);
        }

        void Run()
        {
            while (!stopping)
            {
                try { Capture(); }
                catch (NativeException e) { Log.Warn("Audio: " + e.Message); }
                for (int i = 0; i < 20 && !stopping; i++) Thread.Sleep(100); // sin dispositivo o recien cambiado
            }
        }

        void Capture()
        {
            using (AudioStream s = AudioStream.Open(true, 100))
            {
                if (s == null) return;
                var capture = (IAudioCaptureClient)s.Service;
                HR.Check(s.Client.Start(), "Iniciar audio");
                var block = new byte[BlockBytes];
                int filled = 0;
                double nextCheck = Clock.Ms + 2000;
                AacCodec aac = null;
                bool noAac = false;
                try
                {
                    while (!stopping)
                    {
                        Thread.Sleep(5);
                        if (Clock.Ms > nextCheck)
                        {
                            nextCheck = Clock.Ms + 2000;
                            if (AudioStream.DefaultId() != s.DeviceId) return; // han cambiado los altavoces
                        }
                        while (true)
                        {
                            IntPtr data; int frames, flags; long a, b;
                            int hr = capture.GetBuffer(out data, out frames, out flags, out a, out b);
                            if (hr == 0x08890001 || frames == 0) break; // vacio
                            HR.Check(hr, "Leer audio");
                            bool silent = (flags & 2) != 0;
                            for (int at = 0; at < frames * 4; )
                            {
                                int n = Math.Min(BlockBytes - filled, frames * 4 - at);
                                if (silent) Array.Clear(block, filled, n); else Marshal.Copy(data + at, block, filled, n);
                                at += n; filled += n;
                                if (filled < BlockBytes) continue;
                                filled = 0;
                                if (channel.Queued(Lane.Audio) > 48000) continue; // la conexion no da abasto: se pierde sonido, no imagen
                                if (link.Rate < 5000 && !noAac)
                                {
                                    if (aac == null) { aac = AacCodec.CreateEncoder(); noAac = aac == null; }
                                    if (aac != null) { aac.Process(block, 0, BlockBytes, Send); continue; }
                                }
                                else if (aac != null) { aac.Dispose(); aac = null; }
                                Send(0, block, BlockBytes);
                            }
                            capture.ReleaseBuffer(frames);
                        }
                    }
                }
                finally { if (aac != null) aac.Dispose(); }
            }
        }

        void Send(byte[] data, int length) { Send(1, data, length); }
        void Send(int format, byte[] data, int length)
        {
            var p = Packet.Create(Msg.Audio, length + 8);
            p.U8(format).Raw(data, 0, length);
            channel.Send(Lane.Audio, p);
        }

        public void Dispose() { stopping = true; if (Thread.CurrentThread != thread) thread.Join(1500); }
    }

    /// <summary>
    /// Reproduce el sonido recibido con un pequeno colchon que se adapta a la irregularidad de la conexion.
    /// </summary>
    public sealed class AudioPlayer : IDisposable
    {
        const int MinMs = 40, MaxMs = 240;
        readonly object gate = new object();
        readonly byte[] ring = new byte[192 * 1000]; // un segundo
        readonly Thread thread;
        int read, count;
        double targetMs = MinMs + 20, lastTrouble;
        bool buffering = true;
        volatile bool stopping;
        AacCodec aac;
        bool lastAac;

        /// <summary>Solo para pruebas: recibe lo que se reproduciria.</summary>
        public static Action<byte[], int> TestSink;

        /// <summary>Solo para pruebas: los reproductores nacen en silencio.</summary>
        public static bool StartMuted;

        public volatile bool Muted;
        public int BufferedMs { get { lock (gate) return count / 192; } }

        public AudioPlayer() { thread = Util.Start("Altavoz", ThreadPriority.Highest, Run); }

        /// <summary>Anade un bloque recibido. Se llama siempre desde el hilo de recepcion.</summary>
        public void Add(Reader r)
        {
            int format = r.U8();
            if (format == 0) { lastAac = false; Write(r.Data, r.Pos, r.Remaining & ~3); return; }
            if (format != 1) return;
            if (!lastAac && aac != null) { aac.Dispose(); aac = null; }
            lastAac = true;
            if (aac == null && (aac = AacCodec.CreateDecoder()) == null) return;
            aac.Process(r.Data, r.Pos, r.Remaining, delegate(byte[] d, int n) { Write(d, 0, n & ~3); });
        }

        void Write(byte[] data, int offset, int length)
        {
            Action<byte[], int> sink = TestSink;
            if (sink != null) { var c = new byte[length]; Buffer.BlockCopy(data, offset, c, 0, length); sink(c, length); }
            lock (gate)
            {
                // Si se acumula de mas (la conexion se paro y luego llego todo junto), se salta a lo reciente.
                int limit = (int)(targetMs + 100) * 192;
                if (count + length > limit) { int drop = Math.Min(count, (count + length - (int)targetMs * 192) & ~3); read = (read + drop) % ring.Length; count -= drop; }
                for (int done = 0; done < length; )
                {
                    int at = (read + count) % ring.Length, n = Math.Min(length - done, Math.Min(ring.Length - at, ring.Length - count));
                    if (n <= 0) break;
                    Buffer.BlockCopy(data, offset + done, ring, at, n);
                    count += n; done += n;
                }
            }
        }

        void Run()
        {
            while (!stopping)
            {
                try { Play(); }
                catch (NativeException e) { Log.Warn("Altavoz: " + e.Message); }
                for (int i = 0; i < 10 && !stopping; i++) Thread.Sleep(100);
            }
        }

        void Play()
        {
            using (AudioStream s = AudioStream.Open(false, 40))
            {
                if (s == null) return;
                var render = (IAudioRenderClient)s.Service;
                HR.Check(s.Client.Start(), "Iniciar altavoz");
                double nextCheck = Clock.Ms + 2000;
                var chunk = new byte[s.BufferFrames * 4];
                while (!stopping)
                {
                    Thread.Sleep(5);
                    if (Clock.Ms > nextCheck) { nextCheck = Clock.Ms + 2000; if (AudioStream.DefaultId() != s.DeviceId) return; }
                    int padding;
                    HR.Check(s.Client.GetCurrentPadding(out padding), "Altavoz");
                    int frames = Math.Min(s.BufferFrames, 48 * 25) - padding; // unos 25 ms por delante
                    if (frames <= 0) continue;
                    int got = Take(chunk, frames * 4);
                    if (got == 0) continue;
                    IntPtr p;
                    HR.Check(render.GetBuffer(got / 4, out p), "Altavoz");
                    bool silent = Muted || StartMuted;
                    if (!silent) Marshal.Copy(chunk, 0, p, got);
                    HR.Check(render.ReleaseBuffer(got / 4, silent ? 2 : 0), "Altavoz");
                }
            }
        }

        int Take(byte[] into, int wanted)
        {
            lock (gate)
            {
                double now = Clock.Ms;
                if (buffering) { if (count < targetMs * 192) return 0; buffering = false; }
                if (count == 0)
                {
                    // Se ha quedado sin datos a mitad de un sonido: la proxima vez, mas colchon.
                    buffering = true;
                    if (now - lastTrouble < 10000) targetMs = Math.Min(MaxMs, targetMs * 1.4);
                    lastTrouble = now;
                    return 0;
                }
                if (now - lastTrouble > 30000 && targetMs > MinMs + 20) { targetMs = Math.Max(MinMs + 20, targetMs * 0.9); lastTrouble = now; }
                int n = Math.Min(wanted, count);
                for (int done = 0; done < n; )
                {
                    int k = Math.Min(n - done, ring.Length - read);
                    Buffer.BlockCopy(ring, read, into, done, k);
                    read = (read + k) % ring.Length; count -= k; done += k;
                }
                return n;
            }
        }

        public void Dispose()
        {
            stopping = true;
            if (Thread.CurrentThread != thread) thread.Join(1500);
            if (aac != null) { aac.Dispose(); aac = null; }
        }
    }
}
