package es.puente;

import java.io.BufferedInputStream;
import java.io.ByteArrayOutputStream;
import java.io.DataInputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.math.BigInteger;
import java.net.Socket;
import java.nio.BufferUnderflowException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.text.Normalizer;
import java.util.Arrays;
import javax.crypto.Cipher;
import javax.crypto.Mac;
import javax.crypto.SecretKeyFactory;
import javax.crypto.spec.GCMParameterSpec;
import javax.crypto.spec.PBEKeySpec;
import javax.crypto.spec.SecretKeySpec;

/** Extremo visor del protocolo v1 de Puente. Un hilo envía y otro recibe.
 *  Si falla una lectura o escritura, el propietario debe cerrar el socket. */
final class Channel {
    /** El PC dice que no. Insistir solo sirve si pide que se pruebe más tarde. */
    static final class Refusal extends IOException {
        private static final long serialVersionUID = 1L;
        final boolean later;
        Refusal(String message) { this(message, false); }
        Refusal(String message, boolean later) {
            super(message);
            this.later = later;
        }
    }

    private static final int SIZE = 384;
    private static final BigInteger G = BigInteger.valueOf(5);
    // El mismo grupo de 3072 bits que en src/Net/Crypto.cs.
    private static final BigInteger N = new BigInteger(
        "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
        "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
        "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F" +
        "83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3B" +
        "E39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA0510" +
        "15728E5A8AAAC42DAD33170D04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7DB3970F85A6E1E4C7" +
        "ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200C" +
        "BBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFCE0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF", 16);
    private static final SecureRandom RANDOM = new SecureRandom();

    private static byte[] padded(BigInteger value) {
        byte[] bytes = value.toByteArray(), result = new byte[SIZE];
        int n = Math.min(bytes.length, SIZE); // Omite el posible byte de signo.
        System.arraycopy(bytes, bytes.length - n, result, SIZE - n, n);
        return result;
    }

    private static byte[] sha256(byte[]... parts) throws GeneralSecurityException {
        MessageDigest digest = MessageDigest.getInstance("SHA-256");
        for (byte[] part : parts) digest.update(part);
        return digest.digest();
    }

    private static byte[] hmac(byte[] key, byte[] data) throws GeneralSecurityException {
        Mac mac = Mac.getInstance("HmacSHA256");
        mac.init(new SecretKeySpec(key, "HmacSHA256"));
        return mac.doFinal(data);
    }

    // HKDF-SHA256. Cada salida ocupa exactamente un bloque de 32 bytes.
    private static byte[] expand(byte[] prk, String purpose) throws GeneralSecurityException {
        return hmac(prk, ("puente v1 " + purpose + "\u0001").getBytes(StandardCharsets.US_ASCII));
    }

    private static String temporary(String password) {
        StringBuilder result = new StringBuilder();
        for (int i = 0; i < password.length(); i++) {
            char c = password.charAt(i);
            if (c != '-' && !Character.isWhitespace(c) && !Character.isSpaceChar(c) && c != 0x85)
                result.append(Character.toLowerCase(c));
        }
        return result.toString();
    }

    private static BigInteger passwordKey(String password, byte[] salt, int rounds)
            throws GeneralSecurityException {
        PBEKeySpec spec = new PBEKeySpec(password.toCharArray(), salt, rounds, 256);
        try {
            SecretKeyFactory factory = SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256");
            byte[] bytes = factory.generateSecret(spec).getEncoded();
            try { return new BigInteger(1, bytes); }
            finally { Arrays.fill(bytes, (byte) 0); }
        } finally {
            spec.clearPassword();
        }
    }

    private static Refusal invalid() {
        return new Refusal("El saludo de Puente no es válido.");
    }

    private static void checkStatus(int status, int seconds) throws Refusal {
        switch (status) {
            case 0: return;
            case 1: throw new Refusal("La contraseña no es correcta.");
            case 2: throw new Refusal("Demasiados intentos fallidos. Vuelve a probar en "
                        + Math.max(1, seconds) + " s.", true);
            case 3: throw new Refusal("Han rechazado la conexión en el PC.");
            case 4: throw new Refusal("El PC tiene desactivado el acceso remoto.");
            case 5: throw new Refusal("La versión de Puente del PC no es compatible.");
            case 6: throw new Refusal("El PC está ocupado. Vuelve a probar en unos segundos.", true);
            default: throw invalid();
        }
    }

