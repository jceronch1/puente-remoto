// Ajustes y lista de equipos, en archivos JSON dentro de la carpeta de datos del usuario.
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using Puente.Net;

namespace Puente.App
{
    /// <summary>Lo que se guarda entre sesiones. Ninguna contrasena se guarda en claro.</summary>
    public sealed class Settings
    {
        // Este equipo
        public bool AccessEnabled = true;
        public int Port = 21900;
        public string Salt = "";
        public string PermanentVerifier = "";
        public int Iterations = Srp.Iterations;
        public bool AllowControl = true, AllowClipboard = true, AllowFiles = true, AllowAudio = true;
        public bool AskFirst;
        public bool Discoverable = true;
        public string DeviceTag = "";

        public string DeviceId = "";      // su numero: 9 cifras, desde el primer arranque
        public string DeviceKey = "";     // demuestra ante el servidor que el numero es suyo; protegida con DPAPI

        // Por Internet: conexion directa buscandose en la red publica, Tailscale propio, puerto abierto en el router (UPnP) y
        // servidor (rele) donde se encuentran los equipos por su numero
        public bool InternetEnabled = true;
        public bool InternetChosen;       // alguien lo ha encendido o apagado: vale eso, y no lo que venga de fabrica
        public bool TailscaleEnabled;
        public bool OpenRouter;
        public bool RelayEnabled;         // dejar que encuentren a este equipo a traves del servidor
        public string RelayAddress = "";
        public string RelayKey = "";      // protegida con DPAPI
        public bool ServerEnabled;        // el servidor es este mismo equipo
        public int ServerPort = RelayWire.DefaultPort;
        public string ServerKey = "";     // protegida con DPAPI
        public string ServerName = "";    // su nombre o direccion desde Internet; vacio, la que diga el router

        // Visor
        public int Fps = 60;
        public int Quality;
        public bool Audio = true, Clipboard = true, FitToWindow = true;
        public int SystemKeysMode;        // Alt+Tab, tecla Windows...: 0 al otro equipo solo a pantalla completa, 1 siempre, 2 nunca
        public int KeyboardMode;          // 0 automatico, 1 por posicion, 2 por caracter

        // Programa
        public string Theme = "auto";
        public bool CloseToTray = true;
        public bool TrayHintShown;

        [ScriptIgnore] public string Folder;
        [ScriptIgnore] public bool MachineScope;

        public Allow Permissions
        {
            get { return (AllowControl ? Allow.Control : 0) | (AllowClipboard ? Allow.Clipboard : 0) | (AllowFiles ? Allow.Files : 0) | (AllowAudio ? Allow.Audio : 0); }
        }

        public static string DefaultFolder { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Puente"); } }

        public static Settings Load(string folder, bool machineScope)
        {
            var s = Json.Load<Settings>(Path.Combine(folder, "ajustes.json")) ?? new Settings();
            s.Folder = folder; s.MachineScope = machineScope;
            bool changed = false;
            if (s.Salt == "" || Convert.FromBase64String(s.Salt).Length < 16) { s.Salt = Convert.ToBase64String(Crypto.Random(16)); s.PermanentVerifier = ""; s.Iterations = Srp.Iterations; changed = true; }
            if (s.DeviceTag == "") { s.DeviceTag = Convert.ToBase64String(Crypto.Random(8)); changed = true; }
            if (!Target.IsId(s.DeviceId)) { s.DeviceId = Target.NewId(); changed = true; }
            if (s.Port < 1 || s.Port > 65535) { s.Port = 21900; changed = true; }
            if (s.ServerPort < 1 || s.ServerPort > 65535) { s.ServerPort = RelayWire.DefaultPort; changed = true; }
            // Hasta la 1.2 los numeros por Internet venian apagados. A quien no los uso nunca se le encienden; si hay algo recordado de
            // esa red es que se usaron, y que se apagaron a proposito.
            if (!s.InternetEnabled && !s.InternetChosen) { s.InternetChosen = File.Exists(Path.Combine(folder, Doorway.MemoryName)); s.InternetEnabled = !s.InternetChosen; changed = true; }
            if (changed) s.Save();
            return s;
        }

        public void Save() { Json.Save(Path.Combine(Folder, "ajustes.json"), this); }

        /// <summary>Vuelve a leer el archivo, que puede haber cambiado otro proceso. Falso si todo sigue igual.</summary>
        public bool Reload()
        {
            Settings s = new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(Path.Combine(Folder, "ajustes.json"), Encoding.UTF8));
            if (s == null || s.Salt == "") return false;
            bool changed = false;
            foreach (System.Reflection.FieldInfo f in typeof(Settings).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                if (f.IsDefined(typeof(ScriptIgnoreAttribute), false) || Equals(f.GetValue(s), f.GetValue(this))) continue;
                f.SetValue(this, f.GetValue(s)); changed = true;
            }
            return changed;
        }

        /// <summary>Antes de guardar desde otro proceso: conserva el numero y las claves que mantiene quien atiende las conexiones.</summary>
        public void KeepIdentity()
        {
            var now = Json.Load<Settings>(Path.Combine(Folder, "ajustes.json"));
            if (now == null) return;
            DeviceKey = now.DeviceKey; DeviceId = now.DeviceId;
            if (ServerKey == "") ServerKey = now.ServerKey;
        }

