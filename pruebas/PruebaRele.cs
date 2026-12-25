// Servidor (rele): numero de cada equipo, clave, llamadas, tunel completo y caidas. Puede ser el incluido o el de Python.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using Puente.App;
using Puente.Host;
using Puente.Net;
using Puente.Viewer;

namespace Puente.Pruebas
{
    static class PruebaRele
    {
        static void Check(string n, bool ok) { PruebaRed.Check(n, ok); }

        static HostServer Host(string name, int relayPort, string key, string id = null)
        {
            return PruebaSesion.NewHost(name, s => { s.RelayEnabled = true; s.RelayAddress = "127.0.0.1:" + relayPort; s.RelayKey = s.Protect(key); if (id != null) s.DeviceId = id; });
        }

        public static void Run(string[] args)
        {
            int external = args.Length > 0 ? int.Parse(args[0]) : 0;
            string key = "clave del relé ñ", folder = Path.Combine(PruebaSesion.Folder, "rele");
            RelayServer relay = external > 0 ? null : new RelayServer(IPAddress.Loopback, 0, key, folder);
            int port = external > 0 ? external : relay.Port;
            Console.WriteLine(external > 0 ? "Servidor externo en el puerto " + port : "Servidor incluido");
            // Buscando el numero en la red se llegaria antes: aqui interesa el camino por el servidor.
            Action<RemoteClient.Access> away = a => a.Find = x => null;
            Action<RemoteClient.Access> access = a => { away(a); a.Relay = "127.0.0.1:" + port; a.RelayKey = key; };
            string id;
            using (HostServer host = Host("rele1", port, key))
            {
                id = host.Settings.DeviceId;
                Check("el equipo se registra con su propio número: " + Target.FormatId(id), PruebaSesion.Until(8000, () => host.Relay != null && host.Relay.Online) && host.Settings.DeviceId == id && Target.IsId(id));

                using (var v = new PruebaSesion.View(Target.FormatId(id), host.TemporaryPassword, access))
                {
                    double t = Clock.Ms;
                    Check("conecta por número" + (v.WaitActive(12000) ? "" : ": " + v.Client.Detail), v.Active);
                    Console.WriteLine("  {0:0} ms, ruta: {1}", Clock.Ms - t, v.Client.RouteText);
                    Check("llega vídeo", PruebaSesion.Until(5000, () => v.Player.Stats().Fps > 40));
                    Check("el equipo sabe que viene por el servidor y desde dónde", v.Client.Relayed && host.Session.Relayed && host.Session.Address == "127.0.0.1");
                }
                using (var v = new PruebaSesion.View(id, "mala", access)) { v.WaitEnd(12000); Check("contraseña incorrecta también por el servidor: " + v.Client.Detail, v.Client.PasswordRejected); }
                using (var v = new PruebaSesion.View("999999999", "x", access)) { v.WaitEnd(12000); Check("número que no existe: " + v.Client.Detail, v.Client.Detail.StartsWith("Ese equipo no está")); }
                using (var v = new PruebaSesion.View(id, "x", a => { access(a); a.RelayKey = "otra"; })) { v.WaitEnd(12000); Check("clave del servidor incorrecta: " + v.Client.Detail, v.Client.Detail.StartsWith("La clave del servidor")); }
                using (var v = new PruebaSesion.View(id, "x", a => { access(a); a.RelayKey = ""; })) { v.WaitEnd(12000); Check("sin clave: " + v.Client.Detail, v.Client.Detail.Contains("exige una clave")); }
                using (var v = new PruebaSesion.View(id, "x", a => { access(a); a.Relay = "127.0.0.1:" + host.Port; })) { v.WaitEnd(15000); Check("esa dirección no es un servidor: " + v.Client.Detail, v.Client.Detail != ""); }
                using (var v = new PruebaSesion.View(id, "x", a => { access(a); a.Relay = "127.0.0.1:1"; })) { v.WaitEnd(15000); Check("servidor apagado: " + v.Client.Detail, v.Client.Detail.StartsWith("Ese equipo no está en esta red. Tu servidor no está en marcha")); }
            }
            Thread.Sleep(200);
            using (HostServer host = Host("rele1", port, key)) { PruebaSesion.Until(8000, () => host.Relay.Online); Check("conserva su número al volver", host.Settings.DeviceId == id); }
            using (HostServer twin = Host("rele2", port, key, id))
            {
                PruebaSesion.Until(8000, () => twin.Relay.Online);
                string other = twin.Settings.DeviceId;
                Check("si su número ya es de otro, el servidor le da uno nuevo y lo guarda", Target.IsId(other) && other != id && Settings.Load(twin.Settings.Folder, false).DeviceId == other);
                using (var v = new PruebaSesion.View(other, twin.TemporaryPassword, access)) Check("y contesta por el nuevo", v.WaitActive(12000) && Util.Equal(v.Client.HostTag, Convert.FromBase64String(twin.Settings.DeviceTag)));
            }
            using (HostServer bad = Host("rele3", port, "mala")) { PruebaSesion.Until(8000, () => bad.Relay.Error != ""); Check("equipo con clave incorrecta: " + bad.Relay.Error, !bad.Relay.Online && bad.Relay.Error.StartsWith("La clave")); }

            Numbers(port, key);
            Junk(port);
            if (relay == null) return;

            Console.WriteLine("Caída del servidor");
            using (HostServer host = Host("rele1", port, key))
            {
                PruebaSesion.Until(8000, () => host.Relay.Online);
                using (var v = new PruebaSesion.View(id, host.TemporaryPassword, access))
                {
                    v.WaitActive(12000);
                    relay.Dispose();
                    Check("al apagarlo se corta lo que pasaba por él", PruebaSesion.Until(8000, () => !v.Active));
                }
                Check("el equipo lo nota: " + (PruebaSesion.Until(8000, () => !host.Relay.Online && host.Relay.Error != "") ? host.Relay.Error : "?"), !host.Relay.Online);
                using (new RelayServer(IPAddress.Loopback, port, key, folder))
                    Check("y vuelve con el mismo número", PruebaSesion.Until(15000, () => host.Relay.Online) && host.Settings.DeviceId == id);
            }
        }

