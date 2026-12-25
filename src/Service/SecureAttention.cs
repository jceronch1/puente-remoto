// Ctrl+Alt+Supr. Windows solo permite generarlo a un servicio del sistema, y unicamente si la directiva
// "SoftwareSASGeneration" lo admite. Puente la activa el instante necesario y la deja como estaba.
// El agente que atiende la conexion no es un servicio a ojos de Windows: se lo pide al servicio con una senal.
using System;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Threading;
using Microsoft.Win32;

namespace Puente.Service
{
    public static class SecureAttention
    {
        const string Key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", Value = "SoftwareSASGeneration";

        static EventWaitHandle signal;

        public static string SignalName(string endEvent) { return endEvent + "-cad"; }

        /// <summary>Lado del agente: por donde pedirselo al servicio.</summary>
        public static void UseSignal(string endEvent)
        {
            try { signal = EventWaitHandle.OpenExisting(SignalName(endEvent), EventWaitHandleRights.Modify); }
            catch (WaitHandleCannotBeOpenedException) { Log.Warn("Ctrl+Alt+Supr no estará disponible: el servicio no lo atiende"); }
        }

        public static void Ask(bool service)
        {
            if (service && signal != null) signal.Set(); // sin el servicio, el visor ni siquiera ofrece el boton
        }

        /// <summary>Lado del servicio: genera la combinacion.</summary>
        public static void Fire()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Key, true))
                {
                    object before = k.GetValue(Value);
                    bool change = !(before is int) || ((int)before & 1) == 0;
                    if (change) k.SetValue(Value, before is int ? (int)before | 1 : 1, RegistryValueKind.DWord);
                    try { SendSAS(false); }
                    finally { if (change) { if (before == null) k.DeleteValue(Value, false); else k.SetValue(Value, before, RegistryValueKind.DWord); } }
                }
            }
            catch (Exception e) { Log.Error("Ctrl+Alt+Supr", e); }
        }

        [DllImport("sas.dll")] static extern void SendSAS([MarshalAs(UnmanagedType.Bool)] bool asUser);
    }
}