package es.puente;

import java.io.*;
import java.net.*;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.util.ArrayDeque;
import java.util.Iterator;
import static es.puente.Protocol.now;

/**
 * Flujo ordenado para Channel por el camino que ha abierto Internet, que le entrega lo que
 * llega. Mismo formato que Net/UdpLink.cs. Un trozo conserva su índice al repetirse, pero cada
 * transmisión lleva un número nuevo para distinguir pérdidas y medir el viaje.
 */
final class UdpLink extends Socket {
    private static final byte DATA = 0x51, ACK = 0x52, PING = 0x53, END = 0x54;
    private static final int MTU = 1200, HEADER = 21, BODY = MTU - HEADER;
    private static final int CAPACITY = 4096, MAX_RANGES = 60, MAX_QUEUE = 128;
    private static final int ALIVE_MS = 3000, DEAD_MS = 12000;

    private final DatagramSocket net;
    private final InetSocketAddress remote;
    private final long other;
    private final Object gate = new Object();
    private volatile boolean closed;
    private boolean notifyPeer;
    private IOException failure;
    private int timeout;
    private double heard = now(), sent = heard - ALIVE_MS;

    UdpLink(DatagramSocket net, InetSocketAddress remote, long other) {
        this.net = net;
        this.remote = remote;
        this.other = other;
    }

    /** Desde aquí el puerto es suyo, y lo cierra al terminar. */
    void start() { new Thread(this::sendLoop, "Puente · UDP envío").start(); }

    // El entero de 32 bits que viaja representa el valor más próximo al esperado.
    private static long expand(int value, long near) { return near + (value - (int) near); }

    private void await(double ms) throws InterruptedIOException {
        try { gate.wait(Math.max(1L, (long) Math.ceil(ms))); }
        catch (InterruptedException e) {
            Thread.currentThread().interrupt();
            throw new InterruptedIOException("Se interrumpió la conexión por Internet.");
        }
    }

    private void stop(IOException error, boolean tell) {
        synchronized (gate) {
            if (closed) return;
            failure = error;
            notifyPeer = tell;
            closed = true;
            gate.notifyAll();
        }
    }

    @Override public void close() { stop(null, true); }
    @Override public boolean isClosed() { return closed; }
    @Override public boolean isConnected() { return true; }
    @Override public InetAddress getInetAddress() { return remote.getAddress(); }
    @Override public int getPort() { return remote.getPort(); }
    @Override public SocketAddress getRemoteSocketAddress() { return remote; }
    @Override public void setTcpNoDelay(boolean enabled) { /* El enlace ya envía de inmediato. */ }
    @Override public void setSoTimeout(int ms) {
        if (ms < 0) throw new IllegalArgumentException();
        synchronized (gate) { timeout = ms; }
    }
    @Override public int getSoTimeout() { synchronized (gate) { return timeout; } }
    @Override public InputStream getInputStream() { return input; }
    @Override public OutputStream getOutputStream() { return output; }

    private static void bounds(byte[] bytes, int at, int size) {
        if (at < 0 || size < 0 || at > bytes.length - size) throw new IndexOutOfBoundsException();
    }

    // Bajada de vídeo. Se reservan solo los trozos que llegan y se reciclan al
    // consumirlos. La ventana se mide a partir del primero que aún no se ha leído.
    private final byte[][] incoming = new byte[CAPACITY][];
    private final int[] lengths = new int[CAPACITY];
    private final ArrayDeque<byte[]> spare = new ArrayDeque<>();
    private long reading, wanted, advertised;
    private int offset;

    private final InputStream input = new InputStream() {
        @Override public int read() throws IOException {
            byte[] one = new byte[1];
            return read(one, 0, 1) == -1 ? -1 : one[0] & 255;
        }

        @Override public int read(byte[] data, int at, int length) throws IOException {
            bounds(data, at, length);
            if (length == 0) return 0;
            synchronized (gate) {
                double deadline = timeout == 0 ? Double.POSITIVE_INFINITY : now() + timeout;
                while (reading == wanted) {
                    if (closed) {
                        if (failure != null) throw failure;
                        return -1;
                    }
                    double left = deadline - now();
                    if (left <= 0) throw new SocketTimeoutException();
                    await(Math.min(left, DEAD_MS));
                }
                int done = 0;
                while (reading < wanted && done < length) {
                    int i = (int) (reading % CAPACITY);
                    if (lengths[i] == 0) break; // Fin de flujo, incluso si llega antes que otro trozo.
                    int n = Math.min(length - done, lengths[i] - offset);
                    System.arraycopy(incoming[i], offset, data, at + done, n);
                    offset += n;
                    done += n;
                    if (offset == lengths[i]) {
                        if (spare.size() < 256) spare.addLast(incoming[i]);
                        incoming[i] = null;
                        reading++;
                        offset = 0;
                    }
                }
                if (reading - advertised >= CAPACITY / 4) acknowledge(0);
                return done == 0 ? -1 : done;
            }
        }

        @Override public void close() { UdpLink.this.close(); }
    };

