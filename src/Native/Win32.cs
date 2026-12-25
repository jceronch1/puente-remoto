// Funciones de Windows (user32, gdi32, kernel32...) usadas por Puente.
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Puente.Native
{
    public static class Win32
    {
        // ------------------------------------------------------------ pantallas y GDI

        public delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, ref RECT rect, IntPtr data);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct MONITORINFOEX
        {
            public int Size;
            public RECT Monitor, Work;
            public int Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFOHEADER
        {
            public int Size, Width, Height;
            public short Planes, BitCount;
            public int Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAP { public int Type, Width, Height, WidthBytes; public short Planes, BitsPixel; public IntPtr Bits; }

        [StructLayout(LayoutKind.Sequential)]
        public struct ICONINFO { public int IsIcon, HotX, HotY; public IntPtr Mask, Color; }

        [StructLayout(LayoutKind.Sequential)]
        public struct CURSORINFO { public int Size, Flags; public IntPtr Cursor; public POINT Position; }

        [DllImport("user32.dll")] public static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("user32.dll")] public static extern bool GetCursorInfo(ref CURSORINFO info);
        [DllImport("user32.dll")] public static extern bool GetIconInfo(IntPtr icon, out ICONINFO info);
        [DllImport("user32.dll")] public static extern IntPtr CreateIconIndirect(ref ICONINFO info);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr icon);
        [DllImport("user32.dll")] public static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);
        [DllImport("user32.dll")] public static extern IntPtr SetCursor(IntPtr cursor);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll", SetLastError = true)] public static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER info, int usage, out IntPtr bits, IntPtr section, int offset);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateBitmap(int width, int height, int planes, int bpp, byte[] bits);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll", SetLastError = true)] public static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
        [DllImport("gdi32.dll")] public static extern bool GdiFlush();
        [DllImport("gdi32.dll", EntryPoint = "GetObjectW")] public static extern int GetObject(IntPtr obj, int size, out BITMAP bitmap);
        [DllImport("gdi32.dll")] public static extern int GetDIBits(IntPtr dc, IntPtr bitmap, int start, int lines, IntPtr bits, IntPtr info, int usage);
        [DllImport("gdi32.dll")] public static extern IntPtr GetStockObject(int index);

        // ------------------------------------------------------------ teclado y raton

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT { public int X, Y, Data, Flags, Time; public IntPtr Extra; }

        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT { public short Vk, Scan; public int Flags, Time; public IntPtr Extra; }

        [StructLayout(LayoutKind.Explicit, Size = 40)]
        public struct INPUT
        {
            [FieldOffset(0)] public int Type; // 0 raton, 1 teclado
            [FieldOffset(8)] public MOUSEINPUT Mouse;
            [FieldOffset(8)] public KEYBDINPUT Key;
        }

        public const int MOUSE_MOVE = 1, MOUSE_ABSOLUTE = 0x8000, MOUSE_VIRTUALDESK = 0x4000, MOUSE_WHEEL = 0x800, MOUSE_HWHEEL = 0x1000;
        public const int KEY_EXTENDED = 1, KEY_UP = 2, KEY_UNICODE = 4, KEY_SCANCODE = 8;
        /// <summary>Marca de los eventos que inyecta Puente, para reconocerlos si vuelven por el gancho de teclado.</summary>
        public static readonly IntPtr InputMark = (IntPtr)0x50554E54;

        [DllImport("user32.dll", SetLastError = true)] public static extern int SendInput(int count, [In] INPUT[] inputs, int size);
        [DllImport("user32.dll")] public static extern short GetKeyState(int vk);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] public static extern bool GetKeyboardState(byte[] state);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int ToUnicodeEx(int vk, int scan, byte[] state, StringBuilder text, int size, int flags, IntPtr layout);
        [DllImport("user32.dll")] public static extern IntPtr GetKeyboardLayout(int thread);
        [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")] public static extern int MapVirtualKey(int code, int kind);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern bool LockWorkStation();

        // ------------------------------------------------------------ ventanas y mensajes

        public delegate IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wp, IntPtr lp);
        public delegate IntPtr HookProc(int code, IntPtr wp, IntPtr lp);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WNDCLASSEX
        {
            public int Size, Style;
            public IntPtr Proc;
            public int ClsExtra, WndExtra;
            public IntPtr Instance, Icon, Cursor, Background;
            public string MenuName, ClassName;
            public IntPtr IconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG { public IntPtr Hwnd; public int Message; public IntPtr W, L; public int Time; public POINT Point; }

        [StructLayout(LayoutKind.Sequential)]
        public struct KBDLLHOOKSTRUCT { public int Vk, Scan, Flags, Time; public IntPtr Extra; }

        [StructLayout(LayoutKind.Sequential)]
        public struct TRACKMOUSEEVENT { public int Size, Flags; public IntPtr Hwnd; public int Hover; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern ushort RegisterClassEx(ref WNDCLASSEX cls);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateWindowEx(int exStyle, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr DefWindowProc(IntPtr hwnd, int msg, IntPtr wp, IntPtr lp);
        [DllImport("user32.dll")] public static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetMessage(out MSG msg, IntPtr hwnd, int min, int max);
        [DllImport("user32.dll")] public static extern bool TranslateMessage(ref MSG msg);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr DispatchMessage(ref MSG msg);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wp, IntPtr lp);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool PostThreadMessage(int thread, int msg, IntPtr wp, IntPtr lp);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, int thread);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wp, IntPtr lp);
        [DllImport("user32.dll")] public static extern IntPtr SetCapture(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern bool ReleaseCapture();
        [DllImport("user32.dll")] public static extern IntPtr SetFocus(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string name);
        [DllImport("user32.dll")] public static extern int GetWindowThreadProcessId(IntPtr hwnd, out int pid);
        [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] public static extern bool ScreenToClient(IntPtr hwnd, ref POINT p);
        [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr hwnd, ref POINT p);
        [DllImport("user32.dll")] public static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT e);
        [DllImport("user32.dll")] public static extern bool ValidateRect(IntPtr hwnd, IntPtr rect);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, int flags);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] public static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int RegisterWindowMessage(string name);
        [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
        [DllImport("shell32.dll")] public static extern void DragAcceptFiles(IntPtr hwnd, bool accept);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern int DragQueryFile(IntPtr drop, int index, StringBuilder name, int size);
        [DllImport("shell32.dll")] public static extern void DragFinish(IntPtr drop);

        // ------------------------------------------------------------ escritorios (inicio de sesion, bloqueo, UAC)

        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr OpenInputDesktop(int flags, bool inherit, int access);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool SetThreadDesktop(IntPtr desktop);
        [DllImport("user32.dll")] public static extern IntPtr GetThreadDesktop(int thread);
        [DllImport("user32.dll")] public static extern bool CloseDesktop(IntPtr desktop);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool GetUserObjectInformation(IntPtr obj, int index, StringBuilder info, int size, out int needed);

        // ------------------------------------------------------------ portapapeles y memoria global

        [DllImport("user32.dll", SetLastError = true)] public static extern bool OpenClipboard(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern bool CloseClipboard();
        [DllImport("user32.dll")] public static extern bool EmptyClipboard();
        [DllImport("user32.dll")] public static extern IntPtr GetClipboardData(int format);
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetClipboardData(int format, IntPtr data);
        [DllImport("user32.dll")] public static extern bool IsClipboardFormatAvailable(int format);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int RegisterClipboardFormat(string name);
        [DllImport("user32.dll")] public static extern bool AddClipboardFormatListener(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern int GetClipboardSequenceNumber();
        [DllImport("kernel32.dll")] public static extern IntPtr GlobalAlloc(int flags, IntPtr size);
        [DllImport("kernel32.dll")] public static extern IntPtr GlobalLock(IntPtr mem);
        [DllImport("kernel32.dll")] public static extern bool GlobalUnlock(IntPtr mem);
        [DllImport("kernel32.dll")] public static extern IntPtr GlobalSize(IntPtr mem);
        [DllImport("kernel32.dll")] public static extern IntPtr GlobalFree(IntPtr mem);

        // ------------------------------------------------------------ varios

        [StructLayout(LayoutKind.Sequential)] struct PowerThrottling { public int Version, Control, State; }
        [DllImport("kernel32.dll")] static extern bool SetProcessInformation(IntPtr process, int what, ref PowerThrottling t, int size);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        /// <summary>
        /// Pide a Windows que no frene este programa cuando no tiene ninguna ventana a la vista, que es lo normal en el equipo que
        /// recibe. Windows 11 deja entonces de respetar timeBeginPeriod, y con esperas de 15 ms en vez de 1 todo va a tirones.
        /// </summary>
        public static void KeepPace()
        {
            const int Speed = 1, IgnoreTimer = 4, PowerThrottlingInfo = 4;
            var t = new PowerThrottling(); t.Version = 1; t.Control = Speed | IgnoreTimer;
            try
            {
                if (SetProcessInformation(GetCurrentProcess(), PowerThrottlingInfo, ref t, 12)) return;
                t.Control = Speed; SetProcessInformation(GetCurrentProcess(), PowerThrottlingInfo, ref t, 12); // Windows 10
            }
            catch (EntryPointNotFoundException) { }
        }

        [DllImport("winmm.dll")] public static extern int timeBeginPeriod(int ms);
        [DllImport("winmm.dll")] public static extern int timeEndPeriod(int ms);
        [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")] public static extern void CopyMemory(IntPtr dst, IntPtr src, IntPtr size);
        [DllImport("kernel32.dll")] public static extern int GetCurrentThreadId();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll")] public static extern int SetThreadExecutionState(int flags);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")] public static extern bool AttachConsole(int pid);
    }

    /// <summary>Nivel de permisos de otros programas: Windows no deja controlar a los que tienen mas que este.</summary>
    public static class Integrity
    {
        static readonly int own = Of(GetCurrentProcess());
        static int lastPid; static bool lastHigher;

        // 0x2000 normal, 0x3000 administrador, 0x4000 sistema; -1 si no se deja consultar.
        static int Of(IntPtr process)
        {
            IntPtr token;
            if (!OpenProcessToken(process, 8, out token)) return -1;
            IntPtr b = Marshal.AllocHGlobal(256);
            try
            {
                int n;
                if (!GetTokenInformation(token, 25, b, 256, out n)) return -1;
                IntPtr sid = Marshal.ReadIntPtr(b);
                return Marshal.ReadInt32(sid, 8 + 4 * (Marshal.ReadByte(sid, 1) - 1));
            }
            finally { Marshal.FreeHGlobal(b); Win32.CloseHandle(token); }
        }

        /// <summary>La ventana activa pertenece a un programa con mas permisos que este.</summary>
        public static bool ForegroundIsHigher()
        {
            int pid;
            IntPtr w = Win32.GetForegroundWindow();
            if (w == IntPtr.Zero || Win32.GetWindowThreadProcessId(w, out pid) == 0) return false;
            if (pid == lastPid) return lastHigher;
            IntPtr p = OpenProcess(0x1000, false, pid);
            if (p == IntPtr.Zero) return false;
            int level = Of(p);
            Win32.CloseHandle(p);
            lastPid = pid; lastHigher = level < 0 || level > own;
            return lastHigher;
        }

        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool GetTokenInformation(IntPtr token, int kind, IntPtr info, int size, out int needed);
    }

    /// <summary>
    /// Escritorios de Windows: la pantalla de inicio, la de bloqueo y los avisos de administrador viven en uno
    /// aparte ("Winlogon") al que solo llega el servicio de Puente.
    /// </summary>
    public static class Desktop
    {
        const int AllAccess = 0x01FF;
        [ThreadStatic] static IntPtr attached;
        [ThreadStatic] static string attachedName;

        static string NameOf(IntPtr desktop)
        {
            var sb = new StringBuilder(128);
            int needed;
            return Win32.GetUserObjectInformation(desktop, 2, sb, sb.Capacity * 2, out needed) ? sb.ToString() : "";
        }

        /// <summary>Verdadero si lo que se ve ahora es una pantalla protegida a la que este proceso no puede llegar.</summary>
        public static bool InputIsOutOfReach()
        {
            IntPtr d = Win32.OpenInputDesktop(0, false, AllAccess);
            if (d == IntPtr.Zero) return true;
            Win32.CloseDesktop(d);
            return false;
        }

        /// <summary>
        /// Une el hilo actual al escritorio que recibe la entrada. Solo hace falta (y solo cambia algo) en el
        /// servicio. El hilo no puede tener ventanas ni ganchos. Devuelve verdadero si ha cambiado.
        /// </summary>
        public static bool Follow()
        {
            IntPtr d = Win32.OpenInputDesktop(0, false, AllAccess);
            if (d == IntPtr.Zero) return false;
            string name = NameOf(d);
            if (attachedName == null) attachedName = NameOf(Win32.GetThreadDesktop(Win32.GetCurrentThreadId()));
            if (name == attachedName || !Win32.SetThreadDesktop(d)) { Win32.CloseDesktop(d); return false; }
            if (attached != IntPtr.Zero) Win32.CloseDesktop(attached);
            attached = d; attachedName = name;
            return true;
        }
    }
}
