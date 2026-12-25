// Portapapeles compartido: texto (con formato) e imagenes. Funciona igual en los dos extremos.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;
using Puente.Native;
using Puente.Net;

namespace Puente.Shared
{
    public sealed class ClipboardSync : IDisposable
    {
        const int WM_CLIPBOARDUPDATE = 0x031D, WM_TIMER = 0x0113, WM_APPLY = 0x8001, WM_QUIT = 0x0012, WM_PUSH = 0x8002;
        const int CF_DIB = 8, CF_UNICODETEXT = 13;
        const int MaxBytes = 64 << 20;
        const byte Text = 1, Html = 2, Rtf = 3, Dib = 4;

        static readonly int cfHtml = Win32.RegisterClipboardFormat("HTML Format"), cfRtf = Win32.RegisterClipboardFormat("Rich Text Format");
        static int classCounter;

        sealed class Item { public byte Kind; public byte[] Data; }

        readonly Channel channel;
        readonly bool pushAtStart;
        readonly object gate = new object();
        readonly ManualResetEvent ready = new ManualResetEvent(false);
        readonly Thread thread;
        readonly Win32.WndProc proc; // se guarda para que el recolector no se lo lleve
        IntPtr hwnd;
        List<Item> incoming;
        byte[] lastHash = new byte[0];
        int ownSequence;
        volatile bool closing;

        /// <summary>El visor manda lo que ya tiene copiado al empezar; el equipo controlado espera a que haya algo nuevo.</summary>
        public ClipboardSync(Channel channel, bool viewer)
        {
            this.channel = channel; pushAtStart = viewer;
            proc = WndProc;
            thread = new Thread(Run);
            thread.Name = "Portapapeles"; thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.WaitOne(3000);
        }

        void Run()
        {
            try
            {
                Desktop.Follow();
                var wc = new Win32.WNDCLASSEX();
                wc.Size = Marshal.SizeOf(typeof(Win32.WNDCLASSEX));
                wc.Proc = Marshal.GetFunctionPointerForDelegate(proc);
                wc.Instance = Win32.GetModuleHandle(null);
                wc.ClassName = "PuentePortapapeles" + Interlocked.Increment(ref classCounter);
                Win32.RegisterClassEx(ref wc);
                hwnd = Win32.CreateWindowEx(0, wc.ClassName, "", 0, 0, 0, 0, 0, (IntPtr)(-3), IntPtr.Zero, wc.Instance, IntPtr.Zero);
                if (hwnd == IntPtr.Zero) { Log.Warn("Portapapeles no disponible"); return; }
                Win32.AddClipboardFormatListener(hwnd);
                ownSequence = Win32.GetClipboardSequenceNumber();
                if (pushAtStart) Win32.PostMessage(hwnd, WM_PUSH, IntPtr.Zero, IntPtr.Zero);
                ready.Set();
                Win32.MSG m;
                while (!closing && Win32.GetMessage(out m, IntPtr.Zero, 0, 0) > 0) { Win32.TranslateMessage(ref m); Win32.DispatchMessage(ref m); }
                Win32.RemoveClipboardFormatListener(hwnd);
                Win32.DestroyWindow(hwnd);
            }
            catch (Exception e) { Log.Error("Portapapeles", e); }
            finally { ready.Set(); }
        }

        IntPtr WndProc(IntPtr h, int msg, IntPtr w, IntPtr l)
        {
            try
            {
                switch (msg)
                {
                    case WM_CLIPBOARDUPDATE:
                        // Los programas de oficina escriben varias veces seguidas: se espera a que terminen.
                        if (Win32.GetClipboardSequenceNumber() != ownSequence) SetTimer(h, (IntPtr)1, 60, IntPtr.Zero);
                        return IntPtr.Zero;
                    case WM_TIMER: KillTimer(h, (IntPtr)1); Push(); return IntPtr.Zero;
                    case WM_PUSH: Push(); return IntPtr.Zero;
                    case WM_APPLY: Apply(); return IntPtr.Zero;
                }
            }
            catch (Exception e) { Log.Error("Portapapeles", e); }
            return Win32.DefWindowProc(h, msg, w, l);
        }

        bool Open()
        {
            for (int i = 0; i < 15; i++)
            {
                if (Win32.OpenClipboard(hwnd)) return true;
                Thread.Sleep(20); // otro programa lo tiene abierto un instante
            }
            return false;
        }

        // ------------------------------------------------------------ este equipo -> el otro

        void Push()
        {
            var items = new List<Item>();
            if (!Open()) return;
            int sequence;
            try
            {
                sequence = Win32.GetClipboardSequenceNumber();
                int total = 0;
                Add(items, Text, CF_UNICODETEXT, ref total);
                if (items.Count > 0) { Add(items, Html, cfHtml, ref total); Add(items, Rtf, cfRtf, ref total); }
                else Add(items, Dib, CF_DIB, ref total);
            }
            finally { Win32.CloseClipboard(); }
            if (items.Count == 0 || sequence == ownSequence && !pushAtStart) return;

            byte[] hash = HashOf(items);
            if (Util.Equal(hash, lastHash)) return;
            lastHash = hash;

            var p = Packet.Create(Msg.Clipboard, 4096);
            p.U8(items.Count);
            foreach (Item i in items)
            {
                byte[] z = Deflate(i.Data);
                p.U8(i.Kind).I32(i.Data.Length).Blob(z);
            }
            channel.Send(Lane.Clipboard, p);
        }

