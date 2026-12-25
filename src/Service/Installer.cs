// Lo que Puente cambia en Windows, siempre a peticion del usuario: regla del cortafuegos, arranque con la sesion y servicio.
using System;
using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;
using Puente.App;
using Puente.Net;

namespace Puente.Service
{
    public enum FirewallState { Unknown, Allowed, Missing, Blocked }

    /// <summary>Cortafuegos de Windows, a traves de su interfaz COM.</summary>
    public static class Firewall
    {
        const string RuleName = "Puente (escritorio remoto)";

        static object Get(object o, string name, params object[] args) { return o.GetType().InvokeMember(name, BindingFlags.GetProperty, null, o, args); }
        static void Set(object o, string name, object value) { o.GetType().InvokeMember(name, BindingFlags.SetProperty, null, o, new[] { value }); }
        static object Policy() { return Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", true)); }

        static bool IsFor(object rule, string exe)
        {
            var app = Get(rule, "ApplicationName") as string;
            return app != null && string.Equals(Environment.ExpandEnvironmentVariables(app), exe, StringComparison.OrdinalIgnoreCase) && (int)Get(rule, "Direction") == 1;
        }

        /// <summary>Dice si las conexiones entrantes llegan a este programa. No cambia nada ni necesita permisos.</summary>
        public static FirewallState Check(string exe)
        {
            try
            {
                object policy = Policy();
                int current = (int)Get(policy, "CurrentProfileTypes");
                bool filtering = false;
                foreach (int p in new[] { 1, 2, 4 }) if ((current & p) != 0 && (bool)Get(policy, "FirewallEnabled", p) && (int)Get(policy, "DefaultInboundAction", p) == 0) filtering = true;
                if (!filtering) return FirewallState.Allowed;
                bool allow = false, block = false;
                foreach (object r in (IEnumerable)Get(policy, "Rules"))
                {
                    if (!IsFor(r, exe) || !(bool)Get(r, "Enabled") || ((int)Get(r, "Profiles") & current) == 0 || (int)Get(r, "Protocol") == 17) continue;
                    if ((int)Get(r, "Action") == 1) allow = true; else block = true;
                }
                return block ? FirewallState.Blocked : allow ? FirewallState.Allowed : FirewallState.Missing;
            }
            catch (Exception e) { Log.Warn("No se puede consultar el cortafuegos: " + e.Message); return FirewallState.Unknown; }
        }

        /// <summary>Permite las conexiones entrantes a este programa en el tipo de red actual. Necesita administrador.</summary>
        public static void Allow(string exe)
        {
            object policy = Policy();
            object rules = Get(policy, "Rules");
            object mine = null;
            foreach (object r in (IEnumerable)rules)
            {
                if (!IsFor(r, exe)) continue;
                if ((string)Get(r, "Name") == RuleName) mine = r;
                else if ((int)Get(r, "Action") == 0) Set(r, "Enabled", false); // la crea Windows si se pulso Cancelar en su aviso
            }
            int profiles = 1 | 2 | (int)Get(policy, "CurrentProfileTypes");
            if (mine != null) { Set(mine, "Profiles", profiles); Set(mine, "Enabled", true); return; }
            rules.GetType().InvokeMember("Add", BindingFlags.InvokeMethod, null, rules, new[] { NewRule(exe, profiles) });
        }

        /// <summary>Prepara la regla, sin aplicarla.</summary>
        internal static object NewRule(string exe, int profiles)
        {
            object n = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule", true));
            Set(n, "Name", RuleName); Set(n, "Description", "Permite conectarse a este equipo con Puente."); Set(n, "ApplicationName", exe);
            Set(n, "Direction", 1); Set(n, "Action", 1); Set(n, "Profiles", profiles); Set(n, "Enabled", true);
            return n;
        }

        public static void Remove(string exe)
        {
            object rules = Get(Policy(), "Rules");
            bool any = false;
            foreach (object r in (IEnumerable)rules) if (IsFor(r, exe) && (string)Get(r, "Name") == RuleName) any = true;
            if (any) rules.GetType().InvokeMember("Remove", BindingFlags.InvokeMethod, null, rules, new object[] { RuleName });
        }
    }

