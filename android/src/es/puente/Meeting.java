package es.puente;

import java.io.IOException;
import java.io.InterruptedIOException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.security.MessageDigest;
import java.util.*;
import java.util.concurrent.ExecutionException;
import java.util.concurrent.FutureTask;
import javax.crypto.Mac;
import javax.crypto.SecretKeyFactory;
import javax.crypto.spec.PBEKeySpec;
import javax.crypto.spec.SecretKeySpec;

/**
 * Lo que comparten quienes saben un número: dónde encontrarse en la red pública y con qué firmar los saludos. Todo igual que en
 * Net/Internet.cs. Calcularlo cuesta a propósito, para que no salga a cuenta recorrer todos los números.
 *
 *   saludo  tipo, clase, conexión propia (8), conexión del otro (8), firma (16)
 */
final class Meeting {
    static final int OPEN = 0, CALL = 1, ANSWER = 2;
    private static final byte HELLO = 0x50;
    private static final int ROUNDS = 600000, SIGNED = 18, SIZE = 34;
    private static final Map<String, FutureTask<Meeting>> known = new HashMap<>();

    final byte[] presence, call;
    private final SecretKeySpec secret;

    private Meeting(String number) throws GeneralSecurityException {
        PBEKeySpec spec = new PBEKeySpec(number.toCharArray(), ascii("puente/encuentro/1"), ROUNDS, 256);
        byte[] seed = SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256").generateSecret(spec).getEncoded();
        // HKDF sin sal, que equivale a una clave de ceros. Cada salida cabe en un bloque.
        SecretKeySpec prk = key(hmac(key(new byte[32]), seed));
        presence = Arrays.copyOf(hmac(prk, ascii("clave\u0001")), 20);
        // Solo se distinguen en el último byte: así las guardan los mismos equipos de la red pública.
        call = presence.clone();
        call[19] ^= 1;
        secret = key(hmac(prk, ascii("saludo\u0001")));
    }

    /** Tarda un segundo o varios la primera vez. Si otro hilo ya lo está calculando, lo espera. */
    static Meeting of(String number) throws IOException {
        FutureTask<Meeting> task;
        synchronized (known) {
            if (known.size() > 8) known.clear();
            task = known.get(number);
            if (task == null) known.put(number, task = new FutureTask<>(() -> new Meeting(number)));
        }
        task.run(); // No hace nada si ya está hecho o en marcha.
        try {
            return task.get();
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
            throw new InterruptedIOException("Conexión cancelada.");
        } catch (ExecutionException e) {
            throw new IOException("Este celular no permite calcular las claves para buscar por Internet.", e.getCause());
        }
    }

    private static byte[] ascii(String text) { return text.getBytes(StandardCharsets.US_ASCII); }
    private static SecretKeySpec key(byte[] bytes) { return new SecretKeySpec(bytes, "HmacSHA256"); }

    private static byte[] hmac(SecretKeySpec key, byte[] data) throws GeneralSecurityException {
        Mac mac = Mac.getInstance("HmacSHA256");
        mac.init(key);
        return mac.doFinal(data);
    }

    private byte[] sign(byte[] greeting) {
        try { return Arrays.copyOf(hmac(secret, Arrays.copyOf(greeting, SIGNED)), SIZE - SIGNED); }
        catch (GeneralSecurityException e) { throw new IllegalStateException(e); }
    }

    /** Se puede enviar muchas veces. */
    byte[] greeting(int kind, long own, long other) {
        ByteBuffer b = ByteBuffer.allocate(SIZE).order(ByteOrder.LITTLE_ENDIAN);
        b.put(HELLO).put((byte) kind).putLong(own).putLong(other);
        return b.put(sign(b.array())).array();
    }

    /** Falso si no es un saludo o no lo ha firmado quien sabe el número. */
    boolean signed(byte[] data, int size) {
        return size == SIZE && data[0] == HELLO && MessageDigest.isEqual(sign(data), Arrays.copyOfRange(data, SIGNED, SIZE));
    }
}
