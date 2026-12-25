// Copia de archivos en los dos sentidos, con cortes, sin salir de la carpeta temporal de la prueba.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Threading;
using Puente.Host;
using Puente.Net;
using Puente.Shared;
using Puente.Video;
using Puente.Viewer;

namespace Puente.Pruebas
{
    static class PruebaArchivos
    {
        static void Check(string n, bool ok) { PruebaRed.Check(n, ok); }

        static string Hash(string file) { using (var h = SHA256.Create()) using (var f = File.OpenRead(file)) return Convert.ToBase64String(h.ComputeHash(f)); }

        public static void Fill(string file, long size, int seed)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            var b = new byte[1 << 20]; new Random(seed).NextBytes(b);
            using (var f = File.Create(file)) for (long left = size; left > 0; left -= b.Length) { b[0]++; f.Write(b, 0, (int)Math.Min(left, b.Length)); }
        }

        static string Compare(string a, string b)
        {
            Func<string, List<string>> list = root => Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Select(p => p.Substring(root.Length)).OrderBy(x => x, StringComparer.Ordinal).ToList();
            List<string> x1 = list(a), x2 = list(b);
            if (!x1.SequenceEqual(x2)) return "contenido distinto: " + string.Join(", ", x1.Except(x2).Concat(x2.Except(x1)).Take(5));
            foreach (string p in x1)
                if (File.Exists(a + p))
                {
                    if (Hash(a + p) != Hash(b + p)) return "datos distintos en " + p;
                    if (Math.Abs((File.GetLastWriteTimeUtc(a + p) - File.GetLastWriteTimeUtc(b + p)).TotalSeconds) > 1) return "fecha distinta en " + p;
                }
            return null;
        }

        public static bool Finished(CopyJob j) { return j.State != CopyState.Waiting && j.State != CopyState.Running; }

        static void Names()
        {
            Console.WriteLine("Nombres");
            string[] bad = { "..", @"..\x", @"a\..\..\b", @"C:\x", "a:b", @"\x", "a/b", "", @"a\\b", "a|b", "x\0y" }, good = { "a.txt", @"a\b\c d.txt", "ñandú €.pdf", "..a" };
            Check("rutas peligrosas rechazadas", bad.All(n => !FileText.ValidRelative(n)));
            Check("nombres normales aceptados", good.All(n => FileText.ValidRelative(n)));
        }

        // Una carpeta de la propia prueba que no se deja leer, o que vuelve a dejarse.
        static void Forbid(string folder, bool on)
        {
            var info = new DirectoryInfo(folder); DirectorySecurity acl = info.GetAccessControl();
            using (var me = System.Security.Principal.WindowsIdentity.GetCurrent())
            {
                var rule = new FileSystemAccessRule(me.User, FileSystemRights.ListDirectory, AccessControlType.Deny);
                if (on) acl.AddAccessRule(rule); else acl.RemoveAccessRule(rule);
            }
            info.SetAccessControl(acl);
        }

