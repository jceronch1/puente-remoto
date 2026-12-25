// Servidor de integración para el visor Android. Ejecutar únicamente con host.ps1.
#if !ANDROID_TEST_HOST
#error Compila con host.ps1 para aislar los comandos y datos del escritorio.
#endif
using System;
using System.IO;
using System.Net;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Puente.App;
using Puente.Host;
using Puente.Native;
using Puente.Net;
using Puente.Video;

namespace Puente
{
    static class AndroidHost
    {
        const string Permanent = "Prueba-Árbol-ñ42", RelayKey = "prueba-rele";
        static volatile PatternCapture pattern;

        // Para comprobar la legibilidad de un escritorio quieto sin capturar el escritorio real.
        static PatternCapture Example(Gpu gpu, string path)
        {
            using (var image = new Bitmap(path))
            {
                var capture = new PatternCapture(gpu, image.Width, image.Height, 30) { Moving = false };
                var data = image.LockBits(new Rectangle(0, 0, image.Width, image.Height),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try {
                    for (int i = 0; i < image.Height; i++)
                        Marshal.Copy(data.Scan0 + i * data.Stride, capture.Pixels, i * image.Width * 4, image.Width * 4);
                } finally { image.UnlockBits(data); }
                return capture;
            }
        }

        // Se usa en la copia temporal de HostSession, sin consultar la identidad de Windows.
        public static HostInfo Describe(HostServer server)
        {
            var h = new HostInfo { Computer = "PC de prueba", User = "Prueba",
                System = "Windows", Permissions = server.Settings.Permissions };
            h.Addresses.Add("127.0.0.1:" + server.Port);
            h.Addresses.Add(server.Settings.DeviceId);
            return h;
        }

        static void Inputs(Win32.INPUT[] list)
        {
            foreach (var item in list)
            {
                var p = pattern;
                if (item.Type == 0)
                {
                    var m = item.Mouse;
                    Console.WriteLine("MOUSE x={0} y={1} flags={2} data={3}", m.X, m.Y, m.Flags, m.Data);
                    if (p != null && (m.Flags & 2) != 0) p.NextScene();
                }
                else if (item.Type == 1)
                {
                    var k = item.Key;
                    Console.WriteLine("KEY vk={0} scan={1} flags={2}", k.Vk, (ushort)k.Scan, k.Flags);
                    if (p != null && (k.Flags & Win32.KEY_UP) == 0) p.Type();
                }
            }
        }

        [MTAThread]
        static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            int seconds = int.Parse(args[0]), port = int.Parse(args[1]), udp = int.Parse(args[2]);
            bool relay = bool.Parse(args[3]), quiet = bool.Parse(args[4]), viewOnly = bool.Parse(args[5]);
            string folder = AppDomain.CurrentDomain.BaseDirectory;
            HostServer.LoopbackOnly = true;
            RouterPort.TestTarget = new IPEndPoint(IPAddress.Loopback, 9);
            ScreenSender.TestSource = gpu => args[7] == "-" ?
                (pattern = new PatternCapture(gpu, 960, 540, 30) { Moving = !quiet }) : Example(gpu, args[7]);
            InputInjector.TestSink = Inputs;
            var settings = new Settings {
                Folder = folder, DeviceId = "123456789", Port = port,
                Salt = Convert.ToBase64String(Crypto.Random(16)), DeviceTag = Convert.ToBase64String(Crypto.Random(8)),
                InternetEnabled = false, Discoverable = udp != 0, AllowControl = !viewOnly,
                AllowAudio = false, AllowClipboard = false, AllowFiles = false
            };
            settings.SetPermanentPassword(Permanent);
            using (var hub = relay ? new RelayServer(IPAddress.Loopback, 0, RelayKey, folder) : null)
            using (var host = new HostServer(settings, false))
            {
                host.Apply();
                if (host.Port == 0) throw new IOException(host.Error);
                Discovery.TestPort = udp;
                using (var discovery = udp == 0 ? null : Discovery.Announce(settings, host.Port, false, IPAddress.Loopback))
                using (var agent = hub == null ? null : new RelayHost(host, "127.0.0.1:" + hub.Port, RelayKey))
                {
                    if (udp != 0 && discovery == null) throw new IOException("Puerto UDP ocupado.");
                    if (agent != null && !SpinWait.SpinUntil(() => agent.Online, 6000))
                        throw new IOException("No se registró el PC en el relé local. " + agent.Error);
                    Console.WriteLine("READY port={0} number={1} temporary={2} permanent={3} tag={4} relay={5} key={6} udp={7}",
                        host.Port, settings.DeviceId, host.TemporaryPassword, Permanent, settings.DeviceTag,
                        hub == null ? 0 : hub.Port, relay ? RelayKey : "-", udp);
                    HostSession active = null;
                    var gate = new object();
                    host.Changed += delegate {
                        lock (gate)
                        {
                            var current = host.Session;
                            if (current == active) return;
                            if (active != null) Console.WriteLine("SESSION closed");
                            active = current;
                            if (active != null) Console.WriteLine("SESSION open route={0} control={1}",
                                active.Relayed ? "relay" : "direct", settings.AllowControl);
                        }
                    };
                    var stop = new ManualResetEventSlim(false);
                    Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e) { e.Cancel = true; stop.Set(); };
                    double deadline = Clock.Ms + seconds * 1000;
                    while (Clock.Ms < deadline && !stop.Wait(100))
                        if (args.Length > 6 && args[6] != "-" && File.Exists(args[6])) break;
                    host.Disconnect();
                    SpinWait.SpinUntil(() => host.Session == null, 3000);
                }
            }
            Console.WriteLine("STOP");
            return 0;
        }
    }
}
