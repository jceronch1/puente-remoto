// Sesiones con codificadores que no son el de este equipo: los de otras tarjetas graficas, los que fallan y los que se callan.
// En todas debe acabar viendose la pantalla entera, y con el mejor codificador que funcione.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Threading;
using Puente.Host;
using Puente.Native;
using Puente.Net;
using Puente.Video;

namespace Puente.Pruebas
{
    static class PruebaCodificador
    {
        const string Real = "H264 Encoder MFT"; // el de Windows, que usa el procesador

        sealed class Case
        {
            public string Title, Ends;  // Ends: el codificador con el que debe acabar
            public Manera[] Cards; public Manera? Processor;
            public double Within;       // milisegundos en los que debe verse todo
            public int Times;           // veces que se crea el primero
        }

        static Case New(string title, string ends, double within, int times, Manera? processor, params Manera[] cards)
        {
            var c = new Case(); c.Title = title; c.Ends = ends; c.Within = within; c.Times = times; c.Processor = processor; c.Cards = cards;
            return c;
        }

        static readonly Case[] cases =
        {
            New("Exigente con el orden", "Tarjeta 1", 2500, 1, null, Manera.Estricto),
            New("Cambia de formato con la primera imagen", "Tarjeta 1", 2500, 1, null, Manera.CambiaAlEmpezar),
            New("Cambia de formato a menudo", "Tarjeta 1", 2500, 1, null, Manera.CambiaAMenudo),
            New("Cambia de formato y no vuelve a avisar", "Tarjeta 1", 2500, 1, null, Manera.CambiaSinAvisar),
            New("Cambia de formato y avisa de más", "Tarjeta 1", 2500, 1, null, Manera.CambiaYRepite),
            New("Está ocupado a ratos", "Tarjeta 1", 2500, 1, null, Manera.Ocupado),
            New("Falla al recoger la primera imagen", Real, 3500, 1, null, Manera.FallaAlRecoger),
            New("Avisa de un error", Real, 3500, 1, null, Manera.AvisaDeError),
            New("No entrega ninguna imagen", Real, 6500, 1, null, Manera.Mudo),
            New("No pide ninguna imagen", Real, 6500, 1, null, Manera.NoPide),
            New("Rechaza la segunda imagen", Real, 6500, 3, null, Manera.RechazaLaSegunda),
            New("No arranca", Real, 3500, 1, null, Manera.NoArranca),
            New("Se estropea cada vez, al rato", Real, 2500, 3, null, Manera.SeEstropea),
            New("Tropieza una sola vez", "Tarjeta 1", 2500, 2, null, Manera.TropiezaUnaVez),
            New("Se queda mudo cada vez, al rato", Real, 2500, 3, null, Manera.Enmudece),
            New("Dos en la tarjeta, y falla el primero", "Tarjeta 2", 3500, 1, null, Manera.FallaAlRecoger, Manera.CambiaAlEmpezar),
            New("Dos en la tarjeta, y fallan los dos", Real, 4500, 1, null, Manera.FallaAlRecoger, Manera.AvisaDeError),
            New("No funciona ninguno", "sin vídeo", 6500, 1, Manera.NoArranca, Manera.FallaAlRecoger),
            New("El del procesador también falla", "sin vídeo", 8500, 1, Manera.RechazaLaSegunda, Manera.FallaAlRecoger),
        };

        static void Photo(PruebaSesion.View v, string path)
        {
            byte[] px = v.Player.Snapshot();
            using (var b = new Bitmap(v.Player.DesktopWidth, v.Player.DesktopHeight, PixelFormat.Format32bppRgb))
            {
                BitmapData d = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.WriteOnly, b.PixelFormat);
                for (int y = 0; y < b.Height; y++) System.Runtime.InteropServices.Marshal.Copy(px, y * b.Width * 4, d.Scan0 + y * d.Stride, b.Width * 4);
                b.UnlockBits(d);
                b.Save(path, ImageFormat.Png);
            }
        }