        static void Add(List<Item> items, byte kind, int format, ref int total)
        {
            if (!Win32.IsClipboardFormatAvailable(format)) return;
            IntPtr h = Win32.GetClipboardData(format);
            if (h == IntPtr.Zero) return;
            long size = (long)Win32.GlobalSize(h);
            if (size <= 0 || total + size > MaxBytes) return;
            IntPtr p = Win32.GlobalLock(h);
            if (p == IntPtr.Zero) return;
            var i = new Item(); i.Kind = kind;
            try { i.Data = new byte[size]; Marshal.Copy(p, i.Data, 0, (int)size); }
            finally { Win32.GlobalUnlock(h); }
            if (kind == Text)
            {
                // Hasta el primer caracter nulo.
                int n = 0;
                while (n + 1 < i.Data.Length && (i.Data[n] != 0 || i.Data[n + 1] != 0)) n += 2;
                Array.Resize(ref i.Data, n);
                if (n == 0) return;
            }
            total += i.Data.Length;
            items.Add(i);
        }

        // El formato enriquecido puede variar entre lecturas; lo que identifica el contenido es el texto o la imagen.
        static byte[] HashOf(List<Item> items) { return Crypto.Sha256(new[] { items[0].Kind }, items[0].Data); }

        // ------------------------------------------------------------ el otro equipo -> este

        /// <summary>Recibe el contenido copiado en el otro extremo.</summary>
        public void Receive(Packet p)
        {
            Reader r = p.Read();
            var items = new List<Item>();
            int total = 0;
            for (int n = Math.Min(r.U8(), 8); n > 0; n--)
            {
                var i = new Item();
                i.Kind = (byte)r.U8();
                int size = r.I32();
                byte[] z = r.Blob(MaxBytes + 65536);
                if (size < 0 || (total += size) > MaxBytes) throw new InvalidDataException("Portapapeles demasiado grande");
                i.Data = Inflate(z, size);
                items.Add(i);
            }
            if (items.Count == 0) return;
            lock (gate) incoming = items;
            if (hwnd != IntPtr.Zero) Win32.PostMessage(hwnd, WM_APPLY, IntPtr.Zero, IntPtr.Zero);
        }

        void Apply()
        {
            List<Item> items;
            lock (gate) { items = incoming; incoming = null; }
            if (items == null || !Open()) return;
            try
            {
                Win32.EmptyClipboard();
                foreach (Item i in items)
                {
                    int format = i.Kind == Text ? CF_UNICODETEXT : i.Kind == Html ? cfHtml : i.Kind == Rtf ? cfRtf : i.Kind == Dib ? CF_DIB : 0;
                    if (format == 0) continue;
                    if (i.Kind == Dib && !ValidDib(i.Data)) continue;
                    int extra = i.Kind == Dib ? 0 : 2;
                    IntPtr h = Win32.GlobalAlloc(0x42 /* movible, a cero */, (IntPtr)(i.Data.Length + extra));
                    if (h == IntPtr.Zero) continue;
                    IntPtr p = Win32.GlobalLock(h);
                    Marshal.Copy(i.Data, 0, p, i.Data.Length);
                    Win32.GlobalUnlock(h);
                    if (Win32.SetClipboardData(format, h) == IntPtr.Zero) Win32.GlobalFree(h);
                }
                lastHash = HashOf(items);
            }
            finally { Win32.CloseClipboard(); ownSequence = Win32.GetClipboardSequenceNumber(); }
        }

        // La imagen viene de otro equipo: se comprueba que la cabecera cuadra con los datos antes de dejarla a otros programas.
        static bool ValidDib(byte[] d)
        {
            if (d.Length < 40) return false;
            int size = BitConverter.ToInt32(d, 0), bpp = BitConverter.ToInt16(d, 14), compression = BitConverter.ToInt32(d, 16);
            long w = BitConverter.ToInt32(d, 4), h = Math.Abs((long)BitConverter.ToInt32(d, 8));
            if (size < 40 || size > 124 || size > d.Length || w <= 0 || h <= 0 || w > 65535 || h > 65535) return false;
            if (compression != 0 && compression != 3) return false;
            if (bpp != 1 && bpp != 4 && bpp != 8 && bpp != 16 && bpp != 24 && bpp != 32) return false;
            long colors = BitConverter.ToUInt32(d, 32);
            if (bpp <= 8) { if (colors == 0) colors = 1 << bpp; if (colors > 256) return false; } else if (colors > 256) return false;
            return size + (compression == 3 && size == 40 ? 12 : 0) + colors * 4 + (w * bpp + 31) / 32 * 4 * h <= d.Length;
        }

        static byte[] Deflate(byte[] d)
        {
            var ms = new MemoryStream();
            using (var z = new DeflateStream(ms, CompressionLevel.Fastest, true)) z.Write(d, 0, d.Length);
            return ms.ToArray();
        }

        static byte[] Inflate(byte[] z, int size)
        {
            var d = new byte[size];
            using (var s = new DeflateStream(new MemoryStream(z), CompressionMode.Decompress))
                for (int at = 0; at < size; )
                {
                    int n = s.Read(d, at, size - at);
                    if (n <= 0) throw new InvalidDataException("Portapapeles incompleto");
                    at += n;
                }
            return d;
        }

        public void Dispose()
        {
            closing = true;
            if (hwnd != IntPtr.Zero) Win32.PostMessage(hwnd, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            if (Thread.CurrentThread != thread) thread.Join(1500);
        }

        [DllImport("user32.dll")] static extern IntPtr SetTimer(IntPtr hwnd, IntPtr id, int ms, IntPtr proc);
        [DllImport("user32.dll")] static extern bool KillTimer(IntPtr hwnd, IntPtr id);
    }
}
