// El servicio funciona con la cuenta del sistema. Para tocar archivos actua en nombre de quien ha iniciado sesion,
// de modo que el visor solo llega a donde llegaria esa persona.
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Puente.Native;

namespace Puente.Service
{
    public static class UserContext
    {
        /// <summary>Si service es verdadero, suplanta al usuario de la sesion activa hasta el Dispose; si no, no hace nada.</summary>
        public static IDisposable Enter(bool service)
        {
            if (!service) return null;
            IntPtr token;
            if (!WTSQueryUserToken(WTSGetActiveConsoleSessionId(), out token)) throw new IOException("Nadie ha iniciado sesión en ese equipo, así que no se pueden abrir sus archivos.");
            try { return WindowsIdentity.Impersonate(token); }
            finally { Win32.CloseHandle(token); }
        }

        /// <summary>Quien ha iniciado sesion en la pantalla; "" si nadie.</summary>
        public static string Name()
        {
            IntPtr p; int n;
            if (!WTSQuerySessionInformation(IntPtr.Zero, WTSGetActiveConsoleSessionId(), 5 /* WTSUserName */, out p, out n)) return "";
            string s = Marshal.PtrToStringUni(p);
            WTSFreeMemory(p);
            return s ?? "";
        }

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool WTSQuerySessionInformation(IntPtr server, int session, int what, out IntPtr buffer, out int bytes);
        [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr p);
        [DllImport("kernel32.dll")] public static extern int WTSGetActiveConsoleSessionId();
        [DllImport("wtsapi32.dll", SetLastError = true)] public static extern bool WTSQueryUserToken(int session, out IntPtr token);
    }
}