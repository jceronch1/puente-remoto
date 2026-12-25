// Traduccion del teclado del visor, con teclas simuladas. No instala el gancho ni toca el teclado real.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Puente.Viewer;

namespace Puente.Pruebas
{
    static class PruebaTeclado
    {
        sealed class Sink : IKeySink
        {
            public readonly List<string> Got = new List<string>();
            public void Key(int vk, int scan, int flags, int locks) { Got.Add(((flags & 2) != 0 ? "-" : "+") + vk.ToString("X2") + (scan == 0 ? "c" : "") + ((flags & 1) != 0 ? "e" : "")); }
            public void Text(string s) { Got.Add("«" + s + "»"); }
            public void ReleaseKeys() { Got.Add("suelta"); }
            public void Local(LocalKey k) { Got.Add(k.ToString()); }
            public string Take() { string s = string.Join(" ", Got); Got.Clear(); return s; }
        }

        [DllImport("user32.dll")] static extern int GetKeyboardLayoutList(int n, IntPtr[] list);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int MapVirtualKeyEx(int code, int kind, IntPtr layout);

        const int Ctrl = 0xA2, Alt = 0xA4, AltGr = 0xA5, Shift = 0xA0, Win = 0x5B;
        static Sink sink; static KeyTranslator t; static IntPtr layout;

        static void Check(string n, string expected) { string got = sink.Take(); PruebaRed.Check(n, got == expected); if (got != expected) Console.WriteLine("      esperado: " + expected + "\n      obtenido: " + got); }
        static bool Down(int vk) { return t.Handle(vk, MapVirtualKeyEx(vk, 0, layout) & 0xFF, vk == Win || vk == AltGr || (vk >= 0x21 && vk <= 0x2E), false); }
        static bool Up(int vk) { return t.Handle(vk, MapVirtualKeyEx(vk, 0, layout) & 0xFF, vk == Win || vk == AltGr || (vk >= 0x21 && vk <= 0x2E), true); }
        static bool Tap(int vk) { bool a = Down(vk); return Up(vk) & a; }

