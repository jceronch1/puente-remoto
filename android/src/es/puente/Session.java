package es.puente;

import java.io.*;
import java.net.*;
import java.nio.*;
import java.nio.charset.StandardCharsets;
import java.util.*;
import java.util.concurrent.*;
import static es.puente.Protocol.*;

/** Una sola sesión en primer plano. Si se corta, vuelve a conectar sola. Los métodos de Listener se llaman en el hilo de lectura. */
final class Session implements Closeable {
    interface Listener {
        void status(String text);
        void welcome(Host pc, byte[] tag);
        void frame(byte[] message) throws IOException;
        void cursor(boolean visible, int x, int y);
        void monitors(int current, String[] names);
        void lost();
        void finished(String reason);
    }

    interface Tunnel {
        Endpoint server();
        byte[] join(Socket socket, String number) throws IOException;
    }

    /** Una conexión recién abierta y, si se sabe, el identificador que anuncia el PC. */
    private static final class Route {
        final Socket socket;
        final byte[] tag;
        Route(Socket socket, byte[] tag) {
            this.socket = socket;
            this.tag = tag;
        }
    }

    private interface Way { Route open() throws IOException, InterruptedException; }

    private static final String LOST = "Se ha perdido la conexión con el PC. Comprueba la cobertura del celular y vuelve a conectar.";
    private static final int SILENCE_MS = 8000;
    private static final int[] PAUSES = {0, 250, 500, 1000, 2000, 4000};
    /** Lo que se insiste después de un corte, en ms. Mientras, la pantalla del celular sigue encendida. */
    static int patience = 180000;

    private final Listener listener;
    private final LinkedBlockingDeque<byte[]> queue = new LinkedBlockingDeque<>(512);
    private final String viewer;
    private volatile boolean closed, live, control; // live: se ha entrado en el PC y no se ha cortado
    private volatile Thread sending, reading;
    private volatile Socket socket;
    private volatile double trip;
    private volatile int monitor;
    private volatile boolean light;
    private byte[] tag; // el identificador que debe dar el PC

    Session(Listener events, String viewer) {
        this.listener = events;
        this.viewer = viewer;
    }

    void start(Endpoint pc, String password, byte[] savedTag, Tunnel relay) {
        tag = savedTag;
        reading = new Thread(() -> run(pc, password, relay), "Puente · conexión");
        reading.start();
    }

    private void run(Endpoint pc, String password, Tunnel relay) {
        String reason = "";
        double cut = 0; // cuándo se cortó, si ya se había entrado
        int tries = 0;
        try {
            while (!closed) {
                Exception why = visit(pc, password, relay, cut > 0);
                boolean inside = live;
                drop();
                if (closed) break;
                if (inside) {
                    cut = now();
                    tries = 0;
                }
                if (cut == 0 || settled(why, inside)) {
                    reason = explain(why, pc);
                    break;
                }
                if (now() - cut > patience) {
                    reason = LOST;
                    break;
                }
                if (inside) {
                    listener.lost();
                    listener.status("Se ha cortado la conexión. Volviendo a conectar…");
                }
                Thread.sleep(PAUSES[Math.min(tries++, PAUSES.length - 1)]);
            }
        } catch (InterruptedException cancelled) {
            // Solo lo interrumpe close.
        } finally {
            close();
            listener.finished(reason);
        }
    }

    // Una conexión entera, desde que se busca el PC hasta que algo falla, que es lo que devuelve.
    private Exception visit(Endpoint pc, String password, Tunnel relay, boolean again) {
        try {
            byte[] advertised = null;
            if (relay == null && !pc.number.isEmpty()) {
                if (!again) listener.status("Buscando el PC en esta red y por Internet…");
                Route route = find(pc);
                socket = route.socket;
                advertised = route.tag;
            } else {
                if (!again) listener.status(relay == null ? "Conectando al PC…" : "Conectando a tu servidor…");
                socket = connect(relay == null ? pc : relay.server());
                if (closed) return null;
                if (relay != null) advertised = relay.join(socket, pc.number);
            }
            if (closed) return null;
            if (!again) listener.status("Comprobando la contraseña…");
            Socket mine = socket;
            mine.setSoTimeout(20000);
            Channel channel = Channel.connect(mine, password, tag == null ? advertised : tag);
            tag = channel.tag;
            mine.setSoTimeout(SILENCE_MS);
            channel.send(options(viewer, monitor, light));
            queue.clear();
            trip = -1;
            sending = new Thread(() -> transmit(channel, mine), "Puente · envío");
            sending.start();
            while (!closed) handle(channel.receive(), pc.number);
            return null;
        } catch (IOException | RuntimeException e) {
            return e;
        }
    }

