package es.puente;

import java.io.IOException;
import java.net.*;
import java.nio.BufferUnderflowException;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.security.SecureRandom;
import java.util.*;
import static es.puente.Protocol.*;

final class Endpoint {
    static final int PORT = 21900;
    final String host, number, name;
    final int port;
    final byte[] tag;

    Endpoint(String host, int port, String number, String name, byte[] tag) {
        this.host = host;
        this.port = port;
        this.number = number;
        this.name = name;
        this.tag = tag;
    }

    static Endpoint parse(String text, int defaultPort) {
        String host = text.trim();
        if (host.matches("[0-9 -]+")) {
            String id = host.replace(" ", "").replace("-", "");
            if (!id.matches("[1-9][0-9]{8}"))
                throw new IllegalArgumentException("El número del PC debe tener 9 cifras.");
            return new Endpoint("", defaultPort, id, "", null);
        }
        int port = defaultPort;
        String explicit = null;
        if (host.startsWith("[")) {
            int end = host.indexOf(']');
            if (end < 2 || end + 1 < host.length() && host.charAt(end + 1) != ':')
                throw new IllegalArgumentException("Revisa los corchetes de la dirección IPv6.");
            if (end + 1 < host.length()) explicit = host.substring(end + 2);
            host = host.substring(1, end);
        } else if (host.contains(":") && host.indexOf(':') == host.lastIndexOf(':')) {
            explicit = host.substring(host.indexOf(':') + 1);
            host = host.substring(0, host.indexOf(':'));
        }
        if (explicit != null) {
            if (!explicit.matches("[0-9]{1,5}") || (port = Integer.parseInt(explicit)) < 1 || port > 65535)
                throw new IllegalArgumentException("Usa un puerto entre 1 y 65535.");
        }
        if (host.isEmpty() || host.length() > 253 || !host.matches("[\\p{L}\\p{N}_.:%-]+"))
            throw new IllegalArgumentException("Escribe el número del PC, su nombre o su dirección IP.");
        return new Endpoint(host, port, "", "", null);
    }

    String address() {
        if (host.isEmpty()) return number;
        return (host.contains(":") ? "[" + host + "]" : host) + (port == PORT ? "" : ":" + port);
    }

    static String format(String id) {
        if (!id.matches("[1-9][0-9]{8}")) return id;
        return id.substring(0, 3) + " " + id.substring(3, 6) + " " + id.substring(6);
    }

    private static Set<InetAddress> broadcasts() throws IOException {
        Set<InetAddress> targets = new LinkedHashSet<>();
        targets.add(InetAddress.getByName("255.255.255.255"));
        // Algunas versiones de Android solo permiten consultar parte de las interfaces.
        try {
            Enumeration<NetworkInterface> interfaces = NetworkInterface.getNetworkInterfaces();
            while (interfaces != null && interfaces.hasMoreElements()) {
                NetworkInterface net = interfaces.nextElement();
                if (!net.isUp() || net.isLoopback()) continue;
                for (InterfaceAddress a : net.getInterfaceAddresses())
                    if (a.getBroadcast() != null) targets.add(a.getBroadcast());
            }
        } catch (SocketException | SecurityException ignored) { }
        return targets;
    }

    // PNTE?1 enumera equipos visibles. PNTE?2 pregunta por uno, aunque esté oculto.
    static List<Endpoint> discover(String number) throws IOException {
        return only == null ? discover(number, broadcasts(), PORT)
                : discover(number, Collections.singleton(only.getAddress()), only.getPort());
    }

    /** En las pruebas, a quién preguntar en lugar de a toda la red. */
    static InetSocketAddress only;

    static List<Endpoint> discover(String number, Set<InetAddress> targets, int port) throws IOException {
        byte[] nonce = new byte[8];
        new SecureRandom().nextBytes(nonce);
        byte[] question = ByteBuffer.allocate(14 + number.length())
                .put((number.isEmpty() ? "PNTE?1" : "PNTE?2").getBytes(StandardCharsets.US_ASCII))
                .put(nonce).put(number.getBytes(StandardCharsets.US_ASCII)).array();
        byte[] prefix = ByteBuffer.allocate(14).put("PNTE!1".getBytes(StandardCharsets.US_ASCII)).put(nonce).array();
        Map<String, Endpoint> peers = new LinkedHashMap<>();
        try (DatagramSocket socket = new DatagramSocket()) {
            socket.setBroadcast(true);
            byte[] data = new byte[1024];
            long end = System.nanoTime() + 1_850_000_000L, next = 0;
            while (!Thread.currentThread().isInterrupted() && System.nanoTime() < end && peers.size() < 32) {
                if (System.nanoTime() >= next) {
                    for (InetAddress target : targets) {
                        try { socket.send(new DatagramPacket(question, question.length, target, port)); }
                        catch (IOException ignored) { }
                    }
                    next = System.nanoTime() + 500_000_000L;
                }
                DatagramPacket reply = new DatagramPacket(data, data.length);
                socket.setSoTimeout(180);
                try { socket.receive(reply); } catch (SocketTimeoutException timeout) { continue; }
                if (reply.getLength() < 24) continue;
                ByteBuffer b = read(data);
                b.limit(reply.getLength());
                byte[] check = new byte[14], tag = new byte[8];
                b.get(check).get(tag);
                if (!Arrays.equals(check, prefix)) continue;
                try {
                    int serverPort = u16(b);
                    String name = label(str(b, 256));
                    str(b, 256);
                    String id = b.hasRemaining() ? str(b, 16) : "";
                    if (serverPort == 0 || !id.matches("[1-9][0-9]{8}")) continue;
                    if (!number.isEmpty() && !number.equals(id)) continue;
                    Endpoint pc = new Endpoint(reply.getAddress().getHostAddress(), serverPort, id, name, tag);
                    peers.put(id, pc);
                    if (!number.isEmpty()) break;
                } catch (BufferUnderflowException | IOException malformed) { /* Otro datagrama. */ }
            }
        }
        return new ArrayList<>(peers.values());
    }
}