        public static int Run()
        {
            sink = new Sink(); t = new KeyTranslator(sink);
            layout = Native.Win32.GetKeyboardLayout(0); t.Layout = layout; t.Begin(0);

            Console.WriteLine("Por posición");
            bool eaten = Tap('A'); Check("una letra va al otro equipo y no a este", "+41 -41"); PruebaRed.Check("no llega a este", eaten);
            Down(Ctrl); Tap('C'); Up(Ctrl); Check("Ctrl+C", "+A2 +43 -43 -A2");
            bool here = Down(Alt) | Down(0x09); Up(0x09); Up(Alt); Check("Alt+Tab se queda aquí si no se captura", "+A4 -A4"); PruebaRed.Check("y Windows lo recibe", !here);
            here = Down(Win); Up(Win); Check("la tecla Windows también", ""); PruebaRed.Check("y Windows la recibe", !here);
            t.GrabSystem = true;
            here = Down(Alt) & Down(0x09); Up(0x09); Up(Alt); Check("capturando, Alt+Tab va al otro equipo", "+A4 +09 -09 -A4"); PruebaRed.Check("y aquí no hace nada", here);
            Down(Win); Tap('E'); Up(Win); Check("Windows+E va al otro equipo", "+5Be +45 -45 -5Be");

            Console.WriteLine("Combinaciones del propio visor");
            Down(Ctrl); Down(Alt); Tap(0x0D); Up(Alt); Up(Ctrl); Check("Ctrl+Alt+Intro: pantalla completa", "+A2 +A4 suelta FullScreen -A4 -A2");
            Down(Ctrl); Down(Alt); Tap(0x23); Up(Alt); Up(Ctrl); Check("Ctrl+Alt+Fin: Ctrl+Alt+Supr remoto", "+A2 +A4 suelta CtrlAltDel -A4 -A2");
            Down(Ctrl); Down(Alt); bool mine = Down(0x2E); Check("Ctrl+Alt+Supr real: es de este equipo y no deja teclas pulsadas allí", "+A2 +A4 suelta"); PruebaRed.Check("no se lo queda", !mine);
            t.Begin(0); sink.Take();
            Down(Win); mine = Down('L'); Check("Windows+L: lo decide la ventana", "+5Be suelta WindowsL"); PruebaRed.Check("Windows puede bloquear este equipo", !mine);
            t.Begin(0); sink.Take();
            mine = Up('A'); Check("soltar una tecla que se pulsó antes de llegar no se envía", ""); PruebaRed.Check("la recibe quien la vio pulsar", !mine);
            Down('B'); t.End(); Check("al perder el foco se suelta todo", "+42 suelta");

            // AltGr llega como un Control falso (codigo 21D) seguido del Alt derecho.
            t.Begin(0);
            t.Handle(Ctrl, 0x21D, false, false); Down(AltGr); Tap('2'); t.Handle(Ctrl, 0x21D, false, true); Up(AltGr);
            Check("AltGr no deja un Control pulsado", "+A5e +32 -32 -A5e");

            Console.WriteLine("Por carácter");
            t.ByCharacter = true; t.Begin(0);
            string upper = Letter('A', true), lower = Letter('A', false);
            Tap('A'); Check("letra", "«" + lower + "»");
            Down(Shift); Tap('A'); Up(Shift); Check("mayúscula", "+A0 «" + upper + "» -A0");
            Tap(0x0D); Check("Intro va como tecla", "+0D -0D");
            Tap(0x20); Check("espacio va como tecla", "+20c -20c".Replace("c", ""));
            Down(Ctrl); Tap('C'); Up(Ctrl); Check("un atajo manda la letra, no la posición", "+A2 +43c -43c -A2");
            Tap(0x61); Check("el teclado numérico va como tecla", "+61 -61");
            PruebaRed.Check("acento y letra se juntan", KeyTranslator.Combine('\u00B4', "a") == "á" && KeyTranslator.Combine('\u00A8', "u") == "ü" && KeyTranslator.Combine('~', "n") == "ñ");
            PruebaRed.Check("acento que no combina: van los dos", KeyTranslator.Combine('\u00B4', "x") == "\u00B4x" && KeyTranslator.Combine('`', " ") == "`");

            // Con un teclado espanol, si lo hay en este equipo: comprueba la tecla de acento de verdad.
            var list = new IntPtr[32]; int n = GetKeyboardLayoutList(32, list);
            IntPtr spanish = list.Take(n).FirstOrDefault(l => { int id = (int)((long)l >> 16) & 0xFFFF; return id == 0x0C0A || id == 0x040A; });
            if (spanish != IntPtr.Zero)
            {
                t.Layout = spanish; t.Begin(0); sink.Take();
                Tap(0xDE); Tap('A'); Check("teclado español: ´ y a dan á", "«á»");
                Tap(0xC0); Check("teclado español: ñ", "«ñ»");
                t.Handle(Ctrl, 0x21D, false, false); Down(AltGr); Tap('E'); t.Handle(Ctrl, 0x21D, false, true); Up(AltGr); Check("teclado español: AltGr+E da €", "«€»");
                Tap(0xDE); Tap(0xDE); Tap('E'); Check("dos acentos seguidos", "«´» «é»");
            }
            else Console.WriteLine("  (sin teclado español en este equipo: no se prueban sus acentos)");

            Console.WriteLine("Disposición de los teclados");
            PruebaRed.Check("español tradicional y moderno son el mismo teclado", !UI.SessionWindow.DifferentLayout(0x040A0C0A, 0x0C0A0C0A));
            PruebaRed.Check("español e inglés son distintos", UI.SessionWindow.DifferentLayout(0x040A0C0A, 0x04090409));
            return PruebaRed.Finish();
        }

        static string Letter(int vk, bool shift)
        {
            var state = new byte[256]; if (shift) state[0x10] = 0x80;
            var sb = new System.Text.StringBuilder(8);
            Native.Win32.ToUnicodeEx(vk, MapVirtualKeyEx(vk, 0, layout), state, sb, 8, 4, layout);
            return sb.ToString();
        }
    }
}
