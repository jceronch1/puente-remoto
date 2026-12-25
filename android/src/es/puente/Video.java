package es.puente;

import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.Paint;
import android.graphics.SurfaceTexture;
import android.media.MediaCodec;
import android.media.MediaCodecList;
import android.media.MediaFormat;
import android.os.Build;
import android.os.Handler;
import android.os.HandlerThread;
import android.view.Surface;
import android.view.TextureView;
import android.view.View;
import android.widget.FrameLayout;

import java.io.IOException;
import java.nio.ByteBuffer;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicInteger;

/** H.264 debajo, texto y zonas sin pérdida encima. Las dos capas llenan la misma vista. */
final class Video extends FrameLayout implements TextureView.SurfaceTextureListener {
    private final Runnable needKey;
    private final Overlay overlay;
    private SurfaceTexture texture;
    private boolean missed, closed;
    private volatile VideoTiles tiles;
    // Solo el hilo de recepción cambia el formato y crea o cierra el decodificador.
    private int epoch = -1, streamWidth, streamHeight, failures;
    private Decoder decoder;

    Video(Context context, Runnable needKey) {
        super(context);
        this.needKey = needKey;
        TextureView video = new TextureView(context);
        video.setSurfaceTextureListener(this);
        addView(video, new LayoutParams(LayoutParams.MATCH_PARENT, LayoutParams.MATCH_PARENT));
        overlay = new Overlay(context);
        addView(overlay, new LayoutParams(LayoutParams.MATCH_PARENT, LayoutParams.MATCH_PARENT));
    }

    @Override public void onSurfaceTextureAvailable(SurfaceTexture value, int width, int height) {
        boolean request;
        synchronized (this) {
            if (closed) return;
            texture = value;
            request = missed;
            missed = false;
        }
        if (request) needKey.run();
    }

    @Override public synchronized boolean onSurfaceTextureDestroyed(SurfaceTexture value) {
        texture = null;
        missed = true;
        return true;
    }

    @Override public void onSurfaceTextureSizeChanged(SurfaceTexture s, int w, int h) {}
    @Override public void onSurfaceTextureUpdated(SurfaceTexture s) {}

    void accept(byte[] data) throws IOException {
        if (data.length < 2) throw new IOException("Mensaje de vídeo incompleto.");
        int incoming = data[1] & 255;
        if (data[0] == 2) {
            if (data.length < 12 || data[7] != 1) throw new IOException("Se necesita vídeo H.264.");
            streamWidth = VideoTiles.u16(data, 8);
            streamHeight = VideoTiles.u16(data, 10);
            if (streamWidth < 16 || streamWidth > 4096 || streamHeight < 16 || streamHeight > 2304) {
                throw new IOException("Tamaño del vídeo no válido.");
            }
            releaseDecoder();
            epoch = incoming;
            tiles = new VideoTiles(VideoTiles.u16(data, 3), VideoTiles.u16(data, 5));
            overlay.postInvalidateOnAnimation();
        } else if (incoming == epoch) {
            if (data[0] == 4) {
                tiles.decode(data);
            } else if (data[0] == 3) {
                int offset = tiles.mask(data);
                play(data, offset);
            }
            if (tiles.changed()) overlay.postInvalidateOnAnimation();
        }
    }

    private void play(byte[] data, int offset) throws IOException {
        SurfaceTexture target;
        synchronized (this) {
            if (closed) return;
            target = texture;
            if (target == null) { missed = true; return; }
        }
        boolean key = (data[6] & 1) != 0;
        if (decoder != null && decoder.target != target) releaseDecoder();
        if (decoder == null && !key) return;
        try {
            if (decoder == null) {
                decoder = new Decoder(target);
                offset = decoder.start(data, offset);
            }
            decoder.submit(data, offset, key);
            if (decoder.rendered) failures = 0;
        } catch (IOException | RuntimeException e) {
            releaseDecoder();
            if (++failures >= 3) {
                throw new IOException("Android no pudo reproducir el vídeo H.264. Prueba a reducir la resolución del PC.", e);
            }
            needKey.run();
        }
    }

    private void releaseDecoder() {
        if (decoder != null) { decoder.close(); decoder = null; }
    }

    void close() {
        synchronized (this) { closed = true; texture = null; }
        releaseDecoder();
        tiles = null;
        overlay.postInvalidateOnAnimation();
    }

    // La salida se atiende también cuando ya no llegan paquetes (pantalla estática).
    private final class Decoder extends MediaCodec.Callback {
        final SurfaceTexture target;
        final HandlerThread worker = new HandlerThread("Puente H.264");
        final ArrayBlockingQueue<Integer> available = new ArrayBlockingQueue<>(64);
        volatile boolean failed, stopped, rendered;
        MediaCodec codec;
        Surface output;
        long timestamp;
        final AtomicInteger silent = new AtomicInteger();

        Decoder(SurfaceTexture target) { this.target = target; }

        int start(byte[] first, int offset) throws IOException {
            String mime = MediaFormat.MIMETYPE_VIDEO_AVC;
            MediaFormat format = MediaFormat.createVideoFormat(mime, streamWidth, streamHeight);
            int start = configureAvc(format, first, offset);
            // Algunos móviles rechazan las opciones de baja latencia o el tamaño de búfer sugerido.
            // En el reintento solo se pasan la resolución y los parámetros del propio flujo.
            if (failures == 0) {
                format.setInteger(MediaFormat.KEY_MAX_INPUT_SIZE,
                        Math.min(8 << 20, Math.max(2 << 20, streamWidth * streamHeight)));
                format.setInteger(MediaFormat.KEY_COLOR_STANDARD, MediaFormat.COLOR_STANDARD_BT709);
                format.setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_LIMITED);
                if (Build.VERSION.SDK_INT >= 30) format.setInteger("low-latency", 1);
            }
            String name = failures == 0 ? null :
                    new MediaCodecList(MediaCodecList.REGULAR_CODECS).findDecoderForFormat(format);
            codec = name == null ? MediaCodec.createDecoderByType(mime) : MediaCodec.createByCodecName(name);
            output = new Surface(target);
            worker.start();
            codec.setCallback(this, new Handler(worker.getLooper()));
            codec.configure(format, output, null, 0);
            codec.start();
            return start;
        }

