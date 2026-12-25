package es.puente;

import java.io.File;
import java.io.IOException;
import java.io.InterruptedIOException;
import java.net.*;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.security.SecureRandom;
import java.util.*;
import java.util.concurrent.locks.LockSupport;
import java.util.function.BooleanSupplier;
import static es.puente.Protocol.now;

/**
 * Conexión directa por Internet con un PC del que solo se sabe el número, sin cuentas ni servidores. Es el lado que llama en
 * Net/Internet.cs.
 *
 *   1. Encontrarse. El PC apunta su dirección en la red pública de BitTorrent (Dht) bajo una clave que sale de su número. El
 *      celular la busca, y se apunta él bajo otra que el PC mira cada segundo. Es su forma de llamar.
 *   2. Abrirse paso. Un router solo deja entrar lo que contesta a algo que ha salido, así que los dos envían a la vez paquetes
 *      firmados a la dirección del otro.
 *   3. Conectar. Por ese camino, UdpLink da una conexión fiable en la que se saluda como en cualquier otra.
 *
 * Todo va por un solo puerto. Así la dirección que ven los demás es siempre la misma.
 */
final class Internet {
    interface Ports { DatagramSocket open() throws IOException; }

    private static final int LIMIT_MS = 20000, PATIENCE_MS = 14000, TURN_MS = 6000;
    /** Las pruebas los abren en una red simulada. */
    static Ports ports = DatagramSocket::new;
    /** Donde se recuerdan equipos de la red pública entre un arranque y otro. */
    static File memory;

    private final Meeting keys;
    private final BooleanSupplier cancelled;
    private final long own = new SecureRandom().nextLong();
    private final byte[] call;
    private final DatagramSocket port;
    private final Dht[] networks = new Dht[2]; // por IPv4 y por IPv6; null si el celular no tiene
    private final Knocker knocker = new Knocker();
    private int searching, neighbours;
    private long other;
    private volatile InetSocketAddress pc;     // desde donde contesta; null hasta entonces
    private volatile UdpLink link;

    /** Olvida esos equipos, que son los cercanos a la clave de cada número que se ha buscado. */
    static void forget() { Dht.forget(memory); }

    /** Adelanta el cálculo de las claves de ese número, que tarda un poco, mientras se escribe la contraseña. */
    static void prepare(String number) {
        new Thread(() -> {
            try { Meeting.of(number); }
            catch (IOException later) { /* Se explicará al conectar. */ }
        }, "Puente · claves").start();
    }

    /** Llama a ese número y devuelve la conexión, lista para saludar. Si no puede, el mensaje de la excepción lo explica. */
    static Socket open(String number, BooleanSupplier cancelled) throws IOException, InterruptedException {
        Meeting keys = Meeting.of(number);
        if (memory != null) Dht.load(memory);
        // Si las operadoras de los dos reparten las salidas entre varias direcciones, hace falta que alguna de aquí y alguna de
        // allí se elijan una a otra, y es cuestión de suerte. Con otro puerto, el reparto es otro.
        for (int left = 2; ; left--) {
            Internet attempt = new Internet(keys, cancelled);
            try {
                Socket found = attempt.call(Endpoint.format(number), left > 0);
                if (found != null) return found;
            } finally {
                if (attempt.link == null) attempt.port.close();
            }
        }
    }

    private Internet(Meeting keys, BooleanSupplier cancelled) throws IOException {
        this.keys = keys;
        this.cancelled = cancelled;
        call = keys.greeting(Meeting.CALL, own, 0);
        port = ports.open();
        try { port.setReceiveBufferSize(2 << 20); } catch (SocketException smaller) { /* Con el normal también funciona. */ }
        networks[0] = new Dht(false, this::send);
        if (six()) networks[1] = new Dht(true, this::send);
        new Thread(this::receive, "Puente · UDP recepción").start();
    }

    // No envía nada. Solo mira con qué dirección se saldría hacia una IPv6 de Internet.
    private static boolean six() {
        try (DatagramSocket probe = ports.open()) {
            probe.connect(new InetSocketAddress("2001:4860:4860::8888", 53));
            InetAddress from = probe.getLocalAddress();
            return from instanceof Inet6Address && !from.isAnyLocalAddress() && !from.isLinkLocalAddress();
        } catch (IOException unavailable) {
            return false;
        }
    }

