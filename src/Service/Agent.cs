// Servicio de Windows. El servicio en si no ve ninguna pantalla: arranca un "agente" dentro de la sesion que se esta
// mostrando, con la cuenta del sistema, y ese agente es quien atiende las conexiones. Asi se ven tambien la pantalla de
// inicio, la de bloqueo y los avisos de administrador.
//
// La ventana de Puente de cada usuario habla con el agente por una canalizacion: puede ver el estado, renovar la
// contrasena temporal y desconectar. Cambiar los ajustes exige ser administrador.
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using Microsoft.Win32.SafeHandles;
using Puente.App;
using Puente.Host;
using Puente.Native;
using Puente.Net;
using Puente.UI;

namespace Puente.Service
{
    public sealed class PuenteService : ServiceBase
    {
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        volatile bool stopping;
        Thread thread;

        public PuenteService() { ServiceName = Installer.ServiceName; CanHandleSessionChangeEvent = true; CanShutdown = true; }

        protected override void OnStart(string[] args) { Log.Open(Installer.DataFolder, "servicio.log"); Log.Info("Servicio en marcha"); thread = Util.Start("Vigilante", ThreadPriority.Normal, Watch); }
        protected override void OnStop() { stopping = true; wake.Set(); thread.Join(8000); }
        protected override void OnShutdown() { OnStop(); }
        protected override void OnSessionChange(SessionChangeDescription d) { wake.Set(); }

        // Mantiene un agente en la sesion que se ve en la pantalla y lo cambia de sitio si cambia el usuario.
        void Watch()
        {
            Process agent = null; int where = -1; EventWaitHandle end = null, secure = null; double started = 0; int quick = 0;
            while (!stopping)
            {
                int session = UserContext.WTSGetActiveConsoleSessionId();
                if (agent != null && agent.HasExited)
                {
                    Log.Warn("El agente ha terminado con código " + agent.ExitCode);
                    quick = Clock.Ms - started < 10000 ? quick + 1 : 0;
                    agent.Dispose(); agent = null;
                }
                if (agent != null && where != session) { StopAgent(agent, end); agent = null; }
                if (agent == null && session != -1)
                {
                    try
                    {
                        string name = @"Global\PuenteAgente-" + Guid.NewGuid().ToString("N");
                        if (end != null) { end.Dispose(); secure.Dispose(); }
                        end = new EventWaitHandle(false, EventResetMode.ManualReset, name);
                        secure = new EventWaitHandle(false, EventResetMode.AutoReset, SecureAttention.SignalName(name));
                        agent = Launch(session, "--agente " + name + " " + Process.GetCurrentProcess().Id);
                        where = session; started = Clock.Ms;
                        Log.Info("Agente en la sesión " + session);
                    }
                    catch (Exception e) { Log.Error("No se puede arrancar el agente", e); quick++; }
                }
                int pause = quick > 0 ? Math.Min(1000 << Math.Min(quick, 5), 30000) : 1000;
                if (secure == null) wake.WaitOne(pause);
                else if (WaitHandle.WaitAny(new WaitHandle[] { wake, secure }, pause) == 1) SecureAttention.Fire();
            }
            if (agent != null) StopAgent(agent, end);
        }

        static void StopAgent(Process p, EventWaitHandle end)
        {
            end.Set();
            if (!p.WaitForExit(5000)) { try { p.Kill(); } catch (InvalidOperationException) { } catch (Win32Exception) { } }
            p.Dispose();
        }

