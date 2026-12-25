// Sonido: codec AAC, captura de lo que suena y entrega al visor. El tono de prueba esta unos 75 dB por debajo del
// maximo, asi que no se oye; se reconoce por su frecuencia aunque suene otra cosa.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Puente.Audio;
using Puente.Host;
using Puente.Net;
using Puente.Viewer;

namespace Puente.Pruebas
{
    static class PruebaAudio
    {
        const int Tone = 13000;
        static void Check(string n, bool ok) { PruebaRed.Check(n, ok); }

        static byte[] Sine(double hz, double amplitude, int frames, int start)
        {
            var b = new byte[frames * 4];
            for (int i = 0; i < frames; i++)
            {
                short v = (short)Math.Round(amplitude * Math.Sin(2 * Math.PI * hz * (start + i) / 48000));
                b[i * 4] = b[i * 4 + 2] = (byte)v; b[i * 4 + 1] = b[i * 4 + 3] = (byte)(v >> 8);
            }
            return b;
        }

        /// <summary>Amplitud de una frecuencia concreta (Goertzel).</summary>
        static double Level(byte[] pcm, double hz)
        {
            int n = pcm.Length / 4;
            if (n == 0) return 0;
            double c = 2 * Math.Cos(2 * Math.PI * hz / 48000), a = 0, b = 0;
            for (int i = 0; i < n; i++) { double w = (short)(pcm[i * 4] | pcm[i * 4 + 1] << 8) * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / n)); double t = w + c * a - b; b = a; a = t; }
            return 4 * Math.Sqrt(Math.Max(0, a * a + b * b - c * a * b)) / n;
        }

        static void Codec()
        {
            Console.WriteLine("Códec AAC de Windows");
            AacCodec e = AacCodec.CreateEncoder(), d = AacCodec.CreateDecoder();
            Check("codificador y decodificador disponibles", e != null && d != null);
            if (e == null || d == null) return;
            var output = new MemoryStream(); long bytes = 0; double ms = 0;
            for (int i = 0; i < 150; i++)
            {
                byte[] block = Sine(1000, 8000, 1024, i * 1024);
                double t = Clock.Ms;
                e.Process(block, 0, block.Length, (x, n) => { bytes += n; d.Process(x, 0, n, (y, m) => output.Write(y, 0, m)); });
                ms += Clock.Ms - t;
            }
            byte[] pcm = output.ToArray().Skip(48000).ToArray();
            double level = Level(pcm, 1000);
            Console.WriteLine("  {0:0} kb/s, {1:0.00} ms por bloque de 21 ms, nivel {2:0} de 8000, retraso {3} muestras", bytes * 8 / 1000.0 / (150 * 1024 / 48000.0), ms / 150, level, 150 * 1024 - output.Length / 4);
            Check("el tono sale igual", Math.Abs(level - 8000) < 400 && Level(pcm, 3000) < 80);
            e.Dispose(); d.Dispose();
        }

        // Hace sonar un tono casi inaudible por la salida predeterminada.
        static void Play(ManualResetEvent stop, ManualResetEvent ready)
        {
            using (AudioStream s = AudioStream.Open(false, 60))
            {
                if (s == null) { ready.Set(); return; }
                var r = (IAudioRenderClient)s.Service; int at = 0;
                s.Client.Start(); ready.Set();
                while (!stop.WaitOne(5))
                {
                    int pad; s.Client.GetCurrentPadding(out pad);
                    int n = s.BufferFrames - pad; if (n <= 0) continue;
                    IntPtr p; r.GetBuffer(n, out p); Marshal.Copy(Sine(Tone, 6, n, at), 0, p, n * 4); r.ReleaseBuffer(n, 0); at += n;
                }
            }
        }

        static void Session(string name, double mbps, bool expectAac)
        {
            var received = new MemoryStream(); int blocks = 0;
            AudioPlayer.TestSink = (d, n) => { lock (received) { received.Write(d, 0, n); blocks++; } };
            using (HostServer host = PruebaSesion.NewHost("audio" + mbps, null))
            using (var link = new EnlaceLento(host.Port, mbps, mbps > 0 ? 15 : 0))
            using (var v = new PruebaSesion.View("127.0.0.1:" + link.Port, host.TemporaryPassword, null))
            {
                Check(name + ": conecta", v.WaitActive(8000));
                Thread.Sleep(800);
                ViewOptions o = v.Client.Options.Copy(); o.Audio = true;
                AudioPlayer.StartMuted = true; // si no, se capturaria a si mismo
                v.Client.SetOptions(o);
                Thread.Sleep(1200); lock (received) received.SetLength(0); v.Client.TakeRate(); double t = Clock.Ms;
                Thread.Sleep(3000);
                byte[] pcm; lock (received) pcm = received.ToArray();
                double seconds = (Clock.Ms - t) / 1000, level = Level(pcm.Skip(Math.Max(0, pcm.Length - 48000 * 4)).ToArray(), Tone);
                Console.WriteLine("  {0}: {1:0.00} s de sonido en {2:0.00} s, tono de amplitud 6 recibido con {3:0.0}, colchón {4} ms, {5:0.00} Mb/s en total", name, pcm.Length / 192000.0, seconds, level, v.Client.AudioBufferMs, v.Client.TakeRate());
                Check(name + ": llega entero y a tiempo", Math.Abs(pcm.Length / 192000.0 - seconds) < 0.15 && level > (expectAac ? 1 : 4));
                o = o.Copy(); o.Audio = false; v.Client.SetOptions(o); Thread.Sleep(400);
                int b = blocks; Thread.Sleep(500);
                Check(name + ": al quitarlo deja de enviarse", blocks == b);
            }
            AudioPlayer.TestSink = null;
        }

        public static void Run()
        {
            Codec();
            if (AudioStream.DefaultId() == null) { Console.WriteLine("  este equipo no tiene salida de audio: no se prueba la captura"); return; }
            Console.WriteLine("Sonido durante la sesión");
            var stop = new ManualResetEvent(false); var ready = new ManualResetEvent(false);
            Thread t = Util.Start("tono", ThreadPriority.Highest, delegate { Play(stop, ready); });
            ready.WaitOne(3000);
            Session("red rápida, sin comprimir", 0, false);
            Session("8 Mb/s, AAC", 8, true);
            stop.Set(); t.Join(2000);
        }
    }
}