        /// <summary>Clave del servidor de este equipo. Se crea la primera vez; con renew, se cambia y los codigos ya dados dejan de valer.</summary>
        public string OwnKey(bool renew = false)
        {
            string key = renew ? "" : UnprotectText(ServerKey);
            if (key == "") { ServerKey = Protect(key = ServerCode.NewKey()); Save(); }
            return key;
        }

        /// <summary>Alguien enciende o apaga los numeros por Internet.</summary>
        public void ChooseInternet(bool on) { InternetEnabled = on; InternetChosen = true; }

        public void SetPermanentPassword(string password)
        {
            PermanentVerifier = string.IsNullOrEmpty(password) ? "" : Convert.ToBase64String(Srp.Verifier(Crypto.NormalizePermanent(password), Convert.FromBase64String(Salt), Iterations));
        }

        // ------------------------------------------------------------ secretos (DPAPI)

        public string Protect(string text) { return Protect(Encoding.UTF8.GetBytes(text)); }
        public string Protect(byte[] data)
        {
            return data.Length == 0 ? "" : Convert.ToBase64String(ProtectedData.Protect(data, null, MachineScope ? DataProtectionScope.LocalMachine : DataProtectionScope.CurrentUser));
        }
        public byte[] Unprotect(string value)
        {
            if (string.IsNullOrEmpty(value)) return new byte[0];
            try { return ProtectedData.Unprotect(Convert.FromBase64String(value), null, MachineScope ? DataProtectionScope.LocalMachine : DataProtectionScope.CurrentUser); }
            catch (CryptographicException) { return new byte[0]; } // copiado de otro usuario o equipo
            catch (FormatException) { return new byte[0]; }
        }
        public string UnprotectText(string value) { return Encoding.UTF8.GetString(Unprotect(value)); }
    }

    /// <summary>Un equipo guardado en la lista.</summary>
    public sealed class SavedHost
    {
        public string Name = "";
        public string Address = "";
        public string Password = "";      // protegida con DPAPI
        public string Tag = "";           // identifica el equipo aunque cambie de direccion
        public List<string> Macs = new List<string>();
        public List<string> Others = new List<string>(); // otras maneras de llegar a el: en su red, desde Internet y su numero
        public string LastUsed = "";
        public bool Pinned;

        /// <summary>Su numero, o "" si no se conoce.</summary>
        public string Number()
        {
            if (Target.IsId(Address)) return Address;
            return Others.Find(Target.IsId) ?? "";
        }
    }

    public sealed class AddressBook
    {
        public List<SavedHost> Hosts = new List<SavedHost>();
        string path;

        public static AddressBook Load(string folder)
        {
            string p = Path.Combine(folder, "equipos.json");
            var b = Json.Load<AddressBook>(p) ?? new AddressBook();
            b.path = p;
            if (b.Hosts == null) b.Hosts = new List<SavedHost>();
            b.Hosts.RemoveAll(h => h == null || string.IsNullOrEmpty(h.Address));
            foreach (SavedHost h in b.Hosts) { h.Macs = h.Macs ?? new List<string>(); h.Others = h.Others ?? new List<string>(); }
            return b;
        }
        public void Save() { Json.Save(path, this); }
        public SavedHost Find(string address) { return Hosts.Find(h => string.Equals(h.Address, address, StringComparison.OrdinalIgnoreCase)) ?? (Target.IsId(address) ? Hosts.Find(h => h.Number() == address) : null); }
    }

    static class Json
    {
        static readonly object gate = new object();

        public static T Load<T>(string path) where T : class
        {
            lock (gate)
            {
                foreach (string p in new[] { path, path + ".anterior" })
                {
                    try { if (File.Exists(p)) { var v = new JavaScriptSerializer().Deserialize<T>(File.ReadAllText(p, Encoding.UTF8)); if (v != null) return v; } }
                    catch (ArgumentException e) { Log.Warn("Archivo dañado " + p + ": " + e.Message); }
                    catch (InvalidOperationException e) { Log.Warn("Archivo dañado " + p + ": " + e.Message); }
                    catch (IOException e) { Log.Warn("No se puede leer " + p + ": " + e.Message); }
                }
                return null;
            }
        }

        /// <summary>Escribe en un archivo temporal y lo cambia de golpe: un corte de luz no deja nada a medias.</summary>
        public static void Save(string path, object value)
        {
            lock (gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, Pretty(new JavaScriptSerializer().Serialize(value)), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(tmp, path, path + ".anterior"); else File.Move(tmp, path);
            }
        }

        static string Pretty(string json)
        {
            var sb = new StringBuilder();
            int depth = 0; bool text = false;
            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];
                if (text) { sb.Append(c); if (c == '\\') sb.Append(json[++i]); else if (c == '"') text = false; continue; }
                if (c == '"') { text = true; sb.Append(c); }
                else if (c == '{' || c == '[')
                {
                    if (i + 1 < json.Length && (json[i + 1] == '}' || json[i + 1] == ']')) { sb.Append(c).Append(json[++i]); continue; }
                    sb.Append(c).Append("\r\n").Append(' ', ++depth * 2);
                }
                else if (c == '}' || c == ']') sb.Append("\r\n").Append(' ', --depth * 2).Append(c);
                else if (c == ',') sb.Append(c).Append("\r\n").Append(' ', depth * 2);
                else if (c == ':') sb.Append(": ");
                else sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