        // Copia la identidad del servicio (cuenta del sistema) y la lleva a la sesion indicada.
        static Process Launch(int session, string arguments)
        {
            IntPtr own = IntPtr.Zero, token = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0xF01FF, out own)) throw new Win32Exception();
                if (!DuplicateTokenEx(own, 0x02000000, IntPtr.Zero, 2, 1, out token)) throw new Win32Exception();
                if (!SetTokenInformation(token, 12 /* TokenSessionId */, ref session, 4)) throw new Win32Exception();
                var si = new STARTUPINFO(); si.Size = Marshal.SizeOf(typeof(STARTUPINFO)); si.Desktop = @"winsta0\default";
                PROCESS_INFORMATION pi;
                string exe = Assembly.GetExecutingAssembly().Location;
                if (!CreateProcessAsUser(token, exe, new StringBuilder("\"" + exe + "\" " + arguments), IntPtr.Zero, IntPtr.Zero, false, 0x08000000, IntPtr.Zero, Path.GetDirectoryName(exe), ref si, out pi)) throw new Win32Exception();
                Win32.CloseHandle(pi.Thread);
                Process p = Process.GetProcessById(pi.ProcessId);
                IntPtr keep = p.Handle; // mientras se conserve, el numero de proceso no se reutiliza
                Win32.CloseHandle(pi.Process);
                return p;
            }
            finally { if (token != IntPtr.Zero) Win32.CloseHandle(token); if (own != IntPtr.Zero) Win32.CloseHandle(own); }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFO
        {
            public int Size; public string Reserved, Desktop, Title; public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
            public short Show, Reserved2; public IntPtr Reserved3, In, Out, Err;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_INFORMATION { public IntPtr Process, Thread; public int ProcessId, ThreadId; }

        [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool DuplicateTokenEx(IntPtr token, int access, IntPtr attributes, int level, int type, out IntPtr copy);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool SetTokenInformation(IntPtr token, int kind, ref int value, int size);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CreateProcessAsUser(IntPtr token, string app, StringBuilder line, IntPtr pa, IntPtr ta, bool inherit, int flags, IntPtr env, string folder, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    }

    /// <summary>Proceso que atiende las conexiones en nombre del servicio.</summary>
    public static class Agent
    {
        /// <summary>folder y pipe solo cambian en las pruebas, que lo ejecutan sin ser el servicio.</summary>
        public static int Run(string folder, bool service, string pipe, string endEvent, int parent)
        {
            Log.Open(folder, "agente.log");
            Settings settings = Settings.Load(folder, service); Doorway.Folder = folder;
            var app = new Application(); app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            app.DispatcherUnhandledException += delegate(object s, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e) { Log.Error("Agente", e.Exception); e.Handled = true; };
            Ui.ApplyTheme("auto");
            if (service) SecureAttention.UseSignal(endEvent);
            using (var server = new HostServer(settings, service))
            using (new HostNotices(server))
            using (new AgentPipe(server, pipe))
            {
                Util.Start("Fin del agente", ThreadPriority.Normal, delegate
                {
                    WaitForEnd(endEvent, parent);
                    server.Dispose(); Thread.Sleep(300); Net.RouterPort.Finish(3000);
                    app.Dispatcher.BeginInvoke(new Action(app.Shutdown));
                });
                Util.Start("Ajustes", ThreadPriority.BelowNormal, delegate { WatchSettings(server); });
                server.Apply();
                app.Run();
            }
            return 0;
        }

        static void WaitForEnd(string endEvent, int parent)
        {
            var handles = new System.Collections.Generic.List<WaitHandle>();
            handles.Add(EventWaitHandle.OpenExisting(endEvent, EventWaitHandleRights.Synchronize));
            IntPtr p = OpenProcess(0x00100000, false, parent);
            if (p != IntPtr.Zero) { var h = new ManualResetEvent(false); h.SafeWaitHandle = new SafeWaitHandle(p, true); handles.Add(h); } // si muere el servicio, el agente no se queda suelto
            WaitHandle.WaitAny(handles.ToArray());
        }

        // Los ajustes los cambia otra ventana, con permiso de administrador: aqui solo se vuelven a leer.
        static void WatchSettings(HostServer server)
        {
            string file = Path.Combine(server.Settings.Folder, "ajustes.json");
            DateTime last = File.GetLastWriteTimeUtc(file);
            while (true)
            {
                Thread.Sleep(700);
                DateTime now = File.GetLastWriteTimeUtc(file);
                if (now == last || !File.Exists(file)) continue;
                bool changed;
                try { changed = server.Settings.Reload(); }
                catch (IOException) { continue; } // justo lo estan guardando: se vuelve a mirar enseguida
                catch (ArgumentException e) { Log.Warn("Ajustes no válidos: " + e.Message); last = now; continue; }
                last = now;
                if (!changed) continue; // lo ha guardado este mismo proceso
                Log.Info("Ajustes cambiados");
                server.Apply();
                server.SettingsChanged();
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    }

    /// <summary>Extremo del agente: envia el estado en lineas JSON y atiende "renovar" y "desconectar".</summary>
    public sealed class AgentPipe : IDisposable
    {
        readonly HostServer server;
        readonly string name;
        readonly object gate = new object();
        int serial;
        volatile bool stopping;

        public static string NameFor(string name) { return name ?? "Puente-" + Process.GetCurrentProcess().SessionId; }

        public AgentPipe(HostServer server, string name)
        {
            this.server = server; this.name = NameFor(name);
            server.Changed += Pulse;
            Util.Start("Canalización", ThreadPriority.BelowNormal, Accept);
        }

        void Pulse() { lock (gate) { serial++; Monitor.PulseAll(gate); } }

        static PipeSecurity Security()
        {
            var s = new PipeSecurity();
            s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            using (WindowsIdentity me = WindowsIdentity.GetCurrent()) s.AddAccessRule(new PipeAccessRule(me.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
            return s;
        }

        void Accept()
        {
            while (!stopping)
            {
                NamedPipeServerStream p = null;
                try
                {
                    p = new NamedPipeServerStream(name, PipeDirection.InOut, 8, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, Security());
                    p.WaitForConnection();
                    int session;
                    // Solo la persona que esta delante de esta pantalla, no otro usuario del mismo equipo.
                    if (!GetNamedPipeClientSessionId(p.SafePipeHandle, out session) || session != Process.GetCurrentProcess().SessionId) { p.Dispose(); continue; }
                    NamedPipeServerStream c = p;
                    Util.Start("Canalización: envío", ThreadPriority.BelowNormal, delegate { Push(c); });
                    Util.Start("Canalización: órdenes", ThreadPriority.BelowNormal, delegate { Orders(c); });
                }
                catch (IOException e) { if (p != null) p.Dispose(); Log.Warn("Canalización: " + e.Message); Thread.Sleep(1000); }
                catch (UnauthorizedAccessException e) { Log.Warn("Canalización: " + e.Message); Thread.Sleep(5000); }
            }
        }

        void Push(NamedPipeServerStream p)
        {
            try
            {
                using (var w = new StreamWriter(p, new UTF8Encoding(false)))
                {
                    int sent = -1;
                    while (!stopping && p.IsConnected)
                    {
                        lock (gate) { if (sent == serial) Monitor.Wait(gate, 2000); sent = serial; }
                        w.WriteLine(new JavaScriptSerializer().Serialize(AccessState.Of(server)));
                        w.Flush();
                    }
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        void Orders(NamedPipeServerStream p)
        {
            try
            {
                var r = new StreamReader(p, Encoding.UTF8);
                string line;
                while ((line = r.ReadLine()) != null)
                {
                    if (line == "renovar") server.Renew();
                    else if (line == "desconectar") server.Disconnect();
                    else if (line == "entrar") { TailscaleNode t = server.Tail; if (t != null) t.Login(); }
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            p.Dispose();
        }

        public void Dispose()
        {
            stopping = true; server.Changed -= Pulse; Pulse();
            try { using (var c = new NamedPipeClientStream(".", name, PipeDirection.InOut)) c.Connect(50); } catch (Exception) { } // desbloquea la espera
        }

        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out int session);
    }

    /// <summary>Extremo de la ventana de Puente: sigue el estado del agente.</summary>
    public sealed class PipeAccess : IAccess
    {
        readonly string name;
        readonly object gate = new object();
        AccessState state = new AccessState();
        NamedPipeClientStream pipe;
        volatile bool stopping;

        public AccessState State { get { lock (gate) return state; } }
        public bool Service { get { return true; } }
        public event Action Changed;

        public PipeAccess(string name)
        {
            this.name = name;
            state.Enabled = true; state.Error = "Conectando con el servicio…";
            Util.Start("Servicio", ThreadPriority.BelowNormal, Run);
        }

        void Set(AccessState s) { lock (gate) state = s; s.UseTailscale(); Action h = Changed; if (h != null) h(); }

        void Run()
        {
            while (!stopping)
            {
                var p = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    p.Connect(1500);
                    lock (gate) pipe = p;
                    var r = new StreamReader(p, Encoding.UTF8);
                    string line, last = null;
                    while ((line = r.ReadLine()) != null) if (line != last) { last = line; Set(new JavaScriptSerializer().Deserialize<AccessState>(line)); }
                }
                catch (System.TimeoutException) { }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (ArgumentException) { }
                catch (ObjectDisposedException) { }
                lock (gate) pipe = null;
                p.Dispose();
                if (stopping) return;
                var s = new AccessState(); s.Enabled = true; s.Error = "El servicio de Puente no responde.";
                Set(s);
                Thread.Sleep(700);
            }
        }

        void Order(string text)
        {
            NamedPipeClientStream p; lock (gate) p = pipe;
            if (p == null) return;
            byte[] b = Encoding.UTF8.GetBytes(text + "\n");
            try { p.Write(b, 0, b.Length); p.Flush(); } catch (IOException) { } catch (ObjectDisposedException) { }
        }
        public void Renew() { Order("renovar"); }
        public void Disconnect() { Order("desconectar"); }
        public void TailLogin() { Order("entrar"); }
        public void Dispose() { stopping = true; NamedPipeClientStream p; lock (gate) p = pipe; if (p != null) p.Dispose(); }
    }
}
