package es.puente;

import java.io.*;
import java.net.*;
import java.nio.ByteBuffer;
import java.security.SecureRandom;
import java.util.*;
import java.util.function.BooleanSupplier;
import static es.puente.Protocol.now;

/**
 * Cliente de la red pública de BitTorrent (la DHT, normas BEP 5, 32 y 43), como Net/Dht.cs. Puente la usa solo como punto de
 * encuentro, sin descargar ni compartir nada. Por IPv4 y por IPv6 son dos redes separadas que funcionan igual.
 */
final class Dht {
    interface Port { void send(InetSocketAddress to, byte[] data); }
    /** Un equipo de la red sabe quién hay bajo la clave que se busca. */
    interface Found { void at(Node node, List<InetSocketAddress> peers); }
    interface Peers { void take(List<InetSocketAddress> peers, byte[] token); }
    private interface Answer { void take(Map<?, ?> reply); }

    static final class Node {
        final InetSocketAddress at;
        private final byte[] id;     // null en las entradas conocidas
        private byte[] token;        // permiso para apuntarse en él bajo la clave buscada
        private int state;           // 0 sin preguntar, 1 preguntado, 2 ha contestado, 3 no sirve
        private double asked;
        Node(byte[] id, InetSocketAddress at) { this.id = id; this.at = at; }
    }

    private static final class Question {
        final InetSocketAddress to;
        final Answer done;
        final double sent = now();
        Question(InetSocketAddress to, Answer done) { this.to = to; this.done = done; }
    }

    private static final int PARALLEL = 12, SLOW_MS = 300, LATE_MS = 900, REMEMBERED = 120;
    /** Equipos conocidos por los que entrar. Las pruebas ponen los suyos. */
    static String[] entrances = {"dht.transmissionbt.com:6881", "router.bittorrent.com:6881",
            "dht.libtorrent.org:25401", "router.utorrent.com:6881"};
    private static final SecureRandom RANDOM = new SecureRandom();
    // Los que han contestado, por IPv4 y por IPv6. Se entra otra vez por ellos sin depender de las entradas conocidas.
    private static final List<Map<InetSocketAddress, byte[]>> known = Arrays.asList(recent(REMEMBERED), recent(REMEMBERED));

    private final boolean six;
    private final Port port;
    private final byte[] id = new byte[20];
    private final Map<Integer, Question> pending = new HashMap<>();
    private final Map<InetAddress, InetSocketAddress> seen = recent(14); // con qué dirección dice cada equipo que nos ve
    private int next = RANDOM.nextInt();

    Dht(boolean six, Port port) {
        this.six = six;
        this.port = port;
        RANDOM.nextBytes(id);
    }

    private static <K, V> Map<K, V> recent(int max) {
        return new LinkedHashMap<K, V>() {
            private static final long serialVersionUID = 1L;
            @Override protected boolean removeEldestEntry(Map.Entry<K, V> eldest) { return size() > max; }
        };
    }

    // ---------------------------------------------------------------- direcciones

    private static InetAddress address(byte[] bytes) {
        try { return InetAddress.getByAddress(bytes); }
        catch (UnknownHostException impossible) { throw new IllegalArgumentException(impossible); }
    }

    // El mismo equipo, sea cual sea el puerto. En IPv6 cuenta toda su red, donde cambia de dirección a menudo.
    private static InetAddress host(InetSocketAddress at) {
        byte[] b = at.getAddress().getAddress();
        if (b.length == 4) return at.getAddress();
        Arrays.fill(b, 8, 16, (byte) 0);
        return address(b);
    }

    private InetSocketAddress compact(byte[] b, int at) {
        int n = six ? 16 : 4;
        return new InetSocketAddress(address(Arrays.copyOfRange(b, at, at + n)), (b[at + n] & 255) << 8 | b[at + n + 1] & 255);
    }

