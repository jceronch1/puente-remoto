// Zona de la ventana donde se ve el escritorio remoto. Es una ventana hija propia: la imagen va directa de la tarjeta
// grafica a la pantalla y el raton y el teclado llegan sin pasar por el resto de la interfaz.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using System.Windows.Threading;
using Puente.Native;
using Puente.Net;
using Puente.Video;

namespace Puente.Viewer
{
    public sealed class VideoSurface : HwndHost, IKeySink
    {
        const string ClassName = "PuenteVideo";
        static bool registered;
        static readonly Win32.WndProc defaultProc = Win32.DefWindowProc; // se guarda para que el recolector no se lo lleve

        readonly KeyTranslator keys;
        readonly DispatcherTimer timer;
        IntPtr hwnd;
        RemoteClient client;
        bool fit = true, mouseInside, tracking, focused;
        double panX, panY;
        int buttons, sentX = int.MinValue, sentY = int.MinValue, mouseX, mouseY;
        double sentAt;

        // Puntero remoto
        volatile CursorImage shape;
        volatile bool remoteVisible = true;
        volatile int remoteX, remoteY;
        IntPtr shapeCursor, dotCursor;
        CursorImage builtShape;
        double builtScale;

        public VideoPlayer Player { get; private set; }
        /// <summary>La ventana hija ya existe y el reproductor esta listo.</summary>
        public event Action Ready;
        public event Action<LocalKey> LocalKeyPressed;
        /// <summary>El raton toca el borde superior (para mostrar la barra a pantalla completa).</summary>
        public event Action TopTouched;
        public event Action<string[]> FilesDropped;
        public event Action FocusChanged;

        public KeyTranslator Keys { get { return keys; } }
        public bool HasKeyboard { get { return focused; } }
        /// <summary>El raton sigue pegado al borde superior.</summary>
        public bool AtTop { get { return tracking && mouseY <= 2 && buttons == 0; } }

        public VideoSurface()
        {
            keys = new KeyTranslator(this);
            Focusable = true;
            timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Input, delegate { Tick(); }, Dispatcher);
            timer.Stop();
        }

        // ------------------------------------------------------------ ventana hija

