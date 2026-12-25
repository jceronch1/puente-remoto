// El programa terminado (Puente.exe), arrancado de verdad en un escritorio aparte y con su propia carpeta de datos.
// No admite conexiones durante la prueba, para que Windows no pregunte por el cortafuegos.
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Puente.App;
using Puente.Net;
using Puente.Service;

namespace Puente.Pruebas
{
    static class PruebaPrograma
    {
        // Con la variable PUENTE_EXE se puede probar uno compilado en otra carpeta.
        static readonly string exe = Environment.GetEnvironmentVariable("PUENTE_EXE") ?? Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), @"..\..\dist\Puente.exe"));

        static void Check(string n, bool ok) { PruebaRed.Check(n, ok); }

        static Process Start(string arguments, bool read)
        {
            var i = new ProcessStartInfo(exe, arguments); i.UseShellExecute = false;
            if (read) { i.RedirectStandardOutput = true; i.StandardOutputEncoding = Encoding.UTF8; }
            return Process.Start(i);
        }

        static string Log(string folder) { try { using (var f = new FileStream(Path.Combine(folder, "puente.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) return new StreamReader(f, Encoding.UTF8).ReadToEnd(); } catch (IOException) { return ""; } }

        delegate bool Each(IntPtr window, IntPtr data);
        [DllImport("user32.dll")] static extern bool EnumWindows(Each each, IntPtr data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder text, int max);

        static bool Titled(string title)
        {
            bool found = false;
            Each look = delegate(IntPtr w, IntPtr d) { var t = new StringBuilder(300); GetWindowText(w, t, 300); found |= t.ToString() == title; return true; };
            EnumWindows(look, IntPtr.Zero);
            return found;
        }

        static bool Answers(string ip) { try { using (var c = new System.Net.Sockets.TcpClient(ip, 21979)) return c.Connected; } catch (System.Net.Sockets.SocketException) { return false; } }

        // El rele abre su propia ventana de texto. Todo esto ocurre en el escritorio aparte de la prueba, y solo escucha
        // dentro de este equipo: si no, Windows preguntaria por el cortafuegos.
        static void Relay()
        {
            string data = Path.Combine(PruebaSesion.Folder, "rele"); Directory.CreateDirectory(data);
            string key = Path.Combine(data, "clave.txt"); File.WriteAllText(key, "una clave larga ñ", new UTF8Encoding(false));
            var i = new ProcessStartInfo(exe, "--rele --escuchar 127.0.0.1 --puerto 21979 --clave-archivo \"" + key + "\" --datos \"" + data + "\""); i.UseShellExecute = true;
            using (Process p = Process.Start(i))
            {
                IntPtr window = IntPtr.Zero;
                Each look = delegate(IntPtr w, IntPtr d)
                {
                    var t = new StringBuilder(200); var c = new StringBuilder(200); GetWindowText(w, t, 200); GetClassName(w, c, 200);
                    if (t.ToString() == "Servidor de Puente" && c.ToString() == "ConsoleWindowClass") window = w;
                    return true;
                };
                Check("el servidor abre su propia ventana", PruebaSesion.Until(6000, () => { EnumWindows(look, IntPtr.Zero); return window != IntPtr.Zero; }) && !p.HasExited);
                Check("y atiende", PruebaSesion.Until(4000, () => Answers("127.0.0.1")));
                System.Net.IPAddress lan = Host.HostServer.LocalAddresses().Find(x => true);
                if (lan != null) Check("solo en la dirección pedida", !Answers(lan.ToString()));
                if (window != IntPtr.Zero) Native.Win32.PostMessage(window, 0x10 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
                Check("al cerrarla termina", p.WaitForExit(7000));
                if (!p.HasExited) p.Kill();
            }

            // Sin decirle ninguna clave: la crea la primera vez, la guarda y da el codigo para los demas equipos.
            string own = Path.Combine(PruebaSesion.Folder, "rele-solo"); var codes = new string[2]; bool good = true;
            for (int n = 0; n < 2; n++)
                using (Process p = Start("--rele --escuchar 127.0.0.1 --puerto 21978 --direccion casa.example.com --datos \"" + own + "\"", true))
                {
                    good &= p.StandardOutput.ReadLine().StartsWith("Servidor de Puente en el puerto 21978.");
                    string line = p.StandardOutput.ReadLine(); codes[n] = line.Substring(line.IndexOf("puente://"));
                    p.Kill(); p.WaitForExit(3000);
                }
            ServerCode code = ServerCode.Parse(codes[0]);
            Check("sin clave indicada, crea una, la conserva y da el código", good && codes[0] == codes[1] && code.Address == "casa.example.com:21978" && code.Key.Length == 24 && File.ReadAllText(Path.Combine(own, "clave.txt")).Trim() == code.Key);
            using (Process p = Start("--rele --sin-clave --escuchar 127.0.0.1 --puerto 21978 --datos \"" + own + "\"", true)) { string line = p.StandardOutput.ReadLine(); p.Kill(); p.WaitForExit(3000); Check("--sin-clave lo avisa: " + line, line.Contains("SIN clave")); }
        }

        // Windows borro la version 1.0 creyendola un virus: llevaba otro programa comprimido dentro. Que no vuelva a pasar.
        static void Plain()
        {
            Assembly a = Assembly.Load(File.ReadAllBytes(exe)); long most = 0; bool program = false; string largest = "";
            foreach (string name in a.GetManifestResourceNames())
                using (Stream s = a.GetManifestResourceStream(name)) { if (s.Length > most) { most = s.Length; largest = name; } program |= s.ReadByte() == 'M' && s.ReadByte() == 'Z'; }
            Check(string.Format("Puente.exe no lleva otro programa dentro ({0:0} KB; lo mayor, {1}, {2:0} KB)", new FileInfo(exe).Length / 1024.0, largest, most / 1024.0), !program && most < 200000 && new FileInfo(exe).Length < 1000000);
            Check("ni necesita ninguno a su lado", Directory.GetFiles(Path.GetDirectoryName(exe), "*.exe").Length == 1);
        }

        public static int Inside()
        {
            PruebaSesion.Prepare();
            string data = Path.Combine(PruebaSesion.Folder, "datos de prueba");
            Settings s = Settings.Load(data, false); s.AccessEnabled = false; s.Discoverable = false; s.ChooseInternet(false); s.Save(); // es el programa de verdad: que no salga de aqui
            string background = "--datos \"" + data + "\" --segundo-plano";

            using (Process p = Start("--ayuda", true)) { string text = p.StandardOutput.ReadToEnd(); Check("--ayuda", p.WaitForExit(5000) && p.ExitCode == 0 && text.Contains("escritorio remoto") && text.Contains("--conectar NÚMERO") && text.Contains("--archivos NÚMERO")); }
            double t = Clock.Ms;
            using (Process p = Start(background, false))
            {
                Check("arranca", PruebaSesion.Until(8000, () => Log(data).Contains("Puente " + Program.VersionText)) && !p.HasExited);
                Console.WriteLine("  en {0:0} ms", Clock.Ms - t);
                Thread.Sleep(1500);
                using (Process q = Start(background, false)) Check("abrirlo otra vez no lo duplica", q.WaitForExit(6000) && q.ExitCode == 0 && !p.HasExited);
                p.Refresh();
                Console.WriteLine("  en segundo plano: {0:0} MB de memoria, {1:0} ms de procesador en total", p.PrivateMemorySize64 / 1048576.0, p.TotalProcessorTime.TotalMilliseconds);
                TimeSpan before = p.TotalProcessorTime; Thread.Sleep(3000); p.Refresh();
                Console.WriteLine("  procesador en reposo: {0:0.0} %", (p.TotalProcessorTime - before).TotalMilliseconds / 30);
                using (Process q = Start("--datos \"" + data + "\" --archivos 127.0.0.1:1", false)) Check("--archivos abre solo los archivos, en el que ya estaba en marcha", q.WaitForExit(6000) && q.ExitCode == 0 && PruebaSesion.Until(6000, () => Titled("Archivos: 127.0.0.1:1 — Puente")));
                using (Process q = Start("--datos \"" + data + "\" --conectar 127.0.0.1:1", false)) Check("y --conectar, la pantalla", q.WaitForExit(6000) && PruebaSesion.Until(6000, () => Titled("127.0.0.1:1 — Puente")));
                Check("sin errores en su registro", !Log(data).Contains("ERROR"));
                p.Kill(); p.WaitForExit(3000);
            }
            if (!Installer.IsAdmin)
                foreach (string mode in new[] { "--instalar", "--desinstalar", "--ajustes-servicio" })
                    using (Process p = Start(mode, false)) Check(mode + " sin permiso de administrador no hace nada", p.WaitForExit(8000) && p.ExitCode == 10);
            using (Process p = Start("--rele --escuchar nada", true)) { string text = p.StandardOutput.ReadToEnd(); Check("--rele con una dirección imposible: " + text.Trim(), p.WaitForExit(5000) && p.ExitCode == 2); }
            using (Process p = Start("--rele --puerto 99999", true)) { string text = p.StandardOutput.ReadToEnd(); Check("--rele con un puerto imposible: " + text.Trim(), p.WaitForExit(5000) && p.ExitCode == 2); }
            Plain();
            Relay();
            PruebaSesion.CleanUp();
            return PruebaRed.Finish();
        }
    }
}
