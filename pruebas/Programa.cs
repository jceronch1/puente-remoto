// Entrada del ejecutable de pruebas: PuentePruebas.exe <prueba> [opciones]
using System;
using System.Linq;
using System.Text;
using Puente.Native;

namespace Puente.Pruebas
{
    static class Programa
    {
        [STAThread]
        static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            Win32.KeepPace(); Win32.timeBeginPeriod(1);
            Log.Console = args.Contains("-v");
            args = args.Where(a => a != "-v").ToArray();
            string name = args.Length > 0 ? args[0] : "";
            string[] rest = args.Skip(1).ToArray();
            int code = 2;
            // Los objetos graficos viven en hilos MTA, como en el programa real.
            var t = new System.Threading.Thread(delegate()
            {
                try
                {
                    switch (name)
                    {
                        case "video": code = PruebaVideo.Run(rest); break;
                        case "red": code = PruebaRed.Run(rest); break;
                        case "cifrado": PruebaCifrado.Run(rest); code = PruebaRed.Finish(); break;
                        case "internet": code = PruebaInternet.Run(rest); break;
                        case "nodo": code = PruebaNodo.Run(rest); break;
                        case "tailscale": code = PruebaTailscale.Run(rest); break;
                        case "sesion": code = PruebaSesion.Run(rest); break;
                        case "portapapeles":
                            if (rest.Length == 0) { code = PruebaPortapapeles.Launch(); break; }
                            PruebaPortapapeles.Inside(); code = PruebaRed.Finish(); break;
                        case "ventanas":
                            if (rest.Length == 0) Console.WriteLine("Falta la carpeta donde dejar las imágenes; detrás puede ir una parte: principal, internet, sesion o copias");
                            else if (rest[rest.Length - 1] == "dentro") code = PruebaVentanas.Inside(rest[0], rest.Length > 2 ? rest[1] : "");
                            else code = PruebaPortapapeles.LaunchHidden((Log.Console ? "-v " : "") + "ventanas \"" + System.IO.Path.GetFullPath(rest[0]) + "\" " + (rest.Length > 1 ? rest[1] + " " : "") + "dentro", 150000);
                            break;
                        case "agente":
                            if (rest.Length == 0) code = PruebaPortapapeles.LaunchHidden((Log.Console ? "-v " : "") + "agente dentro", 90000);
                            else if (rest[0] == "hijo") code = PruebaAgente.Child(rest.Skip(1).ToArray());
                            else if (rest[0] == "espera") { System.Threading.Thread.Sleep(60000); code = 0; }
                            else code = PruebaAgente.Inside();
                            break;
                        case "programa":
                            if (rest.Length == 0) code = PruebaPortapapeles.LaunchHidden((Log.Console ? "-v " : "") + "programa dentro", 90000); else code = PruebaPrograma.Inside();
                            break;
                        case "asomar": code = PruebaVentanas.Visible(rest[0]); break;
                        case "teclado": code = PruebaTeclado.Run(); break;
                        default: Console.WriteLine("Pruebas: video red cifrado internet nodo tailscale sesion portapapeles teclado ventanas agente programa"); break;
                    }
                }
                catch (Exception e) { Console.WriteLine("EXCEPCIÓN: " + e); code = 3; }
            });
            t.SetApartmentState(System.Threading.ApartmentState.MTA);
            t.Start(); t.Join();
            return code;
        }
    }
}