    // Conserva los dos bytes de longitud en el array para la transcripción del saludo.
    private static ByteBuffer readFrame(DataInputStream input) throws IOException {
        int n = input.readUnsignedByte() | input.readUnsignedByte() << 8;
        if (n < 1 || n > 4096) throw invalid();
        ByteBuffer frame = ByteBuffer.allocate(n + 2).order(ByteOrder.LITTLE_ENDIAN);
        frame.putShort((short) n);
        input.readFully(frame.array(), 2, n);
        return frame;
    }

    private static byte[] blob(ByteBuffer frame, int min, int max) throws Refusal {
        int n = frame.getInt();
        if (n < min || n > max) throw invalid();
        byte[] bytes = new byte[n];
        frame.get(bytes);
        return bytes;
    }

    static Channel connect(Socket socket, String password, byte[] expectedTag) throws IOException {
        socket.setTcpNoDelay(true);
        DataInputStream input = new DataInputStream(new BufferedInputStream(socket.getInputStream(), 65536));
        OutputStream output = socket.getOutputStream();
        try {
            byte[] hello = { 5, 0, 'P', 'N', 'T', 'E', 1 };
            output.write(hello);
            ByteBuffer host = readFrame(input);
            for (int i = 2; i < 6; i++) {
                if (host.get() != hello[i]) throw new Refusal("El otro extremo no es Puente.");
            }
            if (host.get() != 1) checkStatus(5, 0);
            int status = host.get() & 255;
            byte[] tag = blob(host, 1, 32);
            if (expectedTag != null && !MessageDigest.isEqual(expectedTag, tag))
                throw new Refusal("El PC que responde es distinto del que elegiste.");
            if (status != 0) checkStatus(status, host.getInt());
            byte[] salt = blob(host, 16, 64);
            int rounds = host.getInt(), count = host.get() & 255;
            if (rounds < 100000 || rounds > 5000000 || count < 1 || count > 2
                    || host.remaining() != count * (1 + SIZE) + 32) throw invalid();

            BigInteger a;
            do { a = new BigInteger(256, RANDOM); } while (a.signum() == 0);
            byte[] publicA = padded(G.modPow(a, N)), nonce = new byte[32];
            RANDOM.nextBytes(nonce);
            byte[] transcript = sha256(sha256(hello), sha256(host.array()), publicA, nonce);
            BigInteger k = new BigInteger(1, sha256(padded(N), padded(G)));
            ByteBuffer reply = ByteBuffer.allocate(2 + SIZE + 32 + count * 32).order(ByteOrder.LITTLE_ENDIAN);
            reply.putShort((short) (reply.capacity() - 2)).put(publicA).put(nonce);
            byte[][] prks = new byte[count][], proofs = new byte[count][];
            for (int i = 0; i < count; i++) {
                int kind = host.get() & 255;
                if (kind != 1 && kind != 2) throw invalid();
                byte[] publicB = new byte[SIZE];
                host.get(publicB);
                BigInteger b = new BigInteger(1, publicB);
                BigInteger u = new BigInteger(1, sha256(publicA, publicB));
                if (b.signum() == 0 || b.compareTo(N) >= 0 || u.signum() == 0) throw invalid();
                String normalized = kind == 1 ? temporary(password)
                        : Normalizer.normalize(password, Normalizer.Form.NFC);
                BigInteger x = passwordKey(normalized, salt, rounds);
                BigInteger base = b.subtract(k.multiply(G.modPow(x, N))).mod(N);
                if (base.signum() == 0) throw invalid();
                BigInteger shared = base.modPow(a.add(u.multiply(x)), N);
                prks[i] = hmac(transcript, sha256(padded(shared)));
                byte[] confirm = expand(prks[i], "confirmacion");
                reply.put(hmac(confirm, "visor".getBytes(StandardCharsets.US_ASCII)));
                proofs[i] = hmac(confirm, "equipo".getBytes(StandardCharsets.US_ASCII));
            }
            output.write(reply.array());
            ByteBuffer result = readFrame(input);
            checkStatus(result.get() & 255, result.getInt());
            if (result.remaining() != 32) throw invalid();
            byte[] proof = new byte[32];
            result.get(proof);
            for (int i = 0; i < count; i++) {
                if (MessageDigest.isEqual(proofs[i], proof))
                    return new Channel(input, output, tag, prks[i]);
            }
            throw new Refusal("El PC no ha demostrado que conoce la contraseña.");
        } catch (BufferUnderflowException e) {
            throw invalid();
        } catch (GeneralSecurityException e) {
            throw new IOException("No se pudo establecer el canal cifrado.", e);
        }
    }

