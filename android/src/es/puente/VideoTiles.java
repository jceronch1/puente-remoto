package es.puente;

import java.io.ByteArrayInputStream;
import java.io.DataInputStream;
import java.io.IOException;
import java.util.ArrayDeque;
import java.util.zip.Inflater;
import java.util.zip.InflaterInputStream;

/** Parte del protocolo de imagen que no depende de Android (src/Video/Tiles.cs). */
final class VideoTiles {
    static final int SIDE = 64;
    private static final int MAX_RECT = 1088;
    private static final int[] CLEAR = new int[SIDE * SIDE];

    final int width, height;
    private final int columns;
    private final boolean[] exact;
    private final int[][] pending;
    private final ArrayDeque<int[]> free = new ArrayDeque<>();
    private final int[] rect = new int[MAX_RECT * SIDE];
    private final byte[] row = new byte[MAX_RECT * 3 + 1];
    private boolean dirty;

    VideoTiles(int width, int height) throws IOException {
        if (width < 16 || height < 16 || width > 8192 || height > 8192 ||
                (long) width * height > 4096 * 2304) {
            throw new IOException("Resolución del escritorio no admitida. Prueba a reducirla en el PC.");
        }
        this.width = width;
        this.height = height;
        columns = (width + SIDE - 1) / SIDE;
        exact = new boolean[columns * ((height + SIDE - 1) / SIDE)];
        pending = new int[exact.length][];
    }

    static int u16(byte[] data, int pos) {
        return (data[pos] & 255) | ((data[pos + 1] & 255) << 8);
    }

    // Una máscara alterna tramos de vídeo y tramos ya exactos. Devuelve el inicio de Annex B.
    synchronized int mask(byte[] data) throws IOException {
        if (data.length < 18) throw new IOException("Fotograma incompleto.");
        int runs = u16(data, 15), start = 17 + runs * 2;
        if (start >= data.length || runs > exact.length + 1) throw new IOException("Máscara incompleta.");
        int tile = 0;
        for (int run = 0; run < runs; run++) {
            int end = tile + u16(data, 17 + run * 2);
            if (end > exact.length) throw new IOException("Máscara de vídeo no válida.");
            if ((run & 1) == 0) clear(tile, end);
            tile = end;
        }
        clear(tile, exact.length);
        return start;
    }

    private void clear(int start, int end) {
        for (int i = start; i < end; i++) {
            if (!exact[i]) continue;
            exact[i] = false;
            recycle(pending[i]);
            pending[i] = CLEAR;
            dirty = true;
        }
    }

    // El PC agrupa baldosas contiguas por filas, con recorte a la derecha y abajo.
    void decode(byte[] data) throws IOException {
        if (data.length < 16) throw new IOException("Imagen exacta incompleta.");
        int count = u16(data, 14), start = 16 + count * 8;
        if (count < 1 || count > 512 || start >= data.length) throw new IOException("Lista de baldosas no válida.");
        Inflater inflater = new Inflater(true); // DeflateStream de .NET sin cabecera zlib
        try (DataInputStream input = new DataInputStream(new InflaterInputStream(
                new ByteArrayInputStream(data, start, data.length - start), inflater, 16384))) {
            int total = 0;
            for (int at = 16; at < start; at += 8) {
                int x = u16(data, at), y = u16(data, at + 2);
                int w = u16(data, at + 4), h = u16(data, at + 6);
                total += (w + SIDE - 1) / SIDE;
                if (x % SIDE != 0 || y % SIDE != 0 || w < 1 || w > MAX_RECT ||
                        x + w > width || (w % SIDE != 0 && x + w != width) ||
                        h < 1 || h != Math.min(SIDE, height - y) || total > 512) {
                    throw new IOException("Baldosa fuera de la pantalla.");
                }
                unfilter(input, w, h);
                put(x, y, w, h);
            }
        } finally {
            inflater.end();
        }
    }

    // Filtros 0, 1 y 2: BGR literal, diferencia a la izquierda y diferencia arriba.
    private void unfilter(DataInputStream in, int w, int h) throws IOException {
        for (int y = 0, i = 0; y < h; y++) {
            in.readFully(row, 0, 1 + 3 * w);
            int filter = row[0] & 255;
            if (filter > 2 || (filter == 2 && y == 0)) throw new IOException("Filtro de imagen no válido.");
            for (int x = 0, p = 1; x < w; x++, i++, p += 3) {
                int ref = filter == 2 ? rect[i - w] : (filter == 1 && x > 0 ? rect[i - 1] : 0);
                int b = (ref + row[p]) & 255;
                int g = ((ref >>> 8) + row[p + 1]) & 255;
                int r = ((ref >>> 16) + row[p + 2]) & 255;
                rect[i] = 0xff000000 | (r << 16) | (g << 8) | b;
            }
        }
    }

    // Solo se conserva la última actualización de cada baldosa hasta el siguiente dibujo.
    // El hilo gráfico nunca espera la descompresión ni manipula datos que se estén escribiendo.
    private synchronized void put(int x, int y, int w, int h) {
        for (int dx = 0; dx < w; dx += SIDE) {
            int index = (y / SIDE) * columns + (x + dx) / SIDE;
            int[] pixels = pending[index];
            if (pixels == null || pixels == CLEAR) {
                pixels = free.isEmpty() ? new int[SIDE * SIDE] : free.removeFirst();
                pending[index] = pixels;
            }
            for (int j = 0; j < h; j++) {
                System.arraycopy(rect, j * w + dx, pixels, j * SIDE, Math.min(SIDE, w - dx));
            }
            exact[index] = true;
            dirty = true;
        }
    }

    private void recycle(int[] pixels) {
        if (pixels != null && pixels != CLEAR && free.size() < 128) free.addLast(pixels);
    }

    interface Sink {
        void tile(int x, int y, int width, int height, int[] pixels);
    }

    synchronized boolean changed() { return dirty; }

    synchronized void draw(Sink sink) {
        if (!dirty) return;
        for (int i = 0; i < pending.length; i++) {
            int[] pixels = pending[i];
            if (pixels == null) continue;
            int x = (i % columns) * SIDE, y = (i / columns) * SIDE;
            sink.tile(x, y, Math.min(SIDE, width - x), Math.min(SIDE, height - y), pixels);
            recycle(pixels);
            pending[i] = null;
        }
        dirty = false;
    }
}