    // Se puede llegar a ella desde Internet. Ni local, ni reservada, ni de difusión.
    private boolean usable(InetSocketAddress at) {
        byte[] b = at.getAddress().getAddress();
        if (at.getPort() == 0 || (b.length == 16) != six) return false;
        if (six) return (b[0] & 0xE0) == 0x20;
        int x = b[0] & 255, y = b[1] & 255;
        return x != 0 && x != 10 && x != 127 && x < 224 && !(x == 100 && y >= 64 && y < 128) && !(x == 169 && y == 254)
                && !(x == 172 && y >= 16 && y < 32) && !(x == 192 && y == 168);
    }

    // ---------------------------------------------------------------- cómo nos ven desde fuera

    private void vote(InetSocketAddress from, byte[] ip) {
        if (ip == null || ip.length != (six ? 18 : 6)) return;
        InetSocketAddress me = compact(ip, 0);
        if (me.getPort() == 0) return;
        synchronized (seen) {
            seen.remove(host(from)); // De cada equipo vale lo último que ha dicho.
            seen.put(host(from), me);
        }
    }

    private List<InetSocketAddress> seen() {
        synchronized (seen) { return new ArrayList<>(seen.values()); }
    }

    // Cuántas veces sale el valor más repetido.
    private static int most(Collection<?> values) {
        int most = 0;
        for (Object v : values) most = Math.max(most, Collections.frequency(values, v));
        return most;
    }

    /** La red usa un puerto distinto con cada destino, así que los demás no pueden saber por cuál llegar. */
    boolean hard() {
        List<Integer> ports = new ArrayList<>();
        for (InetSocketAddress e : seen()) ports.add(e.getPort());
        return ports.size() >= 5 && most(ports) * 5 < ports.size() * 2; // Unos pocos se equivocan siempre.
    }

    /** El puerto se mantiene, pero la dirección cambia con el destino. La operadora reparte las salidas entre varias. */
    boolean spread() {
        List<InetSocketAddress> all = seen();
        return all.size() >= 4 && most(all) * 3 < all.size() * 2 && !hard();
    }

    // ---------------------------------------------------------------- mensajes

    void receive(InetSocketAddress from, byte[] data, int size) {
        Map<?, ?> m = Bencode.read(data, size);
        if (m == null) return;
        byte[] t = Bencode.bytes(m, "t"), y = Bencode.bytes(m, "y");
        // Solo pregunta, sin guardar nada para los demás (y así lo avisa). Lo que no sea una respuesta sobra.
        if (t == null || t.length != 4 || y == null || y.length != 1 || y[0] == 'q') return;
        int n = ByteBuffer.wrap(t).getInt();
        Question q;
        synchronized (pending) {
            q = pending.get(n);
            if (q == null || !q.to.equals(from)) return;
            pending.remove(n);
        }
        vote(from, Bencode.bytes(m, "ip"));
        Object reply = m.get("r");
        q.done.take(y[0] == 'r' && reply instanceof Map ? (Map<?, ?>) reply : Collections.emptyMap());
    }

    // done recibe un diccionario vacío si contesta con un error. Si no contesta, no se llama.
    private void ask(InetSocketAddress to, String what, Object[] about, Answer done) {
        Question q = new Question(to, done);
        int n;
        synchronized (pending) {
            if (pending.size() > 400) pending.values().removeIf(old -> old.sent < q.sent - 10000);
            n = next++;
            pending.put(n, q);
        }
        port.send(to, Bencode.dictionary("a", about, "q", what, "ro", 1,
                "t", ByteBuffer.allocate(4).putInt(n).array(), "v", "PNTE", "y", "q"));
    }

    private void getPeers(InetSocketAddress to, byte[] key, Answer done) {
        ask(to, "get_peers", new Object[]{"id", id, "info_hash", key}, done);
    }

    private List<InetSocketAddress> values(Map<?, ?> reply) {
        List<InetSocketAddress> all = new ArrayList<>();
        Object values = reply.get("values");
        if (values instanceof List) for (Object v : (List<?>) values) {
            if (!(v instanceof byte[]) || ((byte[]) v).length != (six ? 18 : 6) || all.size() >= 30) continue;
            InetSocketAddress e = compact((byte[]) v, 0);
            if (usable(e) && !all.contains(e)) all.add(e);
        }
        return all;
    }

