// El Tailscale escrito aqui, contra el de verdad: su servidor de coordinacion (en version de pruebas, dentro de este equipo) y su
// programa oficial como el otro equipo de la red. Se compilan con pruebas\red\compilar.ps1 y no forman parte de Puente.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Puente.App;
using Puente.Net;

namespace Puente.Pruebas
{
    static class PruebaNodo
    {
        static void Check(string n, bool ok) { PruebaRed.Check(n, ok); }
        static bool Until(int ms, Func<bool> f) { return PruebaSesion.Until(ms, f); }

        /// <summary>El programa oficial, dentro de la misma red.</summary>
        public sealed class Official : IDisposable
        {
            public readonly PruebaTailscale.Child Child; public string Status = ""; readonly string folder; public readonly int Gate;
            public Official(string name, string control)
            {
                folder = Path.Combine(PruebaSesion.Folder, "oficial-" + name); Directory.CreateDirectory(folder);
                Child = new PruebaTailscale.Child(name, Exe, "-local -dir \"" + folder + "\" -name " + name + " -control " + control + (Environment.GetEnvironmentVariable("PUENTE_LOG") != null ? " -v" : ""));
                Child.Say("{\"do\":\"start\",\"port\":0,\"secret\":\"00112233445566778899aabbccddeeff\",\"listen\":21900}");
                string g = Child.Wait("{\"is\":\"gate\"", 10000); if (g != null) Gate = RelayWire.Int(TailAccount.Parse(Encoding.UTF8.GetBytes("{\"is\":\"gate\"" + g)), "port");
            }
            /// <summary>PUENTE_OFICIAL es para usar siempre la misma copia: Windows pregunta por cada una si puede usar la red.</summary>
            public static string Exe { get { return Environment.GetEnvironmentVariable("PUENTE_OFICIAL") ?? PruebaTailscale.Bin("OficialPrueba.exe"); } }
            public string Folder { get { return folder; } }
            /// <summary>Le pide que llame a otro de la manera que se diga: "disco" o "ICMP". Devuelve por donde ha llegado, o null.</summary>
            public string Ping(string to, string kind)
            {
                Child.Say("{\"do\":\"ping\",\"to\":\"" + to + "\",\"kind\":\"" + kind + "\"}"); string l = Child.Wait("{\"is\":\"pong\"", 6000); if (l == null) return null;
                Dictionary<string, object> d = TailAccount.Parse(Encoding.UTF8.GetBytes("{\"is\":\"pong\"" + l)); return RelayWire.Text(d, "error") != "" ? null : kind == "ICMP" ? "sí" : RelayWire.Text(d, "from");
            }

            /// <summary>Lo que dice de la red, cuando cumpla algo.</summary>
            public bool Says(int ms, Func<Dictionary<string, object>, bool> ok)
            {
                return Until(ms, delegate
                {
                    Child.Say("{\"do\":\"status\"}"); string l = Child.Wait("{\"is\":\"status\"", 1000); if (l == null) return false;
                    Status = l; return ok(TailAccount.Parse(Encoding.UTF8.GetBytes("{\"is\":\"status\"" + l)));
                });
            }
            /// <summary>Su parte del estado, venga como venga envuelto.</summary>
            public static Dictionary<string, object> Net(Dictionary<string, object> d) { return TailBook.Part(d, "status") ?? TailBook.Part(d, "net") ?? d; }
            public bool Enter(PruebaTailscale.Child control)
            {
                string page = "";
                if (!Says(20000, d => (page = RelayWire.Text(Net(d), "AuthURL")) != "" || RelayWire.Text(Net(d), "BackendState") == "Running")) return false;
                if (page != "") control.Say(page);
                return Says(20000, d => RelayWire.Text(Net(d), "BackendState") == "Running");
            }
            public void Dispose() { Child.Dispose(); }
        }

        static Settings New(string name) { string f = Path.Combine(PruebaSesion.Folder, name); Directory.CreateDirectory(f); return Settings.Load(f, false); }

        static void Account()
        {
            Console.WriteLine("La cuenta");
            using (var control = new PruebaTailscale.Child("servidor", PruebaTailscale.Bin("RedPrueba.exe"), ""))
            {
                string url = "http" + control.Wait("http", 15000); Settings s = New("cuenta"); string folder = Path.Combine(s.Folder, "identidad"); byte[] disco = Curve25519.Public(Curve25519.NewPrivate());
                var me = new TailIdentity(s, folder); int changes = 0;
                using (var a = new TailAccount(url, me, "cuenta-prueba", disco, () => Interlocked.Increment(ref changes)))
                {
                    double t = Clock.Ms;
                    Check("da la página para iniciar la sesión", Until(10000, () => a.Page != "") && a.Map == null && me.Node == null);
                    Console.WriteLine("     en {0:0} ms", Clock.Ms - t); string page = a.Page;
                    Thread.Sleep(1000); Check("y espera sin cambiarla", a.Page == page && a.Error == "");
                    t = Clock.Ms; control.Say(page);
                    Check("al aceptarla, entra en la red", Until(10000, () => a.Map != null) && a.Page == "" && a.Map.Own != null && a.Map.Approved && me.Node != null);
                    if (a.Map == null) return;
                    Console.WriteLine("     en {0:0} ms, con la dirección {1}, {2} servidores de reserva y {3} reglas", Clock.Ms - t, a.Map.Own, a.Map.Regions.Count, a.Map.Rules.Count);
                    Check("sabe los servidores de reserva", a.Map.Regions.Count == 1 && a.Map.Regions[1].Servers.Count == 1 && a.Map.Regions[1].Servers[0].Stun > 0 && a.Map.Regions[1].Servers[0].Port > 0);
                    Check("y quién puede entrar", a.Map.Rules.Exists(r => r.Allows(TailRule.Number(IPAddress.Parse("100.64.0.9")), 21900)));
                    Check("las claves quedan guardadas, y cifradas", File.Exists(Path.Combine(folder, "claves.json")) && !File.ReadAllText(Path.Combine(folder, "claves.json")).Contains(Convert.ToBase64String(me.Node).Substring(0, 20)));

                    using (var o = new Official("oficial", url))
                    {
                        Check("el programa oficial entra en la misma red", o.Enter(control));
                        Check("y aparece en la lista", Until(10000, () => a.Map.Peers.Count == 1 && a.Map.Peers[0].Online && a.Map.Peers[0].Disco != null)); if (a.Map.Peers.Count == 0) return;
                        Check("con su región y por dónde se llega a él", Until(10000, () => a.Map.Peers[0].Home == 1 && a.Map.Peers[0].At.Count > 0)); TailPeer p = a.Map.Peers[0];
                        Console.WriteLine("     {0} ({1}) {2}, región {3}, {4}", p.Name, p.System, p.Own, p.Home, string.Join(" ", p.At));
                        // Lo que se cuenta de aqui tiene que llegarle.
                        a.Tell(new List<KeyValuePair<Ep, int>> { new KeyValuePair<Ep, int>(new Ep(IPAddress.Parse("127.0.0.1"), 4321), 1) }, new Dictionary<string, object> { { "PreferredDERP", 1 }, { "WorkingUDP", true } });
                        Func<Dictionary<string, object>, Dictionary<string, object>> seen = d => { Dictionary<string, object> all = TailBook.Part(Official.Net(d), "Peer"); return all == null || all.Count == 0 ? null : all.Values.First() as Dictionary<string, object>; };
                        Check("él ve este equipo, su región y su dirección", o.Says(10000, d => seen(d) != null && RelayWire.Text(seen(d), "Relay") == "test" && RelayWire.Text(seen(d), "HostName") == "cuenta-prueba")); if (!o.Status.Contains("cuenta-prueba")) Console.WriteLine(o.Status);
                    }
                }
                Console.WriteLine("Al volver");
                byte[] before = me.Node; var again = new TailIdentity(s, folder);
                Check("las claves se recuperan", again.Node != null && Util.Equal(before, again.Node) && Util.Equal(me.Machine, again.Machine) && again.Install == me.Install);
                using (var a = new TailAccount(url, again, "cuenta-prueba", disco, delegate { }))
                {
                    double t = Clock.Ms; Check("entra sin preguntar", Until(10000, () => a.Map != null || a.Page != "") && a.Page == ""); Console.WriteLine("     en {0:0} ms", Clock.Ms - t);
                    a.Moved(); Thread.Sleep(300); bool kept = a.Map != null; Check("al cambiar de red vuelve a conectar, sin olvidar lo que sabía", kept && a.Error == "");
                    Thread.Sleep(1000); Check("al salir de la cuenta avisa al servidor", a.Leave(5000) && again.Node == null);
                }
            }
            Console.WriteLine("Sin servidor");
            using (var a = new TailAccount("http://127.0.0.1:1", new TailIdentity(New("sin"), Path.Combine(PruebaSesion.Folder, "sin")), "sin", new byte[32], delegate { }))
                Check("dice qué pasa: " + (Until(10000, () => a.Error != "") ? a.Error : ""), a.Error != "" && a.Map == null && a.Page == "");
        }