    // Intervalos de transmisiones recibidas en orden ascendente. Basta conservar
    // los últimos 60 que caben en un acuse de Puente.
    private final long[] low = new long[MAX_RANGES + 1], high = new long[MAX_RANGES + 1];
    private int ranges, unacked;
    private double topAt, ackDue = Double.POSITIVE_INFINITY;

    private void removeRange(int index) {
        int n = --ranges - index;
        System.arraycopy(low, index + 1, low, index, n);
        System.arraycopy(high, index + 1, high, index, n);
    }

    private boolean note(long number, long floor, double time) {
        while (ranges > 1 && high[0] < floor) removeRange(0);
        int i = ranges;
        while (i > 0 && low[i - 1] > number) i--;
        if (i > 0 && high[i - 1] >= number) return false;
        if (i == ranges) topAt = time;
        boolean append = i > 0 && high[i - 1] + 1 == number;
        if (append) {
            high[i - 1] = number;
            if (i < ranges && low[i] == number + 1) {
                high[i - 1] = high[i];
                removeRange(i);
            }
        } else if (i < ranges && low[i] == number + 1) {
            low[i] = number;
        } else {
            System.arraycopy(low, i, low, i + 1, ranges - i);
            System.arraycopy(high, i, high, i + 1, ranges - i);
            low[i] = high[i] = number;
            if (++ranges > MAX_RANGES) removeRange(0);
        }
        return append && ranges == 1;
    }

    private void acknowledge(double when) {
        if (when < ackDue) {
            ackDue = when;
            gate.notifyAll();
        }
    }

    private void writeAck(ByteBuffer b, double time) {
        b.put(ACK).putLong(other).putInt((int) high[ranges - 1]);
        b.putShort((short) Math.min(65535, (int) ((time - topAt) * 10)));
        b.putInt((int) wanted).putShort((short) (CAPACITY - 1 - (wanted - reading)));
        b.put((byte) ranges);
        for (int i = ranges - 1; i >= 0; i--) {
            long gap = i == ranges - 1 ? 0 : low[i + 1] - high[i] - 1;
            b.putShort((short) Math.min(65535, gap));
            b.putShort((short) Math.min(65535, high[i] - low[i]));
        }
        advertised = reading;
        unacked = 0;
        ackDue = Double.POSITIVE_INFINITY;
    }

    /** Atiende un datagrama que viene de ese PC y es de esta conexión. */
    void receive(ByteBuffer b, int size) {
        synchronized (gate) {
            if (!closed && size <= MTU) receive(b, size, now());
        }
    }

    private void receive(ByteBuffer b, int size, double time) {
        byte type = b.get(0);
        if (type == END && size == 9) { stop(null, false); return; }
        if (type == ACK) { readAck(b, size, time); return; }
        if (!(type == DATA && size >= HEADER || type == PING && size == 17)) return;
        long largest = ranges == 0 ? 1 : high[ranges - 1];
        long n = expand(b.getInt(9), largest), floor = expand(b.getInt(13), n);
        if (n < 1 || n > largest + 65535 || floor < 1 || floor > n) return;
        boolean ordered = true;
        if (type == DATA) {
            long segment = expand(b.getInt(17), wanted);
            // Nunca confirmar como recibido lo que no se pudo almacenar.
            if (segment < 0 || segment - reading >= CAPACITY - 1) return;
            int i = (int) (segment % CAPACITY);
            if (segment >= wanted && incoming[i] == null) {
                incoming[i] = spare.isEmpty() ? new byte[BODY] : spare.removeLast();
                lengths[i] = size - HEADER;
                System.arraycopy(b.array(), HEADER, incoming[i], 0, lengths[i]);
                if (segment == wanted) {
                    do { wanted++; } while (incoming[(int) (wanted % CAPACITY)] != null);
                    gate.notifyAll();
                } else ordered = false;
            } else ordered = false;
        }
        heard = time;
        ordered &= note(n, floor, time);
        acknowledge(++unacked >= 2 || !ordered || type == PING ? 0 : time + 4);
    }

    // El visor solo sube mensajes de control y el saludo. Ventana independiente
    // de la del vídeo, limitada por los acuses y por el espacio libre del PC.
    private static final class Piece {
        final byte[] data = new byte[BODY];
        final long segment;
        long number;
        int length, retries;
        double at, due;
        Piece(long segment) { this.segment = segment; }
    }

    private final ArrayDeque<Piece> outgoing = new ArrayDeque<>();
    private long written, fresh, limit = 64, number = 1;
    private double window = 16, recoveryUntil, rtt, deviation;

    private final OutputStream output = new OutputStream() {
        @Override public void write(int v) throws IOException { write(new byte[]{(byte) v}, 0, 1); }

        @Override public void write(byte[] source, int at, int size) throws IOException {
            bounds(source, at, size);
            synchronized (gate) {
                while (size > 0) {
                    while (!closed && outgoing.size() >= MAX_QUEUE) await(DEAD_MS);
                    if (closed) throw failure == null ? new SocketException("Enlace cerrado.") : failure;
                    Piece p = outgoing.peekLast();
                    if (p == null || p.number != 0 || p.length == BODY) {
                        p = new Piece(written++);
                        outgoing.addLast(p);
                    }
                    int n = Math.min(size, BODY - p.length);
                    System.arraycopy(source, at, p.data, p.length, n);
                    p.length += n;
                    size -= n;
                    at += n;
                    gate.notifyAll();
                }
            }
        }

        @Override public void close() { UdpLink.this.close(); }
    };

