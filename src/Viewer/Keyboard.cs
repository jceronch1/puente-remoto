// Teclado del visor. Un gancho de Windows recoge las teclas solo mientras la imagen remota tiene el foco: asi llegan
// al otro equipo tambien Alt+Tab o la tecla Windows, que un programa normal no puede ver.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Puente.Native;

namespace Puente.Viewer
{
    /// <summary>Combinaciones que atiende el propio visor.</summary>
    public enum LocalKey { FullScreen, CtrlAltDel, Toolbar, WindowsL }

    /// <summary>Destino de las teclas. Se llama desde el hilo del gancho.</summary>
    public interface IKeySink
    {
        void Key(int vk, int scan, int flags, int locks);
        void Text(string s);
        void ReleaseKeys();
        void Local(LocalKey k);
    }

    /// <summary>Decide que hacer con cada tecla. No depende del gancho, asi que se puede probar sin teclado.</summary>
    public sealed class KeyTranslator
    {
        const int LSHIFT = 0xA0, RSHIFT = 0xA1, LCTRL = 0xA2, RCTRL = 0xA3, LALT = 0xA4, RALT = 0xA5, LWIN = 0x5B, RWIN = 0x5C;
        const int TAB = 0x09, RETURN = 0x0D, ESC = 0x1B, SPACE = 0x20, END = 0x23, HOME = 0x24, DEL = 0x2E, CAPITAL = 0x14, NUMLOCK = 0x90, SCROLL = 0x91, PACKET = 0xE7;
        const int AltGrScan = 0x21D; // el Control falso que Windows anade delante de AltGr

        enum Fate { Sent, SentAndLocal, Ignored }

        readonly object gate = new object();
        readonly IKeySink sink;
        readonly Dictionary<int, Fate> pressed = new Dictionary<int, Fate>();
        readonly HashSet<int> held = new HashSet<int>();
        int locks;
        bool altGr;
        char dead;

        /// <summary>Alt+Tab, la tecla Windows y similares van al otro equipo en vez de a este.</summary>
        public volatile bool GrabSystem;
        /// <summary>Los teclados son de idiomas distintos: se envia lo escrito en vez de la posicion de la tecla.</summary>
        public volatile bool ByCharacter;
        public IntPtr Layout;

        public KeyTranslator(IKeySink sink) { this.sink = sink; }

        /// <summary>lockState: 1 mayusculas, 2 numeros, 4 desplazamiento.</summary>
        public void Begin(int lockState) { lock (gate) { locks = lockState; Clear(); } }

        public void End() { lock (gate) { Clear(); sink.ReleaseKeys(); } }

        void Clear() { pressed.Clear(); held.Clear(); altGr = false; dead = '\0'; }

        bool Ctrl { get { return held.Contains(LCTRL) || held.Contains(RCTRL); } }
        bool Alt { get { return held.Contains(LALT); } }
        bool Win { get { return held.Contains(LWIN) || held.Contains(RWIN); } }