        // ------------------------------------------------------------ el trafico

        /// <summary>Un puerto UDP del programa oficial, como si fuera de este.</summary>
        sealed class Theirs : Datagrams
        {
            readonly Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            public Theirs(int gate)
            {
                s.NoDelay = true; s.ReceiveBufferSize = s.SendBufferSize = 1 << 20; s.Connect(IPAddress.Loopback, gate);
                var h = new byte[17]; for (int i = 0; i < 16; i++) h[i] = (byte)(i * 0x11); h[16] = (byte)'U'; s.Send(h);
                Util.Start("oficial", ThreadPriority.AboveNormal, delegate
                {
                    try
                    {
                        while (true)
                        {
                            byte[] n = TailscaleNode.Take(s, 2), f = TailscaleNode.Take(s, n[0] | n[1] << 8), d = new byte[MaxSize]; Ep from; Buffer.BlockCopy(f, 1 + f[0], d, 0, f.Length - 1 - f[0]);
                            Action<Ep, byte[], int> r = Received; if (r != null && TailBook.Place(Encoding.ASCII.GetString(f, 1, f[0]), out from)) r(from, d, f.Length - 1 - f[0]);
                        }
                    }
                    catch (IOException) { } catch (SocketException) { } catch (ObjectDisposedException) { }
                });
            }
            public override bool Has(bool six) { return !six; }
            public override int Port(bool six) { return six ? 0 : 1; }
            public override void Send(Ep to, byte[] data, int size)
            {
                byte[] who = Encoding.ASCII.GetBytes(to.ToString()), f = new byte[3 + who.Length + size]; int all = f.Length - 2; f[0] = (byte)all; f[1] = (byte)(all >> 8); f[2] = (byte)who.Length;
                Buffer.BlockCopy(who, 0, f, 3, who.Length); Buffer.BlockCopy(data, 0, f, 3 + who.Length, size);
                try { lock (s) s.Send(f); } catch (SocketException) { } catch (ObjectDisposedException) { }
            }
            public override void Dispose() { s.Close(); }
        }

        // El otro equipo, con el programa oficial, y este, con el Tailscale de Puente, en la misma red.
        sealed class Pair : IDisposable
        {
            public readonly PruebaTailscale.Child Control; public Official Other; public TailscaleNode Here; public readonly Settings Settings; public readonly string Url;
            public readonly List<Socket> Arrived = new List<Socket>(); public IPAddress From; public int Asked; public Ep Mine, His; public readonly bool Ok;

            public Pair(string name, bool router = false)
            {
                this.router = router;
                Control = new PruebaTailscale.Child("servidor", PruebaTailscale.Bin("RedPrueba.exe"), ""); Url = "http" + Control.Wait("http", 15000); TailscaleNode.TestControl = Url; Host.HostServer.LoopbackOnly = true;
                Settings = New(name); Other = new Official("oficial", Url); Turn(null);
                Until(15000, () => Here.LoginUrl != ""); Control.Say(Here.LoginUrl); double t = Clock.Ms;
                Ok = Until(15000, () => Here.Net.State == TailscaleState.Running) && Other.Enter(Control); Check("los dos entran en la red", Ok); if (!Ok) return;
                Mine = new Ep(IPAddress.Parse(Here.Net.Own), 21900);
                Check("y este ve al otro", Until(10000, () => Here.Net.Peers.Count == 1)); if (Here.Net.Peers.Count == 0) { Ok = false; return; }
                His = new Ep(Here.Net.Peers[0], 21900);
            }
            readonly bool router;
            public void Turn(TailscaleNode before)
            {
                Here = new TailscaleNode(Settings, "puente-prueba", router, before, delegate { }, delegate(Socket s, IPAddress from) { lock (Arrived) { Arrived.Add(s); From = from; } }, delegate(byte[] q) { Interlocked.Increment(ref Asked); return q.Reverse().ToArray(); });
            }
            public void Say(Ep to, byte[] d) { Other.Child.Say("{\"do\":\"send\",\"to\":\"" + to + "\",\"data\":\"" + Convert.ToBase64String(d) + "\"}"); }
            /// <summary>Lo siguiente que le llega.</summary>
            public byte[] Got(int ms, out Ep from)
            {
                from = new Ep(); string l = Other.Child.Wait("{\"is\":\"data\"", ms); if (l == null) return null;
                Dictionary<string, object> d = TailAccount.Parse(Encoding.UTF8.GetBytes("{\"is\":\"data\"" + l)); TailBook.Place(RelayWire.Text(d, "from"), out from); return Convert.FromBase64String(RelayWire.Text(d, "data"));
            }
            /// <summary>Por donde cree el otro que llega aqui: su direccion, o "" si es por el servidor.</summary>
            public string Path() { string at = "?"; Other.Says(3000, d => { Dictionary<string, object> all = TailBook.Part(Official.Net(d), "Peer"); if (all == null || all.Count == 0) return false; at = RelayWire.Text((Dictionary<string, object>)all.Values.First(), "CurAddr"); return true; }); return at; }
            public string Way { get { return Here.Traffic.Path(His.Address); } }
            public void Dispose() { if (Here != null) Here.Dispose(); Other.Dispose(); Control.Dispose(); TailNet.TestNoDirect = false; }
        }