        /// <summary>Que parte de la pantalla se ve bien, aunque todavia no sea identica.</summary>
        static double Seen(PruebaSesion.View v)
        {
            PatternCapture p = PruebaSesion.Pattern; byte[] b = p == null ? null : v.Player.Snapshot();
            if (b == null) return 0;
            byte[] a = p.Pixels; int same = 0, all = 0;
            for (int i = 0; i < a.Length; i += 28, all++) if (Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]) < 90) same++;
            return (double)same / all;
        }

        /// <summary>Todos los casos, o solo una parte: 2/4 es la segunda de cuatro. "foto" guarda lo que se ve en cuanto se ve algo.</summary>
        public static void Run(string[] args)
        {
            int part = 1, parts = 1;
            if (args.Length > 0) { string[] q = args[0].Split('/'); part = int.Parse(q[0]); parts = int.Parse(q[1]); }
            for (int i = part - 1; i < cases.Length; i += parts) One(cases[i], args.Length > 1 ? args[1] : null);
        }

        /// <summary>Desde ahora este equipo tiene esos codificadores: los de la tarjeta y, si se indica, el del procesador.</summary>
        public static void Use(Manera? processor, Manera[] cards)
        {
            MfEncoder.TestEncoders = delegate(bool hardware, List<IMFActivate> all)
            {
                if (hardware) return cards.Select((m, i) => (IMFActivate)new ActivadorSimulado(all[0], "Tarjeta " + (i + 1), m)).ToList();
                return processor == null ? all : all.Select(a => (IMFActivate)new ActivadorSimulado(a, "Procesador", processor.Value)).ToList();
            };
        }

        static void One(Case c, string photo)
        {
            Console.WriteLine(c.Title);
            MfEncoder.TestForget(); lock (ActivadorSimulado.Creados) ActivadorSimulado.Creados.Clear();
            PruebaSesion.Quiet = true;
            Use(c.Processor, c.Cards);
            // Como en la conexion en la que se vio el fallo: por Internet, con la pantalla quieta y cambios pequenos y sueltos.
            using (HostServer host = PruebaSesion.NewHost("codificador", null))
            using (var link = new EnlaceLento(host.Port, 20, 40))
            using (var v = new PruebaSesion.View("127.0.0.1:" + link.Port, host.TemporaryPassword, null))
            {
                double start = Clock.Ms;
                if (!v.WaitActive(15000)) { PruebaSesion.Check("conecta", false); return; }
                double first = -1, seen = 0, active = Clock.Ms; bool blamed = false;
                while (Clock.Ms - active < 12000 && seen < 0.97)
                {
                    Thread.Sleep(45);
                    if (PruebaSesion.Pattern != null) PruebaSesion.Pattern.Type();
                    seen = Seen(v); blamed |= v.Player.HostFails;
                }
                first = Clock.Ms - active;
                if (photo != null) Photo(v, photo + (Array.IndexOf(cases, c) + 1) + ".png");
                PruebaSesion.Check("se ve toda la pantalla en " + first.ToString("0") + " ms (" + (seen * 100).ToString("0.0") + " %)", seen >= 0.97 && first < c.Within);
                double same = PruebaSesion.UntilSame(v, 12000);
                PruebaSesion.Check("queda idéntica en " + same.ToString("0") + " ms más", same >= 0);

                // En movimiento, hasta quedarse con el que toca; despues, dos segundos mas.
                PruebaSesion.Pattern.Moving = true;
                double moving = Clock.Ms;
                PruebaSesion.Until(25000, () => { PruebaSesion.Pattern.Moving = true; blamed |= v.Player.HostFails; return Clock.Ms - moving > 2500 && v.Player.Stats().Encoder.StartsWith(c.Ends) && ActivadorSimulado.Veces("Tarjeta 1") >= c.Times; });
                PruebaSesion.Pattern.Moving = true;
                Thread.Sleep(2500);
                Puente.Viewer.VideoStats s = v.Player.Stats();
                PruebaSesion.Check("codifica: " + s.Encoder, s.Encoder.StartsWith(c.Ends));
                PruebaSesion.Check("se probó " + ActivadorSimulado.Veces("Tarjeta 1") + " veces el primero", ActivadorSimulado.Veces("Tarjeta 1") == c.Times);
                PruebaSesion.Check("con movimiento, " + s.Fps + " imágenes por segundo y " + s.LatencyMs.ToString("0") + " ms", s.Fps >= (c.Ends.StartsWith("Tarjeta") ? 45 : c.Ends == Real ? 20 : 5));
                PruebaSesion.Pattern.Moving = false;
                same = PruebaSesion.UntilSame(v, 12000);
                PruebaSesion.Check("al parar queda idéntica en " + same.ToString("0") + " ms", same >= 0);
                Thread.Sleep(600); int shown = v.Count; Thread.Sleep(1000);
                PruebaSesion.Check("y en reposo no se envía nada", v.Count == shown);
                PruebaSesion.Check("el visor no lo toma por una versión anterior", !blamed && !v.Player.HostFails);
            }
            MfEncoder.TestEncoders = null;
        }

        // ------------------------------------------------------------ fallos del visor y de la tarjeta

        /// <summary>El visor pierde el decodificador o la tarjeta grafica; al equipo le falla la suya.</summary>
        public static void Faults()
        {
            PruebaSesion.Quiet = true;
            using (HostServer host = PruebaSesion.NewHost("fallos", null))
            using (var link = new EnlaceLento(host.Port, 50, 10))
            using (var v = new PruebaSesion.View("127.0.0.1:" + link.Port, host.TemporaryPassword, null))
            {
                if (!v.WaitActive(15000) || !PruebaSesion.Until(8000, () => PruebaSesion.Pattern != null) || PruebaSesion.UntilSame(v, 8000) < 0) { PruebaSesion.Check("conecta", false); return; }
                Console.WriteLine("Visor");
                Break(v, "falla el decodificador", 1, false);
                Break(v, "falla la tarjeta gráfica", 2, false);
                Break(v, "vuelve a fallar el decodificador, y sigue por software", 1, true);
                Break(v, "falla la tarjeta con el decodificador por software", 2, true);

                Console.WriteLine("Equipo");
                string told = null; bool normal = false;
                v.Client.Changed += delegate { if (v.Client.Status == HostStatus.Trouble) told = v.Client.StatusText; else if (told != null && v.Client.Status == HostStatus.Normal) normal = true; };
                PruebaSesion.CardFaults = 5; PruebaSesion.Pattern.Lose = true;
                bool heard = PruebaSesion.Until(6000, () => told != null);
                PruebaSesion.Check("dice qué le pasa: " + told, heard && told.Contains("Fallo simulado"));
                PruebaSesion.Check("la pantalla vuelve sola", PruebaSesion.Until(8000, () => PruebaSesion.CardFaults == 0) && PruebaSesion.UntilSame(v, 8000) >= 0);
                PruebaSesion.Check("y retira el aviso", PruebaSesion.Until(6000, () => normal));
            }
        }

        static void Break(PruebaSesion.View v, string title, int fault, bool software)
        {
            v.Player.TestFault = fault;
            PruebaSesion.Pattern.NextScene();
            bool broken = PruebaSesion.Until(3000, () => v.Player.TestFault == 0);
            Thread.Sleep(1000); // mientras se rehace no hay imagen que leer
            double same = PruebaSesion.UntilSame(v, 8000);
            string d = v.Player.Stats().Decoder;
            PruebaSesion.Check(title + ": idéntica otra vez " + same.ToString("0") + " ms después, decodifica " + d, broken && same >= 0 && (d == "Software") == software);
        }
    }
}