        protected override HandleRef BuildWindowCore(HandleRef parent)
        {
            if (!registered)
            {
                var wc = new Win32.WNDCLASSEX();
                wc.Size = Marshal.SizeOf(typeof(Win32.WNDCLASSEX));
                wc.Proc = Marshal.GetFunctionPointerForDelegate(defaultProc);
                wc.Instance = Win32.GetModuleHandle(null);
                wc.Background = Win32.GetStockObject(4); // negro
                wc.ClassName = ClassName;
                registered = Win32.RegisterClassEx(ref wc) != 0;
            }
            hwnd = Win32.CreateWindowEx(0, ClassName, "", 0x40000000 | 0x04000000 | 0x02000000, 0, 0, 8, 8, parent.Handle, IntPtr.Zero, Win32.GetModuleHandle(null), IntPtr.Zero);
            if (hwnd == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            Win32.DragAcceptFiles(hwnd, true);
            dotCursor = MakeCursor(Dot(), 1);
            Player = new VideoPlayer(hwnd, 8, 8);
            timer.Start();
            Dispatcher.BeginInvoke(new Action(delegate { Action h = Ready; if (h != null) h(); }));
            return new HandleRef(this, hwnd);
        }

        protected override void DestroyWindowCore(HandleRef h)
        {
            timer.Stop();
            EndKeys();
            if (Player != null) Player.Dispose();
            Win32.DestroyWindow(h.Handle);
            if (shapeCursor != IntPtr.Zero) { Win32.DestroyIcon(shapeCursor); shapeCursor = IntPtr.Zero; }
            if (dotCursor != IntPtr.Zero) { Win32.DestroyIcon(dotCursor); dotCursor = IntPtr.Zero; }
            hwnd = IntPtr.Zero;
        }

        /// <summary>Une la superficie a una conexion (o la suelta, con null).</summary>
        public void Attach(RemoteClient c)
        {
            if (client != null) { client.CursorShape -= OnShape; client.CursorMoved -= OnRemoteCursor; }
            client = c; sentX = int.MinValue;
            if (c != null) { c.CursorShape += OnShape; c.CursorMoved += OnRemoteCursor; }
        }

        public void SetFit(bool value)
        {
            fit = value;
            if (!fit) { panX = panY = 0; }
            if (Player != null) Player.SetView(fit, panX, panY);
        }

        public void TakeFocus() { if (hwnd != IntPtr.Zero) Win32.SetFocus(hwnd); }

        // ------------------------------------------------------------ mensajes

        protected override IntPtr WndProc(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            try
            {
                IntPtr r = IntPtr.Zero;
                if (OnMessage(msg, w, l, ref r)) { handled = true; return r; }
            }
            catch (Exception e) { Log.Error("Ventana de vídeo", e); }
            return base.WndProc(h, msg, w, l, ref handled);
        }

        static int LowWord(IntPtr v) { return (short)((long)v & 0xFFFF); }
        static int HighWord(IntPtr v) { return (short)((long)v >> 16 & 0xFFFF); }

        bool OnMessage(int msg, IntPtr w, IntPtr l, ref IntPtr r)
        {
            switch (msg)
            {
                case 0x0005: if (Player != null) Player.Resize((int)((long)l & 0xFFFF), (int)((long)l >> 16 & 0xFFFF)); return false; // WM_SIZE
                case 0x000F: Win32.ValidateRect(hwnd, IntPtr.Zero); if (Player != null) Player.Redraw(); return true; // WM_PAINT
                case 0x0014: r = (IntPtr)1; return true; // WM_ERASEBKGND
                case 0x0020: if (LowWord(l) != 1) return false; ShowCursor(); r = (IntPtr)1; return true; // WM_SETCURSOR
                case 0x0007: BeginKeys(); return false; // WM_SETFOCUS
                case 0x0008: EndKeys(); return false; // WM_KILLFOCUS
                case 0x0100: case 0x0101: case 0x0104: case 0x0105: FallbackKey(w, l, msg == 0x0101 || msg == 0x0105); return true; // WM_KEYDOWN...
                case 0x0102: case 0x0103: case 0x0106: case 0x0107: return true; // WM_CHAR...
                case 0x0200: Move(LowWord(l), HighWord(l)); return true;
                case 0x0201: case 0x0203: Button(1, true, l); return true;
                case 0x0202: Button(1, false, l); return true;
                case 0x0204: case 0x0206: Button(2, true, l); return true;
                case 0x0205: Button(2, false, l); return true;
                case 0x0207: case 0x0209: Button(3, true, l); return true;
                case 0x0208: Button(3, false, l); return true;
                case 0x020B: case 0x020D: Button(HighWord(w) == 1 ? 4 : 5, true, l); r = (IntPtr)1; return true;
                case 0x020C: Button(HighWord(w) == 1 ? 4 : 5, false, l); r = (IntPtr)1; return true;
                case 0x020A: if (client != null) client.Wheel(HighWord(w), 0); return true;
                case 0x020E: if (client != null) client.Wheel(0, HighWord(w)); return true;
                case 0x0215: LostCapture(); return false; // WM_CAPTURECHANGED
                case 0x02A3: tracking = mouseInside = false; UpdatePointer(); return true; // WM_MOUSELEAVE
                case 0x0233: Dropped(w); return true;
            }
            return false;
        }

        // ------------------------------------------------------------ raton

        bool Remote(int x, int y, out int rx, out int ry)
        {
            rx = ry = 0;
            if (Player == null) return false;
            ViewRect v = Player.CurrentView();
            if (v.DstWidth <= 0 || v.SrcWidth <= 0) return false;
            rx = Map(x, v.DstX, v.DstWidth, v.SrcX, v.SrcWidth);
            ry = Map(y, v.DstY, v.DstHeight, v.SrcY, v.SrcHeight);
            return x >= v.DstX && y >= v.DstY && x < v.DstX + v.DstWidth && y < v.DstY + v.DstHeight;
        }

        /// <summary>Coordenada remota. Los bordes caen justo en los bordes, para alcanzar las esquinas activas.</summary>
        public static int Map(int p, int dst, int dstSize, int src, int srcSize)
        {
            if (p <= dst) return src;
            if (p >= dst + dstSize - 1) return src + srcSize - 1;
            return src + Util.Clamp((int)((p - dst + 0.5) * srcSize / dstSize), 0, srcSize - 1);
        }

        void Move(int x, int y)
        {
            mouseX = x; mouseY = y;
            if (!tracking)
            {
                var t = new Win32.TRACKMOUSEEVENT(); t.Size = Marshal.SizeOf(typeof(Win32.TRACKMOUSEEVENT)); t.Flags = 2; t.Hwnd = hwnd;
                tracking = Win32.TrackMouseEvent(ref t);
            }
            int rx, ry;
            mouseInside = Remote(x, y, out rx, out ry);
            if (y <= 2 && buttons == 0 && TopTouched != null) TopTouched();
            if (client == null || (!mouseInside && buttons == 0)) return;
            if (rx == sentX && ry == sentY) return;
            sentX = rx; sentY = ry; sentAt = Clock.Ms;
            client.MouseMove(rx, ry);
            UpdatePointer();
        }

        void Button(int b, bool down, IntPtr l)
        {
            int x = LowWord(l), y = HighWord(l), rx, ry;
            bool inside = Remote(x, y, out rx, out ry);
            if (down)
            {
                Win32.SetFocus(hwnd);
                if (!inside || client == null) return;
                if (buttons == 0) Win32.SetCapture(hwnd);
                buttons |= 1 << b;
            }
            else
            {
                if ((buttons & 1 << b) == 0) return;
                buttons &= ~(1 << b);
                if (buttons == 0) Win32.ReleaseCapture();
            }
            sentX = rx; sentY = ry; sentAt = Clock.Ms;
            if (client != null) client.MouseButton(b, down, rx, ry);
        }

        // Otra ventana se ha quedado con el raton a mitad de un arrastre: no dejar botones pulsados al otro lado.
        void LostCapture()
        {
            int left = buttons; buttons = 0;
            for (int b = 1; b <= 5; b++) if ((left & 1 << b) != 0 && client != null) client.MouseButton(b, false, sentX, sentY);
        }

        void Dropped(IntPtr drop)
        {
            var list = new List<string>();
            int n = Win32.DragQueryFile(drop, -1, null, 0);
            for (int i = 0; i < n; i++)
            {
                var sb = new StringBuilder(Win32.DragQueryFile(drop, i, null, 0) + 1);
                Win32.DragQueryFile(drop, i, sb, sb.Capacity);
                list.Add(sb.ToString());
            }
            Win32.DragFinish(drop);
            if (list.Count > 0 && FilesDropped != null) FilesDropped(list.ToArray());
        }

        // ------------------------------------------------------------ puntero

        void OnShape(CursorImage c) { shape = c; Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(delegate { if (mouseInside) ShowCursor(); UpdatePointer(); })); }