        /// <summary>Devuelve verdadero si la tecla no debe llegar al resto de Windows en este equipo.</summary>
        public bool Handle(int vk, int scan, bool extended, bool up)
        {
            lock (gate)
            {
                int id = vk << 1 | (extended ? 1 : 0);
                bool modifier = (vk >= LSHIFT && vk <= RALT) || vk == LWIN || vk == RWIN;

                if (vk == LCTRL && scan == AltGrScan) { altGr = !up; return GrabSystem; }
                if (vk == PACKET) { if (!up) sink.Text(((char)scan).ToString()); return true; }

                if (up)
                {
                    held.Remove(vk);
                    if (vk == RALT) altGr = false;
                    Fate f;
                    // Se pulso antes de llegar aqui: que la suelte quien la vio pulsar.
                    if (!pressed.TryGetValue(id, out f)) return false;
                    pressed.Remove(id);
                    if (f != Fate.Ignored) Send(vk, scan, extended, true);
                    return f != Fate.SentAndLocal;
                }

                bool again = held.Contains(vk);
                if (Ctrl && Alt && !again)
                {
                    LocalKey? k = vk == RETURN ? LocalKey.FullScreen : vk == END ? LocalKey.CtrlAltDel : vk == HOME ? LocalKey.Toolbar : (LocalKey?)null;
                    if (k != null) { pressed[id] = Fate.Ignored; sink.ReleaseKeys(); sink.Local(k.Value); return true; }
                    // Ctrl+Alt+Supr lo atiende siempre Windows y las teclas ya no se veran soltar.
                    if (vk == DEL) { Clear(); sink.ReleaseKeys(); return false; }
                }
                if (Win && vk == 'L' && !again) { Clear(); sink.ReleaseKeys(); sink.Local(LocalKey.WindowsL); return false; }
                held.Add(vk);

                if (vk == CAPITAL || vk == NUMLOCK || vk == SCROLL)
                {
                    // Cambia en los dos equipos, para que tambien aqui se vea la luz correcta.
                    if (!again) locks ^= vk == CAPITAL ? 1 : vk == NUMLOCK ? 2 : 4;
                    pressed[id] = Fate.SentAndLocal;
                    Send(vk, scan, extended, false);
                    return false;
                }

                if (!GrabSystem)
                {
                    if (Win || (vk == TAB && Alt) || (vk == ESC && (Alt || Ctrl))) return false;
                    if (modifier) { pressed[id] = Fate.SentAndLocal; if (!Hidden(vk)) Send(vk, scan, extended, false); return false; }
                }
                if (Hidden(vk) || (ByCharacter && !modifier && Write(vk, scan))) { pressed[id] = Fate.Ignored; return true; }
                pressed[id] = Fate.Sent;
                Send(vk, scan, extended, false);
                return true;
            }
        }

        // Escribiendo por caracter, AltGr ya se ha usado aqui para componerlo; en el otro teclado podria ser un Alt normal.
        bool Hidden(int vk) { return ByCharacter && vk == RALT && altGr; }

        void Send(int vk, int scan, bool extended, bool up)
        {
            if (ByCharacter && !(vk >= 0x60 && vk <= 0x6F) && (MapVirtualKeyEx(vk, 2, Layout) & 0x7FFF) > 32) scan = 0; // atajos: manda la letra, no la posicion
            sink.Key(vk, scan & 0xFF, (extended ? Win32.KEY_EXTENDED : 0) | (up ? Win32.KEY_UP : 0), locks);
        }

        // Envia el caracter que produce la tecla en este teclado. Falso si no produce ninguno.
        bool Write(int vk, int scan)
        {
            if (Ctrl || Alt || Win) return false;
            if (vk >= 0x60 && vk <= 0x6F && vk != 0x6E) return false; // teclado numerico, salvo la coma o punto
            var state = new byte[256];
            if (held.Contains(LSHIFT) || held.Contains(RSHIFT)) state[0x10] = 0x80;
            if (altGr) state[0x11] = state[0x12] = 0x80;
            if ((locks & 1) != 0) state[CAPITAL] = 1;
            if ((locks & 2) != 0) state[NUMLOCK] = 1;
            var text = new StringBuilder(16);
            int n = Win32.ToUnicodeEx(vk, scan & 0xFF, state, text, text.Capacity, 4 /* sin alterar el teclado de este equipo */, Layout);
            if (n < 0) { if (dead != '\0') sink.Text(dead.ToString()); dead = text.Length > 0 ? text[0] : '\0'; return true; }
            if (n == 0) return false;
            string s = text.ToString(0, Math.Min(n, text.Length));
            if (s.Length == 0 || s[0] < 32 || s[0] == 127) { dead = '\0'; return false; }
            if (dead != '\0') { s = Combine(dead, s); dead = '\0'; }
            else if (vk == SPACE) return false;
            sink.Text(s);
            return true;
        }

