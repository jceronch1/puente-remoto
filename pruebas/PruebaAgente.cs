// Proceso que atiende las conexiones en nombre del servicio, probado sin instalar nada ni ser administrador:
// se ejecuta igual que lo haria el servicio, pero con la cuenta de este usuario, en una carpeta temporal y en un
// escritorio aparte. Lo que exige ser el sistema (pantalla de inicio, archivos en nombre del usuario) no se prueba aqui.
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using Puente.App;
using Puente.Host;
using Puente.Net;
using Puente.Service;

namespace Puente.Pruebas
{
    static class PruebaAgente
    {
        static void Check(string n, bool ok) { PruebaRed.Check(n, ok); }
        static bool Until(int ms, Func<bool> f) { return PruebaSesion.Until(ms, f); }

        /// <summary>Lo que haria "Puente.exe --agente".</summary>
        public static int Child(string[] a)
        {
            PruebaSesion.Prepare(); PruebaTailscale.Prepare();
            int code = -1;
            var t = new Thread(delegate() { code = Agent.Run(a[0], true, a[1], a[2], int.Parse(a[3])); });
            t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join();
            PruebaSesion.CleanUp();
            return code;
        }

        public static Process Launch(string arguments)
        {
            var i = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, arguments); i.UseShellExecute = false;
            return Process.Start(i);
        }

        public static void Change(string folder, Action<Settings> f)
        {
            Settings s = Settings.Load(folder, true); f(s); s.KeepIdentity(); s.Save();
        }

