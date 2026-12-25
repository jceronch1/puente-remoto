// Teclado y raton del visor aplicados en este equipo.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Puente.Native;
using Puente.Net;

namespace Puente.Host
{
    public sealed class InputInjector : IDisposable
    {
        struct Item { public byte Kind; public int A, B, C, D; }

        /// <summary>Solo para pruebas: recibe los eventos en vez de inyectarlos.</summary>
        public static Action<Win32.INPUT[]> TestSink;

        const int VK_SHIFT_R = 0xA1, VK_PAUSE = 0x13, VK_SNAPSHOT = 0x2C, VK_CAPITAL = 0x14, VK_NUMLOCK = 0x90, VK_SCROLL = 0x91;

        readonly object gate = new object();
        readonly LinkedList<Item> queue = new LinkedList<Item>();
        readonly Dictionary<int, Item> keysDown = new Dictionary<int, Item>();
        readonly bool[] buttonsDown = new bool[6];
        readonly Thread thread;
        RECT screen;
        bool stopping;
        int lastX, lastY;

        public InputInjector()
        {
            screen.Right = Win32.GetSystemMetrics(0); screen.Bottom = Win32.GetSystemMetrics(1);
            thread = Util.Start("Entrada", ThreadPriority.Highest, Run);
        }

        public void SetScreen(RECT r) { lock (gate) screen = r; }

        public void Move(int x, int y) { Post(Msg.MouseMove, x, y, 0, 0); }
        public void Button(int button, bool down, int x, int y) { Post(Msg.MouseButton, x, y, button, down ? 1 : 0); }
        public void Wheel(int vertical, int horizontal) { Post(Msg.Wheel, vertical, horizontal, 0, 0); }
        public void Key(int vk, int scan, int flags, int locks) { Post(Msg.Key, vk, scan, flags, locks); }
        public void Char(char c) { Post(Msg.Text, c, 0, 0, 0); }
        public void ReleaseAll() { Post(Msg.ReleaseKeys, 0, 0, 0, 0); }

        void Post(byte kind, int a, int b, int c, int d)
        {
            var i = new Item(); i.Kind = kind; i.A = a; i.B = b; i.C = c; i.D = d;
            lock (gate)
            {
                if (stopping) return;
                // De varios movimientos seguidos solo importa el ultimo.
                if (kind == Msg.MouseMove && queue.Count > 0 && queue.Last.Value.Kind == Msg.MouseMove) queue.RemoveLast();
                if (queue.Count > 2000) return;
                queue.AddLast(i);
                Monitor.Pulse(gate);
            }
        }

        void Run()
        {
            // Un movimiento nulo enciende la pantalla si estaba apagada.
            if (TestSink == null) { Desktop.Follow(); Send(Mouse(0, 0, 0, Win32.MOUSE_MOVE)); }
            while (true)
            {
                Item i;
                lock (gate)
                {
                    while (queue.Count == 0 && !stopping) Monitor.Wait(gate);
                    if (queue.Count == 0) break;
                    i = queue.First.Value; queue.RemoveFirst();
                }
                Desktop.Follow();
                Handle(i);
            }
            Desktop.Follow();
            Release();
        }

        void Handle(Item i)
        {
            switch (i.Kind)
            {
                case Msg.MouseMove: Send(MoveTo(i.A, i.B)); break;
                case Msg.MouseButton: Click(i.C, i.D != 0, i.A, i.B); break;
                case Msg.Wheel:
                    if (i.A != 0) Send(Mouse(0, 0, i.A, Win32.MOUSE_WHEEL));
                    if (i.B != 0) Send(Mouse(0, 0, i.B, Win32.MOUSE_HWHEEL));
                    break;
                case Msg.Key: Press(i); break;
                case Msg.Text: Send(Unicode((char)i.A, false), Unicode((char)i.A, true)); break;
                case Msg.ReleaseKeys: Release(); break;
            }
        }

        // ------------------------------------------------------------ raton

        Win32.INPUT MoveTo(int x, int y)
        {
            RECT r; lock (gate) r = screen;
            lastX = r.Left + Util.Clamp(x, 0, Math.Max(0, r.Width - 1));
            lastY = r.Top + Util.Clamp(y, 0, Math.Max(0, r.Height - 1));
            // Escritorio virtual completo en 0..65535, redondeando hacia arriba para caer en el pixel exacto.
            int vx = Win32.GetSystemMetrics(76), vy = Win32.GetSystemMetrics(77), vw = Math.Max(1, Win32.GetSystemMetrics(78)), vh = Math.Max(1, Win32.GetSystemMetrics(79));
            int nx = (int)(((long)(lastX - vx) * 65536 + vw - 1) / vw), ny = (int)(((long)(lastY - vy) * 65536 + vh - 1) / vh);
            return Mouse(nx, ny, 0, Win32.MOUSE_MOVE | Win32.MOUSE_ABSOLUTE | Win32.MOUSE_VIRTUALDESK);
        }

