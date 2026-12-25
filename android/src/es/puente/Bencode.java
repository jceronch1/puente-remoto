package es.puente;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.util.*;

/** Diccionarios de la DHT. Los identificadores, direcciones y permisos son bytes, no texto. */
final class Bencode {
    private final byte[] data;
    private final int size;
    private int at, items;

    private Bencode(byte[] data, int size) {
        this.data = data;
        this.size = size;
    }

    /** Devuelve null si no es un diccionario bien escrito. Como en el PC, no importa lo que venga detrás. */
    static Map<?, ?> read(byte[] data, int size) {
        if (size < 2 || size > data.length || data[0] != 'd') return null;
        try { return (Map<?, ?>) new Bencode(data, size).value(0); }
        catch (IOException malformed) { return null; }
    }

    static byte[] bytes(Map<?, ?> map, String key) {
        Object value = map.get(key);
        return value instanceof byte[] ? (byte[]) value : null;
    }

    private int peek() throws IOException {
        if (at >= size) throw new IOException();
        return data[at] & 255;
    }

    private Object value(int depth) throws IOException {
        if (depth > 8 || ++items > 256) throw new IOException();
        switch (peek()) {
            case 'd':
                at++;
                Map<String, Object> dict = new HashMap<>();
                while (peek() != 'e') {
                    String key = new String(string(), StandardCharsets.ISO_8859_1);
                    dict.put(key, value(depth + 1));
                }
                at++;
                return dict;
            case 'l':
                at++;
                List<Object> list = new ArrayList<>();
                while (peek() != 'e') list.add(value(depth + 1));
                at++;
                return list;
            case 'i':
                at++;
                boolean minus = peek() == '-';
                if (minus) at++;
                long number = number('e');
                return minus ? -number : number;
            default:
                return string();
        }
    }

    private long number(int end) throws IOException {
        long n = 0;
        int first = at;
        while (peek() != end) {
            int digit = data[at++] - '0';
            if (digit < 0 || digit > 9 || at - first > 19 || n > (Long.MAX_VALUE - digit) / 10)
                throw new IOException();
            n = n * 10 + digit;
        }
        if (first == at) throw new IOException();
        at++;
        return n;
    }

    private byte[] string() throws IOException {
        long n = number(':');
        if (n > size - at) throw new IOException();
        int start = at;
        at += (int) n;
        return Arrays.copyOfRange(data, start, at);
    }

    // Los pares de cada diccionario se indican en orden alfabético.
    static byte[] dictionary(Object... pairs) {
        ByteArrayOutputStream out = new ByteArrayOutputStream(192);
        write(out, pairs);
        return out.toByteArray();
    }

    private static void write(ByteArrayOutputStream out, Object[] pairs) {
        out.write('d');
        for (Object o : pairs) {
            if (o instanceof Object[]) {
                write(out, (Object[]) o);
            } else if (o instanceof Integer) {
                ascii(out, "i" + o + "e");
            } else {
                byte[] bytes = o instanceof byte[] ? (byte[]) o : ((String) o).getBytes(StandardCharsets.US_ASCII);
                ascii(out, bytes.length + ":");
                out.write(bytes, 0, bytes.length);
            }
        }
        out.write('e');
    }

    private static void ascii(ByteArrayOutputStream out, String text) {
        byte[] bytes = text.getBytes(StandardCharsets.US_ASCII);
        out.write(bytes, 0, bytes.length);
    }
}