    /** Pregunta a un vecino qué direcciones hay bajo esa clave y, de paso, obtiene permiso para apuntarse. */
    void peers(Node n, byte[] key, Peers done) {
        getPeers(n.at, key, r -> done.take(values(r), Bencode.bytes(r, "token")));
    }

    /** Apunta la dirección de este puerto bajo esa clave, con el permiso que ese vecino dio para ella. */
    void announce(Node n, byte[] key, byte[] token) {
        if (token == null) return;
        // Con implied_port el vecino apunta el puerto por el que le llega esto, que es justo el que hace falta.
        ask(n.at, "announce_peer", new Object[]{"id", id, "implied_port", 1, "info_hash", key, "port", 1, "token", token}, r -> { });
    }

    // ---------------------------------------------------------------- búsqueda

    /**
     * Busca los equipos de la red más cercanos a esa clave, que son los que guardan lo que se apunta en ella. Da a found las
     * direcciones que ya haya, según aparecen. Devuelve los cercanos, o ninguno si no se llega a la red.
     */
    List<Node> search(byte[] key, int wanted, BooleanSupplier stop, Found found) throws InterruptedException {
        return new Search(key, found).run(wanted, stop);
    }

    private final class Search {
        private final byte[] key;
        private final Found found;
        private final List<Node> nodes = new ArrayList<>(); // del más cercano al más lejano
        private final Set<InetAddress> hosts = new HashSet<>();
        private boolean over;

        Search(byte[] key, Found found) {
            this.key = key;
            this.found = found;
        }

        // Bits iguales al principio.
        private int shared(byte[] who) {
            for (int i = 0; i < 20; i++) {
                int d = (who[i] ^ key[i]) & 255;
                if (d != 0) return i * 8 + Integer.numberOfLeadingZeros(d) - 24;
            }
            return 160;
        }

        private boolean closer(byte[] a, byte[] b) {
            for (int i = 0; i < 20; i++) {
                int d = ((a[i] ^ key[i]) & 255) - ((b[i] ^ key[i]) & 255);
                if (d != 0) return d < 0;
            }
            return false;
        }

        private void add(byte[] who, InetSocketAddress at) {
            // Hay quien se inventa un nombre pegado a cada clave para espiar lo que se busca. Con millones de equipos, ninguno
            // de verdad coincide en tantos bits. Y de cada dirección, uno.
            if (shared(who) > 48 || !usable(at) || hosts.contains(host(at))) return;
            int i = 0;
            while (i < nodes.size() && closer(nodes.get(i).id, who)) i++;
            if (i >= 60) return;
            nodes.add(i, new Node(who, at));
            hosts.add(host(at));
        }

        private void answer(Node n, Map<?, ?> reply) {
            List<InetSocketAddress> peers = Collections.emptyList();
            synchronized (this) {
                if (over) return;
                byte[] who = Bencode.bytes(reply, "id"), more = Bencode.bytes(reply, six ? "nodes6" : "nodes");
                boolean good = who != null && who.length == 20 && (n.id == null || Arrays.equals(who, n.id));
                n.state = good ? 2 : 3;
                if (good) {
                    n.token = Bencode.bytes(reply, "token");
                    int size = six ? 38 : 26;
                    for (int i = 0; more != null && i + size <= more.length && i < 16 * size; i += size)
                        add(Arrays.copyOfRange(more, i, i + 20), compact(more, i + 20));
                    peers = values(reply);
                    if (n.id != null) remember(six, n.at, n.id);
                }
                notifyAll();
            }
            if (!peers.isEmpty()) found.at(n, peers);
        }

        private void question(Node n) {
            n.state = 1;
            n.asked = now();
            getPeers(n.at, key, r -> answer(n, r));
        }

