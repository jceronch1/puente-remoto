// Portapapeles. Se ejecuta en una estacion de ventanas propia: su portapapeles no es el del usuario, que queda intacto.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Puente.Native;
using Puente.Net;
using Puente.Shared;

namespace Puente.Pruebas
{
    static class PruebaPortapapeles
    {
        static void Check(string n, bool ok) { PruebaRed.Check(n, ok); }

        // ------------------------------------------------------------ lanzamiento aislado

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFO
        {
            public int Size; public string Reserved, Desktop, Title;
            public int X, Y, W, H, CharsX, CharsY, Fill, Flags; public short Show, R2; public IntPtr R3, In, Out, Err;
        }
        [StructLayout(LayoutKind.Sequential)] struct PROCESS_INFORMATION { public IntPtr Process, Thread; public int Pid, Tid; }
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateWindowStation(string name, int flags, int access, IntPtr sec);
        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr GetProcessWindowStation();
        [DllImport("user32.dll", SetLastError = true)] static extern bool SetProcessWindowStation(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateDesktop(string name, IntPtr dev, IntPtr mode, int flags, int access, IntPtr sec);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool GetUserObjectInformation(IntPtr h, int index, StringBuilder info, int size, out int needed);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CreateProcess(string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, int flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
        [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int n);
        [DllImport("kernel32.dll")] static extern bool SetHandleInformation(IntPtr h, int mask, int flags);
        [DllImport("kernel32.dll")] static extern int WaitForSingleObject(IntPtr h, int ms);
        [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr h, out int code);
        [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr h, int code);

        static string NameOf(IntPtr h) { var sb = new StringBuilder(256); int n; return GetUserObjectInformation(h, 2, sb, 512, out n) ? sb.ToString() : ""; }

        public static int Launch()
        {
            IntPtr mine = GetProcessWindowStation(), own = CreateWindowStation(null, 0, 0x37F, IntPtr.Zero);
            if (own == IntPtr.Zero) { Console.WriteLine("No se puede crear la estación de ventanas aislada (" + Marshal.GetLastWin32Error() + "): prueba no realizada"); return 2; }
            string name = NameOf(own);
            SetProcessWindowStation(own);
            IntPtr desk = CreateDesktop("Prueba", IntPtr.Zero, IntPtr.Zero, 0, 0x1FF, IntPtr.Zero);
            SetProcessWindowStation(mine);
            if (desk == IntPtr.Zero || name == NameOf(mine)) { Console.WriteLine("Sin aislamiento: prueba no realizada"); return 2; }
            return Start(name + "\\Prueba", "portapapeles dentro", 40000);
        }

        /// <summary>Repite este programa en un escritorio aparte de la misma sesion: sus ventanas no se ven ni quitan el foco.</summary>
        public static int LaunchHidden(string arguments, int timeoutMs)
        {
            string name = "PuentePruebas-" + System.Diagnostics.Process.GetCurrentProcess().Id;
            IntPtr desk = CreateDesktop(name, IntPtr.Zero, IntPtr.Zero, 0, 0x1FF, IntPtr.Zero);
            if (desk == IntPtr.Zero) { Console.WriteLine("No se puede crear el escritorio aparte (" + Marshal.GetLastWin32Error() + "): prueba no realizada"); return 2; }
            return Start("winsta0\\" + name, arguments, timeoutMs);
        }

        static int Start(string desktop, string arguments, int timeoutMs)
        {
            var si = new STARTUPINFO(); si.Size = Marshal.SizeOf(typeof(STARTUPINFO));
            si.Desktop = desktop; si.Flags = 0x100; si.In = GetStdHandle(-10); si.Out = GetStdHandle(-11); si.Err = GetStdHandle(-12);
            SetHandleInformation(si.Out, 1, 1); SetHandleInformation(si.Err, 1, 1);
            PROCESS_INFORMATION pi;
            var cmd = new StringBuilder("\"" + System.Reflection.Assembly.GetExecutingAssembly().Location + "\" " + arguments);
            if (!CreateProcess(null, cmd, IntPtr.Zero, IntPtr.Zero, true, 0, IntPtr.Zero, null, ref si, out pi)) { Console.WriteLine("No arranca: " + Marshal.GetLastWin32Error()); return 2; }
            if (WaitForSingleObject(pi.Process, timeoutMs) != 0) { TerminateProcess(pi.Process, 9); Console.WriteLine("NO TERMINA"); }
            int code; GetExitCodeProcess(pi.Process, out code);
            return code;
        }

        // ------------------------------------------------------------ dentro

        static byte[] Utf16(string s) { return Encoding.Unicode.GetBytes(s); }

        static Dictionary<int, byte[]> Decode(Packet p)
        {
            Reader r = p.Read(); var d = new Dictionary<int, byte[]>();
            for (int n = r.U8(); n > 0; n--)
            {
                int kind = r.U8(), size = r.I32(); byte[] z = r.Blob(100 << 20); var o = new MemoryStream();
                using (var s = new DeflateStream(new MemoryStream(z), CompressionMode.Decompress)) s.CopyTo(o);
                if (o.Length != size) throw new InvalidDataException();
                d[kind] = o.ToArray();
            }
            return d;
        }
        static Packet Encode(params object[] pairs)
        {
            Packet p = Packet.Create(Msg.Clipboard); p.U8(pairs.Length / 2);
            for (int i = 0; i < pairs.Length; i += 2)
            {
                var o = new MemoryStream(); var data = (byte[])pairs[i + 1];
                using (var s = new DeflateStream(o, CompressionLevel.Fastest, true)) s.Write(data, 0, data.Length);
                p.U8((int)pairs[i]).I32(data.Length).Blob(o.ToArray());
            }
            return p;
        }

        // Hace de "programa" que copia y pega.
        static void Copy(params object[] pairs)
        {
            for (int i = 0; i < 50 && !Win32.OpenClipboard(IntPtr.Zero); i++) Thread.Sleep(10);
            Win32.EmptyClipboard();
            for (int i = 0; i < pairs.Length; i += 2)
            {
                var d = (byte[])pairs[i + 1];
                IntPtr h = Win32.GlobalAlloc(0x42, (IntPtr)(d.Length + 2)), p = Win32.GlobalLock(h);
                Marshal.Copy(d, 0, p, d.Length); Win32.GlobalUnlock(h);
                Win32.SetClipboardData((int)pairs[i], h);
            }
            Win32.CloseClipboard();
        }
        static byte[] Paste(int format)
        {
            for (int i = 0; i < 50 && !Win32.OpenClipboard(IntPtr.Zero); i++) Thread.Sleep(10);
            try
            {
                IntPtr h = Win32.GetClipboardData(format);
                if (h == IntPtr.Zero) return null;
                var d = new byte[(long)Win32.GlobalSize(h)]; IntPtr p = Win32.GlobalLock(h);
                Marshal.Copy(p, d, 0, d.Length); Win32.GlobalUnlock(h);
                return d;
            }
            finally { Win32.CloseClipboard(); }
        }
        static string Text() { byte[] d = Paste(13); if (d == null) return null; string s = Encoding.Unicode.GetString(d); int z = s.IndexOf('\0'); return z < 0 ? s : s.Substring(0, z); }

        static byte[] Image(int w, int h)
        {
            var d = new byte[40 + w * h * 4];
            BitConverter.GetBytes(40).CopyTo(d, 0); BitConverter.GetBytes(w).CopyTo(d, 4); BitConverter.GetBytes(h).CopyTo(d, 8);
            d[12] = 1; d[14] = 32; new Random(5).NextBytes(d.Skip(40).ToArray());
            for (int i = 40; i < d.Length; i++) d[i] = (byte)(i * 7);
            return d;
        }

        public static void Inside()
        {
            Socket a, b; PruebaRed.Pair(out a, out b);
            byte[] k1 = Crypto.Random(32), k2 = Crypto.Random(32);
            var got = new List<Dictionary<int, byte[]>>();
            ClipboardSync sync = null;
            var here = new Channel(a, k1, k2); var there = new Channel(b, k2, k1);
            here.Start("aqui", p => sync.Receive(p), w => { });
            there.Start("alli", p => { lock (got) got.Add(Decode(p)); }, w => { });
            Func<int> count = () => { lock (got) return got.Count; };

            Copy(13, Utf16("algo de antes"));
            sync = new ClipboardSync(here, false);
            Thread.Sleep(250);
            Check("el equipo controlado no manda lo que ya había", count() == 0);

            Copy(13, Utf16("Hola, ñandú €\r\nsegunda línea"));
            PruebaSesion.Until(2000, () => count() == 1);
            Check("texto copiado aquí llega allí", count() == 1 && Encoding.Unicode.GetString(got[0][1]) == "Hola, ñandú €\r\nsegunda línea");

            int html = Win32.RegisterClipboardFormat("HTML Format"), rtf = Win32.RegisterClipboardFormat("Rich Text Format");
            Copy(13, Utf16("negrita"), html, Encoding.UTF8.GetBytes("Version:0.9<b>negrita</b>"), rtf, Encoding.ASCII.GetBytes("{\\rtf1\\b negrita}"));
            PruebaSesion.Until(2000, () => count() == 2);
            Check("con su formato (HTML y RTF)", count() == 2 && got[1].Count == 3 && Encoding.UTF8.GetString(got[1][2]).Contains("<b>negrita</b>"));

            byte[] img = Image(300, 200);
            Copy(8, img);
            PruebaSesion.Until(2000, () => count() == 3);
            Check("imagen", count() == 3 && got[2].ContainsKey(4) && got[2][4].Take(img.Length).SequenceEqual(img));

            there.Send(Lane.Clipboard, Encode(1, Utf16("desde el otro PC"), 2, Encoding.UTF8.GetBytes("Version:0.9<i>x</i>")));
            PruebaSesion.Until(2000, () => Text() == "desde el otro PC");
            Check("texto copiado allí se pega aquí", Text() == "desde el otro PC" && Paste(html) != null);
            Thread.Sleep(300);
            Check("y no vuelve rebotado", count() == 3);

            there.Send(Lane.Clipboard, Encode(4, img));
            PruebaSesion.Until(2000, () => { byte[] d = Paste(8); return d != null && d.Length >= img.Length; });
            Check("imagen de allí se pega aquí", Paste(8).Take(img.Length).SequenceEqual(img));

            byte[] bad = Image(300, 200); BitConverter.GetBytes(60000).CopyTo(bad, 4);
            there.Send(Lane.Clipboard, Encode(4, bad)); Thread.Sleep(300);
            Check("imagen con medidas falsas: se descarta", Paste(8) == null);

            // Un programa que escribe tres veces seguidas cuenta como una copia.
            int before = count();
            for (int i = 0; i < 3; i++) { Copy(13, Utf16("ráfaga " + i)); Thread.Sleep(10); }
            PruebaSesion.Until(2000, () => count() > before); Thread.Sleep(250);
            Check("ráfaga de copias: solo llega la última", count() == before + 1 && Encoding.Unicode.GetString(got.Last()[1]) == "ráfaga 2");

            string big = new string('x', 3000000);
            Copy(13, Utf16(big)); PruebaSesion.Until(3000, () => count() == before + 2);
            Check("6 MB de texto", count() == before + 2 && got.Last()[1].Length == 6000000);
            sync.Dispose();

            var viewer = new ClipboardSync(here, true); sync = viewer;
            PruebaSesion.Until(2000, () => count() == before + 3);
            Check("el visor manda al empezar lo que tiene copiado", count() == before + 3);
            viewer.Dispose();
            Copy(13, Utf16("tras cerrar")); Thread.Sleep(250);
            Check("al cerrar deja de vigilar", count() == before + 3);
            here.Dispose(); there.Dispose();
        }
    }
}
