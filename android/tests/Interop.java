package es.puente;

import java.io.Closeable;
import java.io.File;
import java.io.IOException;
import java.net.*;
import java.nio.ByteBuffer;
import java.text.Normalizer;
import java.util.*;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicInteger;

/** Ejecuta los componentes de la APK que son independientes de Android contra Host.cs y, con "internet", contra PruebaInternet.cs. */
public final class Interop implements Session.Listener {
    private final CountDownLatch image = new CountDownLatch(1), ended = new CountDownLatch(1);
    private final CountDownLatch afterInput = new CountDownLatch(3);
    private volatile boolean sent;
    private volatile String reason = "";
    private Protocol.Host host;
    private byte[] tag;
    private VideoTiles tiles;
    private boolean screen, keyFrame, exact;
    private static int width = 960, height = 540;
    private volatile double welcomed;
    private volatile int frames, visits;
    private volatile long bytes;

    public void welcome(Protocol.Host pc, byte[] id) {
        host = pc;
        tag = id;
        welcomed = Protocol.now();
        visits++;
    }
    public void monitors(int current, String[] names) {
        screen = current == 0 && names.length == 1 && names[0].contains(width + " × " + height);
    }
    public void status(String text) {}
    public void cursor(boolean visible, int x, int y) {}
    public void lost() {}
    public void finished(String text) {
        reason = text;
        ended.countDown();
        image.countDown();
    }

    public void frame(byte[] data) throws IOException {
        if (data[0] == Protocol.DISPLAY) {
            if (VideoTiles.u16(data, 3) != width || VideoTiles.u16(data, 5) != height || data[7] != 1) throw new IOException("Formato de imagen inesperado.");
            tiles = new VideoTiles(width, height);
        } else if (data[0] == Protocol.VIDEO) {
            int offset = tiles.mask(data);
            frames++;
            if ((data[6] & 1) != 0) {
                // El decodificador del teléfono espera unidades H.264 Annex B.
                while (offset < data.length && data[offset] == 0) offset++;
                if (offset >= data.length || data[offset] != 1) throw new IOException("Falta el inicio de Annex B.");
                keyFrame = true;
            }
            if (sent) afterInput.countDown();
        } else if (data[0] == Protocol.EXACT) {
            tiles.decode(data);
            tiles.draw((x, y, w, h, pixels) -> {
                // El píxel superior izquierdo del patrón siempre tiene ese color BGR.
                if (x == 0 && y == 0 && pixels[0] == 0xfff6f8fa) exact = true;
            });
        }
        bytes += data.length;
        if (host != null && screen && keyFrame && exact) image.countDown();
    }

    private static void check(boolean ok, String message) throws IOException {
        if (!ok) throw new IOException(message);
    }

    private static void rejected(Endpoint pc, String password, byte[] tag, String expected) throws Exception {
        Interop events = new Interop();
        try (Session session = new Session(events, "Android de prueba")) {
            session.start(pc, password, tag, null);
            check(events.ended.await(15, TimeUnit.SECONDS) && events.host == null && events.reason.contains(expected),
                    "Rechazo inesperado. " + events.reason);
        }
    }

    private static void accepted(Endpoint pc, String password, byte[] saved, byte[] expected) throws Exception {
        Interop events = new Interop();
        try (Session session = new Session(events, "Android de prueba")) {
            session.start(pc, password, saved, null);
            check(events.image.await(18, TimeUnit.SECONDS) && events.ended.getCount() == 1,
                    "No llegó la imagen completa. " + events.reason);
            check(events.host.control && events.host.number.equals("123456789")
                    && events.host.name.equals("PC de prueba") && Arrays.equals(events.tag, expected),
                    "Welcome no corresponde al PC simulado.");
            events.control(session);
        }
        check(events.ended.await(3, TimeUnit.SECONDS), "No se cerró la sesión.");
    }

    private void control(Session session) throws Exception {
        session.move(20, 25);
        session.button(1, true, 120, 90);
        session.button(1, false, 120, 90);
        session.wheel(-120);
        session.shortcut(0x11, 0x41);
        session.text("ñ€");
        session.release();
        sent = true;
        check(afterInput.await(5, TimeUnit.SECONDS), "El vídeo se detuvo durante el control. " + reason);
    }

    /** Un puerto de la red de PruebaInternet.cs. Cada paquete lleva delante la dirección del otro extremo. */
    private static final class Port extends DatagramSocket {
        static final AtomicInteger opened = new AtomicInteger();
        private final InetSocketAddress gateway;
        private final boolean six;

        Port(int gateway, boolean six) throws IOException {
            super(new InetSocketAddress("127.0.0.1", 0));
            this.gateway = new InetSocketAddress("127.0.0.1", gateway);
            this.six = six;
            opened.incrementAndGet();
        }