        /// <summary>Un equipo hecho a mano, que pide el numero que se quiera. Sigue registrado hasta cerrar el socket.</summary>
        static Dictionary<string, object> Register(int port, string key, CngKey identity, string wanted, bool forged, out Socket s)
        {
            byte[] nonce, pub = new byte[64]; bool needsKey;
            s = RelayWire.Open("127.0.0.1:" + port, key, 3000, null, out nonce, out needsKey);
            Buffer.BlockCopy(identity.Export(CngKeyBlobFormat.EccPublicBlob), 8, pub, 0, 64);
            if (forged) nonce[0] ^= 1;
            byte[] sig; using (var ec = new ECDsaCng(identity)) sig = ec.SignHash(RelayWire.Signed(nonce, pub));
            if (forged) nonce[0] ^= 1;
            RelayWire.Send(s, "op", "host", "id", wanted, "pub", Convert.ToBase64String(pub), "sig", Convert.ToBase64String(sig), "mac", RelayWire.Mac(key, nonce), "port", 21900, "tag", "AAAAAAAAAAA=", "ips", new[] { "192.168.1.9" });
            return RelayWire.Receive(s);
        }

        static void Numbers(int port, string key)
        {
            Console.WriteLine("Reparto de números");
            var open = new List<Socket>();
            Func<CngKey, string, string> ask = delegate(CngKey who, string wanted) { Socket s; Dictionary<string, object> r = Register(port, key, who, wanted, false, out s); open.Add(s); return RelayWire.Text(r, "id"); };
            using (CngKey a = CngKey.Create(CngAlgorithm.ECDsaP256), b = CngKey.Create(CngAlgorithm.ECDsaP256), c = CngKey.Create(CngAlgorithm.ECDsaP256))
            {
                string old = ask(a, null), mine = Target.NewId(), free = Target.NewId();
                Check("a una versión anterior, que no propone ninguno, le da uno y se lo conserva", Target.IsId(old) && ask(a, null) == old);
                Check("al que propone uno libre se lo respeta", ask(b, mine) == mine);
                string given = ask(c, mine);
                Check("nadie puede quedarse con el de otro", Target.IsId(given) && given != mine && ask(c, mine) == given && ask(b, mine) == mine);
                Check("ni inventarse uno que no lo sea", ask(c, "012345678") == given && ask(c, "puente") == given);
                Check("un equipo puede cambiar a otro libre", ask(c, free) == free);
                Socket f; Dictionary<string, object> r = Register(port, key, b, mine, true, out f); open.Add(f);
                Check("sin su clave privada no se puede ocupar un número", RelayWire.Text(r, "error") == "firma");

                byte[] nonce; bool k; Socket v = RelayWire.Open("127.0.0.1:" + port, key, 3000, null, out nonce, out k); open.Add(v);
                RelayWire.Send(v, "op", "call", "id", mine, "mac", RelayWire.Mac(key, nonce));
                r = RelayWire.Receive(v);
                Check("a quien llama desde la misma red le da sus direcciones, para ir directo", RelayWire.Texts(r, "ips").SequenceEqual(new[] { "192.168.1.9" }) && RelayWire.Int(r, "port") == 21900);
            }
            foreach (Socket s in open) s.Close();
        }

        // Datos sin sentido y conexiones que no dicen nada: el servidor debe seguir en pie.
        static void Junk(int port)
        {
            var open = new List<Socket>(); var rnd = new Random(1);
            for (int i = 0; i < 40; i++)
            {
                var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp); s.Connect(IPAddress.Loopback, port); open.Add(s);
                var b = new byte[i * 400]; rnd.NextBytes(b);
                try
                {
                    if (i % 4 == 1) s.Send(b);
                    if (i % 4 == 2) s.Send(System.Text.Encoding.ASCII.GetBytes("{\"op\":\"" + (i % 8 == 2 ? "accept\",\"token\":\"xx\"" : "call\",\"id\":123") + "}\n"));
                    if (i % 4 == 3) s.Send(System.Text.Encoding.ASCII.GetBytes("[[[[[[\n{\"op\":"));
                }
                catch (SocketException) { }
            }
            Thread.Sleep(300);
            foreach (Socket s in open) s.Close();
            bool alive = false;
            try { byte[] nonce; bool k; using (RelayWire.Open("127.0.0.1:" + port, null, 3000, null, out nonce, out k)) alive = nonce.Length == 32 && k; } catch (Exception e) { Console.WriteLine("  " + e.Message); }
            Check("aguanta datos sin sentido", alive);
        }
    }
}
