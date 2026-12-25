// Una version de Puente a cada lado: "sesion equipo" con un PuentePruebas.exe y "sesion visor" con otro, que puede ser de una
// version anterior. Solo usa lo que hay en todas, para poder compilarla con cualquiera.
using System;
using System.IO;
using System.Threading;
using Puente.Host;
using Puente.Video;
using Puente.Viewer;

namespace Puente.Pruebas
{
    static class PruebaVersiones
    {
        const int Letters = 20;

        /// <summary>Escribe un poco y, despues, tres pantallas nuevas con una letra cada una. Deja en el archivo como entrar.</summary>
        public static void Host(string file)
        {
            using (HostServer host = PruebaSesion.NewHost("version", null))
            {
                File.WriteAllText(file + ".tmp", host.Port + " " + host.TemporaryPassword); File.Move(file + ".tmp", file);
                if (!PruebaSesion.Until(20000, () => host.Session != null && host.Session.Open && PruebaSesion.Pattern != null)) { PruebaSesion.Check("se conecta el visor", false); return; }
                Thread.Sleep(2500); // si ha tenido que cambiar de codificador, la pantalla se ha vuelto a abrir y es otra
                PatternCapture p = PruebaSesion.Pattern; p.Moving = false; p.NextScene();
                for (int i = 0; i < Letters; i++) { p.Type(); Thread.Sleep(50); }
                for (int i = 0; i < 3; i++) { p.NextScene(); Thread.Sleep(2500); p.Type(); Thread.Sleep(2000); }
                PruebaSesion.Until(5000, () => host.Session == null);
            }
        }

        /// <summary>Comprueba que ve las tres pantallas y sus letras. Con fault, en la segunda le falla la tarjeta grafica.</summary>
        public static void Viewer(string file, bool fault)
        {
            if (!PruebaSesion.Until(20000, () => File.Exists(file))) { PruebaSesion.Check("hay un equipo", false); return; }
            string[] at = File.ReadAllText(file).Split(' ');
            var expected = new PatternCapture(null, 1920, 1080, 60); expected.NextScene();
            for (int i = 0; i < Letters; i++) expected.Type();
            using (var v = new PruebaSesion.View("127.0.0.1:" + at[0], at[1], null))
            {
                PruebaSesion.Check("conecta con la otra versión", v.WaitActive(15000));
                for (int i = 1; i <= 3; i++)
                {
                    expected.NextScene(); Compare(v, expected, "pantalla " + i, false);
                    System.Reflection.FieldInfo f = typeof(VideoPlayer).GetField("TestFault");
                    bool now = fault && i == 2 && f != null;
                    if (now) { f.SetValue(v.Player, 2); PruebaSesion.Until(6000, () => (int)f.GetValue(v.Player) == 0); Thread.Sleep(700); }
                    // Tras perder la tarjeta basta con que se vea todo: una version anterior no vuelve a mandar lo exacto.
                    expected.Type(); Compare(v, expected, now ? "tras fallar la tarjeta" : "su letra", now);
                }
                Console.WriteLine("  codifica " + v.Player.Stats().Encoder + "; decodifica " + v.Player.Stats().Decoder);
            }
        }

        /// <summary>Con un equipo que no consigue enviar video, el visor tiene que darse cuenta.</summary>
        public static void Broken(string file)
        {
            if (!PruebaSesion.Until(20000, () => File.Exists(file))) { PruebaSesion.Check("hay un equipo", false); return; }
            string[] at = File.ReadAllText(file).Split(' ');
            System.Reflection.PropertyInfo f = typeof(VideoPlayer).GetProperty("HostFails");
            using (var v = new PruebaSesion.View("127.0.0.1:" + at[0], at[1], null))
            {
                PruebaSesion.Check("conecta con la otra versión", v.WaitActive(15000)); double t = Clock.Ms;
                PruebaSesion.Check("nota que el otro equipo no lo consigue", PruebaSesion.Until(12000, () => (bool)f.GetValue(v.Player, null)));
                Console.WriteLine("  avisa a los {0:0.0} s", (Clock.Ms - t) / 1000);
                bool still = true; for (int i = 0; i < 80; i++) { Thread.Sleep(100); still &= (bool)f.GetValue(v.Player, null); }
                PruebaSesion.Check("y el aviso no parpadea", still);
                Console.WriteLine("  codifica " + v.Player.Stats().Encoder);
            }
        }

        static void Compare(PruebaSesion.View v, PatternCapture expected, string what, bool roughly)
        {
            double seen = 0, t = Clock.Ms, enough = roughly ? 0.97 : 1;
            while (Clock.Ms - t < 6000 && seen < enough) { seen = Match(expected.Pixels, v.Player.Snapshot(), roughly ? 90 : 1); Thread.Sleep(20); }
            PruebaSesion.Check(what + ": " + (roughly ? "se ve" : "idéntico") + " el " + (seen * 100).ToString("0.0") + " %", seen >= enough);
        }

        static double Match(byte[] a, byte[] b, int less)
        {
            if (b == null || a.Length != b.Length) return 0;
            int same = 0;
            for (int i = 0; i < a.Length; i += 4) if (Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]) < less) same++;
            return same * 4.0 / a.Length;
        }
    }
}