        void submit(byte[] data, int offset, boolean key) throws IOException {
            if (failed || silent.incrementAndGet() > 24) throw new IOException("El decodificador no entrega imágenes.");
            Integer slot;
            try {
                slot = available.poll(750, TimeUnit.MILLISECONDS);
            } catch (InterruptedException e) {
                Thread.currentThread().interrupt();
                throw new IOException("Se interrumpió el vídeo.", e);
            }
            if (slot == null || failed) throw new IOException("El decodificador no responde.");
            ByteBuffer buffer = codec.getInputBuffer(slot);
            int size = data.length - offset;
            if (buffer == null || buffer.capacity() < size) throw new IOException("Fotograma demasiado grande.");
            buffer.clear();
            buffer.put(data, offset, size);
            timestamp = Math.max(timestamp + 1, System.nanoTime() / 1000);
            codec.queueInputBuffer(slot, 0, size, timestamp, key ? MediaCodec.BUFFER_FLAG_KEY_FRAME : 0);
        }

        @Override public void onInputBufferAvailable(MediaCodec c, int slot) {
            if (!stopped && !available.offer(slot)) failed = true;
        }

        @Override public void onOutputBufferAvailable(MediaCodec c, int slot, MediaCodec.BufferInfo info) {
            if (stopped) return;
            try {
                c.releaseOutputBuffer(slot, true);
                silent.set(0);
                rendered = true;
            } catch (RuntimeException e) {
                failed = true;
            }
        }

        @Override public void onOutputFormatChanged(MediaCodec c, MediaFormat f) {}
        @Override public void onError(MediaCodec c, MediaCodec.CodecException e) { failed = true; }

        void close() {
            stopped = true;
            if (codec != null) {
                try { codec.release(); } catch (RuntimeException ignored) {}
            }
            if (output != null) output.release();
            if (worker.isAlive()) worker.quitSafely();
        }
    }

    // Puente envía SPS y PPS en el primer fotograma clave, con prefijos Annex B de 3 o 4 bytes.
    private static int configureAvc(MediaFormat format, byte[] data, int offset) throws IOException {
        int start = findNal(data, offset);
        while (start < data.length) {
            int header = start + (data[start + 2] == 1 ? 3 : 4);
            if (header >= data.length) break;
            int type = data[header] & 31;
            if (type == 5) return start;
            int end = findNal(data, header + 1);
            if (type == 7 || type == 8) {
                if (end - header > 65536) throw new IOException("Parámetros de vídeo no válidos.");
                ByteBuffer parameter = ByteBuffer.allocate(4 + end - header);
                parameter.putInt(1);
                parameter.put(data, header, end - header);
                parameter.flip();
                format.setByteBuffer(type == 7 ? "csd-0" : "csd-1", parameter);
            }
            start = end;
        }
        throw new IOException("Falta el fotograma clave H.264.");
    }

    private static int findNal(byte[] data, int from) {
        for (int i = from; i + 3 < data.length; i++) {
            if (data[i] == 0 && data[i + 1] == 0 &&
                    (data[i + 2] == 1 || (data[i + 2] == 0 && data[i + 3] == 1))) return i;
        }
        return data.length;
    }

    // Grupos de 4 × 4 baldosas: el cambio de un carácter no obliga a subir todo el escritorio a la GPU.
    private final class Overlay extends View implements VideoTiles.Sink {
        static final int BLOCK = 4 * VideoTiles.SIDE;
        private final Paint paint = new Paint(Paint.FILTER_BITMAP_FLAG);
        private VideoTiles image;
        private int columns;
        private Bitmap[] blocks;

        Overlay(Context context) { super(context); }

        @Override public void tile(int x, int y, int w, int h, int[] pixels) {
            int i = (y / BLOCK) * columns + x / BLOCK;
            if (blocks[i] == null) {
                blocks[i] = Bitmap.createBitmap(Math.min(BLOCK, image.width - x / BLOCK * BLOCK),
                        Math.min(BLOCK, image.height - y / BLOCK * BLOCK), Bitmap.Config.ARGB_8888);
                blocks[i].setDensity(Bitmap.DENSITY_NONE);
            }
            blocks[i].setPixels(pixels, 0, VideoTiles.SIDE, x % BLOCK, y % BLOCK, w, h);
        }

        @Override protected void onDraw(Canvas canvas) {
            VideoTiles next = tiles;
            if (next != image) {
                image = next;
                blocks = null;
                if (image == null) return;
                columns = (image.width + BLOCK - 1) / BLOCK;
                blocks = new Bitmap[columns * ((image.height + BLOCK - 1) / BLOCK)];
            }
            if (image == null) return;
            image.draw(this);
            canvas.save();
            canvas.scale((float) getWidth() / image.width, (float) getHeight() / image.height);
            for (int i = 0; i < blocks.length; i++) {
                if (blocks[i] != null) canvas.drawBitmap(blocks[i], (i % columns) * BLOCK, (i / columns) * BLOCK, paint);
            }
            canvas.restore();
        }
    }
}