    /// <summary>Abrir Puente al iniciar sesion este usuario.</summary>
    public static class Autostart
    {
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Value = "Puente";
        public static bool Enabled
        {
            get { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Key)) return k != null && k.GetValue(Value) != null; }
            set
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Key))
                    if (value) k.SetValue(Value, "\"" + Assembly.GetExecutingAssembly().Location + "\" --segundo-plano"); else k.DeleteValue(Value, false);
            }
        }
    }

    /// <summary>Instalacion del servicio. Las operaciones que cambian algo se ejecutan en otro proceso, con permiso de administrador.</summary>
    public static class Installer
    {
        public const string ServiceName = "Puente";
        const int NotAdmin = 10, CannotCopy = 11, CannotCreate = 12, CannotStart = 13, Failed = 14;

        public static string ProgramFolder { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Puente"); } }
        public static string DataFolder { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Puente"); } }
        public static string InstalledExe { get { return Path.Combine(ProgramFolder, "Puente.exe"); } }

        public static bool Installed
        {
            get { using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + ServiceName)) return k != null && k.GetValue("ImagePath") != null; }
        }

        static string Self { get { return Assembly.GetExecutingAssembly().Location; } }
        static bool Same(string a, string b) { return Util.Equal(File.ReadAllBytes(a), File.ReadAllBytes(b)); }

        /// <summary>El servicio instalado es de otra version.</summary>
        public static bool Outdated
        {
            get
            {
                try
                {
                    return Installed && File.Exists(InstalledExe) && !string.Equals(Self, InstalledExe, StringComparison.OrdinalIgnoreCase)
                        && !Same(Self, InstalledExe);
                }
                catch (IOException) { return false; }
                catch (UnauthorizedAccessException) { return false; }
            }
        }

        public static bool IsAdmin { get { using (WindowsIdentity i = WindowsIdentity.GetCurrent()) return new WindowsPrincipal(i).IsInRole(WindowsBuiltInRole.Administrator); } }

        public static string Explain(int code)
        {
            switch (code)
            {
                case NotAdmin: return "Hace falta permiso de administrador.";
                case CannotCopy: return "No se ha podido copiar el programa a " + ProgramFolder + ".";
                case CannotCreate: return "Windows no ha dejado crear el servicio.";
                case CannotStart: return "El servicio se ha instalado, pero no arranca. Mira el registro en " + DataFolder + ".";
                default: return "No se ha podido completar (código " + code + ").";
            }
        }

        /// <summary>Repite este programa como administrador y espera a que acabe. -1 si el usuario no lo autoriza.</summary>
        public static int RunElevated(string arguments)
        {
            var i = new ProcessStartInfo(Self, arguments); i.Verb = "runas"; i.UseShellExecute = true;
            try { using (Process p = Process.Start(i)) { p.WaitForExit(); return p.ExitCode; } }
            catch (Win32Exception e) { if (e.NativeErrorCode != 1223) Log.Error("Administrador", e); return -1; }
        }

        static int Sc(string arguments)
        {
            var i = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"), arguments); i.UseShellExecute = false; i.CreateNoWindow = true;
            using (Process p = Process.Start(i)) { p.WaitForExit(); return p.ExitCode; }
        }

        // ------------------------------------------------------------ con permiso de administrador

        // La version 1.1 traia aparte la parte de Tailscale. Ya no hace falta.
        static string Helper { get { return Path.Combine(ProgramFolder, "PuenteRed.exe"); } }

        public static int Install(string userFolder)
        {
            if (!IsAdmin) return NotAdmin;
            try
            {
                Stop();
                // En Archivos de programa, donde un usuario normal no puede sustituirlo: se ejecuta con la cuenta del sistema.
                try { Directory.CreateDirectory(ProgramFolder); if (!string.Equals(Self, InstalledExe, StringComparison.OrdinalIgnoreCase)) { File.Copy(Self, InstalledExe, true); File.Delete(Helper); } }
                catch (IOException e) { Log.Error("Copia", e); return CannotCopy; }
                SecureDataFolder();
                CopySettings(userFolder);
                if (!Installed)
                {
                    if (Sc("create " + ServiceName + " binPath= \"\\\"" + InstalledExe + "\\\" --servicio\" start= auto DisplayName= \"Puente (escritorio remoto)\"") != 0) return CannotCreate;
                    Sc("description " + ServiceName + " \"Permite entrar en este equipo con Puente aunque nadie haya iniciado sesión.\"");
                    Sc("failure " + ServiceName + " reset= 86400 actions= restart/2000/restart/5000/restart/30000");
                }
                Firewall.Allow(InstalledExe);
                using (var s = new ServiceController(ServiceName))
                {
                    try { s.Start(); s.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20)); }
                    catch (InvalidOperationException e) { Log.Error("Arranque del servicio", e); return CannotStart; }
                    catch (System.ServiceProcess.TimeoutException e) { Log.Error("Arranque del servicio", e); return CannotStart; }
                }
                return 0;
            }
            catch (Exception e) { Log.Error("Instalación", e); return Failed; }
        }

        public static int Uninstall()
        {
            if (!IsAdmin) return NotAdmin;
            try
            {
                Stop();
                if (Installed && Sc("delete " + ServiceName) != 0) return CannotCreate;
                Firewall.Remove(InstalledExe);
                if (Directory.Exists(DataFolder)) Directory.Delete(DataFolder, true);
                if (!string.Equals(Self, InstalledExe, StringComparison.OrdinalIgnoreCase) && Directory.Exists(ProgramFolder))
                {
                    File.Delete(InstalledExe); File.Delete(Helper);
                    if (Directory.GetFileSystemEntries(ProgramFolder).Length == 0) Directory.Delete(ProgramFolder);
                }
                return 0;
            }
            catch (Exception e) { Log.Error("Desinstalación", e); return Failed; }
        }

        static void Stop()
        {
            if (!Installed) return;
            using (var s = new ServiceController(ServiceName))
            {
                if (s.Status == ServiceControllerStatus.Stopped) return;
                try { s.Stop(); s.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20)); } catch (InvalidOperationException) { }
            }
            // Los programas tardan un poco en cerrarse del todo y dejar libres sus archivos.
            double limit = Clock.Ms + 8000;
            foreach (string f in new[] { InstalledExe, Helper })
                while (File.Exists(f) && Clock.Ms < limit)
                    try { new FileStream(f, FileMode.Open, FileAccess.Write, FileShare.None).Dispose(); break; }
                    catch (IOException) { System.Threading.Thread.Sleep(100); }
                    catch (UnauthorizedAccessException) { System.Threading.Thread.Sleep(100); }
        }

        // Aqui van las contrasenas (cifradas) del servicio: solo el sistema y los administradores pueden leerlas.
        static void SecureDataFolder()
        {
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null); var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.SetOwner(admins);
            foreach (SecurityIdentifier who in new[] { system, admins })
                acl.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            var d = new DirectoryInfo(DataFolder);
            if (d.Exists)
            {
                // Cualquier usuario puede crear carpetas en ProgramData: si esta no la hizo un administrador, no se aprovecha.
                IdentityReference owner = d.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
                if ((d.Attributes & FileAttributes.ReparsePoint) != 0 || (!owner.Equals(system) && !owner.Equals(admins))) d.MoveTo(DataFolder + ".anterior-" + DateTime.Now.ToString("yyyyMMddHHmmss"));
                else { d.SetAccessControl(acl); return; }
            }
            Directory.CreateDirectory(DataFolder, acl);
        }

        // El servicio empieza con los ajustes de acceso que ya tenia quien lo instala.
        static void CopySettings(string userFolder)
        {
            if (File.Exists(Path.Combine(DataFolder, "ajustes.json"))) return;
            if (userFolder == null || !File.Exists(Path.Combine(userFolder, "ajustes.json"))) return;
            MoveSettings(Settings.Load(userFolder, false), DataFolder, true);
            TailscaleNode.CopyIdentity(Settings.Load(userFolder, false), Settings.Load(DataFolder, true));
            // Si este equipo es el servidor, los demas conservan el numero que ya tenian en el.
            string numbers = Path.Combine(userFolder, @"rele\rele-numeros.json"), to = Path.Combine(DataFolder, @"rele\rele-numeros.json");
            if (File.Exists(numbers)) { Directory.CreateDirectory(Path.GetDirectoryName(to)); File.Copy(numbers, to, true); }
        }

        /// <summary>Guarda los ajustes en otra carpeta, con los secretos cifrados para quien los va a leer alli.</summary>
        internal static void MoveSettings(Settings s, string folder, bool machine)
        {
            byte[] relay = s.Unprotect(s.RelayKey), server = s.Unprotect(s.ServerKey), device = s.Unprotect(s.DeviceKey);
            s.Folder = folder; s.MachineScope = machine; s.AccessEnabled = true;
            s.RelayKey = s.Protect(relay); s.ServerKey = s.Protect(server); s.DeviceKey = s.Protect(device);
            s.Save();
        }
    }
}