        void OnRemoteCursor(bool visible, int x, int y)
        {
            bool changed = visible != remoteVisible;
            remoteVisible = visible; remoteX = x; remoteY = y;
            if (changed) Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(delegate { if (mouseInside) ShowCursor(); }));
            UpdatePointer();
        }

        /// <summary>El raton de este equipo manda ahora mismo sobre el puntero remoto.</summary>
        bool Driving { get { return client != null && client.CanControl && mouseInside && (buttons != 0 || Clock.Ms - sentAt < 400 + Math.Max(0, client.Rtt) * 2 || (Math.Abs(remoteX - sentX) <= 2 && Math.Abs(remoteY - sentY) <= 2)); } }

        // Si alguien mueve el raton en el otro equipo (o solo se mira), su puntero se dibuja sobre la imagen.
        void UpdatePointer()
        {
            VideoPlayer p = Player;
            if (p == null) return;
            CursorImage s = shape;
            p.SetPointer(s != null && remoteVisible && !Driving, remoteX, remoteY, s);
        }

        void ShowCursor()
        {
            RemoteClient c = client;
            if (c == null || !c.CanControl || !mouseInside) { Win32.SetCursor(Win32.LoadCursor(IntPtr.Zero, (IntPtr)32512)); return; }
            CursorImage s = shape;
            if (!remoteVisible || s == null) { Win32.SetCursor(s == null ? Win32.LoadCursor(IntPtr.Zero, (IntPtr)32512) : dotCursor); return; }
            ViewRect v = Player.CurrentView();
            double scale = v.SrcWidth > 0 ? Util.Clamp((double)v.DstWidth / v.SrcWidth, 0.4, 4) : 1;
            if (s != builtShape || Math.Abs(scale - builtScale) > 0.01)
            {
                IntPtr old = shapeCursor;
                shapeCursor = MakeCursor(s, scale); builtShape = s; builtScale = scale;
                Win32.SetCursor(shapeCursor);
                if (old != IntPtr.Zero) Win32.DestroyIcon(old);
            }
            else Win32.SetCursor(shapeCursor);
        }

        static CursorImage Dot()
        {
            var c = new CursorImage(); c.Width = c.Height = 7; c.HotX = c.HotY = 3; c.Bgra = new byte[7 * 7 * 4];
            for (int y = 0; y < 7; y++)
                for (int x = 0; x < 7; x++)
                {
                    int d = (x - 3) * (x - 3) + (y - 3) * (y - 3), o = (y * 7 + x) * 4;
                    if (d > 10) continue;
                    byte v = (byte)(d <= 4 ? 20 : 240);
                    c.Bgra[o] = c.Bgra[o + 1] = c.Bgra[o + 2] = v; c.Bgra[o + 3] = 255;
                }
            return c;
        }

        /// <summary>Cambia de tamano una imagen con transparencia, sin halos en los bordes.</summary>
        public static byte[] Scale(byte[] src, int sw, int sh, int w, int h)
        {
            if (sw == w && sh == h) return src;
            var d = new byte[w * h * 4];
            int n = Math.Max(2, (int)Math.Ceiling(Math.Max((double)sw / w, (double)sh / h)) * 2);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    double b = 0, g = 0, r = 0, a = 0;
                    for (int j = 0; j < n; j++)
                        for (int i = 0; i < n; i++)
                        {
                            double fx = (x + (i + 0.5) / n) * sw / w - 0.5, fy = (y + (j + 0.5) / n) * sh / h - 0.5;
                            int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy);
                            for (int k = 0; k < 4; k++)
                            {
                                int px = x0 + (k & 1), py = y0 + (k >> 1);
                                if (px < 0 || py < 0 || px >= sw || py >= sh) continue;
                                double q = ((k & 1) == 0 ? 1 - (fx - x0) : fx - x0) * (k < 2 ? 1 - (fy - y0) : fy - y0);
                                int o = (py * sw + px) * 4;
                                double al = src[o + 3] * q;
                                b += src[o] * al; g += src[o + 1] * al; r += src[o + 2] * al; a += al;
                            }
                        }
                    int t = (y * w + x) * 4;
                    if (a > 0) { d[t] = (byte)(b / a + 0.5); d[t + 1] = (byte)(g / a + 0.5); d[t + 2] = (byte)(r / a + 0.5); d[t + 3] = (byte)Math.Min(255, a / (n * n) + 0.5); }
                }
            return d;
        }

        static IntPtr MakeCursor(CursorImage c, double scale)
        {
            int w = Util.Clamp((int)Math.Round(c.Width * scale), 1, 256), h = Util.Clamp((int)Math.Round(c.Height * scale), 1, 256);
            byte[] px = Scale(c.Bgra, c.Width, c.Height, w, h);
            var bi = new Win32.BITMAPINFOHEADER();
            bi.Size = Marshal.SizeOf(typeof(Win32.BITMAPINFOHEADER)); bi.Width = w; bi.Height = -h; bi.Planes = 1; bi.BitCount = 32;
            IntPtr bits, color = Win32.CreateDIBSection(IntPtr.Zero, ref bi, 0, out bits, IntPtr.Zero, 0);
            if (color == IntPtr.Zero) return IntPtr.Zero;
            Marshal.Copy(px, 0, bits, px.Length);
            // La mascara solo se usa si toda la imagen es transparente; sin ella se veria un cuadrado negro.
            int stride = (w + 15) / 16 * 2;
            var mask = new byte[stride * h];
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) if (px[(y * w + x) * 4 + 3] == 0) mask[y * stride + x / 8] |= (byte)(0x80 >> (x & 7));
            IntPtr m = Win32.CreateBitmap(w, h, 1, 1, mask);
            var info = new Win32.ICONINFO();
            info.HotX = Util.Clamp((int)(c.HotX * scale), 0, w - 1); info.HotY = Util.Clamp((int)(c.HotY * scale), 0, h - 1); info.Mask = m; info.Color = color;
            IntPtr cursor = Win32.CreateIconIndirect(ref info);
            Win32.DeleteObject(m); Win32.DeleteObject(color);
            return cursor;
        }

        // ------------------------------------------------------------ desplazamiento a tamano real

        void Tick()
        {
            UpdatePointer();
            bool scrolling = false;
            if (!fit && Player != null && tracking && focused)
            {
                ViewRect v = Player.CurrentView();
                RECT c;
                Win32.GetClientRect(hwnd, out c);
                int spareX = Player.DesktopWidth - v.SrcWidth, spareY = Player.DesktopHeight - v.SrcHeight;
                double dx = Push(mouseX, c.Width), dy = Push(mouseY, c.Height);
                if ((spareX > 0 && dx != 0) || (spareY > 0 && dy != 0))
                {
                    double x = spareX > 0 ? Util.Clamp(panX + dx / spareX, 0, 1) : 0, y = spareY > 0 ? Util.Clamp(panY + dy / spareY, 0, 1) : 0;
                    if (x != panX || y != panY)
                    {
                        panX = x; panY = y; scrolling = true;
                        Player.SetView(false, panX, panY);
                        Move(mouseX, mouseY); // el puntero queda ahora sobre otro punto del escritorio
                    }
                }
            }
            timer.Interval = TimeSpan.FromMilliseconds(scrolling ? 15 : 100);
        }

        // Puntos por paso al acercar el raton al borde: mas rapido cuanto mas cerca.
        static double Push(int p, int size)
        {
            const int margin = 36;
            if (p < margin) return -(margin - Math.Max(0, p)) * 0.9;
            if (p >= size - margin) return (margin - Math.Max(0, size - 1 - p)) * 0.9;
            return 0;
        }

        // ------------------------------------------------------------ teclado

        static int LockState() { return (Win32.GetKeyState(0x14) & 1) | (Win32.GetKeyState(0x90) & 1) << 1 | (Win32.GetKeyState(0x91) & 1) << 2; }

        void BeginKeys()
        {
            focused = true;
            keys.Layout = Win32.GetKeyboardLayout(0);
            keys.Begin(LockState());
            if (client != null) KeyboardHook.Capture(keys);
            if (FocusChanged != null) FocusChanged();
        }

        void EndKeys()
        {
            if (!focused) return;
            focused = false;
            KeyboardHook.Release(keys);
            keys.End();
            if (FocusChanged != null) FocusChanged();
        }

        /// <summary>Tras conectar, si el foco ya estaba aqui, empieza a recoger el teclado.</summary>
        public void RefreshKeys() { if (focused) BeginKeys(); }

        void FallbackKey(IntPtr w, IntPtr l, bool up)
        {
            if (KeyboardHook.Installed) return; // ya ha pasado por el gancho
            int vk = (int)w, scan = (int)((long)l >> 16 & 0xFF); bool ext = ((long)l >> 24 & 1) != 0;
            if (vk == 0x10) vk = scan == 0x36 ? 0xA1 : 0xA0; else if (vk == 0x11) vk = ext ? 0xA3 : 0xA2; else if (vk == 0x12) vk = ext ? 0xA5 : 0xA4;
            keys.Handle(vk, scan, ext, up);
        }

        void IKeySink.Key(int vk, int scan, int flags, int locks) { RemoteClient c = client; if (c != null) c.Key(vk, scan, flags, locks); }
        void IKeySink.Text(string s) { RemoteClient c = client; if (c != null) c.Text(s); }
        void IKeySink.ReleaseKeys() { RemoteClient c = client; if (c != null) c.ReleaseKeys(); }
        void IKeySink.Local(LocalKey k)
        {
            Dispatcher.BeginInvoke(new Action(delegate { if (LocalKeyPressed != null) LocalKeyPressed(k); }));
        }
    }
}
