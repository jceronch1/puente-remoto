package es.puente;

import android.app.AlertDialog;
import android.content.SharedPreferences;
import android.graphics.Typeface;
import android.graphics.drawable.StateListDrawable;
import android.os.*;
import android.text.*;
import android.text.method.PasswordTransformationMethod;
import android.view.*;
import android.view.inputmethod.*;
import android.widget.*;
import java.io.File;
import java.util.*;

public final class MainActivity extends UiActivity {
    private SharedPreferences prefs;
    private EditText address, password, server;
    private TextView error, nearbyHint;
    private LinearLayout nearby;
    private ImageButton refresh;
    private Thread search;
    private Viewer viewer;
    private Endpoint selected;
    private String lastAddress;
    private byte[] lastTag;
    private LinearLayout relayOptions;
    private ImageButton relayArrow;
    private TextView useRelay;
    private boolean inFront;

    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        prefs = getSharedPreferences("puente", MODE_PRIVATE);
        Internet.memory = new File(getFilesDir(), "internet.bin");
        home("", "");
        if (Build.VERSION.SDK_INT >= 33) {
            getOnBackInvokedDispatcher().registerOnBackInvokedCallback(
                    android.window.OnBackInvokedDispatcher.PRIORITY_DEFAULT, this::back);
        }
    }

    private void home(String target, String message) {
        appearance(false);
        selected = null;
        lastAddress = prefs.getString("address", "");
        lastTag = lastAddress.isEmpty() ? null : Base64.getDecoder().decode(prefs.getString("tag", ""));
        root.removeAllViews();
        ScrollView scroll = new ScrollView(this);
        scroll.setFillViewport(true);
        FrameLayout outer = new FrameLayout(this);
        scroll.addView(outer);
        LinearLayout body = line(true);
        body.setFocusableInTouchMode(true);
        body.setPadding(dp(20), dp(12), dp(20), dp(32));
        outer.addView(body, new FrameLayout.LayoutParams(MATCH, WRAP, Gravity.CENTER_HORIZONTAL));
        outer.addOnLayoutChangeListener((v, l, t, r, b, ol, ot, or, ob) -> {
            int w = Math.min(dp(560), r - l);
            if (w != body.getLayoutParams().width) {
                body.getLayoutParams().width = w;
                body.requestLayout();
            }
        });
        root.addView(scroll);
        LinearLayout header = line(false);
        ImageView logo = new ImageView(this);
        logo.setImageResource(R.drawable.bridge);
        logo.setBackground(box(BLUE, 0, 10));
        header.addView(logo, params(36, 36, 0));
        TextView brand = text("Puente", 21, INK, true);
        brand.setPadding(dp(10), 0, 0, 0);
        header.addView(brand, params(0, WRAP, 1));
        header.addView(icon(R.drawable.help, "Cómo conectar", MUTED, this::help), params(48, 48, 0));
        row(body, header, 0);
        row(body, text("Conectar a un PC", 28, INK, true), 20);
        row(body, text("Abre Puente en Windows y usa los datos que aparecen en la pantalla del PC.", 15, MUTED, false), 8);

        LinearLayout form = line(true);
        form.setBackground(box(WHITE, BORDER, 18));
        form.setPadding(dp(16), dp(18), dp(16), dp(16));
        row(body, form, 20);
        address = field(form, "Número o dirección del PC", "123 456 789  o  192.168.1.8", false, 0);
        address.setText(target);
        address.setSelection(target.length());
        password = field(form, "Contraseña", "Temporal o permanente", true, 16);
        password.setImeOptions(EditorInfo.IME_ACTION_DONE | EditorInfo.IME_FLAG_NO_EXTRACT_UI);
        password.setOnFocusChangeListener((v, focused) -> { if (focused) prepare(); });
        password.setOnEditorActionListener((v, what, event) -> {
            if (what == EditorInfo.IME_ACTION_DONE) { connect(); return true; }
            return false;
        });
        LinearLayout relay = line(false);
        useRelay = text("Usar mi servidor", 14, BLUE, true);
        relay.addView(useRelay, params(WRAP, WRAP, 0));
        relayArrow = icon(R.drawable.expand, null, BLUE, null);
        relay.addView(relayArrow, params(32, 44, 0));
        row(form, relay, 3);
        relayOptions = line(true);
        server = field(relayOptions, "Código del servidor de Puente", "puente://dirección/clave", true, 0);
        server.setImeOptions(EditorInfo.IME_ACTION_DONE | EditorInfo.IME_FLAG_NO_EXTRACT_UI);
        server.setOnEditorActionListener((v, what, event) -> {
            if (what == EditorInfo.IME_ACTION_DONE) { connect(); return true; }
            return false;
        });
        relayOptions.setPadding(0, 0, 0, dp(14));
        row(form, relayOptions, 0);
        showRelay(false);
        action(relay, 0, 0, 8, () -> showRelay(!relayOptions.isShown()));
        error = text(message, 14, ERROR, false);
        error.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        error.setPadding(0, 0, 0, dp(12));
        if (message.isEmpty()) error.setVisibility(View.GONE);
        row(form, error, 0);
        TextView connect = button("Conectar", BLUE, WHITE, this::connect);
        row(form, connect, 2);

        if (!lastAddress.isEmpty()) {
            LinearLayout title = line(false);
            title.addView(text("Último equipo", 18, INK, true), params(0, WRAP, 1));
            TextView forget = button("Olvidar", 0, BLUE, () -> {
                prefs.edit().clear().apply();
                Internet.forget();
                home(address.getText().toString(), "");
            });
            forget.setTextSize(14);
            title.addView(forget);
            row(body, title, 12);
            String name = prefs.getString("name", "PC");
            row(body, pc(name, Endpoint.format(lastAddress), () -> choose(lastAddress, null)), 0);
        }
        LinearLayout title = line(false);
        title.addView(text("En esta red", 18, INK, true), params(0, WRAP, 1));
        refresh = icon(R.drawable.refresh, "Buscar equipos", BLUE, this::search);
        title.addView(refresh, params(48, 48, 0));
        row(body, title, 12);
        nearby = line(true);
        row(body, nearby, 0);
        nearbyHint = text("Busca equipos con Puente en tu red wifi.", 14, MUTED, false);
        row(body, nearbyHint, 0);
        if (inFront) search();
    }

    private void showRelay(boolean expand) {
        relayOptions.setVisibility(expand ? View.VISIBLE : View.GONE);
        if (!expand) server.setText("");
        relayArrow.setRotation(expand ? 180 : 0);
        useRelay.setText(expand ? "Servidor propio" : "Usar mi servidor");
        password.setImeOptions((expand ? EditorInfo.IME_ACTION_NEXT : EditorInfo.IME_ACTION_DONE)
                | EditorInfo.IME_FLAG_NO_EXTRACT_UI);
        password.setNextFocusForwardId(expand ? server.getId() : View.NO_ID);
    }

    private LinearLayout pc(String name, String hint, Runnable pick) {
        LinearLayout tile = line(false);
        action(tile, WHITE, BORDER, 13, pick);
        tile.setPadding(dp(12), dp(12), dp(12), dp(12));
        ImageButton pc = icon(R.drawable.monitor, null, BLUE, null);
        pc.setBackground(box(SOFT, 0, 10));
        tile.addView(pc, params(42, 42, 0));
        LinearLayout description = line(true);
        description.setPadding(dp(12), 0, dp(6), 0);
        TextView title = text(name.isEmpty() ? "PC con Puente" : name, 16, INK, true);
        title.setSingleLine();
        title.setEllipsize(TextUtils.TruncateAt.END);
        row(description, title, 0);
        row(description, text(hint, 14, MUTED, false), 4);
        tile.addView(description, params(0, WRAP, 1));
        tile.addView(icon(R.drawable.arrow, null, MUTED, null), params(28, 40, 0));
        return tile;
    }

    private EditText field(LinearLayout parent, String label, String hint, boolean secret, int margin) {
        TextView caption = text(label, 14, INK, true);
        row(parent, caption, margin);
        LinearLayout box = line(false);
        box.setAddStatesFromChildren(true);
        StateListDrawable outline = new StateListDrawable();
        outline.addState(new int[]{android.R.attr.state_focused}, box(WHITE, BLUE, 10));
        outline.addState(new int[0], box(WHITE, 0xffb9c3cf, 10));
        box.setBackground(outline);
        row(parent, box, 7);
        EditText value = new EditText(this);
        value.setId(View.generateViewId());
        caption.setLabelFor(value.getId());
        value.setSaveEnabled(false);
        value.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO);
        value.setSingleLine();
        value.setBackground(null);
        value.setInputType(InputType.TYPE_CLASS_TEXT | (secret ? InputType.TYPE_TEXT_VARIATION_PASSWORD :
                InputType.TYPE_TEXT_VARIATION_URI) | InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS);
        value.setFilters(new InputFilter[]{new InputFilter.LengthFilter(600)});
        value.setTypeface(Typeface.DEFAULT);
        value.setTextSize(16);
        value.setHint(hint);
        value.setHintTextColor(0xff6c788a);
        value.setTextColor(INK);
        value.setMinHeight(dp(50));
        value.setPadding(dp(12), dp(8), dp(secret ? 0 : 12), dp(8));
        box.addView(value, params(0, WRAP, 1));
        if (secret) {
            ImageButton eye = icon(R.drawable.eye, "Mostrar " + label.toLowerCase(Locale.ROOT), MUTED, null);
            action(eye, 0, 0, 8, () -> {
                int pos = value.getSelectionEnd();
                boolean reveal = value.getTransformationMethod() != null;
                value.setTransformationMethod(reveal ? null : PasswordTransformationMethod.getInstance());
                value.setSelection(Math.max(0, pos));
                eye.setImageResource(reveal ? R.drawable.hide : R.drawable.eye);
                eye.setContentDescription((reveal ? "Ocultar " : "Mostrar ") + label.toLowerCase(Locale.ROOT));
            });
            box.addView(eye, params(48, 48, 0));
        }
        return value;
    }

    private void choose(String target, Endpoint item) {
        selected = item;
        showRelay(item == null && prefs.getBoolean("relay", false));
        error.setVisibility(View.GONE);
        address.setText(Endpoint.format(target));
        address.setSelection(address.length());
        password.setText("");
        password.requestFocus();
        getSystemService(InputMethodManager.class).showSoftInput(password, InputMethodManager.SHOW_IMPLICIT);
    }

    private void search() {
        if (search != null) search.interrupt();
        nearby.removeAllViews();
        nearbyHint.setVisibility(View.VISIBLE);
        nearbyHint.setText("Buscando equipos…");
        refresh.setEnabled(false);
        search = new Thread(() -> {
            List<Endpoint> found;
            try { found = Endpoint.discover(""); }
            catch (Exception offline) { found = Collections.emptyList(); }
            Thread job = Thread.currentThread();
            List<Endpoint> result = found;
            runOnUiThread(() -> {
                if (job != search) return;
                refresh.setEnabled(true);
                nearbyHint.setText("No se ven equipos en esta red. Si el PC está en otra, escribe su número.");
                if (!result.isEmpty()) nearbyHint.setVisibility(View.GONE);
                for (Endpoint pc : result) {
                    row(nearby, pc(pc.name, Endpoint.format(pc.number) + "  ·  " + pc.address(),
                            () -> choose(pc.number, pc)), 6);
                }
            });
        }, "Puente · búsqueda");
        search.start();
    }

    private void stopSearch() {
        if (search != null) search.interrupt();
        search = null;
    }

    // Las claves con las que se busca un número por Internet tardan un poco. Se calculan mientras se escribe la contraseña.
    private void prepare() {
        try {
            String number = Endpoint.parse(address.getText().toString(), Endpoint.PORT).number;
            if (!number.isEmpty()) Internet.prepare(number);
        } catch (IllegalArgumentException incomplete) { /* Se avisa al conectar. */ }
    }

    private void connect() {
        if (viewer != null) return;
        try {
            Endpoint pc = Endpoint.parse(address.getText().toString(), Endpoint.PORT);
            String pass = password.getText().toString();
            if (pass.isEmpty()) throw new IllegalArgumentException("Escribe la contraseña que muestra Puente en el PC.");
            String code = server.getText().toString().trim();
            if (relayOptions.isShown() && code.isEmpty())
                throw new IllegalArgumentException("Pega el código del servidor o cierra «Servidor propio» para conectar directamente.");
            Relay relay = code.isEmpty() ? null : new Relay(code);
            if (relay != null && pc.number.isEmpty())
                throw new IllegalArgumentException("Para usar tu servidor, escribe el número de 9 cifras del PC.");
            String target = pc.address();
            if (relay == null && selected != null && selected.number.equals(pc.number)) pc = selected;
            stopSearch();
            getSystemService(InputMethodManager.class).hideSoftInputFromWindow(password.getWindowToken(), 0);
            password.setText("");
            server.setText("");
            viewer = new Viewer(this, target, relay != null);
            viewer.start(pc, pass, target.equals(lastAddress) ? lastTag : null, relay);
        } catch (IllegalArgumentException e) {
            error.setText(e.getMessage());
            error.setVisibility(View.VISIBLE);
        }
    }

    void remember(String target, String name, byte[] tag) {
        prefs.edit().putString("address", target).putString("name", name).putBoolean("relay", viewer.relayed)
                .putString("tag", Base64.getEncoder().encodeToString(tag)).apply();
    }

    void end(Viewer source, String message) {
        if (source != viewer) return;
        viewer = null;
        source.close();
        home(Endpoint.format(source.target), message);
        showRelay(source.relayed);
    }

    boolean current(Viewer source) { return viewer == source; }

    private void help() {
        new AlertDialog.Builder(this).setTitle("Conectar desde el celular")
                .setMessage("1. Abre Puente en el PC y activa «Permitir conexiones».\n\n"
                        + "2. Escribe el número de 9 cifras que muestra. Si el celular está en la misma red, también puedes tocar el PC en la lista.\n\n"
                        + "3. Escribe la contraseña temporal o permanente y pulsa «Conectar».\n\n"
                        + "El número sirve igual con datos móviles o desde otra wifi. El celular y el PC se localizan en la red pública de BitTorrent, donde solo se ve su dirección de Internet, y se conectan directamente. Con datos móviles, «Ahorrar datos» está en el menú de la sesión.\n\n"
                        + "Algunas redes no permiten la conexión directa. En ese caso, prueba con otra o pega el código de tu servidor de Puente en «Usar mi servidor».\n\n"
                        + "La app recuerda el último equipo. Las contraseñas y el código del servidor no se guardan.")
                .setPositiveButton("Entendido", null).show();
    }

    @Override protected void onStart() {
        super.onStart();
        inFront = true;
        if (viewer == null) search();
    }

    @Override protected void onPause() {
        if (viewer != null) viewer.release();
        super.onPause();
    }

    @Override protected void onStop() {
        inFront = false;
        stopSearch();
        if (viewer != null) end(viewer, "Se cerró la sesión al salir de Puente.");
        password.setText("");
        server.setText("");
        super.onStop();
    }

    @Override public boolean dispatchKeyEvent(KeyEvent e) {
        if (viewer != null && viewer.handle(e)) return true;
        return super.dispatchKeyEvent(e);
    }

    private void back() {
        if (viewer != null) viewer.back();
        else finish();
    }

    @Override public void onBackPressed() { back(); }
}
