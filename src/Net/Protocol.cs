// Mensajes que viajan dentro del canal cifrado. Los dos extremos deben tener la misma version (Handshake.Version).
using System;
using System.Collections.Generic;

namespace Puente.Net
{
    public static class Msg
    {
        // Equipo controlado -> visor
        public const byte Welcome = 1;      // HostInfo
        public const byte Display = 2;      // epoca, monitor, ancho, alto, codec, ancho y alto del flujo
        public const byte Video = 3;        // epoca, serie, clave, momento de captura, mascara, datos
        public const byte Exact = 4;        // epoca, serie, momento de captura (0 = solo mejora), baldosas sin perdida
        public const byte CursorShape = 5;  // forma del puntero
        public const byte CursorMove = 6;   // visible, x, y
        public const byte Status = 7;       // HostStatus, texto
        public const byte Bye = 8;          // ByeReason, texto
        public const byte Pong = 9;         // reloj del visor, reloj del equipo
        public const byte Audio = 10;       // formato, datos
        public const byte Monitors = 11;    // lista de pantallas

        // Visor -> equipo controlado
        // Nombre del visor, lo que quiere (1 H.264, 2 HEVC, 4 solo archivos), opciones y, si solo quiere archivos, 8 bytes que
        // identifican su ventana. Un equipo con una version sin sesiones de archivos los ignora, y envia tambien la imagen.
        public const byte Start = 64;
        public const byte Ack = 65;         // serie, tiempo de proceso
        public const byte NeedKey = 66;
        public const byte Options = 67;     // ViewOptions
        public const byte MouseMove = 68;   // x, y en pixeles de la pantalla vista
        public const byte MouseButton = 69; // boton, pulsado, x, y
        public const byte Wheel = 70;       // vertical, horizontal
        public const byte Key = 71;         // vk, scan, indicadores, bloqueos
        public const byte Text = 72;        // caracteres sueltos (teclados de idiomas distintos)
        public const byte ReleaseKeys = 73;
        public const byte Command = 74;     // HostCommand
        public const byte Ping = 75;        // reloj del visor, ultimo retardo medido (-1 si no hay)

        // En los dos sentidos
        public const byte Clipboard = 100;
        public const byte FileRequest = 110, FileReply = 111, FileData = 112;
    }

    public enum HostStatus : byte { Normal = 0, AwaitingApproval = 1, SecureDesktop = 2, NoScreen = 3, ControlDenied = 4, /* no consigue enviar la pantalla; el texto dice por que */ Trouble = 5 }

    public enum ByeReason : byte { Closed = 0, Replaced = 1, Rejected = 2, ShuttingDown = 3, Error = 4, NoFiles = 5 }

    public enum HostCommand : byte { CtrlAltDel = 1, Lock = 2, TaskManager = 3 }

    public enum QualityMode : byte { Auto = 0, Best = 1, Light = 2 }

    /// <summary>Lo que pide el visor. Se puede cambiar durante la sesion.</summary>
    public sealed class ViewOptions
    {
        public int Monitor;
        public int Fps = 60;
        public QualityMode Quality = QualityMode.Auto;
        public bool Audio = true;
        public bool Clipboard = true;

        public ViewOptions Copy() { return (ViewOptions)MemberwiseClone(); }

        public void Write(Packet p) { p.U8(Monitor).U8(Fps).U8((int)Quality).Bool(Audio).Bool(Clipboard); }
        public static ViewOptions Read(Reader r)
        {
            var o = new ViewOptions();
            o.Monitor = r.U8(); o.Fps = Util.Clamp(r.U8(), 5, 144); o.Quality = (QualityMode)Util.Clamp(r.U8(), 0, 2);
            o.Audio = r.Bool(); o.Clipboard = r.Bool();
            return o;
        }
    }

    [Flags]
    public enum Allow { None = 0, Control = 1, Clipboard = 2, Files = 4, Audio = 8, All = 15 }

    /// <summary>Datos del equipo controlado que recibe el visor al entrar.</summary>
    public sealed class HostInfo
    {
        public string Computer = "", User = "", System = "";
        public int KeyboardLayout;
        public Allow Permissions;
        /// <summary>El programa funciona como servicio: puede mostrar la pantalla de inicio y los avisos UAC.</summary>
        public bool Service;
        /// <summary>Direcciones fisicas, para poder encenderlo por red mas adelante.</summary>
        public List<byte[]> Macs = new List<byte[]>();
        /// <summary>Todas las maneras de llegar a el, para que el visor las recuerde: en su red, desde Internet y su numero.</summary>
        public List<string> Addresses = new List<string>();

        public void Write(Packet p)
        {
            p.Str(Computer).Str(User).Str(System).I32(KeyboardLayout).I32((int)Permissions).Bool(Service).U8(Macs.Count);
            foreach (byte[] m in Macs) p.Raw(m, 0, 6);
            p.U8(Addresses.Count);
            foreach (string a in Addresses) p.Str(a);
        }
        public static HostInfo Read(Reader r)
        {
            var h = new HostInfo();
            h.Computer = r.Str(256); h.User = r.Str(256); h.System = r.Str(256);
            h.KeyboardLayout = r.I32(); h.Permissions = (Allow)r.I32(); h.Service = r.Bool();
            for (int n = Math.Min(r.U8(), 16); n > 0; n--) h.Macs.Add(r.Raw(6));
            for (int n = Math.Min(r.U8(), 8); n > 0; n--) h.Addresses.Add(r.Str(256));
            return h;
        }
    }

    public sealed class ScreenInfo
    {
        public int Width, Height;
        public bool Primary;
        public static void WriteList(Packet p, IList<ScreenInfo> list, int current)
        {
            p.U8(current).U8(list.Count);
            foreach (ScreenInfo s in list) p.U16(s.Width).U16(s.Height).Bool(s.Primary);
        }
        public static List<ScreenInfo> ReadList(Reader r, out int current)
        {
            current = r.U8();
            var list = new List<ScreenInfo>();
            for (int n = r.U8(); n > 0; n--) { var s = new ScreenInfo(); s.Width = r.U16(); s.Height = r.U16(); s.Primary = r.Bool(); list.Add(s); }
            return list;
        }
    }
}
