// Utilidades comunes: registro, reloj de precision y reserva de memoria reutilizable.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace Puente
{
    /// <summary>Registro en archivo con tamano limitado. No guarda contrasenas ni contenido de la sesion.</summary>
    public static class Log
    {
        const long MaxBytes = 1024 * 1024;
        static readonly object gate = new object();
        static string path;
        public static bool Console;

        public static void Open(string folder, string name)
        {
            lock (gate)
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    path = Path.Combine(folder, name);
                    if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                    {
                        File.Copy(path, path + ".1", true);
                        File.Delete(path);
                    }
                }
                catch (Exception) { path = null; }
            }
        }

        public static string FilePath { get { return path; } }

        public static void Info(string text) { Write("INFO ", text); }
        public static void Warn(string text) { Write("AVISO", text); }
        public static void Error(string text, Exception e) { Write("ERROR", text + ": " + e.GetType().Name + ": " + e.Message + "\r\n" + e.StackTrace); }

        static void Write(string level, string text)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + level + " " + text;
            lock (gate)
            {
                if (Console) System.Console.WriteLine(line);
                if (path == null) return;
                try { File.AppendAllText(path, line + "\r\n", Encoding.UTF8); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public static class Clock
    {
        static readonly double ticksToMs = 1000.0 / Stopwatch.Frequency;
        /// <summary>Milisegundos desde el arranque del equipo, con resolucion de microsegundos.</summary>
        public static double Ms { get { return Stopwatch.GetTimestamp() * ticksToMs; } }
    }

    /// <summary>Reserva de matrices grandes para no presionar al recolector de basura en cada fotograma.</summary>
    public static class Pool
    {
        const int Smallest = 12, Largest = 25; // 4 KB .. 32 MB
        // Cuantas se guardan de cada tamano: muchas de las medianas (archivos, video) y pocas de las enormes.
        static int Keep(int c) { return c <= 18 ? 64 : c <= 21 ? 12 : 3; }
        static readonly Stack<byte[]>[] stacks = CreateStacks();

        static Stack<byte[]>[] CreateStacks()
        {
            var s = new Stack<byte[]>[Largest + 1];
            for (int i = 0; i < s.Length; i++) s[i] = new Stack<byte[]>();
            return s;
        }

        static int Class(int size)
        {
            int c = Smallest;
            while (c <= Largest && (1 << c) < size) c++;
            return c;
        }

        public static byte[] Rent(int size)
        {
            int c = Class(size);
            if (c > Largest) return new byte[size];
            lock (stacks[c]) if (stacks[c].Count > 0) return stacks[c].Pop();
            return new byte[1 << c];
        }

        public static void Return(byte[] buffer)
        {
            if (buffer == null) return;
            int c = Class(buffer.Length);
            if (c > Largest || buffer.Length != (1 << c)) return;
            lock (stacks[c]) if (stacks[c].Count < Keep(c)) stacks[c].Push(buffer);
        }
    }

    public static class Util
    {
        public static int Clamp(int v, int min, int max) { return v < min ? min : v > max ? max : v; }
        public static double Clamp(double v, double min, double max) { return v < min ? min : v > max ? max : v; }

        /// <summary>Arranca un hilo en segundo plano que registra sus errores en vez de cerrar el programa.</summary>
        public static Thread Start(string name, ThreadPriority priority, Action body)
        {
            var t = new Thread(delegate()
            {
                try { body(); }
                catch (ThreadAbortException) { }
                catch (Exception e) { Log.Error("Hilo " + name, e); }
            });
            t.Name = name; t.IsBackground = true; t.Priority = priority;
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            return t;
        }

        public static string Size(double bytes)
        {
            string[] u = { "B", "KB", "MB", "GB", "TB" };
            int i = 0;
            while (bytes >= 1024 && i < u.Length - 1) { bytes /= 1024; i++; }
            return bytes.ToString(i == 0 || bytes >= 100 ? "0" : "0.0") + " " + u[i];
        }

        /// <summary>Tiempo en palabras: "40 segundos", "3 minutos".</summary>
        public static string Duration(double seconds)
        {
            int s = (int)Math.Ceiling(seconds);
            if (s < 60) return s == 1 ? "1 segundo" : s + " segundos";
            int m = (s + 59) / 60;
            if (m < 60) return m == 1 ? "1 minuto" : m + " minutos";
            int h = (m + 59) / 60;
            return h == 1 ? "1 hora" : h + " horas";
        }

        /// <summary>Compara sin revelar por el tiempo empleado en que posicion difieren.</summary>
        public static bool Equal(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int d = 0;
            for (int i = 0; i < a.Length; i++) d |= a[i] ^ b[i];
            return d == 0;
        }
    }
}