        public static int Inside()
        {
            PruebaSesion.Prepare();
            string folder = Path.Combine(PruebaSesion.Folder, "servicio"), pipe = "PuentePrueba-" + Guid.NewGuid().ToString("N"), end = @"Local\" + pipe;
            Change(folder, s => { s.Discoverable = false; s.AllowAudio = false; s.Port = FreePort(); });
            using (var stop = new EventWaitHandle(false, EventResetMode.ManualReset, end))
            using (var secure = new EventWaitHandle(false, EventResetMode.AutoReset, SecureAttention.SignalName(end)))
            using (Process p = Launch("agente hijo \"" + folder + "\" " + pipe + " " + end + " " + Process.GetCurrentProcess().Id))
            using (var access = new PipeAccess(pipe))
            {
                Console.WriteLine("Agente y ventana");
                Check("la ventana recibe su estado", Until(10000, () => access.State.Error == "" && access.State.Port > 0 && access.State.Password != ""));
                string old = access.State.Password;
                access.Renew();
                Check("cambia la contraseña desde la ventana", Until(3000, () => access.State.Password != old));
                string at = "127.0.0.1:" + access.State.Port;
                using (var v = new PruebaSesion.View(at, access.State.Password, null))
                {
                    Check("acepta una conexión y se ve la imagen", v.WaitActive(8000) && Until(5000, () => v.Count > 0));
                    Check("la ventana sabe quién está conectado", Until(3000, () => access.State.InSession && access.State.Viewer == Environment.MachineName));
                    Check("el visor sabe que hay servicio y quién usa el equipo", v.Client.Host.Service && v.Client.Host.User == Environment.UserName);
                    secure.Reset(); v.Client.Command(HostCommand.CtrlAltDel);
                    Check("Ctrl+Alt+Supr llega al servicio", secure.WaitOne(3000));
                    string error = "";
                    try { v.Client.Files.List(""); } catch (IOException e) { error = e.Message; }
                    Check("los archivos se abren en nombre del usuario, nunca con la cuenta del servicio: " + error, error.StartsWith("Nadie ha iniciado"));

                    Change(folder, s => s.AllowControl = false);
                    Check("los ajustes nuevos se aplican sin reiniciar", Until(4000, () => !v.Client.CanControl) && v.Active);
                    Change(folder, s => s.AllowControl = true);
                    Until(4000, () => v.Client.CanControl);
                    access.Disconnect();
                    Check("desconecta desde la ventana", v.WaitEnd(4000) && v.Client.Detail.StartsWith("Han terminado"));
                }
                Change(folder, s => s.AccessEnabled = false);
                Check("se puede cerrar el acceso", Until(4000, () => !access.State.Enabled));
                using (var v = new PruebaSesion.View(at, "x", null)) Check("y entonces no contesta", v.WaitEnd(12000) && v.Client.Detail.StartsWith("El equipo responde"));

                // Al instalar el servicio, el Puente del usuario aun ocupa el puerto unos segundos.
                var busy = new TcpListener(IPAddress.Loopback, 0); busy.ExclusiveAddressUse = true; busy.Start();
                int port = ((IPEndPoint)busy.LocalEndpoint).Port;
                Change(folder, s => { s.AccessEnabled = true; s.Port = port; });
                Check("puerto ocupado: lo dice", Until(4000, () => access.State.Enabled && access.State.Error != ""));
                Console.WriteLine("  «" + access.State.Error + "»");
                busy.Stop();
                Check("y lo abre solo cuando queda libre", Until(8000, () => access.State.Error == "" && access.State.Port == port));

                stop.Set();
                Check("termina cuando el servicio lo pide", p.WaitForExit(6000) && p.ExitCode == 0);
                Check("la ventana avisa de que el servicio no responde", Until(5000, () => access.State.Error.Contains("no responde")));
            }

            Console.WriteLine("Si el servicio muere");
            string end2 = end + "-2";
            using (new EventWaitHandle(false, EventResetMode.ManualReset, end2))
            using (Process fake = Launch("agente espera"))
            using (Process p = Launch("agente hijo \"" + folder + "\" " + pipe + "-2 " + end2 + " " + fake.Id))
            using (var access = new PipeAccess(pipe + "-2"))
            {
                Until(10000, () => access.State.Port > 0 && access.State.Error == "");
                fake.Kill();
                Check("el agente no se queda suelto", p.WaitForExit(6000));
            }

            Console.WriteLine("Permisos y consultas");
            Check("otro usuario de esta pantalla puede hablar con él, pero no hacerse pasar por él", InteractivePipe());
            Check("no hay servicio instalado en este equipo", !Installer.Installed);
            if (!Installer.IsAdmin) Check("instalar sin ser administrador se rechaza sin tocar nada", Installer.Install(null) == 10 && !Installer.Installed && !Directory.Exists(Installer.ProgramFolder));
            // La regla solo se prepara: aplicarla cambiaria el equipo y necesita permiso de administrador.
            object rule = Firewall.NewRule(@"C:\Prueba\Puente.exe", 3);
            Func<string, object> has = n => rule.GetType().InvokeMember(n, BindingFlags.GetProperty, null, rule, null);
            Check("prepara bien la regla del cortafuegos", (string)has("ApplicationName") == @"C:\Prueba\Puente.exe" && (int)has("Direction") == 1 && (int)has("Action") == 1 && (int)has("Profiles") == 3 && (bool)has("Enabled"));
            FirewallState f = Firewall.Check(Assembly.GetExecutingAssembly().Location);
            Console.WriteLine("  cortafuegos para este programa: " + f);
            Check("consulta el cortafuegos", f != FirewallState.Unknown);
            Check("usuario de la pantalla", UserContext.Name() == Environment.UserName);
            PruebaSesion.CleanUp();
            return PruebaRed.Finish();
        }

        public static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); int p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

        // El permiso que tienen las ventanas de los usuarios sobre la canalizacion del servicio.
        static bool InteractivePipe()
        {
            string name = "PuentePrueba-" + Guid.NewGuid().ToString("N");
            var acl = new PipeSecurity();
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
            using (var s = new NamedPipeServerStream(name, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 256, 256, acl))
            {
                IAsyncResult w = s.BeginWaitForConnection(null, null);
                using (var c = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))
                {
                    try { c.Connect(2000); } catch (UnauthorizedAccessException) { return false; }
                    s.EndWaitForConnection(w);
                    c.WriteByte(65); c.Flush();
                    if (s.ReadByte() != 65) return false;
                }
                try { using (new NamedPipeServerStream(name, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, acl)) return false; }
                catch (UnauthorizedAccessException) { return true; }
            }
        }
    }
}