        @Override public void send(DatagramPacket p) throws IOException {
            byte[] ip = p.getAddress().getAddress();
            byte[] data = ByteBuffer.allocate(3 + ip.length + p.getLength()).put((byte) (ip.length + 2)).put(ip)
                    .putShort((short) p.getPort()).put(p.getData(), p.getOffset(), p.getLength()).array();
            super.send(new DatagramPacket(data, data.length, gateway));
        }

        @Override public void receive(DatagramPacket p) throws IOException {
            byte[] data = new byte[2048];
            DatagramPacket in = new DatagramPacket(data, data.length);
            super.receive(in);
            int at = 1 + data[0];
            p.setAddress(InetAddress.getByAddress(Arrays.copyOfRange(data, 1, at - 2)));
            p.setPort((data[at - 2] & 255) << 8 | data[at - 1] & 255);
            System.arraycopy(data, at, p.getData(), 0, in.getLength() - at);
            p.setLength(in.getLength() - at);
        }

        // Para saber si hay IPv6, que lo decide la prueba.
        @Override public void connect(SocketAddress to) { }
        @Override public InetAddress getLocalAddress() {
            try { return InetAddress.getByName(six ? "2001:db8::1" : "0.0.0.0"); }
            catch (UnknownHostException impossible) { throw new IllegalStateException(impossible); }
        }
    }

    // Al terminar no puede quedar ningún hilo de la aplicación, ni por tanto ningún puerto abierto.
    private static void stopped() throws Exception {
        String left = "";
        for (int i = 0; i < 40; i++) {
            left = "";
            for (Thread t : Thread.getAllStackTraces().keySet()) if (t.getName().startsWith("Puente")) left += " " + t.getName();
            if (left.isEmpty()) return;
            Thread.sleep(100);
        }
        throw new IOException("Sigue en marcha:" + left);
    }

    /** Un camino por la red local hasta el PC, que se corta al cerrar lo que devuelve. */
    private static List<Closeable> lan(ServerSocket door, int port) {
        List<Closeable> open = Collections.synchronizedList(new ArrayList<>());
        open.add(door);
        new Thread(() -> {
            try {
                Socket in = door.accept(), out = new Socket("127.0.0.1", port);
                open.add(in);
                open.add(out);
                copy(in, out);
                copy(out, in);
            } catch (IOException cut) { }
        }).start();
        return open;
    }

    private static void copy(Socket from, Socket to) {
        new Thread(() -> {
            byte[] data = new byte[65536];
            try { for (int n; (n = from.getInputStream().read(data)) > 0;) to.getOutputStream().write(data, 0, n); }
            catch (IOException cut) { }
        }).start();
    }

    // Avisa cada vez que la imagen vuelve después de un corte, y comprueba que se puede seguir manejando.
    private void watch(Session session) throws Exception {
        int seen = frames, met = visits, back = 0;
        double last = Protocol.now();
        while (!ended.await(50, TimeUnit.MILLISECONDS)) {
            if (frames == seen) continue;
            if (Protocol.now() - last > 1000 || visits != met) {
                control(session);
                System.out.println("VUELVE " + ++back + (visits == met ? " por el mismo camino" : " por otro camino"));
                met = visits;
            }
            seen = frames;
            last = Protocol.now();
        }
        System.out.println("FIN " + reason);
    }