    // Si volver a conectar no lo arregla: lo ha decidido alguien en el PC, la contraseña ya no vale o no se puede ver el vídeo.
    private static boolean settled(Exception why, boolean inside) {
        if (why instanceof Channel.Refusal) return !((Channel.Refusal) why).later;
        return inside && !(why instanceof SocketException || why instanceof EOFException || why instanceof InterruptedIOException);
    }

    private static String explain(Exception why, Endpoint pc) {
        String byNumber = pc.number.isEmpty() ? " Desde otra red, usa su número de 9 cifras." : "";
        if (why instanceof UnknownHostException) return "No se encuentra esa dirección. Revisa el nombre o prueba con la IP.";
        if (why instanceof ConnectException || why instanceof NoRouteToHostException)
            return "No se pudo conectar. Comprueba la dirección, el puerto y que Puente esté abierto en el PC." + byNumber;
        if (why instanceof SocketTimeoutException) return "El equipo no responde. Comprueba la red y el cortafuegos de Windows." + byNumber;
        if (why instanceof EOFException || why instanceof SocketException) return "Se ha cerrado la conexión con el PC.";
        if (why instanceof IOException) return why.getMessage() == null ? "Se interrumpió la sesión." : why.getMessage();
        return "No se pudo completar la sesión. Comprueba la versión de Puente y los permisos de red.";
    }

    // Busca el número en esta red y por Internet a la vez, y se queda con la primera conexión que se abra.
    private Route find(Endpoint pc) throws IOException {
        CompletableFuture<Route> first = new CompletableFuture<>();
        CompletableFuture<IOException> near = attempt(first, () -> nearby(pc)), far = attempt(first, () -> {
            Thread.sleep(300); // En la misma red contesta antes, y no hace falta salir de ella.
            return first.isDone() ? null : new Route(Internet.open(pc.number, first::isDone), null);
        });
        // Si está en esta red pero no se puede conectar, esa es la explicación que sirve.
        near.thenAcceptBoth(far, (here, there) -> {
            if (!first.isDone()) first.completeExceptionally(here != null ? here : there);
        });
        try {
            return first.get();
        } catch (ExecutionException e) {
            throw (IOException) e.getCause();
        } catch (InterruptedException e) {
            throw new InterruptedIOException("Conexión cancelada.");
        } finally {
            first.cancel(false); // El camino que siga buscando lo ve y para.
        }
    }

    // Da la explicación de por qué no se ha podido, o null si no hay nada que explicar.
    private static CompletableFuture<IOException> attempt(CompletableFuture<Route> first, Way way) {
        CompletableFuture<IOException> problem = new CompletableFuture<>();
        new Thread(() -> {
            IOException why = null;
            try {
                Route found = way.open();
                if (found != null && !first.complete(found)) found.socket.close();
            } catch (IOException e) {
                why = e;
            } catch (InterruptedException | RuntimeException e) {
                why = new IOException("No se pudo buscar el PC. Comprueba la conexión del celular.", e);
            }
            problem.complete(why);
        }, "Puente · camino al PC").start();
        return problem;
    }

    // Null si el número no está en esta red. El que se elige en la lista ya trae su dirección.
    private static Route nearby(Endpoint pc) throws IOException {
        if (pc.host.isEmpty()) {
            List<Endpoint> found = Collections.emptyList();
            try { found = Endpoint.discover(pc.number); } catch (IOException offline) { /* Tampoco está en esta red. */ }
            if (found.isEmpty()) return null;
            pc = found.get(0);
        }
        return new Route(connect(pc), pc.tag);
    }

    private static Socket connect(Endpoint target) throws IOException {
        InetAddress[] addresses = InetAddress.getAllByName(target.host);
        IOException problem = new UnknownHostException();
        for (InetAddress address : addresses) {
            Socket s = new Socket();
            try {
                s.connect(new InetSocketAddress(address, target.port), addresses.length > 1 ? 4000 : 7500);
                s.setSoTimeout(20000);
                return s;
            } catch (IOException e) {
                s.close();
                problem = e;
            }
        }
        throw problem;
    }

    private void transmit(Channel channel, Socket mine) {
        try {
            double next = 0;
            int pings = 0;
            while (sending == Thread.currentThread()) {
                double t = now();
                if (t >= next) {
                    channel.send(packet(PING, 16).putDouble(t).putDouble(trip).array());
                    next = t + (pings++ < 6 ? 100 : 1000);
                }
                byte[] message = queue.pollFirst(Math.max(1, (long) (next - now())), TimeUnit.MILLISECONDS);
                if (message != null) channel.send(message);
            }
        } catch (InterruptedException stopped) {
            Thread.currentThread().interrupt();
        } catch (IOException | RuntimeException error) {
            hangUp(mine);
        }
    }