        // Lo que pasa a los seis meses, y en las cuentas donde alguien tiene que aprobar cada equipo.
        static void Expiry()
        {
            Console.WriteLine("Sesiones que caducan");
            using (var control = new PruebaTailscale.Child("servidor", PruebaTailscale.Bin("RedPrueba.exe"), ""))
            {
                TailscaleNode.TestControl = "http" + control.Wait("http", 15000); Host.HostServer.LoopbackOnly = true; control.Say("exigir"); Settings s = New("caduca"); int changes = 0;
                using (var n = new TailscaleNode(s, "puente-prueba", false, null, () => Interlocked.Increment(ref changes), (x, f) => x.Close(), q => null))
                {
                    Until(15000, () => n.LoginUrl != ""); control.Say(n.LoginUrl);
                    Check("si hay que aprobar el equipo, lo dice", Until(10000, () => n.Net.Approval) && n.Net.State == TailscaleState.NeedsLogin && n.LoginUrl == "");
                    control.Say("aprobar"); Check("y al aprobarlo entra solo", Until(10000, () => n.Net.State == TailscaleState.Running)); string own = n.Net.Own; TailNet before = n.Traffic; int seen = changes;
                    Thread.Sleep(1500); Check("mientras no pasa nada, no avisa de nada", changes == seen);
                    control.Say("caducar"); Check("al caducar la sesión pide iniciarla otra vez", Until(15000, () => n.LoginUrl != "") && n.Net.State == TailscaleState.NeedsLogin);
                    string page = n.LoginUrl; Thread.Sleep(1500); Check("con una sola página", n.LoginUrl == page && n.Error == "");
                    control.Say("valer"); control.Say(page);
                    Check("y vuelve, con la misma dirección", Until(15000, () => n.Net.State == TailscaleState.Running) && n.Net.Own == own && n.Traffic != null && n.Traffic != before);
                }
                var again = new TailIdentity(s, Path.Combine(s.Folder, @"tailscale\identidad")); Check("la clave nueva queda guardada", again.Node != null);

                Console.WriteLine("Desde las versiones anteriores"); string url = TailscaleNode.TestControl; Settings old = New("anterior"); string own2;
                string at = Path.Combine(old.Folder, @"tailscale\identidad"); Directory.CreateDirectory(at);
                using (var o = new Official("anterior", url)) { control.Say("aprobar"); o.Says(20000, d => RelayWire.Text(Official.Net(d), "AuthURL") != ""); Check("el programa que usaban inicia la sesión", o.Enter(control) || Again(o, control)); own2 = Regex.Match(o.Status, "\"TailscaleIPs\":\\[\"([\\d.]+)").Groups[1].Value; Copy(o.Folder, at); }
                File.WriteAllText(Path.Combine(old.Folder, @"tailscale\PuenteRed.exe"), "el que sacaba la 1.0"); Check("ha dejado sus claves", File.Exists(Path.Combine(at, "tailscaled.state")));
                using (var n = new TailscaleNode(old, "puente-prueba", false, null, delegate { }, (x, f) => x.Close(), q => null))
                    Check("Puente sigue con esa sesión, sin pedir nada", Until(15000, () => n.Net.State == TailscaleState.Running || n.LoginUrl != "") && n.LoginUrl == "" && n.Net.Own == own2 && own2 != "");
                string[] left = Directory.GetFileSystemEntries(Path.GetDirectoryName(at), "*", SearchOption.AllDirectories); Check("y no deja nada de lo anterior", left.All(f => f == at || Path.GetFileName(f).StartsWith("claves.json")) && left.Length > 1); if (left.Length > 3) Console.WriteLine("     " + string.Join(" ", left));

                // El servicio guarda las suyas de otra manera, porque lo abre otra cuenta de Windows.
                Settings service = Settings.Load(Path.Combine(PruebaSesion.Folder, "servicio"), true); TailscaleNode.CopyIdentity(old, service);
                var here = new TailIdentity(old, at); var there = new TailIdentity(service, Path.Combine(service.Folder, @"tailscale\identidad"));
                Check("el servicio sigue con la sesión de quien lo instala", here.Node != null && there.Node != null && Util.Equal(here.Node, there.Node) && Util.Equal(here.Machine, there.Machine));
                File.WriteAllText(Path.Combine(at, "tailscaled.state"), "{\"_current-profile\":\"no es base64\""); foreach (string f in Directory.GetFiles(at, "claves.json*")) File.Delete(f);
                Check("si no se entienden las claves, empieza de nuevo", new TailIdentity(old, at).Node == null);
            }
        }
        static bool Again(Official o, PruebaTailscale.Child control) { control.Say("aprobar"); return o.Says(10000, d => RelayWire.Text(Official.Net(d), "BackendState") == "Running"); }
        static void Copy(string from, string to) { foreach (string f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f))); foreach (string d in Directory.GetDirectories(from)) { string x = Path.Combine(to, Path.GetFileName(d)); Directory.CreateDirectory(x); Copy(d, x); } }

        static byte[] Pattern(int size, int seed) { var b = new byte[size]; new Random(seed).NextBytes(b); return b; }

        // Envia mb por un lado y comprueba lo que sale por el otro.
        static double Move(Socket a, Socket b, int mb, int seed)
        {
            byte[] block = Pattern(1 << 20, seed); double t = Clock.Ms;
            Util.Start("envia", ThreadPriority.Normal, delegate { try { for (int i = 0; i < mb; i++) { var m = (byte[])block.Clone(); m[0] = (byte)i; for (int at = 0; at < m.Length; ) at += a.Send(m, at, m.Length - at, SocketFlags.None); } } catch (SocketException) { } catch (ObjectDisposedException) { } });
            b.ReceiveTimeout = 20000;
            try { for (int i = 0; i < mb; i++) { byte[] m = TailscaleNode.Take(b, 1 << 20); block[0] = (byte)i; if (!Util.Equal(m, block)) return -1; } } catch (SocketException) { return -2; } catch (IOException) { return -3; }
            return mb / ((Clock.Ms - t) / 1000);
        }

        static void Data()
        {
            Console.WriteLine("Los datos");
            using (var p = new Pair("datos"))
            {
                if (!p.Ok) return; Ep from; byte[] d = Pattern(300, 1), got = null; double t = Clock.Ms;
                using (TailPort port = p.Here.Traffic.Listen(0))
                {
                    var back = new System.Collections.Concurrent.ConcurrentQueue<byte[]>(); port.Received = (f, b, n) => { if (f.Equals(p.His)) back.Enqueue(ControlChannel.Part(b, 0, n)); };
                    port.Send(p.His, d, d.Length); got = p.Got(10000, out from);
                    Check("lo que sale de aquí le llega", got != null && Util.Equal(got, d) && from.Address.Equals(p.Mine.Address) && from.Port == port.Port(false)); Console.WriteLine("     el primero, en {0:0} ms", Clock.Ms - t);
                    if (got == null) { Console.WriteLine(p.Path()); return; }
                    t = Clock.Ms; p.Say(from, Pattern(40, 2)); byte[] r = null;
                    Check("y su respuesta vuelve", Until(5000, () => back.TryDequeue(out r)) && Util.Equal(r, Pattern(40, 2))); Console.WriteLine("     en {0:0} ms", Clock.Ms - t);
                    foreach (int size in new[] { 1, 15, 16, 17, 1000, 1200, 1232 }) { d = Pattern(size, size); port.Send(p.His, d, size); got = p.Got(3000, out from); if (got == null || !Util.Equal(got, d)) { Check("con " + size + " bytes", false); break; } }
                    Check("de cualquier tamaño", got != null && got.Length == 1232);
                }
                Check("al cerrar un puerto ya no se le contesta", p.Asked == 0);
                p.Say(p.Mine, Encoding.ASCII.GetBytes("hola")); got = p.Got(5000, out from);
                Check("a lo que pregunta se le contesta", got != null && Encoding.ASCII.GetString(got) == "aloh" && from.Equals(p.Mine) && p.Asked == 1);
                t = Clock.Ms; Check("este encuentra el camino directo", Until(6000, () => p.Way != "")); Console.WriteLine("     en {0:0} ms: {1}", Clock.Ms - t, p.Way);
                Check("y el otro también", Until(6000, () => p.Path() != "")); Console.WriteLine("     {0}", p.Path()); if (p.Way == "") return;
                string way = p.Other.Ping(p.Here.Net.Own, "disco"); Check("lo comprueba con \"tailscale ping\"", way != null && way.StartsWith("127.0.0.1:")); Check("y con un ping normal", p.Other.Ping(p.Here.Net.Own, "ICMP") != null);
                Links(p, "directo", 100);

                Console.WriteLine("Por el servidor");
                TailNet.TestNoDirect = true; Check("sin camino directo, los dos pasan al servidor", Until(15000, () => p.Way == "" && p.Path() == "")); Console.WriteLine("     {0} {1}", p.Way, p.Path());
                p.Say(p.Mine, Encoding.ASCII.GetBytes("oro")); got = p.Got(5000, out from); Check("y siguen hablando", got != null && Encoding.ASCII.GetString(got) == "oro" && p.Asked == 2);
                Links(p, "servidor", 40);
                TailNet.TestNoDirect = false; t = Clock.Ms;
                Check("al recuperarse vuelven al directo", Until(40000, () => { p.Say(p.Mine, new byte[] { 1 }); Thread.Sleep(400); return p.Way != "" && p.Path() != ""; })); Console.WriteLine("     en {0:0.0} s", (Clock.Ms - t) / 1000);
            }
        }

        // Una conexion como las de Puente, en cada sentido.
        static void Links(Pair p, string name, int mb)
        {
            var theirs = new Theirs(p.Other.Gate); double t = Clock.Ms; UdpLink l = PrivateDoor.Call(theirs, p.Mine, 10000, null);
            Check(name + ": llama el otro", l != null && Until(5000, () => p.Arrived.Count > 0) && p.From.Equals(p.His.Address)); if (l == null || p.Arrived.Count == 0) return; Console.WriteLine("     conecta en {0:0} ms", Clock.Ms - t);
            using (Socket a = l.Bridge()) using (Socket b = p.Arrived[0])
            {
                p.Arrived.Clear(); double go = Move(a, b, mb, 1), come = Move(b, a, mb, 2); Console.WriteLine("     llegan {0:0.0} MB/s, salen {1:0.0} MB/s, ida y vuelta {2:0.0} ms, repetido {3:0.00} %", go, come, l.Rtt, l.BytesSent == 0 ? 0 : 100.0 * l.BytesRepeated / l.BytesSent);
                Check("todo llega entero", go > 0 && come > 0);
            }
            // Al reves: para eso el otro tiene que decir primero en que puerto espera.
            theirs = new Theirs(p.Other.Gate); var sockets = new List<Socket>(); var door = new PrivateDoor(theirs, (s, f) => { lock (sockets) sockets.Add(s); }); Ep at = new Ep();
            theirs.Received = (f, b, n) => door.Receive(f, b, n);
            TailPort port = p.Here.Traffic.Listen(0); port.Received = (f, b, n) => at = f; port.Send(p.His, new byte[] { 7 }, 1); Ep me; p.Got(3000, out me); // para que se sepa desde donde
            Until(3000, () => { theirs.Send(me, new byte[] { 8 }, 1); Thread.Sleep(50); return !at.Empty; });
            if (at.Empty) { TailPort open = p.Here.Traffic.Listen(4000); open.Received = (f, b, n) => at = f; Until(3000, () => { theirs.Send(new Ep(p.Mine.Address, 4000), new byte[] { 8 }, 1); Thread.Sleep(50); return !at.Empty; }); open.Dispose(); }
            port.Dispose(); if (at.Empty) { Check(name + ": el puerto del otro", false); return; }
            t = Clock.Ms; l = PrivateDoor.Call(p.Here.Traffic.Listen(0), at, 10000, null); Check(name + ": llama este", l != null && Until(5000, () => sockets.Count > 0)); if (l == null || sockets.Count == 0) return; Console.WriteLine("     conecta en {0:0} ms", Clock.Ms - t);
            using (Socket a = l.Bridge()) using (Socket b = sockets[0]) { double go = Move(a, b, mb, 3); Console.WriteLine("     salen {0:0.0} MB/s", go); Check("también entero", go > 0); }
            door.Dispose(); theirs.Dispose();
        }

        // Las claves se renuevan cada dos minutos: no se tiene que perder nada. first dice quien empieza, que es quien las renueva.
        static void Renewal(bool here)
        {
            Console.WriteLine("Renovar las claves, " + (here ? "este" : "el otro"));
            using (var p = new Pair("claves" + here))
            {
                if (!p.Ok) return; Ep from; byte[] got; int sent = 0, lost = 0; double worst = 0, end = Clock.Ms + 135000;
                using (TailPort port = p.Here.Traffic.Listen(0))
                {
                    port.Received = delegate { };
                    if (here) { port.Send(p.His, new byte[] { 9 }, 1); p.Got(5000, out from); }
                    while (Clock.Ms < end)
                    {
                        double t = Clock.Ms; byte[] q = BitConverter.GetBytes(sent++); p.Say(p.Mine, q); got = p.Got(1000, out from);
                        if (got == null || !Util.Equal(got, q.Reverse().ToArray())) { lost++; Console.WriteLine("     se pierde uno a los {0:0.0} s", 135 - (end - Clock.Ms) / 1000); while (p.Got(300, out from) != null) { } }
                        worst = Math.Max(worst, Clock.Ms - t); Thread.Sleep(20);
                    }
                }
                Console.WriteLine("     {0} preguntas, {1} perdidas, la más lenta {2:0} ms", sent, lost, worst); Check("no se pierde nada", lost == 0 && sent > 1000);
            }
        }

        static void Restart()
        {
            Console.WriteLine("Reinicios");
            using (var p = new Pair("reinicio"))
            {
                if (!p.Ok) return; Ep from; Func<string, bool> ask = delegate(string s) { byte[] q = Encoding.ASCII.GetBytes(s); p.Say(p.Mine, q); for (byte[] g; (g = p.Got(1500, out from)) != null; ) if (Util.Equal(g, q.Reverse().ToArray())) return true; return false; };
                Check("hablan", ask("uno") || ask("dos"));
                Console.WriteLine("  Este se cierra y se abre"); double t = Clock.Ms; TailscaleNode old = p.Here; p.Turn(old); old.Dispose();
                Check("sigue en la cuenta", Until(10000, () => p.Here.Net.State == TailscaleState.Running) && p.Here.Net.Own == p.Mine.Address.ToString()); int n = 0;
                Check("y el otro vuelve a encontrarlo", Until(30000, () => ask("abc" + n++))); Console.WriteLine("     en {0:0.0} s", (Clock.Ms - t) / 1000);
                Console.WriteLine("  El otro se cierra de golpe y se abre"); p.Other.Dispose(); t = Clock.Ms; p.Other = new Official("oficial", p.Url); Check("sigue en la cuenta", p.Other.Enter(p.Control));
                using (TailPort port = p.Here.Traffic.Listen(0))
                {
                    port.Received = delegate { }; byte[] d = Encoding.ASCII.GetBytes("vuelve");
                    Check("y este vuelve a encontrarlo", Until(30000, () => { port.Send(p.His, d, d.Length); byte[] g = p.Got(400, out from); return g != null && Util.Equal(g, d); })); Console.WriteLine("     en {0:0.0} s", (Clock.Ms - t) / 1000);
                }
                Check("y al revés", ask("otra") || ask("vez"));
                Console.WriteLine("  Salir"); p.Here.Forget(); Check("al salir borra las claves", Until(10000, () => !Directory.Exists(Path.Combine(p.Settings.Folder, @"tailscale\identidad"))));
                p.Turn(p.Here); Check("y para volver hay que iniciar sesión", Until(15000, () => p.Here.LoginUrl != "") && p.Here.Net.State == TailscaleState.NeedsLogin);
            }
        }

        // Si se deja que Puente abra un puerto en el router, tambien por ahi se llega a este equipo.
        static void Router()
        {
            Console.WriteLine("Con un puerto en el router"); 
            using (var r = new RouterFalso())
            {
                RouterPort.TestTarget = r.At;
                using (var p = new Pair("router", true))
                {
                    if (!p.Ok) return; Func<RouterFalso.Entry> mine = () => { lock (r.Map) return r.Map.Values.FirstOrDefault(e => e.Protocol == "UDP"); };
                    Check("lo abre para UDP", Until(6000, () => mine() != null) && r.Count == 1 && mine().Client == "127.0.0.1"); if (mine() == null) return; int port; lock (r.Map) port = r.Map.Keys.First();
                    string at = r.PublicIp + ":" + port; Settings s = New("otro-mas");
                    using (var a = new TailAccount(p.Url, new TailIdentity(s, s.Folder), "otro-mas", Curve25519.Public(Curve25519.NewPrivate()), delegate { }))
                    {
                        Until(10000, () => a.Page != ""); p.Control.Say(a.Page);
                        Check("y los demás se enteran", Until(10000, () => a.Map != null && a.Map.Peers.Any(x => x.Own.Equals(p.Mine.Address) && x.At.Any(e => e.ToString() == at))));
                    }
                    p.Here.Dispose(); Check("al cerrar lo quita", Until(4000, () => r.Count == 0));
                }
                RouterPort.TestTarget = PruebaSesion.NoRouter;
            }
        }

        // ------------------------------------------------------------ routers

        // Un equipo con el Tailscale de Puente en una red simulada. Lo que el servidor contaria a cada uno del otro se lo dicen ellos.
        sealed class Side : IDisposable
        {
            readonly byte[] key = Curve25519.NewPrivate(), disco = Curve25519.NewPrivate(); public readonly IPAddress Own; public readonly TailNet Net; public Side Other; readonly TailRegion[] regions;
            List<KeyValuePair<Ep, int>> at = new List<KeyValuePair<Ep, int>>(); int home; public volatile bool Knows;
            public Side(Datagrams udp, string own, TailRegion[] regions)
            {
                Own = IPAddress.Parse(own); this.regions = regions;
                Net = new TailNet(key, disco, udp, delegate(List<KeyValuePair<Ep, int>> l, Dictionary<string, object> d) { at = l; home = (int)d["PreferredDERP"]; Util.Start("cuenta", ThreadPriority.Normal, delegate { Thread.Sleep(150); Other.Learn(); }); });
            }
            public void Learn()
            {
                var m = new TailMap(); m.Own = Own; m.Approved = true; foreach (TailRegion r in regions) m.Regions[r.Id] = r;
                var p = new TailPeer(); p.Id = 1; p.Key = Curve25519.Public(Other.key); p.Disco = Curve25519.Public(Other.disco); p.Own = Other.Own; p.Name = Other.Own.ToString(); p.Home = Other.home; p.Online = true; p.At.AddRange(Other.at.Select(x => x.Key)); m.Peers.Add(p);
                var all = new Dictionary<string, object> { { "IP", "*" }, { "Ports", new Dictionary<string, object> { { "First", 0 }, { "Last", 65535 } } } };
                m.Rules.Add(TailRule.Read(new Dictionary<string, object> { { "SrcIPs", new object[] { "*" } }, { "DstPorts", new object[] { all } } }, TailRule.Number(Own))); Net.Use(m); if (p.Home != 0) Knows = true;
            }
            public void Dispose() { Net.Dispose(); }
        }

        // Lo que contesta un servidor STUN: con que direccion se ve a quien pregunta.
        static byte[] Seen(Ep who, byte[] q, int n)
        {
            if (n < 20) return null; byte[] a = who.Address.GetAddressBytes(), r = new byte[28 + a.Length]; r[0] = r[1] = 1; r[3] = (byte)(8 + a.Length); Buffer.BlockCopy(q, 4, r, 4, 16);
            int port = who.Port ^ 0x2112; r[21] = 0x20; r[23] = (byte)(4 + a.Length); r[25] = (byte)(a.Length == 4 ? 1 : 2); r[26] = (byte)(port >> 8); r[27] = (byte)port; for (int i = 0; i < a.Length; i++) r[28 + i] = (byte)(a[i] ^ r[4 + i]);
            return r;
        }

        // direct: si tienen que verse directamente. Null si depende de la suerte.
        static string Behind(string name, TailServer real, bool? direct, Action<RedSimulada.Casa> a, Action<RedSimulada.Casa> b, bool restart)
        {
            var text = new StringBuilder(); bool ok = true; Action<string, bool> check = (what, good) => { if (!good) { ok = false; text.AppendLine("     FALLO: " + what); } };
            using (var net = new RedSimulada())
            {
                var regions = new TailRegion[2];
                for (int i = 0; i < 2; i++)
                {
                    var s = new TailServer { Host = real.Host, Cert = real.Cert, Four = real.Four, Six = "2001:db8:5::" + (i + 1), TestAddress = "192.0.2.1" + i, Port = real.Port, Stun = 3478, Insecure = true };
                    regions[i] = new TailRegion { Id = i + 1, Name = "R" + i }; regions[i].Servers.Add(s);
                    foreach (string ip in new[] { s.TestAddress, s.Six }) net.Servidor(new Ep(IPAddress.Parse(ip), 3478), 5 + 40 * i, Seen);
                }
                RedSimulada.Casa ca = net.Nueva("a", a), cb = net.Nueva("b", b);
                using (var x = new Side(net.Abrir(ca), "100.64.0.1", regions)) using (var y = new Side(net.Abrir(cb), "100.64.0.2", regions))
                {
                    x.Other = y; y.Other = x; double begin = Clock.Ms; x.Learn(); y.Learn();
                    check("no conecta con la reserva", Until(12000, () => x.Net.Reachable && y.Net.Reachable && x.Knows && y.Knows)); double ready = Clock.Ms - begin;
                    TailPort p = x.Net.Listen(0), q = y.Net.Listen(21900); q.Received = (from, d, n) => q.Send(from, d, n); int sent = 0, got = 0; double first = 0, last = 0, gap = 0; bool stop = false; var there = new Ep(y.Own, 21900);
                    p.Received = (from, d, n) => { double now = Clock.Ms; if (got++ == 0) first = now; else if (now - last > gap) gap = now - last; last = now; };
                    begin = Clock.Ms; Thread t = Util.Start("envia", ThreadPriority.Normal, delegate { var d = new byte[200]; while (!stop) { p.Send(there, d, d.Length); sent++; Thread.Sleep(20); } });
                    check("no llega nada", Until(5000, () => got > 0)); bool found = Until(direct == true ? 15000 : 12000, () => x.Net.Path(y.Own) != "" && y.Net.Path(x.Own) != ""); double took = Clock.Ms - begin;
                    text.AppendFormat(System.Globalization.CultureInfo.CurrentCulture, "     preparado en {0:0.0} s, primera respuesta en {1:0} ms, {2}", ready / 1000, first - begin, found ? string.Format("directo a los {0:0.0} s por {1}", took / 1000, x.Net.Path(y.Own)) : "sigue por la reserva").AppendLine();
                    if (direct != null) check(direct == true ? "no se ven directamente" : "no debería poder", found == direct);
                    if (restart)
                    {
                        Thread.Sleep(1000); gap = 0; begin = Clock.Ms; net.Reiniciar(ca, "198.51.100.77"); string old = x.Net.Path(y.Own); int before = got; Thread.Sleep(500); before = got;
                        check("no vuelve a llegar nada", Until(12000, () => got > before + 5)); double back = Clock.Ms - begin; Thread.Sleep(7000);
                        bool again = Until(40000, () => x.Net.Path(y.Own) != "" && y.Net.Path(x.Own).StartsWith("198.51.100.77")); text.AppendFormat("     tras reiniciar el router, sin respuesta {0:0.0} s; directo otra vez a los {1:0.0} s", gap / 1000, (Clock.Ms - begin) / 1000).AppendLine(); check("no vuelve al camino directo", again);
                    }
                    Thread.Sleep(1500); stop = true; t.Join(); Thread.Sleep(400); if (!restart) { text.AppendFormat("     {0} de {1} con respuesta, la espera más larga {2:0} ms", got, sent, gap).AppendLine(); check("se pierden", got > sent * 0.97 && gap < 700); }
                }
            }
            return (ok ? "+" : "-") + name + "\n" + text;
        }

        static void Routers()
        {
            Console.WriteLine("Cada equipo detrás de su router"); TailServer real = null; Host.HostServer.LoopbackOnly = true;
            using (var control = new PruebaTailscale.Child("servidor", PruebaTailscale.Bin("RedPrueba.exe"), ""))
            {
                string url = "http" + control.Wait("http", 15000); TailscaleNode.TestControl = url; Settings s = New("mapa");
                using (var a = new TailAccount(url, new TailIdentity(s, s.Folder), "mapa", Curve25519.Public(Curve25519.NewPrivate()), delegate { })) { Until(10000, () => a.Page != ""); control.Say(a.Page); if (Until(10000, () => a.Map != null && a.Map.Regions.Count > 0)) real = a.Map.Regions.Values.First().Servers[0]; }
                Check("hay servidor de reserva", real != null); if (real == null) return;
                Action<RedSimulada.Casa> usual = c => { }, answers = c => c.Filtro = Filtro.Direccion, changes = c => c.PuertoPorDestino = true, shared = c => c.Direcciones = 4, none = c => c.Perdida = 1;
                Func<string, Action<RedSimulada.Casa>> six = ip => c => { c.PuertoPorDestino = true; c.Ip6 = IPAddress.Parse(ip); };
                var cases = new List<Func<string>>
                {
                    () => Behind("dos routers de casa corrientes: directo", real, true, usual, usual, false),
                    () => Behind("uno cambia de puerto con cada destino y el otro deja contestar: directo", real, true, changes, answers, false),
                    () => Behind("al revés, también", real, true, answers, changes, false),
                    () => Behind("uno cambia de puerto y el otro es corriente: por el servidor", real, false, changes, usual, false),
                    () => Behind("los dos cambian de puerto: por el servidor", real, false, changes, changes, false),
                    () => Behind("la operadora reparte las direcciones: por el servidor, si no coincide la misma", real, null, shared, shared, false),
                    () => Behind("lo mismo, pero con IPv6: directo", real, true, six("2001:db8:1::5"), six("2001:db8:2::5"), false),
                    () => Behind("una red que no deja salir UDP: por el servidor", real, false, none, usual, false),
                    () => Behind("el router se reinicia y cambia de dirección", real, true, usual, usual, true),
                };
                var done = new string[cases.Count]; var all = new List<Thread>();
                for (int i = 0; i < cases.Count; i++) { int k = i; all.Add(Util.Start("caso", ThreadPriority.Normal, delegate { try { done[k] = cases[k](); } catch (Exception e) { done[k] = "-" + e; } })); }
                foreach (Thread t in all) t.Join();
                foreach (string d in done) { int cut = d.IndexOf('\n'); if (cut < 0) cut = d.Length; Check(d.Substring(1, cut - 1), d[0] == '+'); Console.Write(d.Substring(Math.Min(d.Length, cut + 1))); }
                TailscaleNode.TestControl = null;
            }
        }

        // El otro equipo tiene una version anterior: contesta a quien lo busca, pero dentro de Tailscale solo admite TCP.
        static void Older()
        {
            Console.WriteLine("Una versión anterior en el otro equipo");
            using (var p = new Pair("anterior"))
            {
                if (!p.Ok) return; Settings his = New("suyo"); his.DeviceId = Target.NewId(); his.DeviceTag = Convert.ToBase64String(Crypto.Random(8)); his.Discoverable = true; bool stop = false; Discovery.TestPort = 21907;
                Thread t = Util.Start("la 1.1", ThreadPriority.Normal, delegate { while (!stop) { Ep from; byte[] q = p.Got(300, out from); byte[] r = q == null ? null : Discovery.Reply(his, 21900, q); if (r != null) p.Say(from, r); } });
                Tailscale.Use(p.Here.Net, p.Here.Gate, p.Here.Secret);
                Check("se le encuentra por su número", Discovery.Find(his.DeviceId) == p.His.Address.ToString()); double begin = Clock.Ms;
                using (var v = new PruebaSesion.View(his.DeviceId, "x", null)) Check("y al conectar dice qué pasa: " + (v.WaitEnd(25000) ? v.Client.Detail : ""), v.Client.Detail.Contains("versión anterior de Puente")); Console.WriteLine("     en {0:0.0} s", (Clock.Ms - begin) / 1000);
                stop = true; t.Join(); Tailscale.Use(null, 0, null);
            }
        }

        // ------------------------------------------------------------ basura

        // Un puerto que, ademas de lo que se le pide, envia lo mismo estropeado, cortado, alargado y repetido.
        sealed class Noisy : Datagrams
        {
            readonly UdpPort inner = new UdpPort(true); readonly Random r = new Random(5); public Ep To; public volatile bool On; public long Bad;
            public Noisy() { inner.Received = (f, b, n) => { Action<Ep, byte[], int> h = Received; if (h != null) h(f, b, n); }; }
            public override bool Has(bool six) { return !six; }
            public override int Port(bool six) { return inner.Port(six); }
            public override void Send(Ep to, byte[] d, int n)
            {
                inner.Send(to, d, n); if (!On) return;
                lock (r)
                {
                    if (r.Next(4) != 0) return; Bad++; var c = new byte[MaxSize]; Buffer.BlockCopy(d, 0, c, 0, n); int size = n;
                    switch (r.Next(5))
                    {
                        case 0: for (int i = r.Next(1, 8); i > 0; i--) c[r.Next(n)] ^= (byte)(1 << r.Next(8)); break;
                        case 1: size = r.Next(1, n + 1); break;
                        case 2: size = r.Next(n, MaxSize); break;
                        case 3: c[r.Next(Math.Min(n, 16))] = (byte)r.Next(256); break; // los primeros bytes dicen que es
                    }
                    inner.Send(to, c, size);
                }
            }
            public override void Dispose() { inner.Dispose(); }
        }

        static TailPeer Peer(byte[] node, byte[] disco, string own, Ep at) { var p = new TailPeer { Id = 1, Key = Curve25519.Public(node), Disco = Curve25519.Public(disco), Own = IPAddress.Parse(own), Name = own, System = "windows", Online = true }; p.At.Add(at); return p; }
        static TailMap Map(string own, TailPeer other)
        {
            var m = new TailMap { Own = IPAddress.Parse(own), Approved = true }; m.Peers.Add(other);
            m.Rules.Add(TailRule.Read(TailAccount.Parse(Encoding.UTF8.GetBytes("{\"SrcIPs\":[\"*\"],\"DstPorts\":[{\"IP\":\"*\",\"Ports\":{\"First\":0,\"Last\":65535}}]}")), TailRule.Number(m.Own))); return m;
        }

        // A ese puerto le puede llegar cualquier cosa, de cualquiera: no puede ni caerse, ni dejar de atender, ni creerse lo que no es.
        static void Garbage()
        {
            Console.WriteLine("Basura"); Host.HostServer.LoopbackOnly = true; const string A = "100.64.0.1", B = "100.64.0.2";
            byte[] ka = Curve25519.NewPrivate(), kb = Curve25519.NewPrivate(), da = Curve25519.NewPrivate(), db = Curve25519.NewPrivate(); var ua = new UdpPort(true); var ub = new Noisy(); IPAddress me = IPAddress.Loopback;
            using (var a = new TailNet(ka, da, ua, delegate { })) using (var b = new TailNet(kb, db, ub, delegate { }))
            {
                a.Use(Map(A, Peer(kb, db, B, new Ep(me, ub.Port(false))))); b.Use(Map(B, Peer(ka, da, A, new Ep(me, ua.Port(false))))); Ep to = new Ep(IPAddress.Parse(A), 21900), target = new Ep(me, ua.Port(false));
                var sockets = new List<Socket>(); TailPort front = a.Listen(21900); var door = new PrivateDoor(front, (s, f) => { lock (sockets) sockets.Add(s); });
                var got = new Dictionary<int, int>(); int strange = 0; front.Received = (f, d, n) => { if (door.Receive(f, d, n)) return; if (n != 8 || BitConverter.ToInt32(d, 4) != 0x55AA) { Interlocked.Increment(ref strange); return; } lock (got) { int c; int k = BitConverter.ToInt32(d, 0); got.TryGetValue(k, out c); got[k] = c + 1; } };

                using (TailPort p = b.Listen(0))
                {
                    p.Received = delegate { }; Func<int, bool> one = delegate(int k) { byte[] q = BitConverter.GetBytes(k).Concat(BitConverter.GetBytes(0x55AA)).ToArray(); p.Send(to, q, 8); return Until(3000, () => { lock (got) return got.ContainsKey(k); }); };
                    Check("se encuentran sin servidor", one(-1) || one(-1)); ub.On = true;
                    for (int k = 0; k < 20000; k++) { byte[] q = BitConverter.GetBytes(k).Concat(BitConverter.GetBytes(0x55AA)).ToArray(); p.Send(to, q, 8); if (k % 50 == 0) Thread.Sleep(1); }
                    Thread.Sleep(300); int twice, all; lock (got) { twice = got.Values.Count(c => c > 1); all = got.Count; }
                    Check("de 20.000 mensajes, con " + ub.Bad + " copias estropeadas o repetidas, llegan " + all, all > 19900); Check("ninguno dos veces ni cambiado", twice == 0 && strange == 0);
                }

                // De desconocidos: al azar, y con el principio de cada clase de paquete.
                bool stop = false; long thrown = 0; var kinds = new[] { new byte[0], new byte[] { 0x54, 0x53, 0xF0, 0x9F, 0x92, 0xAC }, new byte[] { 1, 1, 0, 40, 0x21, 0x12, 0xA4, 0x42 }, new byte[] { 1, 0, 0, 0 }, new byte[] { 2, 0, 0, 0 }, new byte[] { 3, 0, 0, 0 }, new byte[] { 4, 0, 0, 0 } };
                Thread rain = Util.Start("basura", ThreadPriority.Normal, delegate
                {
                    var r = new Random(6); int[] sizes = { 148, 92, 64, 32, 124, 100, 40 };
                    using (var x = new UdpPort(true)) while (!Volatile.Read(ref stop))
                    {
                        byte[] k = kinds[r.Next(kinds.Length)], d = new byte[Datagrams.MaxSize]; r.NextBytes(d); Buffer.BlockCopy(k, 0, d, 0, k.Length); if (k.Length == 6 && r.Next(2) == 0) Buffer.BlockCopy(Curve25519.Public(db), 0, d, 6, 32);
                        x.Send(target, d, r.Next(3) == 0 ? sizes[r.Next(sizes.Length)] : r.Next(1, d.Length)); if (++thrown % 40 == 0) Thread.Sleep(1);
                    }
                });
                // Y desde dentro, de un equipo de la red: paquetes bien cifrados que no son lo que parecen.
                object mate = ((System.Collections.IDictionary)typeof(TailNet).GetField("byAddress", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(b)).Values.Cast<object>().First(); var wire = (Wire)mate.GetType().GetField("Wire").GetValue(mate); long inner = 0;
                Thread inside = Util.Start("basura dentro", ThreadPriority.Normal, delegate
                {
                    var r = new Random(7); byte[] good = { 0x45, 0, 0, 36, 0, 0, 0, 0, 64, 17, 0, 0, 100, 64, 0, 2, 100, 64, 0, 1, 1, 0, 0x55, 0x8C, 0, 16, 0, 0 };
                    while (!Volatile.Read(ref stop))
                    {
                        int n = r.Next(1, 1280); var d = new byte[Wire.Head + 1280 + 32]; r.NextBytes(d);
                        if (r.Next(4) != 0) { Buffer.BlockCopy(good, 0, d, Wire.Head, good.Length); if (r.Next(3) == 0) d[Wire.Head + 9] = 1; if (r.Next(2) == 0) { d[Wire.Head + 2] = (byte)(n >> 8); d[Wire.Head + 3] = (byte)n; } for (int i = r.Next(3); i > 0; i--) d[Wire.Head + r.Next(good.Length)] = (byte)r.Next(256); }
                        wire.Send(d, n); if (++inner % 20 == 0) Thread.Sleep(1);
                    }
                });
                double t = Clock.Ms; UdpLink l = PrivateDoor.Call(b.Listen(0), to, 8000, null); Check("mientras tanto se puede conectar", l != null && Until(5000, () => sockets.Count > 0)); if (l == null || sockets.Count == 0) { stop = true; return; }
                using (Socket x = l.Bridge()) using (Socket y = sockets[0]) { double go = Move(x, y, 60, 9), come = Move(y, x, 60, 10); Check("y todo llega entero", go > 0 && come > 0); Console.WriteLine("     {0:0} y {1:0} MB/s", go, come); }
                while (Clock.Ms - t < 8000) Thread.Sleep(50);
                Volatile.Write(ref stop, true); rain.Join(); inside.Join(); Console.WriteLine("     {0} paquetes de desconocidos y {1} desde dentro", thrown, inner);
                using (TailPort p = b.Listen(0)) { p.Received = delegate { }; byte[] q = BitConverter.GetBytes(-7).Concat(BitConverter.GetBytes(0x55AA)).ToArray(); p.Send(to, q, 8); Check("y después sigue atendiendo", Until(3000, () => { lock (got) return got.ContainsKey(-7); })); }
                door.Dispose();
            }
        }

        // ------------------------------------------------------------ conexion segura

        // Contra el TLS de Go, que es el que usan los servidores de Tailscale.
        static void Safe()
        {
            Console.WriteLine("Conexión segura"); System.Net.Security.RemoteCertificateValidationCallback any = (o, c, chain, e) => true, strict = (o, c, chain, e) => e == System.Net.Security.SslPolicyErrors.None;
            using (var control = new PruebaTailscale.Child("servidor", PruebaTailscale.Bin("RedPrueba.exe"), ""))
            {
                control.Wait("http", 15000); control.Say("tls"); int[] ports = (control.Wait("tls ", 10000) ?? "0 0 0").Split(' ').Select(int.Parse).ToArray();
                Func<int, string, System.Net.Security.RemoteCertificateValidationCallback, string> tries = delegate(int port, string host, System.Net.Security.RemoteCertificateValidationCallback check)
                {
                    var s = new TcpClient("127.0.0.1", port); s.ReceiveTimeout = 5000;
                    try { using (new Tls(s.GetStream(), host, check)) return ""; } catch (IOException e) { return e.Message; } finally { s.Close(); }
                };
                Check("se entiende con el TLS de los servidores de Tailscale", tries(ports[0], "127.0.0.1", any) == ""); string why;
                Check("no admite un certificado que nadie conoce: " + (why = tries(ports[0], "127.0.0.1", strict)), why.Contains("certificado no vale"));
                Check("ni a quien enseña el certificado de otro: " + (why = tries(ports[1], "127.0.0.1", any)), why.Contains("no tiene la clave"));
                Check("aunque su clave sea de otra clase: " + (why = tries(ports[2], "127.0.0.1", any)), why.Contains("no tiene la clave"));
                Check("ni a quien no habla TLS", tries(int.Parse(TestPort(control)), "127.0.0.1", any) != "");

                // Alguien en medio cambia un byte de lo que contesta el servidor, cada vez en un sitio.
                int good = 0, bad = 0, whole = 0; var reasons = new HashSet<string>();
                for (int k = 0; k < 400; k++)
                    using (var m = new Middle(ports[0], k * 5))
                    {
                        why = tries(m.Port, "127.0.0.1", any); if (!m.Done) { whole++; continue; }
                        if (why == "") { good++; Console.WriteLine("     se le escapa el cambio en " + k * 5); } else { bad++; reasons.Add(why); }
                    }
                Check("si alguien cambia un solo byte por el camino, no sigue (" + bad + " veces; en " + whole + " no había tantos)", good == 0 && bad > 100); foreach (string r in reasons) Console.WriteLine("     " + r);

                using (var c = new TcpClient("127.0.0.1", ports[0]))
                using (var t = new Tls(c.GetStream(), "127.0.0.1", any))
                {
                    c.ReceiveTimeout = 10000; byte[] d = Pattern(20 << 20, 3), back = new byte[d.Length]; double from = Clock.Ms;
                    Thread w = Util.Start("escribe", ThreadPriority.Normal, delegate
                    {
                        var r = new Random(4); for (int at = 0, n; at < d.Length; at += n) { n = Math.Min(d.Length - at, r.Next(1, 100000)); t.Write(d, at, n); if (r.Next(20) == 0) t.Renew(); }
                    });
                    int got = 0; for (int n; got < back.Length && (n = t.Read(back, got, Math.Min(back.Length - got, 70000))) > 0; ) got += n; w.Join();
                    Check("20 MB van y vuelven enteros, cambiando de claves por el camino", got == d.Length && Util.Equal(d, back)); Console.WriteLine("     {0:0} MB/s en cada sentido", 20 / ((Clock.Ms - from) / 1000));
                }
            }
        }
        // Un puerto que contesta, pero no asi.
        static string TestPort(PruebaTailscale.Child control)
        {
            var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); int port = ((IPEndPoint)l.LocalEndpoint).Port;
            Util.Start("no es TLS", ThreadPriority.Normal, delegate { try { using (TcpClient c = l.AcceptTcpClient()) { byte[] b = Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\n\r\n"); c.GetStream().Write(b, 0, b.Length); Thread.Sleep(300); } } catch (SocketException) { } catch (IOException) { } l.Stop(); });
            return port.ToString();
        }
        // Pasa lo que llega de un lado a otro, y cambia el byte numero at de lo que contesta el servidor.
        sealed class Middle : IDisposable
        {
            readonly TcpListener l = new TcpListener(IPAddress.Loopback, 0); public readonly int Port; public volatile bool Done;
            public Middle(int to, int at)
            {
                l.Start(); Port = ((IPEndPoint)l.LocalEndpoint).Port;
                Util.Start("en medio", ThreadPriority.Normal, delegate
                {
                    try
                    {
                        using (TcpClient a = l.AcceptTcpClient()) using (var b = new TcpClient("127.0.0.1", to))
                        {
                            Util.Start("en medio, ida", ThreadPriority.Normal, delegate { try { a.GetStream().CopyTo(b.GetStream()); } catch (IOException) { } catch (InvalidOperationException) { } finally { b.Close(); } });
                            var d = new byte[4096]; int seen = 0; for (int n; (n = b.GetStream().Read(d, 0, d.Length)) > 0; seen += n) { if (at >= seen && at < seen + n) { d[at - seen] ^= 0x20; Done = true; } a.GetStream().Write(d, 0, n); }
                        }
                    }
                    catch (IOException) { } catch (SocketException) { } catch (InvalidOperationException) { }
                });
            }
            public void Dispose() { l.Stop(); }
        }

        // Los servidores de verdad, hasta donde llega "tailscale netcheck" sin tener cuenta: por donde se ve a este equipo, cual le
        // queda mas cerca y que le deja entrar. No se envia nada a nadie.
        static void World()
        {
            Console.WriteLine("Los servidores de reserva de Tailscale"); Host.HostServer.LoopbackOnly = false; TailscaleNode.TestControl = null;
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; byte[] j; using (var w = new WebClient()) j = w.DownloadData("https://controlplane.tailscale.com/derpmap/default");
            byte[] node = Curve25519.NewPrivate(); var message = new Dictionary<string, object> { { "DERPMap", TailAccount.Parse(j) }, { "Node", TailAccount.Parse(Encoding.UTF8.GetBytes("{\"ID\":1,\"Key\":\"" + TailBook.Key("nodekey", Curve25519.Public(node)) + "\",\"Addresses\":[\"100.64.0.1/32\"],\"MachineAuthorized\":true}")) } };
            TailMap m = new TailBook().Apply(message); Check("se entiende su lista: " + m.Regions.Count + " regiones y " + m.Regions.Values.Sum(r => r.Servers.Count) + " servidores", m.Regions.Count > 10 && m.Regions.Values.All(r => r.Name != "" && r.Servers.Count > 0));
            List<KeyValuePair<Ep, int>> at = null; Dictionary<string, object> about = null; double t = Clock.Ms;
            using (var n = new TailNet(node, Curve25519.NewPrivate(), new UdpPort(), (x, y) => { at = x; about = y; }))
            {
                n.Use(m); Check("mide y elige", Until(15000, () => about != null) && (int)about["PreferredDERP"] != 0); if (about == null) return; Console.WriteLine("     en {0:0.0} s", (Clock.Ms - t) / 1000);
                var delays = ((Dictionary<string, object>)about["DERPLatency"]).OrderBy(k => (double)k.Value).Take(4).Select(k => m.Regions[int.Parse(k.Key.Split('-')[0])].Name + k.Key.Substring(k.Key.IndexOf('-')) + " " + ((double)k.Value * 1000).ToString("0") + " ms");
                Console.WriteLine("     elige {0}; las más cercanas: {1}", m.Regions[(int)about["PreferredDERP"]].Name, string.Join(", ", delays)); Console.WriteLine("     UDP {0}, IPv6 {1}, puerto distinto con cada destino {2}, direcciones: {3}", about["WorkingUDP"], about["WorkingIPv6"], about["MappingVariesByDestIP"], string.Join(" ", at.GroupBy(x => x.Value).Select(g => g.Count() + " de clase " + g.Key)));
                Check("y ese servidor le deja entrar", Until(15000, () => n.Reachable)); Console.WriteLine("     a los {0:0.0} s", (Clock.Ms - t) / 1000);
                Thread.Sleep(5000); Check("y sigue conectado", n.Reachable);
                // El certificado de uno no vale para otro nombre.
                TailServer s = m.Regions[(int)about["PreferredDERP"]].Servers[0]; string why = "";
                foreach (string name in new[] { s.Host, "www.example.com" })
                    using (var c = new TcpClient(s.Host, s.Port))
                    {
                        c.ReceiveTimeout = 8000; try { using (new Tls(c.GetStream(), name, (o, x, y, e) => { Console.WriteLine("     {0}: {1}", name, e); return e == System.Net.Security.SslPolicyErrors.None; })) why = ""; } catch (IOException e) { why = e.Message; }
                        if (name == s.Host) Check("su certificado vale para su nombre", why == ""); else Check("y no para otro: " + why, why != "");
                    }
            }
        }

        // Con el servidor de verdad solo se llega hasta la pagina de inicio de sesion: lo demas necesita la cuenta de alguien.
        static void Real()
        {
            Console.WriteLine("Con el servidor de Tailscale"); double t = Clock.Ms; Settings s = New("real");
            using (var a = new TailAccount(TailAccount.Usual, new TailIdentity(s, s.Folder), "prueba", Curve25519.Public(Curve25519.NewPrivate()), delegate { }))
            {
                Check("da la página para iniciar la sesión", Until(30000, () => a.Page != "" || a.Error != "") && a.Page.StartsWith("https://login.tailscale.com/")); Console.WriteLine("     en {0:0.0} s {1}", (Clock.Ms - t) / 1000, a.Error);
                string page = a.Page; Thread.Sleep(40000); Check("y espera a que se inicie", a.Page == page && a.Error == ""); if (a.Error != "") Console.WriteLine("     " + a.Error);
            }
        }

        public static int Run(string[] args)
        {
            if (args.Length > 0 && args[0] == "real") { PruebaSesion.Prepare(); try { Real(); } finally { PruebaSesion.CleanUp(); } return PruebaRed.Finish(); }
            if (args.Length > 0 && args[0] == "mundo") { World(); return PruebaRed.Finish(); }
            if (args.Length > 0 && args[0] == "basura") { Garbage(); return PruebaRed.Finish(); }
            if (args.Length > 0 && args[0] == "tls") { Safe(); return PruebaRed.Finish(); }
            if (!File.Exists(Official.Exe) || !File.Exists(PruebaTailscale.Bin("RedPrueba.exe"))) { Console.WriteLine("Faltan OficialPrueba.exe y RedPrueba.exe: se compilan con pruebas\\red\\compilar.ps1"); return 2; }
            PruebaSesion.Prepare();
            string part = args.Length > 0 ? args[0] : "";
            try
            {
                if (part == "" || part == "cuenta") Account();
                if (part == "" || part == "datos") Data();
                if (part == "" || part == "reinicio") Restart();
                if (part == "" || part == "caducar") Expiry();
                if (part == "" || part == "anterior") Older();
                if (part == "" || part == "router") Router();
                if (part == "" || part == "routers") Routers();
                if (part == "" || part == "claves") Renewal(args.Length < 2 || args[1] != "suyas");
            }
            finally { PruebaSesion.CleanUp(); }
            return PruebaRed.Finish();
        }
    }
}