    private final long[] ackLow = new long[MAX_RANGES], ackHigh = new long[MAX_RANGES];

    private void readAck(ByteBuffer b, int size, double time) {
        if (size < 26) return;
        int count = b.get(21) & 255;
        long largest = expand(b.getInt(9), number), next = expand(b.getInt(15), fresh);
        if (count < 1 || count > MAX_RANGES || 22 + 4 * count != size ||
                largest < 1 || largest >= number || next < 0 || next > fresh) return;
        long edge = largest;
        for (int i = 0; i < count; i++) {
            int gap = b.getShort(22 + 4 * i) & 65535;
            if (i == 0 && gap != 0) return;
            ackHigh[i] = edge - gap;
            ackLow[i] = ackHigh[i] - (b.getShort(24 + 4 * i) & 65535);
            if (ackLow[i] < 1) return;
            edge = ackLow[i] - 1;
        }
        heard = time;
        limit = Math.max(limit, next + (b.getShort(19) & 65535));
        for (Iterator<Piece> it = outgoing.iterator(); it.hasNext();) {
            Piece p = it.next();
            if (p.number == 0) break;
            boolean done = p.segment < next;
            for (int i = 0; !done && i < count && p.number <= ackHigh[i]; i++)
                done = p.number >= ackLow[i];
            if (done) {
                it.remove();
                window = Math.min(MAX_QUEUE, window + 1 / window);
                if (p.number == largest) {
                    double sample = Math.max(.1, time - p.at - Math.min(50, (b.getShort(13) & 65535) / 10.0));
                    if (rtt == 0) { rtt = sample; deviation = sample / 2; }
                    else {
                        deviation += (Math.abs(rtt - sample) - deviation) / 4;
                        rtt += (sample - rtt) / 8;
                    }
                }
            } else if (largest - p.number >= 3) {
                // Pérdida probable. Dejar un breve margen a un paquete desordenado.
                p.due = Math.min(p.due, p.at + Math.max(5, rtt * .75));
            }
        }
        gate.notifyAll();
    }

    private void nextDatagram(ByteBuffer b) throws IOException {
        while (!closed) {
            double time = now();
            if (time - heard >= DEAD_MS) throw new SocketTimeoutException();
            if (time >= ackDue) { writeAck(b, time); break; }
            double due = Math.min(heard + DEAD_MS, ackDue);
            long oldest = number;
            Piece piece = null;
            int flight = 0;
            for (Piece p : outgoing) {
                if (p.number == 0) {
                    if (piece == null && flight < window && p.segment < limit) piece = p;
                    break;
                }
                flight++;
                oldest = Math.min(oldest, p.number);
                if (time >= p.due && piece == null) piece = p;
                due = Math.min(due, p.due);
            }
            double ping = sent + (fresh < written && fresh >= limit ? 300 : ALIVE_MS);
            if (piece == null && time < ping) {
                await(Math.min(due, ping) - time);
                continue;
            }
            b.put(piece == null ? PING : DATA).putLong(other).putInt((int) number).putInt((int) oldest);
            if (piece != null) {
                if (piece.number == 0) fresh++;
                else {
                    piece.retries++;
                    if (time >= recoveryUntil) {
                        window = Math.max(4, window * .7);
                        recoveryUntil = time + Math.max(20, rtt);
                    }
                }
                piece.number = number;
                piece.at = time;
                double wait = rtt == 0 ? 300 : Math.max(40, rtt + 4 * deviation + 12);
                piece.due = time + Math.min(2000, wait * (1 << Math.min(5, piece.retries)));
                b.putInt((int) piece.segment).put(piece.data, 0, piece.length);
            }
            number++;
            break;
        }
        sent = now();
    }

    private void sendLoop() {
        ByteBuffer b = ByteBuffer.allocate(MTU).order(ByteOrder.LITTLE_ENDIAN);
        DatagramPacket packet = new DatagramPacket(b.array(), 0, remote);
        try {
            while (!closed) {
                b.clear();
                synchronized (gate) { nextDatagram(b); }
                if (!closed) send(packet, b.position());
            }
        } catch (IOException e) {
            stop(e, false);
        } catch (RuntimeException e) {
            stop(new IOException("No se pudo enviar por el enlace de Puente.", e), false);
        } finally {
            // También al pulsar Desconectar, toda la E/S queda fuera del hilo de la interfaz.
            if (notifyPeer) {
                b.put(0, END).putLong(1, other);
                for (int i = 0; i < 3; i++) send(packet, 9);
            }
            net.close();
        }
    }

    // Si la cobertura se va un momento, es como si el paquete se perdiera. Del silencio largo se ocupa nextDatagram.
    private void send(DatagramPacket packet, int size) {
        packet.setLength(size);
        try { net.send(packet); } catch (IOException lost) { }
    }
}