    private static void internet(Map<String, String> config) throws Exception {
        width = 1920;
        height = 1080;
        int gateway = Integer.parseInt(config.get("pasarela"));
        Internet.ports = () -> new Port(gateway, config.containsKey("six"));
        if (config.containsKey("entradas")) Dht.entrances = config.get("entradas").split(",");
        if (config.containsKey("memoria")) Internet.memory = new File(config.get("memoria"));
        if (config.containsKey("paciencia")) Session.patience = Integer.parseInt(config.get("paciencia"));
        DatagramSocket nobody = new DatagramSocket(new InetSocketAddress("127.0.0.1", 0));
        Endpoint.only = new InetSocketAddress("127.0.0.1", Integer.parseInt(config.getOrDefault("red", "" + nobody.getLocalPort())));

        Endpoint pc = Endpoint.parse(config.get("numero"), Endpoint.PORT);
        List<Closeable> home = Collections.emptyList();
        if (config.containsKey("casa")) { // Como al elegirlo en la lista de equipos de esta red.
            ServerSocket door = new ServerSocket(0, 1, InetAddress.getByName("127.0.0.1"));
            home = lan(door, Integer.parseInt(config.get("casa")));
            pc = new Endpoint("127.0.0.1", door.getLocalPort(), pc.number, "", null);
        }

        Interop events = new Interop();
        double start = Protocol.now();
        try (Session session = new Session(events, "Android de prueba")) {
            session.start(pc, config.get("clave"), null, null);
            if (config.containsKey("cancela")) {
                // Según lo que tarde esa vez, está buscando, saludando o ya dentro.
                boolean in = events.image.await(Integer.parseInt(config.get("cancela")), TimeUnit.MILLISECONDS);
                session.close();
                check(events.ended.await(1, TimeUnit.SECONDS), "No atiende a la cancelación.");
                stopped();
                System.out.println((in ? "ya dentro, " : "") + "para y no queda nada en marcha");
                return;
            }
            boolean in = events.image.await(60, TimeUnit.SECONDS) && events.ended.getCount() == 1;
            double seconds = (Protocol.now() - start) / 1000;
            String expected = config.get("espera");
            if (expected != null) {
                check(!in && events.reason.contains(expected), in ? "Conectó, y no debía." : events.reason);
                System.out.printf(Locale.ROOT, "«%s» en %.1f s%n", events.reason, seconds);
                stopped();
                return;
            }
            check(in, "No conecta en " + seconds + " s. " + events.reason);
            check(events.host.control && events.host.number.equals(config.get("numero")), "Welcome no corresponde al PC.");
            System.out.printf(Locale.ROOT, "entra en %.1f s y se ve en %.1f s%n", (events.welcomed - start) / 1000, seconds);
            if (config.containsKey("red")) check(Port.opened.get() == 0, "Salió a Internet.");
            if (config.containsKey("sigue")) {
                System.out.println("DENTRO");
                if (!home.isEmpty()) {
                    check(Port.opened.get() == 0, "Salió a Internet.");
                    Thread.sleep(1000);
                    for (Closeable way : home) way.close();
                }
                events.watch(session);
                return;
            }
            if (config.containsKey("mide")) {
                Thread.sleep(4000);
                int frames = events.frames;
                long bytes = events.bytes;
                Thread.sleep(5000);
                System.out.printf(Locale.ROOT, "%.0f imágenes/s, %.1f Mb/s%n", (events.frames - frames) / 5.0, (events.bytes - bytes) / 625000.0);
                check(events.frames - frames > 50, "El vídeo va a tirones.");
            }
            events.control(session);
        }
        check(events.ended.await(3, TimeUnit.SECONDS), "No se cerró la sesión.");
        stopped();
    }

    private static Map<String, String> config(String... items) {
        Map<String, String> config = new HashMap<>();
        for (String item : items) {
            int p = item.indexOf('=');
            if (p > 0) config.put(item.substring(0, p), item.substring(p + 1));
        }
        return config;
    }

    public static void main(String[] args) throws Exception {
        if (args[0].equals("internet")) {
            try { internet(config(args)); }
            catch (IOException failed) { System.out.println("FALLO " + failed.getMessage()); System.exit(1); }
            System.exit(0);
        }
        for (String host : new String[]{"127.0.0.1", "localhost", "10.0.0.10", "[::1]:222"})
            check(host.equals(Endpoint.format(host)), "La dirección se ha agrupado como número de PC.");
        check("123 456 789".equals(Endpoint.format("123456789")), "Formato de número incorrecto.");
        Map<String, String> config = config(args[0].split(" "));
        Set<InetAddress> loopback = Collections.singleton(InetAddress.getByName("127.0.0.1"));
        int udp = Integer.parseInt(config.get("udp"));
        byte[] tag = Base64.getDecoder().decode(config.get("tag"));
        Endpoint direct = Endpoint.parse("127.0.0.1:" + config.get("port"), Endpoint.PORT);
        String id = Endpoint.parse("123 456 789", Endpoint.PORT).number;
        List<Endpoint> found = Endpoint.discover(id, loopback, udp);
        check(found.size() == 1 && found.get(0).address().equals(direct.address())
                && Arrays.equals(found.get(0).tag, tag), "Falló la búsqueda por número.");
        List<Endpoint> all = Endpoint.discover("", loopback, udp);
        check(all.size() == 1 && all.get(0).number.equals(id), "Falló la lista de equipos.");
        System.out.println("OK  UDP local por número y lista de equipos");

        String temporary = config.get("temporary").toUpperCase(Locale.ROOT);
        byte[] other = tag.clone();
        other[0] ^= 1;
        rejected(direct, temporary, other, "distinto");
        rejected(direct, "credencial-ficticia-incorrecta", tag, "contraseña no es correcta");
        System.out.println("OK  Rechazos del host incorrecto y de la contraseña incorrecta");

        accepted(found.get(0), temporary.substring(0, 4) + "- " + temporary.substring(4), null, tag);
        System.out.println("OK  Temporal con mayúsculas, guion y espacio");
        accepted(direct, Normalizer.normalize(config.get("permanent"), Normalizer.Form.NFD), tag, tag);
        System.out.println("OK  Permanente con acentos, etiqueta guardada, H.264 y baldosas exactas");
    }
}
