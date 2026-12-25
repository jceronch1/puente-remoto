package es.puente;

import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.UnknownHostException;
import java.util.*;

/** Direcciones a las que se llama a la vez para abrirse paso, como Knocker en Net/Internet.cs. */
final class Knocker {
    private static final class Target {
        final InetSocketAddress at;
        double next;
        int count;
        Target(InetSocketAddress at) { this.at = at; }
    }

    private final List<Target> targets = new ArrayList<>();
    private final Set<InetSocketAddress> seen = new HashSet<>(), nets = new HashSet<>();
    private final ArrayDeque<InetSocketAddress> around = new ArrayDeque<>();

    /** Ya se sabe alguna dirección del PC. */
    synchronized boolean any() { return !seen.isEmpty(); }
    /** El PC está tras una operadora que reparte sus salidas entre varias direcciones. */
    synchronized boolean wide() { return !nets.isEmpty(); }

    synchronized void add(List<InetSocketAddress> all) {
        for (InetSocketAddress at : all) {
            if (seen.contains(at)) continue;
            if (!sweep(at)) {
                if (targets.size() >= 16) continue;
                targets.add(new Target(at));
            }
            seen.add(at);
        }
    }

    private static InetSocketAddress last(InetSocketAddress at, int value) {
        byte[] ip = at.getAddress().getAddress();
        ip[ip.length - 1] = (byte) value;
        try { return new InetSocketAddress(InetAddress.getByAddress(ip), at.getPort()); }
        catch (UnknownHostException impossible) { throw new IllegalArgumentException(impossible); }
    }

    // Hay operadoras que reparten las salidas de cada cliente entre unas cuantas direcciones seguidas, con el mismo puerto. Si
    // se ha visto al PC en dos, puede llegar desde cualquiera de ellas. Se llama a todas, y ya no hace falta insistir en cada una.
    private boolean sweep(InetSocketAddress at) {
        if (at.getAddress().getAddress().length != 4) return false;
        InetSocketAddress net = last(at, 0);
        if (nets.contains(net)) return true;
        boolean two = false;
        for (InetSocketAddress other : seen) two |= last(other, 0).equals(net);
        if (!two) return false;
        nets.add(net);
        targets.removeIf(t -> last(t.at, 0).equals(net));
        for (int i = 0; i < 3 * 254; i++) around.add(last(at, 1 + i % 254));
        return true;
    }

    /** A quién toca enviar ahora. Hay que preguntarlo a menudo. */
    synchronized List<InetSocketAddress> due() {
        List<InetSocketAddress> now = new ArrayList<>();
        double time = Protocol.now();
        for (Target t : targets) {
            if (time < t.next) continue;
            t.next = time + (++t.count < 12 ? 100 : 250);
            now.add(t.at);
        }
        for (int i = 0; i < 12 && !around.isEmpty(); i++) now.add(around.remove());
        return now;
    }
}