    private static final int FRAGMENT = 32 * 1024, AUTH_BYTES = 16;
    // Límites del visor móvil por vía, en MiB. La de vídeo también lleva las baldosas exactas.
    private static final int[] LIMITS = { 4, 1, 16, 1, 4 };
    private final ByteArrayOutputStream[] partial = new ByteArrayOutputStream[LIMITS.length];
    private final byte[] header = new byte[4], encrypted = new byte[FRAGMENT + 1 + AUTH_BYTES];
    // Algunos proveedores comprueban que quepa toda la entrada antes de separar la etiqueta.
    private final byte[] plain = new byte[FRAGMENT + 1 + AUTH_BYTES];
    private final DataInputStream input;
    private final OutputStream output;
    private final SecretKeySpec toHost, toViewer;
    private final Cipher sender, receiver;
    private long sent, received;
    final byte[] tag;

    private Channel(DataInputStream input, OutputStream output, byte[] tag, byte[] prk)
            throws GeneralSecurityException {
        this.input = input;
        this.output = output;
        this.tag = tag;
        toHost = new SecretKeySpec(expand(prk, "visor-equipo"), "AES");
        toViewer = new SecretKeySpec(expand(prk, "equipo-visor"), "AES");
        sender = Cipher.getInstance("AES/GCM/NoPadding");
        receiver = Cipher.getInstance("AES/GCM/NoPadding");
    }

    private static GCMParameterSpec nonce(long counter) {
        // El contador va en big endian, a diferencia de las longitudes.
        return new GCMParameterSpec(128, ByteBuffer.allocate(12).putInt(0).putLong(counter).array());
    }

    /** Mensaje de control. Su primer byte ya indica el tipo. */
    void send(byte[] message) throws IOException {
        if (message.length == 0 || message.length > (LIMITS[0] << 20))
            throw new IOException("Tamaño de mensaje de control no válido.");
        int capacity = Math.min(FRAGMENT, message.length);
        byte[] fragment = new byte[1 + capacity], frame = new byte[4 + 1 + capacity + AUTH_BYTES];
        try {
            for (int offset = 0; offset < message.length; offset += FRAGMENT) {
                int n = Math.min(FRAGMENT, message.length - offset);
                fragment[0] = (byte) (offset + n == message.length ? 0x80 : 0);
                System.arraycopy(message, offset, fragment, 1, n);
                frame[0] = (byte) (n + 1);
                frame[1] = (byte) ((n + 1) >>> 8);
                sender.init(Cipher.ENCRYPT_MODE, toHost, nonce(sent++));
                sender.updateAAD(frame, 0, 4);
                int size = sender.doFinal(fragment, 0, n + 1, frame, 4);
                output.write(frame, 0, size + 4);
            }
        } catch (GeneralSecurityException e) {
            throw new IOException("No se pudo cifrar el mensaje.", e);
        }
    }

    /** Las vías pueden intercalarse incluso dentro de una única imagen. */
    byte[] receive() throws IOException {
        while (true) {
            input.readFully(header);
            int size = (header[0] & 255) | (header[1] & 255) << 8;
            if (header[2] != 0 || header[3] != 0 || size < 2 || size > FRAGMENT + 1)
                throw new IOException("Tamaño de fragmento no válido.");
            input.readFully(encrypted, 0, size + AUTH_BYTES);
            try {
                receiver.init(Cipher.DECRYPT_MODE, toViewer, nonce(received++));
                receiver.updateAAD(header);
                if (receiver.doFinal(encrypted, 0, size + AUTH_BYTES, plain, 0) != size)
                    throw new IOException("Fragmento incompleto.");
            } catch (GeneralSecurityException e) {
                throw new IOException("El mensaje del PC no es auténtico.", e);
            }
            int lane = plain[0] & 0x7f;
            boolean last = (plain[0] & 0x80) != 0;
            if (lane >= partial.length) throw new IOException("Vía de Puente desconocida.");
            ByteArrayOutputStream previous = partial[lane];
            if (previous == null && last) return Arrays.copyOfRange(plain, 1, size);
            if (previous == null) previous = partial[lane] = new ByteArrayOutputStream(FRAGMENT * 2);
            if (previous.size() + size - 1 > (LIMITS[lane] << 20))
                throw new IOException("Mensaje demasiado grande para el visor.");
            previous.write(plain, 1, size - 1);
            if (last) {
                partial[lane] = null;
                return previous.toByteArray();
            }
        }
    }
}