        void Click(int button, bool down, int x, int y)
        {
            if (button < 1 || button > 5) return;
            buttonsDown[button] = down;
            // El visor manda el boton logico; si aqui estan intercambiados, se deshace el cambio.
            int b = button <= 2 && Win32.GetSystemMetrics(23) != 0 ? 3 - button : button;
            int[] on = { 0, 0x0002, 0x0008, 0x0020, 0x0080, 0x0080 }, off = { 0, 0x0004, 0x0010, 0x0040, 0x0100, 0x0100 };
            Send(MoveTo(x, y), Mouse(0, 0, b == 4 ? 1 : b == 5 ? 2 : 0, down ? on[b] : off[b]));
        }

        static Win32.INPUT Mouse(int x, int y, int data, int flags)
        {
            var i = new Win32.INPUT();
            i.Mouse.X = x; i.Mouse.Y = y; i.Mouse.Data = data; i.Mouse.Flags = flags; i.Mouse.Extra = Win32.InputMark;
            return i;
        }

        // ------------------------------------------------------------ teclado

        void Press(Item i)
        {
            int vk = i.A & 0xFF, flags = i.C;
            bool up = (flags & Win32.KEY_UP) != 0;
            if (!up && vk != VK_CAPITAL && vk != VK_NUMLOCK && vk != VK_SCROLL) SyncLocks(i.D);
            int id = vk << 1 | (flags & 1);
            if (up) { if (!keysDown.Remove(id) && vk != VK_SNAPSHOT) return; } else keysDown[id] = i;
            Send(KeyInput(i, up));
        }

        static Win32.INPUT KeyInput(Item i, bool up)
        {
            int vk = i.A & 0xFF, scan = i.B & 0xFF;
            bool extended = (i.C & 1) != 0 && vk != VK_SHIFT_R;
            var k = new Win32.INPUT();
            k.Type = 1; k.Key.Extra = Win32.InputMark;
            k.Key.Flags = (up ? Win32.KEY_UP : 0) | (extended ? Win32.KEY_EXTENDED : 0);
            // Por posicion fisica, salvo las teclas cuyo codigo es ambiguo o no tienen (multimedia).
            if (scan != 0 && vk != VK_PAUSE && vk != VK_NUMLOCK && vk != VK_SNAPSHOT) k.Key.Flags |= Win32.KEY_SCANCODE;
            else if (scan == 0) scan = Win32.MapVirtualKey(vk, 0); // solo informativo: hay programas que lo miran
            k.Key.Scan = (short)scan; k.Key.Vk = (short)vk;
            return k;
        }

        static Win32.INPUT Unicode(char c, bool up)
        {
            var k = new Win32.INPUT();
            k.Type = 1; k.Key.Extra = Win32.InputMark;
            k.Key.Scan = (short)c; k.Key.Flags = Win32.KEY_UNICODE | (up ? Win32.KEY_UP : 0);
            return k;
        }

        // Bloq Mayus, Bloq Num y Bloq Despl deben coincidir con los del visor, o se escribiria otra cosa.
        void SyncLocks(int wanted)
        {
            if (TestSink != null) return;
            int[] vks = { VK_CAPITAL, VK_NUMLOCK, VK_SCROLL };
            for (int b = 0; b < 3; b++)
            {
                bool on = (Win32.GetKeyState(vks[b]) & 1) != 0;
                if (on == ((wanted >> b) & 1) > 0) continue;
                var i = new Item(); i.A = vks[b]; i.C = b == 1 ? 1 : 0;
                Send(KeyInput(i, false), KeyInput(i, true));
            }
        }

        void Release()
        {
            foreach (Item i in new List<Item>(keysDown.Values)) Send(KeyInput(i, true));
            keysDown.Clear();
            RECT r; lock (gate) r = screen;
            for (int b = 1; b < buttonsDown.Length; b++) if (buttonsDown[b]) Click(b, false, lastX - r.Left, lastY - r.Top);
        }

        static void Send(params Win32.INPUT[] inputs)
        {
            if (TestSink != null) { TestSink(inputs); return; }
            Win32.SendInput(inputs.Length, inputs, Marshal.SizeOf(typeof(Win32.INPUT)));
        }

        public void Dispose()
        {
            lock (gate) { stopping = true; Monitor.PulseAll(gate); }
            if (Thread.CurrentThread != thread) thread.Join(2000);
        }
    }
}