        // Una carpeta con la marca de los enlaces pero que no lo es, como las de OneDrive. Con esta etiqueta, que no es de
        // nadie, Windows ni siquiera deja leerla: sirve para ver que no se pasa por alto.
        static void Mark(string folder)
        {
            Directory.CreateDirectory(folder);
            var b = new byte[28]; BitConverter.GetBytes(0x00000123).CopyTo(b, 0); BitConverter.GetBytes((short)4).CopyTo(b, 4); Guid.NewGuid().ToByteArray().CopyTo(b, 8);
            IntPtr h = CreateFile(folder, 0x40000000, 0, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero); int n;
            bool ok = DeviceIoControl(h, 0x900A4, b, b.Length, IntPtr.Zero, 0, out n, IntPtr.Zero); int error = Marshal.GetLastWin32Error(); CloseHandle(h);
            if (!ok) throw new IOException("No se ha podido marcar la carpeta: " + error);
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateFile(string name, uint access, int share, IntPtr security, int create, int flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool DeviceIoControl(IntPtr h, int code, byte[] data, int size, IntPtr output, int outSize, out int got, IntPtr overlapped);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

        static void Link(string path, string to)
        {
            using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c mklink /J \"" + path + "\" \"" + to + "\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })) p.WaitForExit();
        }

        /// <summary>Carpetas en las que algo no se deja copiar, y que se repiten otro dia.</summary>
        static void Folder(FileClient f, string root)
        {
            foreach (bool upload in new[] { true, false })
            {
                Console.WriteLine(upload ? "Carpetas que no salen a la primera, al enviar" : "Y al traer");
                string src = Path.Combine(root, "varios" + upload), into = Path.Combine(root, "llegan" + upload), dst = Path.Combine(into, "varios" + upload);
                for (int i = 0; i < 40; i++) Fill(Path.Combine(src, "dentro", i + ".dat"), 20000 + i, i);
                Fill(Path.Combine(src, "cerrada", "x.dat"), 3000, 50); Fill(Path.Combine(src, "z.dat"), 4000, 51);
                string busy = Path.Combine(src, "dentro", "7.dat"), first = Path.Combine(dst, "dentro", "0.dat"), last = Path.Combine(dst, "z.dat");
                int asked = 0; IfExists? answer = null; f.AskReplace = (x, p) => { asked++; return answer; };
                CopyJob j;
                Forbid(Path.Combine(src, "cerrada"), true);
                try { using (new FileStream(busy, FileMode.Open, FileAccess.Read, FileShare.None)) { j = f.Copy(upload, src, into); Until(15000, () => Finished(j)); } }
                finally { Forbid(Path.Combine(src, "cerrada"), false); }
                Check("un archivo ocupado y una carpeta sin permiso no impiden lo demás", j.State == CopyState.Failed && j.Failures.Count == 2 && j.FilesDone == 40 && File.Exists(first) && File.Exists(last) && !File.Exists(Path.Combine(dst, "dentro", "7.dat")));
                Check("y se dice qué falta: " + j.Error + " [" + string.Join("; ", j.Failures) + "]", j.Error.StartsWith("Todo copiado menos 2 cosas.") && j.Failures.Exists(x => x == @"dentro\7.dat: Otro programa está usando el archivo.") && j.Failures.Exists(x => x == "cerrada: Sin permiso para acceder a ese sitio."));
                using (new FileStream(busy, FileMode.Open, FileAccess.Read, FileShare.None)) { f.Retry(j); Until(15000, () => Finished(j) && j.Failures.Count < 2); }
                Check("si solo falla uno, se nombra: " + j.Error, j.State == CopyState.Failed && j.Error == "Todo copiado menos «7.dat»: Otro programa está usando el archivo.");
                DateTime written = File.GetCreationTimeUtc(first); Thread.Sleep(50);
                f.Retry(j); Until(15000, () => Finished(j) && j.State == CopyState.Done);
                Check("al reintentar se copia solo lo que faltaba, sin preguntar", j.State == CopyState.Done && Compare(src, dst) == null && File.GetCreationTimeUtc(first) == written && asked == 0);

                j = f.Copy(upload, src, into); Until(15000, () => Finished(j));
                Check("copiar otra vez la carpeta: lo que está igual no se toca ni se pregunta", j.State == CopyState.Done && j.FilesDone == 42 && asked == 0 && File.GetCreationTimeUtc(first) == written);
                Fill(Path.Combine(src, "dentro", "3.dat"), 777, 60); answer = IfExists.Replace; j = f.Copy(upload, src, into); Until(15000, () => Finished(j));
                Check("si uno ha cambiado, se pregunta solo por ese", j.State == CopyState.Done && asked == 1 && Compare(src, dst) == null && File.GetCreationTimeUtc(first) == written);
                File.Delete(first); f.Retry(j); Until(15000, () => File.Exists(first) && Finished(j));
                Check("y si se borra algo del destino, al reintentar vuelve", j.State == CopyState.Done && Compare(src, dst) == null);

                string link = Path.Combine(src, "dentro", "enlace"), old = Path.Combine(src, "de Windows"), odd = Path.Combine(src, "marcada");
                Link(link, src); Link(old, src); new DirectoryInfo(old).Attributes |= FileAttributes.Hidden | FileAttributes.System; Mark(odd); Fill(Path.Combine(src, "z.dat"), 4001, 52);
                try { j = f.Copy(upload, src, into); Until(15000, () => Finished(j)); }
                finally { Directory.Delete(link); Directory.Delete(old); Directory.Delete(odd); }
                Check("un enlace a otra carpeta no se sigue, y se dice; la que solo lleva su marca no se pasa por alto [" + string.Join("; ", j.Failures) + "]", j.State == CopyState.Failed && j.Failures.Count == 2 && j.Failures.Contains(@"dentro\enlace: Es un enlace a otra carpeta, y no se sigue.") && j.Failures.Exists(x => x.StartsWith("marcada: ") && !x.Contains("enlace")) && j.FilesDone == 42 && Compare(src, dst) == null);
            }
            f.AskReplace = null;
        }

        /// <summary>Que pasa con la imagen mientras se copia algo grande a toda velocidad.</summary>
        public static void Load()
        {
            string big = Path.Combine(PruebaSesion.Folder, "origen", "grande.bin");
            Fill(big, 700L << 20, 1);
            using (HostServer host = PruebaSesion.NewHost("carga", null))
            using (var v = new PruebaSesion.View("127.0.0.1:" + host.Port, host.TemporaryPassword, null))
            {
                Check("conecta", v.WaitActive(8000)); Thread.Sleep(2000);
                Console.WriteLine("  sin copia: {0} f/s, órdenes {1:0.0} ms", v.Player.Stats().Fps, v.Client.Rtt);
                foreach (bool upload in new[] { true, false })
                {
                    int g0 = GC.CollectionCount(0), g2 = GC.CollectionCount(2); double t = Clock.Ms;
                    CopyJob j = v.Client.Files.Copy(upload, big, Path.Combine(PruebaSesion.Folder, "destino" + upload));
                    Thread.Sleep(1000);
                    var fps = new List<double>(); var rtt = new List<double>();
                    while (!Finished(j)) { Thread.Sleep(100); fps.Add(v.Player.Stats().Fps); rtt.Add(v.Client.Rtt); }
                    double s = (Clock.Ms - t) / 1000;
                    Console.WriteLine("  {0}: {1:0} MB/s, {2:0} f/s, retardo {3:0} ms, órdenes {4:0.0} ms, recolecciones {5} (completas {6})", upload ? "enviando" : "trayendo", 700 / s, fps.Count > 0 ? fps.Average() : -1, v.Player.Stats().LatencyMs, rtt.Count > 0 ? rtt.Average() : -1, GC.CollectionCount(0) - g0, GC.CollectionCount(2) - g2);
                    Check("la imagen sigue fluida", fps.Count > 0 && fps.Average() > 45);
                }
            }
        }

        public static void Run()
        {
            Names();
            string root = PruebaSesion.Folder, src = Path.Combine(root, "origen"), dst = Path.Combine(root, "destino"), back = Path.Combine(root, "vuelta");
            Fill(Path.Combine(src, "carpeta", "grande.bin"), 200L << 20, 1);
            Fill(Path.Combine(src, "carpeta", "sub", "más hondo", "ñandú €.dat"), 12345, 2);
            Fill(Path.Combine(src, "carpeta", "vacío.txt"), 0, 3);
            Directory.CreateDirectory(Path.Combine(src, "carpeta", "carpeta vacía"));
            for (int i = 0; i < 300; i++) Fill(Path.Combine(src, "carpeta", "muchos", i + ".txt"), 1 + i * 37, i);
            File.SetLastWriteTimeUtc(Path.Combine(src, "carpeta", "vacío.txt"), new DateTime(2020, 5, 17, 10, 20, 30, DateTimeKind.Utc));
            Directory.CreateDirectory(dst); Directory.CreateDirectory(back);

            using (HostServer host = PruebaSesion.NewHost("archivos", null))
            using (var link = new EnlaceLento(host.Port, 0, 0))
            using (var direct = new PruebaSesion.View("127.0.0.1:" + host.Port, host.TemporaryPassword, null))
            {
                Check("conecta", direct.WaitActive(8000));
                FileClient f = direct.Client.Files;
                Console.WriteLine("Carpetas");
                List<FileEntry> roots = f.List("");
                Check("carpetas habituales y unidades (" + roots.Count + ")", roots.Any(e => e.Label == "Escritorio") && roots.Any(e => e.Name.EndsWith(@":\")));
                List<FileEntry> got = f.List(Path.Combine(src, "carpeta"));
                Check("listado ordenado, carpetas primero", got.Count == 5 && got.Take(3).All(e => e.Folder) && got[3].Name == "grande.bin" && got[3].Size == 200L << 20);
                List<string> many = f.List(Path.Combine(src, "carpeta", "muchos")).Select(e => e.Name).ToList();
                Check("orden natural (2 antes que 10)", many.IndexOf("2.txt") < many.IndexOf("10.txt"));
                Check("carpeta inexistente: " + Error(() => f.List(Path.Combine(root, "nada"))), Error(() => f.List(Path.Combine(root, "nada"))) == "La carpeta no existe.");
                f.MakeFolder(Path.Combine(dst, "nueva")); f.Rename(Path.Combine(dst, "nueva"), "renombrada");
                Check("crear y renombrar", Directory.Exists(Path.Combine(dst, "renombrada")));
                Check("renombrar fuera de la carpeta: " + Error(() => f.Rename(Path.Combine(dst, "renombrada"), @"..\x")), Directory.Exists(Path.Combine(dst, "renombrada")));
                Directory.Delete(Path.Combine(dst, "renombrada"));

                Console.WriteLine("Copias");
                double t = Clock.Ms; int fps = 0, samples = 0;
                CopyJob up = f.Copy(true, Path.Combine(src, "carpeta"), dst);
                while (!Finished(up)) { Thread.Sleep(50); Thread.Sleep(50); fps += direct.Player.Stats().Fps; samples++; }
                double ms = Clock.Ms - t;
                string diff = up.State == CopyState.Done ? Compare(Path.Combine(src, "carpeta"), Path.Combine(dst, "carpeta")) : up.Error;
                Check("enviar carpeta con " + up.Files + " archivos: " + (diff ?? "idéntica"), diff == null);
                Console.WriteLine("  {0:0} MB/s; mientras tanto, vídeo a {1:0} f/s con {2:0} ms de retardo", up.Total / 1048576.0 / (ms / 1000), fps / (double)Math.Max(1, samples), direct.Player.Stats().LatencyMs);

                t = Clock.Ms;
                CopyJob down = f.Copy(false, Path.Combine(dst, "carpeta"), back);
                PruebaSesion.Until(60000, () => Finished(down));
                ms = Clock.Ms - t;
                diff = down.State == CopyState.Done ? Compare(Path.Combine(src, "carpeta"), Path.Combine(back, "carpeta")) : down.State + " " + down.Error;
                Check("traer la carpeta: " + (diff ?? "idéntica") + string.Format(", {0:0} MB/s", down.Total / 1048576.0 / (ms / 1000)), diff == null);

                Console.WriteLine("Archivos que ya existen");
                string one = Path.Combine(src, "carpeta", "sub", "más hondo", "ñandú €.dat");
                Fill(Path.Combine(dst, "ñandú €.dat"), 10, 9);
                int asked = 0; IfExists? answer = IfExists.KeepBoth;
                f.AskReplace = (j, p) => { asked++; return answer; };
                CopyJob k = f.Copy(true, one, dst); PruebaSesion.Until(8000, () => Finished(k));
                Check("conservar los dos", asked == 1 && File.Exists(Path.Combine(dst, "ñandú € (2).dat")) && new FileInfo(Path.Combine(dst, "ñandú €.dat")).Length == 10);
                answer = IfExists.Replace; k = f.Copy(true, one, dst); PruebaSesion.Until(8000, () => Finished(k));
                Check("reemplazar", Hash(Path.Combine(dst, "ñandú €.dat")) == Hash(one));
                answer = null; Fill(Path.Combine(dst, "ñandú €.dat"), 10, 9); k = f.Copy(true, one, dst); PruebaSesion.Until(8000, () => Finished(k));
                Check("cancelar", k.State == CopyState.Cancelled && new FileInfo(Path.Combine(dst, "ñandú €.dat")).Length == 10);

                Console.WriteLine("Problemas");
                using (new FileStream(one, FileMode.Open, FileAccess.Read, FileShare.None)) { k = f.Copy(false, one, back); PruebaSesion.Until(8000, () => Finished(k)); }
                Check("archivo en uso: " + k.Error, k.State == CopyState.Failed && k.Error == "Otro programa está usando el archivo.");
                k = f.Copy(false, Path.Combine(src, "no está.txt"), back); PruebaSesion.Until(8000, () => Finished(k));
                Check("archivo que no está: " + k.Error, k.State == CopyState.Failed && k.Error != "");
                host.Settings.AllowFiles = false;
                Check("sin permiso: " + Error(() => f.List("")), Error(() => f.List("")).Contains("desactivados"));
                host.Settings.AllowFiles = true;
                Folder(f, root);
            }

            Console.WriteLine("Copia en una conexión de 5 Mb/s");
            using (HostServer host = PruebaSesion.NewHost("archivos3", null))
            using (var link = new EnlaceLento(host.Port, 5, 20))
            using (var v = new PruebaSesion.View("127.0.0.1:" + link.Port, host.TemporaryPassword, null))
            {
                v.WaitActive(8000); Thread.Sleep(2500);
                CopyJob j = v.Client.Files.Copy(true, Path.Combine(src, "carpeta", "grande.bin"), Path.Combine(root, "lenta"));
                Thread.Sleep(2500);
                var trips = new List<double>(); var frames = new List<double>(); long b0 = j.Done; double t = Clock.Ms;
                for (int i = 0; i < 40; i++) { Thread.Sleep(100); trips.Add(v.Client.Rtt); frames.Add(v.Player.Stats().Fps); }
                Console.WriteLine("  copia a {0:0.0} Mb/s; órdenes en {1:0} ms (40 de base), vídeo a {2:0} f/s", (j.Done - b0) * 8 / 1000.0 / (Clock.Ms - t), trips.Average(), frames.Average());
                Check("se aprovecha la conexión y el control sigue ágil", trips.Average() < 130 && (j.Done - b0) * 8 / 1000.0 / (Clock.Ms - t) > 3);
                v.Client.Files.Cancel(j);
            }
        }

        /// <summary>La conexion se corta, o el usuario cancela, a media copia.</summary>
        public static void Cuts(bool upload)
        {
            string root = PruebaSesion.Folder, big = Path.Combine(root, "origen", "grande.bin"); Fill(big, 200L << 20, 1);
            string parts = Path.Combine(root, "trozos"); for (int i = 0; i < 30; i++) Fill(Path.Combine(parts, i % 3 + "", i + ".bin"), 5L << 20, i);
            using (HostServer host = PruebaSesion.NewHost("archivos2" + upload, null))
            using (var link = new EnlaceLento(host.Port, 400, 1))
            using (var v = new PruebaSesion.View("127.0.0.1:" + link.Port, host.TemporaryPassword, null))
            {
                v.WaitActive(8000);
                string folder = Path.Combine(root, "cortes" + upload);
                Directory.CreateDirectory(folder);
                CopyJob j = v.Client.Files.Copy(upload, big, folder);
                PruebaSesion.Until(20000, () => j.Done > 80L << 20 || Finished(j));
                long before = j.Done;
                link.Cortar();
                PruebaSesion.Until(5000, () => j.Done < before || j.State == CopyState.Waiting);
                bool resumed = PruebaSesion.Until(10000, () => j.State == CopyState.Running && j.Done > 0);
                long at = j.Done;
                PruebaSesion.Until(30000, () => Finished(j));
                string file = Path.Combine(folder, "grande.bin");
                Check(string.Format("{0}: se corta en {1}, sigue desde {2} y llega idéntico", upload ? "envío" : "descarga", Util.Size(before), Util.Size(at)), resumed && at > 20L << 20 && j.State == CopyState.Done && Hash(file) == Hash(big));
                Check("no quedan restos", Directory.GetFiles(folder).Length == 1);

                string whole = Path.Combine(folder, "carpeta"); int asked = 0; v.Client.Files.AskReplace = (x, p) => { asked++; return null; };
                CopyJob k = v.Client.Files.Copy(upload, parts, whole);
                PruebaSesion.Until(20000, () => k.Done > 60L << 20 || Finished(k)); int had = k.FilesDone;
                link.Cortar(); PruebaSesion.Until(30000, () => Finished(k));
                Check(string.Format("una carpeta cortada en el archivo {0} de 30 sigue sola, sin preguntar por lo que ya llegó", had + 1), had > 5 && had < 29 && k.State == CopyState.Done && asked == 0 && Compare(parts, Path.Combine(whole, "trozos")) == null);
                // Muchas veces y a toda velocidad: puede coincidir con una escritura en el disco.
                string other = Path.Combine(folder, "otra"); Directory.CreateDirectory(other); int bad = 0, atEnd = 0; string left = "";
                using (var fast = new Copier("127.0.0.1:" + host.Port, host.TemporaryPassword))
                {
                    fast.WaitActive(8000);
                    for (int i = 0; i < 25; i++)
                    {
                        j = fast.Files.Copy(upload, big, other); PruebaSesion.Until(8000, () => j.Done > 3L << 20 || Finished(j));
                        fast.Files.Cancel(j);
                        bool stopped = PruebaSesion.Until(5000, () => Finished(j)) && j.State == CopyState.Cancelled;
                        if (stopped && PruebaSesion.Until(1000, () => Directory.GetFiles(other).Length == 0)) { if (j.Done == j.Total) atEnd++; continue; }
                        bad++; left = j.State + " " + j.Error + " " + string.Join(", ", Directory.GetFiles(other).Select(x => Path.GetFileName(x) + " " + Util.Size(new FileInfo(x).Length)));
                        foreach (string x in Directory.GetFiles(other)) File.Delete(x);
                    }
                }
                Check(string.Format("cancelar 25 veces a medias no deja nada, tampoco las {0} en que ya había llegado todo", atEnd) + (bad == 0 ? "" : ": falla " + bad + " (" + left + ")"), bad == 0);
            }
        }

        // ------------------------------------------------------------ conexion solo para archivos

        public sealed class Copier : IDisposable
        {
            public readonly RemoteClient Client;
            public Copier(string address, string password, Action<RemoteClient.Access> more = null)
            {
                var a = new RemoteClient.Access(); a.Address = address; a.Password = password;
                if (more != null) more(a);
                Client = new RemoteClient(a, new ViewOptions(), null);
            }
            public FileClient Files { get { return Client.Files; } }
            public bool Active { get { return Client.Phase == Phase.Active; } }
            public bool WaitActive(int ms) { return Until(ms, () => Active || Client.Phase == Phase.Ended) && Active; }
            public bool WaitEnd(int ms) { return Until(ms, () => Client.Phase == Phase.Ended); }
            public void Dispose() { Client.Dispose(); }
        }
        static bool Until(int ms, Func<bool> f) { return PruebaSesion.Until(ms, f); }

        /// <summary>No ve la pantalla, no echa a quien la ve y puede haber varias a la vez.</summary>
        public static void Only()
        {
            string root = PruebaSesion.Folder, src = Path.Combine(root, "origen"), dst = Path.Combine(root, "destino"), back = Path.Combine(root, "vuelta"), big = Path.Combine(root, "grande.bin");
            Fill(big, 150L << 20, 1); Fill(Path.Combine(src, "mediano.bin"), 30L << 20, 4); Fill(Path.Combine(src, "sub", "ñandú €.dat"), 12345, 2); Fill(Path.Combine(src, "sub", "vacío.txt"), 0, 3);
            Directory.CreateDirectory(dst); Directory.CreateDirectory(back);
            int captures = 0; Func<Gpu, ICapture> source = ScreenSender.TestSource; ScreenSender.TestSource = g => { captures++; return source(g); };
            using (HostServer host = PruebaSesion.NewHost("copias", null))
            {
                string at = "127.0.0.1:" + host.Port, pw = host.TemporaryPassword;
                Console.WriteLine("Solo archivos");
                using (var c = new Copier(at, pw))
                {
                    Check("entra sin abrir la pantalla" + (c.WaitActive(8000) ? "" : ": " + c.Client.Detail), c.Active && Until(1000, () => host.Sessions.Count == 1) && host.Sessions[0].FilesOnly && host.Session == null);
                    AccessState a = AccessState.Of(host);
                    Check("el equipo sabe quién es y a qué ha venido", a.InSession && a.FilesOnly && a.Who() == Environment.MachineName + " está conectado");
                    Check("ve sus carpetas y no puede usar el ratón", c.Files.List("").Any(e => e.Label == "Escritorio") && !c.Client.CanControl);
                    // Un programa hecho a proposito podria intentarlo igualmente: el equipo no le hace caso.
                    PruebaSesion.TakeInputs();
                    MethodInfo post = typeof(RemoteClient).GetMethod("Post", BindingFlags.NonPublic | BindingFlags.Instance);
                    foreach (Packet p in new[] { Packet.Create(Msg.MouseMove).I32(5).I32(5), Packet.Create(Msg.MouseButton).U8(0).Bool(true).I32(5).I32(5), Packet.Create(Msg.Wheel).I32(120).I32(0), Packet.Create(Msg.Key).U8(65).U16(30).U8(1).U8(0), Packet.Create(Msg.Text).Str("hola"), Packet.Create(Msg.NeedKey), Packet.Create(Msg.Ack).U32(1).U16(0) }) post.Invoke(c.Client, new object[] { p });
                    Thread.Sleep(300);
                    Check("ni aunque lo intente por su cuenta", PruebaSesion.TakeInputs().Count == 0 && c.Active && captures == 0);
                    double t = Clock.Ms; CopyJob up = c.Files.Copy(true, src, dst); Until(60000, () => Finished(up));
                    Check("envía una carpeta: " + (up.State == CopyState.Done ? Compare(src, Path.Combine(dst, "origen")) ?? "idéntica" : up.State + " " + up.Error), up.State == CopyState.Done && Compare(src, Path.Combine(dst, "origen")) == null);
                    CopyJob down = c.Files.Copy(false, Path.Combine(dst, "origen"), back); Until(60000, () => Finished(down));
                    Check("y la trae: " + (down.State == CopyState.Done ? Compare(src, Path.Combine(back, "origen")) ?? "idéntica" : down.State + " " + down.Error), down.State == CopyState.Done && Compare(src, Path.Combine(back, "origen")) == null);
                    t = Clock.Ms; up = c.Files.Copy(true, big, dst); Until(60000, () => Finished(up)); double ms = Clock.Ms - t;
                    Check(string.Format("un archivo grande, a {0:0} MB/s", 150 / (ms / 1000)), up.State == CopyState.Done && Hash(Path.Combine(dst, "grande.bin")) == Hash(big));
                    Check("en todo ese rato no se ha capturado la pantalla", captures == 0);
                }
                Check("al cerrar no queda nadie", Until(5000, () => host.Sessions.Count == 0) && !AccessState.Of(host).InSession);

                Console.WriteLine("Varios a la vez");
                using (var v = new PruebaSesion.View(at, pw, null))
                {
                    v.WaitActive(8000);
                    using (var one = new Copier(at, pw))
                    using (var two = new Copier(at, pw))
                    {
                        Check("uno ve la pantalla y dos copian archivos", one.WaitActive(8000) && two.WaitActive(8000) && Until(2000, () => host.Sessions.Count == 3) && v.Active && !host.Sessions[0].FilesOnly && !AccessState.Of(host).FilesOnly);
                        CopyJob a = one.Files.Copy(true, big, Path.Combine(dst, "uno")), b = two.Files.Copy(false, big, Path.Combine(back, "dos"));
                        int frames = v.Count; Until(60000, () => Finished(a) && Finished(b));
                        Check("los dos copian bien, y la imagen no se detiene", Hash(Path.Combine(dst, "uno", "grande.bin")) == Hash(big) && Hash(Path.Combine(back, "dos", "grande.bin")) == Hash(big) && v.Active && v.Count > frames);
                        using (var w = new PruebaSesion.View(at, pw, null))
                        {
                            Check("si otro abre la pantalla se la quita al primero, no a los que copian", w.WaitActive(8000) && v.WaitEnd(5000) && v.Client.Detail.StartsWith("Otro visor") && one.Active && two.Active && host.Sessions.Count == 3);
                            host.Disconnect();
                            Check("desconectar los echa a todos", w.WaitEnd(5000) && one.WaitEnd(5000) && two.WaitEnd(5000) && one.Client.Detail.StartsWith("Han terminado") && Until(5000, () => host.Sessions.Count == 0));
                        }
                    }
                }
                var many = new List<Copier>();
                for (int i = 0; i < 9; i++) { many.Add(new Copier(at, pw)); many[i].WaitActive(8000); }
                Check("como mucho ocho: el noveno sustituye al más antiguo", many[0].WaitEnd(5000) && many.Skip(1).All(x => x.Active) && host.Sessions.Count == 8);
                foreach (Copier x in many) x.Dispose();
                Until(5000, () => host.Sessions.Count == 0);

                Console.WriteLine("Permisos");
                host.Settings.AllowFiles = false;
                using (var c = new Copier(at, pw)) Check("con los archivos desactivados no entra: " + (c.WaitEnd(8000) ? c.Client.Detail : "?"), c.Client.Detail.Contains("desactivados los archivos") && !c.Client.PasswordRejected);
                host.Settings.AllowFiles = true;
                foreach (bool upload in new[] { true, false })
                    using (var link = new EnlaceLento(host.Port, 100, 1))
                    using (var v = new PruebaSesion.View("127.0.0.1:" + link.Port, pw, null))
                    using (var c = new Copier(at, pw))
                    {
                        v.WaitActive(8000); c.WaitActive(8000);
                        CopyJob j = v.Client.Files.Copy(upload, big, Path.Combine(root, "quitado" + upload));
                        Until(20000, () => j.Done > 5L << 20 || Finished(j));
                        host.Settings.AllowFiles = false; host.SettingsChanged();
                        Check((upload ? "si se desactivan a media copia, se para y lo dice: " : "también al traer: ") + (Until(4000, () => Finished(j)) ? j.Error : "sigue"), j.State == CopyState.Failed && j.Error.Contains("desactivados") && v.Active);
                        if (upload) Check("y a quien solo copiaba, se le cierra", c.WaitEnd(4000) && c.Client.Detail.Contains("desactivados los archivos"));
                        host.Settings.AllowFiles = true; host.SettingsChanged();
                    }
                Until(5000, () => host.Sessions.Count == 0);
                host.Settings.AskFirst = true; bool? only = null;
                host.Approver = s => { only = s.FilesOnly; Thread.Sleep(700); return true; };
                using (var c = new Copier(at, pw))
                {
                    CopyJob j = c.Files.Copy(true, Path.Combine(src, "sub", "ñandú €.dat"), Path.Combine(root, "antes"));
                    Check("si hay que pedir permiso, espera", Until(5000, () => c.Client.Phase == Phase.Waiting) && Error(() => c.Files.List("")) == "No hay conexión.");
                    Check("y al darlo se hace lo que se había pedido antes", c.WaitActive(5000) && Until(5000, () => Finished(j)) && j.State == CopyState.Done && only == true);
                }
                host.Approver = s => false;
                using (var c = new Copier(at, pw)) Check("rechazado: " + (c.WaitEnd(8000) ? c.Client.Detail : "?"), c.Client.Detail.Contains("no han aceptado"));
                host.Settings.AskFirst = false;

                Console.WriteLine("Cortes");
                using (var link = new EnlaceLento(host.Port, 400, 1))
                using (var c = new Copier("127.0.0.1:" + link.Port, pw, a => a.Others.Add(at)))
                {
                    c.WaitActive(8000);
                    // Un cable desconectado no avisa: el equipo sigue creyendo que la conexion anterior vive, y su copia a medias.
                    string folder = Path.Combine(root, "cortes"); CopyJob j = c.Files.Copy(true, big, folder);
                    Until(20000, () => j.Done > 60L << 20 || Finished(j)); long before = j.Done;
                    link.Bloqueado = true; link.Mudo = true; double t = Clock.Ms;
                    bool noticed = Until(12000, () => !c.Active), back2 = c.WaitActive(8000); double ms = Clock.Ms - t; int now = host.Sessions.Count;
                    long from = 0; Until(8000, () => c.Active && j.State == CopyState.Running && (from = j.Done) > 0);
                    Until(30000, () => Finished(j));
                    Check(string.Format("si la conexión muere sin avisar, vuelve por otro camino en {0:0.0} s", ms / 1000), noticed && back2);
                    Check(string.Format("y la copia sigue: iba por {0}, continúa desde {1} y llega idéntica{2}", Util.Size(before), Util.Size(from), j.Error == "" ? "" : " (" + j.Error + ")"), j.State == CopyState.Done && from > 30L << 20 && Hash(Path.Combine(folder, "grande.bin")) == Hash(big));
                    Check("la nueva sustituye a la anterior, no se acumulan", now == 1 && host.Sessions.Count == 1 && Directory.GetFiles(folder).Length == 1);
                }

                Console.WriteLine("Por el servidor");
                using (var relay = new RelayServer(System.Net.IPAddress.Loopback, 0, "clave de prueba", Path.Combine(root, "rele")))
                {
                    host.Settings.RelayAddress = "127.0.0.1:" + relay.Port; host.Settings.RelayKey = host.Settings.Protect("clave de prueba"); host.Settings.RelayEnabled = true; host.Apply();
                    Until(8000, () => host.Relay != null && host.Relay.Online);
                    Action<RemoteClient.Access> away = x => { x.Find = n => null; x.Relay = "127.0.0.1:" + relay.Port; x.RelayKey = "clave de prueba"; };
                    using (var v = new PruebaSesion.View(host.Settings.DeviceId, pw, away))
                    using (var c = new Copier(host.Settings.DeviceId, pw, away))
                    {
                        Check("pantalla y archivos del mismo equipo, a la vez y por su número", v.WaitActive(12000) && c.WaitActive(12000) && v.Client.Relayed && c.Client.Relayed && v.Active);
                        CopyJob j = c.Files.Copy(false, Path.Combine(src, "mediano.bin"), Path.Combine(root, "rele"));
                        Check("y copia bien", Until(30000, () => Finished(j)) && j.State == CopyState.Done && Hash(Path.Combine(root, "rele", "mediano.bin")) == Hash(Path.Combine(src, "mediano.bin")));
                    }
                }
            }
            ScreenSender.TestSource = source;
        }

        static string Error(Action a) { try { a(); return ""; } catch (IOException e) { return e.Message; } }
    }
}