        const string Accents = "\u00B4\u0301`\u0300^\u0302\u00A8\u0308~\u0303\u00B8\u0327\u00B0\u030A\u02C7\u030C\u02D8\u0306\u02D9\u0307\u02DB\u0328\u02DD\u030B";

        /// <summary>Acento suelto mas letra: "´" y "a" dan "á". Si no combinan, van los dos.</summary>
        public static string Combine(char accent, string s)
        {
            if (s == " ") return accent.ToString();
            int i = Accents.IndexOf(accent);
            if (i >= 0 && i % 2 == 0)
            {
                string joined = (s + Accents[i + 1]).Normalize(NormalizationForm.FormC);
                if (joined.Length == 1) return joined;
            }
            return accent + s;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int MapVirtualKeyEx(int code, int kind, IntPtr layout);
    }

    /// <summary>Gancho de teclado compartido por todas las ventanas. Solo esta puesto mientras una de ellas lo necesita.</summary>
    public static class KeyboardHook
    {
        const int WM_UPDATE = 0x8001;
        static readonly object gate = new object();
        static readonly Win32.HookProc proc = OnKey; // se guarda para que el recolector no se lo lleve
        static readonly ManualResetEvent ready = new ManualResetEvent(false);
        static volatile KeyTranslator active;
        static IntPtr hook;
        static int threadId;

        /// <summary>Falso si Windows no ha dejado ponerlo: entonces la ventana usa los mensajes normales de teclado.</summary>
        public static bool Installed { get { return hook != IntPtr.Zero; } }

        public static void Capture(KeyTranslator t)
        {
            lock (gate)
            {
                if (threadId == 0)
                {
                    Thread th = Util.Start("Teclado", ThreadPriority.Highest, Loop);
                    ready.WaitOne(2000);
                }
                active = t;
            }
            Win32.PostThreadMessage(threadId, WM_UPDATE, IntPtr.Zero, IntPtr.Zero);
        }

        public static void Release(KeyTranslator t)
        {
            lock (gate) { if (active != t) return; active = null; }
            Win32.PostThreadMessage(threadId, WM_UPDATE, IntPtr.Zero, IntPtr.Zero);
        }

        static void Loop()
        {
            Win32.MSG m;
            PeekMessage(out m, IntPtr.Zero, 0, 0, 0); // crea la cola de mensajes del hilo
            threadId = Win32.GetCurrentThreadId();
            ready.Set();
            while (Win32.GetMessage(out m, IntPtr.Zero, 0, 0) > 0)
            {
                if (m.Message != WM_UPDATE) continue;
                bool wanted = active != null;
                if (wanted && hook == IntPtr.Zero)
                {
                    hook = Win32.SetWindowsHookEx(13, proc, Win32.GetModuleHandle(null), 0);
                    if (hook == IntPtr.Zero) Log.Warn("No se puede recoger el teclado: error " + Marshal.GetLastWin32Error());
                }
                else if (!wanted && hook != IntPtr.Zero) { Win32.UnhookWindowsHookEx(hook); hook = IntPtr.Zero; }
            }
        }

        static IntPtr OnKey(int code, IntPtr w, IntPtr l)
        {
            KeyTranslator t = active;
            if (code == 0 && t != null)
            {
                var k = (Win32.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(Win32.KBDLLHOOKSTRUCT));
                // Lo que inyecta Puente en este mismo equipo no vuelve a salir.
                if (k.Extra != Win32.InputMark)
                {
                    try { if (t.Handle(k.Vk, k.Scan, (k.Flags & 1) != 0, (k.Flags & 0x80) != 0)) return (IntPtr)1; }
                    catch (Exception e) { Log.Error("Teclado", e); }
                }
            }
            return Win32.CallNextHookEx(hook, code, w, l);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool PeekMessage(out Win32.MSG msg, IntPtr hwnd, int min, int max, int remove);
    }
}