    // Null si no ha podido ser, pero vale la pena probar con otro puerto.
    private Socket call(String number, boolean more) throws IOException, InterruptedException {
        double began = now(), found = 0;
        for (Dht net : networks) if (net != null) {
            synchronized (this) { searching++; }
            new Search(net).start();
        }
        while (pc == null) {
            if (cancelled.getAsBoolean()) throw new InterruptedIOException("Conexión cancelada.");
            for (InetSocketAddress to : knocker.due()) send(to, call);
            boolean known = knocker.any();
            double time = now();
            if (known && found == 0) found = time;
            if (more && known && time - found > TURN_MS && knocker.wide() && networks[0].spread()) return null;
            synchronized (this) {
                boolean late = time - began > LIMIT_MS;
                if (!known && (late || searching == 0)) throw new IOException(neighbours == 0
                        ? "El PC " + number + " no aparece en esta red, y desde aquí no se le puede buscar por Internet. Comprueba que el celular tenga conexión. Si la tiene, esta red no lo permite y hay que probar con otra."
                        : "El PC " + number + " no aparece ni en esta red ni por Internet. Comprueba el número, y que esté encendido y con Puente abierto. Si allí, debajo de su número, pone «Usarlo también desde Internet», púlsalo.");
                if (late || searching == 0 && time - began > PATIENCE_MS) throw new IOException("Se ha encontrado el PC " + number
                        + " en Internet, pero los routers no dejan abrir un camino directo"
                        + (networks[1] == null && networks[0].hard() ? " (el de esta red cambia de puerto con cada conexión)" : "")
                        + ". Prueba con otra red, por ejemplo una wifi, o con «Usar mi servidor».");
                if (pc == null) wait(known ? 25 : 100);
            }
        }
        link = new UdpLink(port, pc, other);
        link.start();
        return link;
    }

    private boolean over() { return pc != null || port.isClosed() || cancelled.getAsBoolean(); }

    /** Busca el PC en una de las dos redes y, en cuanto alguien sabe dónde está, lo llama. */
    private final class Search extends Thread {
        private final Dht net;
        private final Set<InetSocketAddress> told = new HashSet<>();
        private volatile boolean here;

        Search(Dht net) {
            super("Puente · búsqueda por Internet");
            this.net = net;
        }

        private void found(Dht.Node node, List<InetSocketAddress> addresses) {
            here = true;
            knocker.add(addresses);
            tell(node);
            synchronized (Internet.this) { Internet.this.notifyAll(); }
        }

        // Deja dicho en ese vecino que se busca al PC, que lo verá al preguntar.
        private void tell(Dht.Node node) {
            synchronized (told) { if (!told.add(node.at)) return; }
            net.peers(node, keys.call, (callers, token) -> net.announce(node, keys.call, token));
        }

        @Override public void run() {
            try {
                List<Dht.Node> near = net.search(keys.presence, 8, Internet.this::over, this::found);
                synchronized (Internet.this) { neighbours += near.size(); }
                if (!near.isEmpty() && memory != null) Dht.save(memory);
                // Mientras se llama se insiste, por si se perdió algo. Si aquí no estaba pero en la otra red sí, puede que se esté
                // apuntando ahora mismo.
                double end = now() + 12000, again = 0;
                while ((here || knocker.any()) && !over() && now() < end) {
                    if (now() >= again) {
                        if (again > 0) synchronized (told) { told.clear(); }
                        again = now() + (here ? 4000 : 1500);
                        for (Dht.Node node : near) {
                            if (here) tell(node);
                            else net.peers(node, keys.presence, (addresses, token) -> { if (!addresses.isEmpty()) found(node, addresses); });
                        }
                    }
                    sleep(100);
                }
            } catch (InterruptedException unused) {
                interrupt();
            } finally {
                synchronized (Internet.this) {
                    searching--;
                    Internet.this.notifyAll();
                }
            }
        }
    }

    private void send(InetSocketAddress to, byte[] data) {
        try { port.send(new DatagramPacket(data, data.length, to)); }
        catch (IOException unreachable) { /* Si no hay camino hasta allí, es como si se perdiera por él. */ }
    }

    private void receive() {
        ByteBuffer data = ByteBuffer.allocate(1500).order(ByteOrder.LITTLE_ENDIAN);
        DatagramPacket packet = new DatagramPacket(data.array(), data.capacity());
        while (!port.isClosed()) {
            try {
                packet.setLength(data.capacity());
                port.receive(packet);
                if (packet.getLength() > 0) arrived((InetSocketAddress) packet.getSocketAddress(), data, packet.getLength());
            } catch (IOException cut) {
                LockSupport.parkNanos(20_000_000); // Se ha cerrado, o la red del celular se ha ido un momento.
            } catch (RuntimeException malformed) {
                // Aquí puede escribir cualquiera. Un paquete mal hecho no debe cerrar la aplicación.
            }
        }
    }

    private void arrived(InetSocketAddress from, ByteBuffer data, int size) {
        byte[] bytes = data.array();
        UdpLink open = link;
        if (bytes[0] == 'd') {
            Dht net = networks[from.getAddress() instanceof Inet6Address ? 1 : 0];
            if (net != null) net.receive(from, bytes, size);
        } else if (keys.signed(bytes, size)) {
            // Un paso abierto. Se contesta por donde ha venido, que puede no ser la dirección que se conocía.
            if (bytes[1] == Meeting.OPEN) send(from, call);
            if (bytes[1] == Meeting.ANSWER && data.getLong(10) == own) synchronized (this) {
                if (pc != null) return;
                other = data.getLong(2);
                pc = from;
                notifyAll();
            }
        } else if (open != null && size >= 9 && data.getLong(1) == own && from.equals(open.getRemoteSocketAddress())) {
            open.receive(data, size);
        }
    }
}
