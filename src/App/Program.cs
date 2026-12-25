// Entrada del programa. Sin opciones abre la ventana; las demas formas de uso se ven con --ayuda.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Puente.Native;
using Puente.Net;
using Puente.Service;
using Puente.UI;

namespace Puente.App
{
    public static class Program
    {
        const string Help = @"Puente: escritorio remoto entre equipos Windows

  Puente.exe                       abre la ventana
  Puente.exe --segundo-plano       empieza oculto, junto al reloj
  Puente.exe --conectar NÚMERO     abre una sesión con ese equipo; vale también su
                                   nombre o su dirección
  Puente.exe --archivos NÚMERO     abre solo sus archivos, para copiar entre los dos equipos
  Puente.exe --datos CARPETA       guarda ahí los ajustes (por ejemplo, para llevarlo en un USB)

  Puente.exe --rele [--puerto 21910] [--direccion NOMBRE] [--datos CARPETA]
                    [--clave-archivo ARCHIVO | --sin-clave] [--escuchar IP]
                                   solo hace de servidor (relé), en su propia ventana, para
                                   que otros equipos se encuentren por su número desde
                                   Internet. Crea una clave la primera vez; también puede ir
                                   en la variable de entorno PUENTE_CLAVE";

        public static string VersionText { get { Version v = Assembly.GetExecutingAssembly().GetName().Version; return v.Major + "." + v.Minor; } }

        [STAThread]
        static int Main(string[] args)
        {
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { var x = e.ExceptionObject as Exception; if (x != null) Log.Error("Error grave", x); };
            string mode = args.Length > 0 ? args[0] : "";
            Win32.KeepPace();
            switch (mode)
            {
                case "--servicio": ServiceBase.Run(new PuenteService()); return 0;
                case "--agente": return Agent.Run(Installer.DataFolder, true, null, args[1], int.Parse(args[2]));
                case "--instalar": OpenAdminLog(); return Installer.Install(args.Length > 1 ? args[1] : null);
                case "--desinstalar": return Installer.Uninstall();
                case "--cortafuegos": OpenAdminLog(); try { Firewall.Allow(Assembly.GetExecutingAssembly().Location); return 0; } catch (Exception e) { Log.Error("Cortafuegos", e); return 14; }
                case "--ajustes-servicio": return ServiceSettings();
                case "--rele": return Relay(args);
                case "--ayuda": case "--help": case "/?": UseConsole(null); Console.WriteLine(Help); return 0;
            }
            return Window(args);
        }

        static void OpenAdminLog() { Log.Open(Path.Combine(Path.GetTempPath(), "Puente"), "administrador.log"); }

        static string Value(string[] args, string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }

        // ------------------------------------------------------------ ventana

        static int Window(string[] args)
        {
            string folder = Path.GetFullPath(Value(args, "--datos") ?? Settings.DefaultFolder), connect = Value(args, "--conectar"), copy = Value(args, "--archivos");
            bool hidden = Array.IndexOf(args, "--segundo-plano") >= 0;
            using (var single = new SingleInstance(folder))
            {
                if (!single.First) { single.Tell(copy != null ? Shell.FilesWord + copy : connect ?? (hidden ? "-" : "")); return 0; }
                Log.Open(folder, "puente.log");
                Log.Info("Puente " + VersionText);
                var app = new Application(); app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                app.DispatcherUnhandledException += OnUiError;
                Settings settings = Settings.Load(folder, false); Doorway.Folder = folder;
                Ui.ApplyTheme(settings.Theme);
                var shell = new Shell(app, settings, AddressBook.Load(folder));
                single.Listen(delegate(string text) { app.Dispatcher.BeginInvoke(new Action(delegate { shell.Told(text); })); });
                app.SessionEnding += delegate { shell.Exit(); };
                shell.Start(hidden, copy ?? connect, copy != null);
                app.Run();
                return 0;
            }
        }

        static double lastError;
        static void OnUiError(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            Log.Error("Ventana", e.Exception);
            e.Handled = true;
            if (Clock.Ms - lastError < 5000) return; // un fallo repetido no debe llenar la pantalla de avisos
            lastError = Clock.Ms;
            MessageBox.Show("Algo ha fallado en Puente, pero sigue en marcha.\n\n" + e.Exception.Message + "\n\nEl detalle está en " + Log.FilePath, "Puente", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // Ajustes del servicio, en una ventana aparte que se abre como administrador.
        static int ServiceSettings()
        {
            if (!Installer.IsAdmin) return 10;
            var app = new Application(); app.ShutdownMode = ShutdownMode.OnMainWindowClose; app.DispatcherUnhandledException += OnUiError;
            Settings s = Settings.Load(Installer.DataFolder, true);
            Ui.ApplyTheme("auto");
            using (var access = new PipeAccess(AgentPipe.NameFor(null))) app.Run(new SettingsWindow(s, access)); // el agente nota el cambio en el archivo
            return 0;
        }

        // ------------------------------------------------------------ servidor (rele)

        [DllImport("kernel32.dll")] static extern bool AllocConsole();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool SetConsoleTitle(string text);
        [DllImport("kernel32.dll")] static extern bool SetConsoleOutputCP(int page);
        [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int which);
        [DllImport("kernel32.dll")] static extern int GetFileType(IntPtr handle);

        // Con titulo, el programa abre su propia ventana de texto, y al cerrarla termina: las consolas no esperan a un
        // programa de ventanas ni le pasan Ctrl+C. Si la salida va a un archivo o a otro programa, se respeta.
        static bool UseConsole(string title)
        {
            int kind = GetFileType(GetStdHandle(-11)); // 1: archivo, 3: otro programa
            bool own = title != null && kind != 1 && kind != 3 && AllocConsole();
            if (own) { SetConsoleTitle(title); SetConsoleOutputCP(65001); } else Win32.AttachConsole(-1);
            var o = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)); o.AutoFlush = true;
            Console.SetOut(o);
            return own;
        }