        synchronized List<Node> run(int wanted, BooleanSupplier stop) throws InterruptedException {
            // Primero por equipos que contestaron otras veces. Por las entradas conocidas, solo si no los hay o no responden.
            synchronized (known) { known.get(six ? 1 : 0).forEach((at, who) -> add(who, at)); }
            double begin = now(), entered = Double.NEGATIVE_INFINITY;
            int tries = 0;
            while (!stop.getAsBoolean()) {
                // Más de la mitad de los equipos no contesta nunca (están apagados o detrás de un router), así que no se espera
                // por ninguno. A los 300 ms se pregunta ya al siguiente, y se acaba cuando han contestado los que hacen falta
                // y a los que están más cerca que ellos se les ha dado tiempo de sobra.
                double time = now();
                int good = 0, flying = 0, waiting = 0;
                for (Node n : nodes) {
                    if (n.state == 2 && ++good == wanted) break;
                    if (n.state == 0 && flying < PARALLEL) question(n);
                    if (n.state == 0 || n.state == 1 && time - n.asked < LATE_MS) waiting++;
                    if (n.state == 1 && time - n.asked < SLOW_MS) flying++;
                }
                if (good == wanted && waiting == 0) break;
                if ((good == 0 || waiting == 0) && time - begin >= (nodes.isEmpty() ? 0 : 700) && time - entered > 1500) {
                    if (++tries > 4 || tries > 2 && good > 0) break;
                    entered = time;
                    enter(at -> question(new Node(null, at)));
                }
                wait(25);
            }
            over = true;
            List<Node> near = new ArrayList<>();
            for (Node n : nodes) if (n.state == 2 && n.token != null && near.size() < wanted) near.add(n);
            return near;
        }
    }

    private interface Entrance { void at(InetSocketAddress at); }

    private void enter(Entrance ask) {
        for (String entrance : entrances) new Thread(() -> {
            int cut = entrance.lastIndexOf(':');
            try {
                for (InetAddress a : InetAddress.getAllByName(entrance.substring(0, cut))) {
                    InetSocketAddress at = new InetSocketAddress(a, Integer.parseInt(entrance.substring(cut + 1)));
                    if (usable(at)) ask.at(at);
                }
            } catch (UnknownHostException | SecurityException unavailable) { /* Quedan las demás. */ }
        }, "Puente · entrada").start();
    }

    // ---------------------------------------------------------------- memoria entre arranques

    private static void remember(boolean six, InetSocketAddress at, byte[] who) {
        synchronized (known) {
            Map<InetSocketAddress, byte[]> mine = known.get(six ? 1 : 0);
            mine.remove(at);
            mine.put(at, who);
        }
    }

    /** El mismo formato que internet.bin en el PC. */
    static synchronized void save(File file) {
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        out.write(1);
        synchronized (known) {
            if (known.get(0).size() + known.get(1).size() < 4) return;
            for (Map<InetSocketAddress, byte[]> mine : known) {
                out.write(mine.size());
                mine.forEach((at, who) -> {
                    byte[] ip = at.getAddress().getAddress();
                    out.write(who, 0, 20);
                    out.write(ip, 0, ip.length);
                    out.write(at.getPort() >> 8);
                    out.write(at.getPort());
                });
            }
        }
        try (FileOutputStream to = new FileOutputStream(file)) { out.writeTo(to); }
        catch (IOException full) { /* La próxima vez se entrará por las entradas conocidas. */ }
    }

    static synchronized void load(File file) {
        synchronized (known) { if (!known.get(0).isEmpty() || !known.get(1).isEmpty()) return; }
        try (DataInputStream in = new DataInputStream(new BufferedInputStream(new FileInputStream(file)))) {
            if (in.read() != 1) return;
            for (int i = 0; i < 2; i++) {
                for (int count = in.readUnsignedByte(); count > 0; count--) {
                    byte[] who = new byte[20], ip = new byte[i == 0 ? 4 : 16];
                    in.readFully(who);
                    in.readFully(ip);
                    remember(i == 1, new InetSocketAddress(address(ip), in.readUnsignedShort()), who);
                }
            }
        } catch (IOException missing) { /* Primera vez, o archivo dañado. Vale lo que se haya podido leer. */ }
    }

    static synchronized void forget(File file) {
        synchronized (known) { for (Map<InetSocketAddress, byte[]> mine : known) mine.clear(); }
        file.delete();
    }
}
