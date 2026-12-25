package es.puente;

import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;

// El primer byte siempre es Msg. Los textos de Packet.Str llevan la longitud en bytes.
final class Protocol {
    static final int WELCOME = 1, DISPLAY = 2, VIDEO = 3, EXACT = 4, CURSOR = 6,
            STATUS = 7, BYE = 8, PONG = 9, MONITORS = 11;
    static final int START = 64, ACK = 65, NEED_KEY = 66, OPTIONS = 67,
            MOVE = 68, BUTTON = 69, WHEEL = 70, KEY = 71, TEXT = 72,
            RELEASE = 73, PING = 75;

    /** Milisegundos desde un momento cualquiera, sin que afecte cambiar la hora. */
    static double now() { return System.nanoTime() / 1_000_000.0; }

    static ByteBuffer read(byte[] data) {
        return ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN);
    }

    static int u8(ByteBuffer b) { return b.get() & 255; }
    static int u16(ByteBuffer b) { return b.getShort() & 65535; }

    static String str(ByteBuffer b, int max) throws IOException {
        int count = b.getInt();
        if (count < 0 || count > max || count > b.remaining())
            throw new IOException("Puente recibió un texto de tamaño incorrecto.");
        byte[] bytes = new byte[count];
        b.get(bytes);
        return new String(bytes, StandardCharsets.UTF_8);
    }

    static String label(String text) {
        return text.replaceAll("[\\p{Cc}\\p{Cf}]", "").trim();
    }

    static ByteBuffer packet(int type, int size) {
        return ByteBuffer.allocate(1 + size).order(ByteOrder.LITTLE_ENDIAN).put((byte) type);
    }

    static byte[] options(String viewer, int monitor, boolean light) {
        byte[] name = viewer == null ? null : viewer.getBytes(StandardCharsets.UTF_8);
        ByteBuffer p = name == null ? packet(OPTIONS, 5) :
                packet(START, name.length + 10).putInt(name.length).put(name).put((byte) 1);
        // H.264 con baldosas exactas, sin audio ni sincronización del portapapeles.
        return p.put((byte) monitor).put((byte) (light ? 15 : 30))
                .put((byte) (light ? 2 : 0)).putShort((short) 0).array();
    }

    static final class Host {
        final String name, number;
        final boolean control;
        Host(ByteBuffer b) throws IOException {
            name = label(str(b, 256));
            str(b, 256); str(b, 256); b.getInt();
            control = (b.getInt() & 1) != 0;
            b.get();
            int macs = u8(b);
            b.position(b.position() + macs * 6);
            String id = "";
            for (int i = u8(b); i > 0; i--) {
                String item = str(b, 256);
                if (item.matches("[1-9][0-9]{8}")) id = item;
            }
            number = id;
        }
    }
}