        static int Relay(string[] args)
        {
            bool own = UseConsole("Servidor de Puente");
            int code = Relay(args, own);
            if (own) { Console.WriteLine("Pulsa Intro para cerrar esta ventana."); Console.ReadLine(); }
            return code;
        }

        static int Relay(string[] args, bool own)
        {
            string key = Environment.GetEnvironmentVariable("PUENTE_CLAVE") ?? "", file = Value(args, "--clave-archivo"), folder = Path.GetFullPath(Value(args, "--datos") ?? Path.Combine(Settings.DefaultFolder, "rele"));
            int port; IPAddress bind = Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any;
            string at = Value(args, "--escuchar"), name = Value(args, "--direccion");
            if (at != null && !IPAddress.TryParse(at, out bind)) { Console.WriteLine("La dirección en la que escuchar no es válida."); return 2; }
            if (!int.TryParse(Value(args, "--puerto") ?? RelayWire.DefaultPort.ToString(), out port) || port < 0 || port > 65535) { Console.WriteLine("El puerto no es válido."); return 2; }
            bool open = Array.IndexOf(args, "--sin-clave") >= 0;
            try
            {
                string saved = Path.Combine(folder, "clave.txt");
                if (open) key = "";
                else if (file != null || key == "")
                {
                    if (file == null && !File.Exists(saved)) { Directory.CreateDirectory(folder); File.WriteAllText(saved, ServerCode.NewKey(), Encoding.UTF8); }
                    key = File.ReadAllText(file ?? saved, Encoding.UTF8).Trim();
                    if (key == "") { Console.WriteLine("El archivo de la clave está vacío. Para no usar ninguna, añade --sin-clave."); return 2; }
                }
            }
            catch (IOException e) { Console.WriteLine("No se puede leer la clave: " + e.Message); return 2; }
            catch (UnauthorizedAccessException e) { Console.WriteLine("No se puede leer la clave: " + e.Message); return 2; }
            Log.Open(folder, "rele.log"); Log.Console = true;
            try
            {
                using (var r = new RelayServer(bind, port, key, folder))
                {
                    Console.WriteLine("Servidor de Puente en el puerto " + r.Port + (open ? ", SIN clave: puede usarlo cualquiera" : "") + (own ? ". Cierra esta ventana para terminar." : ". Ctrl+C para terminar."));
                    string where = name ?? "DIRECCIÓN";
                    if (r.Port != RelayWire.DefaultPort && where.IndexOf(':') < 0) where += ":" + r.Port;
                    Console.WriteLine("Código para los demás equipos (Ajustes, «Por Internet»): " + new ServerCode(where, key) + (name == null ? "\nPon en lugar de DIRECCIÓN el nombre o la IP con que se llega aquí desde Internet." : ""));
                    Thread.Sleep(Timeout.Infinite);
                }
            }
            catch (SocketException e) { Console.WriteLine("No se puede abrir el puerto " + port + ": " + NetText.Describe(e)); return 1; }
            return 0;
        }
    }

    /// <summary>Un solo Puente por usuario y carpeta de datos: el segundo avisa al primero y termina.</summary>
    sealed class SingleInstance : IDisposable
    {
        readonly Mutex mutex;
        readonly string name;
        public readonly bool First;

        public SingleInstance(string folder)
        {
            name = "Puente-" + System.Diagnostics.Process.GetCurrentProcess().SessionId + "-" + BitConverter.ToString(Crypto.Sha256(Encoding.UTF8.GetBytes(folder.ToLowerInvariant())), 0, 8).Replace("-", "");
            mutex = new Mutex(true, @"Local\" + name, out First);
        }

        public void Tell(string text)
        {
            AllowSetForegroundWindow(-1); // para que el que ya esta abierto pueda ponerse delante
            try { using (var p = new NamedPipeClientStream(".", name, PipeDirection.Out)) { p.Connect(3000); byte[] b = Encoding.UTF8.GetBytes(text + "\n"); p.Write(b, 0, b.Length); } }
            catch (System.TimeoutException) { } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        public void Listen(Action<string> received)
        {
            Util.Start("Instancia única", ThreadPriority.BelowNormal, delegate
            {
                var acl = new PipeSecurity();
                using (WindowsIdentity me = WindowsIdentity.GetCurrent()) acl.AddAccessRule(new PipeAccessRule(me.User, PipeAccessRights.FullControl, AccessControlType.Allow));
                while (true)
                {
                    try
                    {
                        using (var p = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.None, 0, 0, acl))
                        {
                            p.WaitForConnection();
                            string line = new StreamReader(p, Encoding.UTF8).ReadLine();
                            if (line != null && line.Length < 300) received(line);
                        }
                    }
                    catch (IOException e) { Log.Warn("Instancia única: " + e.Message); Thread.Sleep(1000); }
                }
            });
        }

        public void Dispose() { if (First) mutex.ReleaseMutex(); mutex.Dispose(); }

        [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);
    }
}