    // El hilo de lectura lo nota y vuelve a conectar.
    private static void hangUp(Socket s) {
        if (s != null) try { s.close(); } catch (IOException ignored) { }
    }

    private void handle(byte[] data, String number) throws IOException {
        ByteBuffer b = read(data);
        int type = u8(b);
        switch (type) {
            case WELCOME:
                Host pc = new Host(b);
                if (!number.isEmpty() && !number.equals(pc.number))
                    throw new IOException("El número del PC que respondió no coincide con el solicitado.");
                live = true;
                control = pc.control;
                listener.welcome(pc, tag);
                break;
            case DISPLAY:
                listener.frame(data);
                break;
            case VIDEO:
            case EXACT:
                b.get();
                int seq = b.getInt();
                double at = now();
                listener.frame(data);
                int held = (int) Math.min(65535, (now() - at) * 20);
                post(packet(ACK, 6).putInt(seq).putShort((short) held).array());
                break;
            case CURSOR:
                listener.cursor(u8(b) != 0, b.getInt(), b.getInt());
                break;
            case MONITORS:
                int current = u8(b);
                String[] screens = new String[u8(b)];
                for (int i = 0; i < screens.length; i++)
                    screens[i] = "Pantalla " + (i + 1) + " · " + u16(b) + " × " + u16(b) + (u8(b) == 1 ? " · principal" : "");
                listener.monitors(current, screens);
                break;
            case PONG:
                trip = now() - b.getDouble();
                break;
            case STATUS:
                int code = u8(b);
                String detail = label(str(b, 512));
                String[] states = {"", "Esperando que acepten en el PC…", "Escritorio protegido. Se necesita el servicio de Puente.",
                        "No hay una pantalla disponible en el PC.", "El PC no permite el control.", "No se puede transmitir la pantalla."};
                listener.status(!detail.isEmpty() ? detail : code < states.length ? states[code] : "");
                break;
            case BYE:
                int why = u8(b);
                throw new Channel.Refusal(why == 1 ? "Otro visor se conectó al PC." :
                        why == 2 ? "Han rechazado la sesión en el PC." :
                        why == 3 ? "El PC se está apagando." : "La sesión terminó desde el PC.");
        }
    }

    private void post(byte[] data) {
        // Si la cola se llena, se empieza otra conexión: Windows suelta los botones pulsados y no llegan órdenes atrasadas.
        if (live && !queue.offerLast(data)) hangUp(socket);
    }

    void needKey() { post(new byte[]{NEED_KEY}); }
    void settings(int monitor, boolean light) {
        this.monitor = monitor;
        this.light = light;
        post(options(null, monitor, light));
    }

    void move(int x, int y) {
        if (!control) return;
        byte[] latest = queue.peekLast();
        if (latest != null && latest[0] == MOVE) queue.removeLastOccurrence(latest);
        post(packet(MOVE, 8).putInt(x).putInt(y).array());
    }

    void button(int which, boolean down, int x, int y) {
        if (control) post(packet(BUTTON, 10).put((byte) which).put((byte) (down ? 1 : 0)).putInt(x).putInt(y).array());
    }

    void wheel(int amount) {
        if (control) post(packet(WHEEL, 8).putInt(amount).putInt(0).array());
    }

    void key(int vk, boolean down) {
        if (!control) return;
        boolean extended = (vk >= 33 && vk <= 46) || vk == 91;
        int flags = (down ? 0 : 2) | (extended ? 1 : 0);
        post(packet(KEY, 5).put((byte) vk).putShort((short) 0).put((byte) flags).put((byte) 2).array());
    }

    void shortcut(int... codes) {
        for (int key : codes) key(key, true);
        for (int i = codes.length - 1; i >= 0; i--) key(codes[i], false);
    }

    void text(String value) {
        if (!control) return;
        // El servidor lee como máximo 256 bytes por mensaje. No cortar un par UTF-16.
        for (int i = 0; i < value.length();) {
            int end = Math.min(i + 80, value.length());
            if (end < value.length() && Character.isHighSurrogate(value.charAt(end - 1))) end--;
            byte[] bytes = value.substring(i, end).getBytes(StandardCharsets.UTF_8);
            post(packet(TEXT, 4 + bytes.length).putInt(bytes.length).put(bytes).array());
            i = end;
        }
    }

    void release() { if (control) post(new byte[]{RELEASE}); }

    private void drop() {
        live = control = false;
        Thread sender = sending;
        sending = null;
        if (sender != null) sender.interrupt();
        hangUp(socket);
    }

    @Override public void close() {
        closed = true;
        drop();
        Thread reader = reading;
        if (reader != null && reader != Thread.currentThread()) reader.interrupt();
    }
}
