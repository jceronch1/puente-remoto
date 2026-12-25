package es.puente;

import org.json.JSONException;
import org.json.JSONObject;
import java.io.*;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.util.Base64;
import javax.crypto.Mac;
import javax.crypto.spec.SecretKeySpec;

/** Opción "Con un servidor tuyo" de Puente. El relé solo establece el túnel. */
final class Relay implements Session.Tunnel {
    private final Endpoint address;
    private final String key;

    Relay(String code) {
        String text = code.trim().replaceFirst("(?i)^puente://", "");
        int cut = text.indexOf('/');
        if (cut < 1 || text.length() > 600)
            throw new IllegalArgumentException("Pega el código completo de tu servidor de Puente.");
        address = Endpoint.parse(text.substring(0, cut), 21910);
        if (address.host.isEmpty()) throw new IllegalArgumentException("Falta la dirección del servidor.");
        try {
            key = URLDecoder.decode(text.substring(cut + 1).replace("+", "%2B"), "UTF-8");
        } catch (UnsupportedEncodingException | IllegalArgumentException e) {
            throw new IllegalArgumentException("El código del servidor no es válido.");
        }
    }

    @Override public Endpoint server() { return address; }

    private static JSONObject line(InputStream input) throws IOException, JSONException {
        ByteArrayOutputStream bytes = new ByteArrayOutputStream();
        while (bytes.size() <= 8192) {
            int c = input.read();
            if (c == -1) throw new EOFException();
            if (c != '\n') { bytes.write(c); continue; }
            JSONObject response = new JSONObject(bytes.toString("UTF-8"));
            switch (response.optString("error", "")) {
                case "": return response;
                case "clave": throw new IOException("La clave del servidor es incorrecta.");
                case "desconectado": throw new IOException("Ese PC no está conectado a tu servidor.");
                case "espera": throw new IOException("Tu servidor pide esperar antes de otro intento.");
                default: throw new IOException("El servidor rechazó la conexión.");
            }
        }
        throw new IOException("Respuesta demasiado larga del servidor.");
    }

    @Override public byte[] join(Socket socket, String number) throws IOException {
        try {
            InputStream input = socket.getInputStream();
            JSONObject hello = line(input);
            byte[] nonce = Base64.getDecoder().decode(hello.getString("nonce"));
            if (hello.getInt("puente") != 1 || nonce.length != 32)
                throw new IOException("El servidor no es compatible.");
            JSONObject request = new JSONObject().put("op", "call").put("id", number);
            if (hello.getBoolean("key")) {
                if (key.isEmpty()) throw new IOException("El servidor requiere una clave.");
                Mac mac = Mac.getInstance("HmacSHA256");
                mac.init(new SecretKeySpec(key.getBytes(StandardCharsets.UTF_8), "HmacSHA256"));
                mac.update("puente-rele".getBytes(StandardCharsets.US_ASCII));
                request.put("mac", Base64.getEncoder().encodeToString(mac.doFinal(nonce)));
            }
            socket.getOutputStream().write((request + "\n").getBytes(StandardCharsets.UTF_8));
            JSONObject answer = line(input);
            byte[] tag = Base64.getDecoder().decode(answer.getString("tag"));
            if (!answer.getBoolean("ok") || tag.length != 8 || !line(input).getBoolean("go"))
                throw new IOException("Tu servidor no pudo abrir la sesión.");
            return tag;
        } catch (IllegalArgumentException | GeneralSecurityException | JSONException e) {
            throw new IOException("Respuesta inválida del servidor de Puente.", e);
        }
    }
}
