package es.puente;

import android.app.AlertDialog;
import android.os.Build;
import android.view.*;
import android.widget.*;
import java.io.IOException;
import static es.puente.UiActivity.*;

final class Viewer implements Session.Listener {
    final String target;
    final boolean relayed;
    private final MainActivity ui;
    private final Session session;
    private final Desktop desktop;
    private final RemoteKeyboard keyboard;
    private final LinearLayout controls;
    private final TextView message;
    private final HorizontalScrollView keys;
    private final ImageButton type, shortcuts, mouse, restore;
    private boolean active, control, light, full, touchpad;
    private String name, status = "Conectando…";
    private String[] screens = {};
    private int monitor;
    private AlertDialog dialog;

    Viewer(MainActivity ui, String target, boolean relayed) {
        this.ui = ui;
        this.target = target;
        this.relayed = relayed;
        session = new Session(this, "Puente Android · " + Build.MODEL);
        ui.appearance(true);
        ui.root.removeAllViews();
        desktop = new Desktop(ui, session);
        keyboard = new RemoteKeyboard(ui, session);
        ui.root.addView(keyboard, new FrameLayout.LayoutParams(1, 1));
        LinearLayout layout = ui.line(true);
        ui.root.addView(layout);
        FrameLayout space = new FrameLayout(ui);
        space.addView(desktop);
        message = ui.text(status, 15, WHITE, true);
        message.setGravity(Gravity.CENTER);
        message.setBackground(ui.box(0xee233146, 0, 12));
        message.setPadding(ui.dp(18), ui.dp(12), ui.dp(18), ui.dp(12));
        FrameLayout.LayoutParams pos = new FrameLayout.LayoutParams(WRAP, WRAP, Gravity.CENTER);
        pos.setMargins(ui.dp(12), ui.dp(8), ui.dp(12), ui.dp(8));
        space.addView(message, pos);
        restore = ui.icon(R.drawable.shrink, "Salir de pantalla completa", WHITE, () -> fullscreen(false));
        restore.setBackground(ui.box(0x99233146, 0, 24));
        restore.setVisibility(View.GONE);
        FrameLayout.LayoutParams floating = new FrameLayout.LayoutParams(ui.dp(44), ui.dp(44),
                Gravity.CENTER_VERTICAL | Gravity.END);
        floating.rightMargin = ui.dp(6);
        space.addView(restore, floating);
        layout.addView(space, ui.params(MATCH, 0, 1));

        keys = new HorizontalScrollView(ui);
        LinearLayout buttons = ui.line(false);
        buttons.setPadding(ui.dp(6), ui.dp(2), ui.dp(10), ui.dp(2));
        keys.addView(buttons);
        special(buttons, "Esc", 27);
        special(buttons, "Tab", 9);
        special(buttons, "Win", 91);
        special(buttons, "Alt + Tab", 18, 9);
        special(buttons, "Ctrl + C", 17, 67);
        special(buttons, "Ctrl + V", 17, 86);
        special(buttons, "Ctrl + A", 17, 65);
        special(buttons, "Ctrl + Z", 17, 90);
        special(buttons, "Ctrl + S", 17, 83);
        special(buttons, "Supr", 46);
        special(buttons, "←", 37); special(buttons, "↑", 38);
        special(buttons, "↓", 40); special(buttons, "→", 39);
        special(buttons, "Intro", 13);
        for (int i = 1; i <= 12; i++) special(buttons, "F" + i, 111 + i);
        layout.addView(keys, ui.params(MATCH, WRAP, 0));
        keys.setVisibility(View.GONE);

        controls = ui.line(false);
        type = ui.icon(R.drawable.board, "Teclado", WHITE, () -> keyboard.toggle(!ui.imeVisible));
        shortcuts = ui.icon(R.drawable.expand, "Teclas y atajos", WHITE, this::toggleKeys);
        shortcuts.setRotation(180);
        controls.addView(type, ui.params(0, 50, 1));
        controls.addView(shortcuts, ui.params(0, 50, 1));
        mouse = ui.icon(R.drawable.mouse, "Panel táctil", WHITE, this::togglePad);
        controls.addView(mouse, ui.params(0, 50, 1));
        controls.addView(ui.icon(R.drawable.fit, "Ajustar a la pantalla", WHITE, desktop::fit), ui.params(0, 50, 1));
        controls.addView(ui.icon(R.drawable.menu, "Opciones de sesión", WHITE, this::menu), ui.params(0, 50, 1));
        layout.addView(controls, ui.params(MATCH, WRAP, 0));
        controls.addView(ui.icon(R.drawable.power, "Desconectar", 0xffff8888, this::disconnect), ui.params(0, 50, 1));
        setControl(false);
    }

    private void special(LinearLayout row, String label, int... combination) {
        TextView button = ui.button(label, 0xff2a394e, WHITE, () -> session.shortcut(combination));
        button.setMinWidth(ui.dp(48));
        button.setMinHeight(ui.dp(42));
        button.setTextSize(14);
        LinearLayout.LayoutParams p = ui.params(WRAP, WRAP, 0);
        p.leftMargin = ui.dp(5);
        row.addView(button, p);
    }

    private void toggleKeys() {
        boolean show = keys.getVisibility() != View.VISIBLE;
        keys.setVisibility(show ? View.VISIBLE : View.GONE);
        shortcuts.setRotation(show ? 0 : 180);
    }

    private void setControl(boolean value) {
        control = value;
        desktop.allow(value);
        mouse.setEnabled(value);
        mouse.setAlpha(value ? 1 : .35f);
        type.setEnabled(value);
        type.setAlpha(value ? 1 : .35f);
        shortcuts.setEnabled(value);
        shortcuts.setAlpha(value ? 1 : .35f);
        if (!value) {
            keyboard.toggle(false);
            if (keys.getVisibility() == View.VISIBLE) toggleKeys();
        }
    }

    private void togglePad() {
        touchpad = !touchpad;
        desktop.useTouchpad(touchpad);
        mouse.setColorFilter(touchpad ? 0xff79baff : WHITE);
        mouse.setContentDescription(touchpad ? "Volver al toque directo" : "Panel táctil");
        Toast.makeText(ui, touchpad ? "Panel táctil · Desliza para mover el ratón" :
                "Toque directo · Toca donde quieras hacer clic", Toast.LENGTH_SHORT).show();
    }

    private void fullscreen(boolean enable) {
        full = enable;
        if (enable) {
            keyboard.toggle(false);
            if (keys.getVisibility() == View.VISIBLE) toggleKeys();
        }
        ui.fullScreen(full);
        controls.setVisibility(full ? View.GONE : View.VISIBLE);
        restore.setVisibility(full ? View.VISIBLE : View.GONE);
    }

    void start(Endpoint pc, String password, byte[] tag, Relay relay) {
        session.start(pc, password, tag, relay);
    }

    private void post(Runnable task) {
        ui.runOnUiThread(() -> { if (ui.current(this)) task.run(); });
    }

    private void showStatus() {
        String info = status.isEmpty() && active && !control ? "Solo lectura · El PC no permite control" : status;
        message.setText(info);
        message.setVisibility(info.isEmpty() ? View.GONE : View.VISIBLE);
        FrameLayout.LayoutParams p = (FrameLayout.LayoutParams) message.getLayoutParams();
        p.gravity = active ? Gravity.TOP | Gravity.CENTER_HORIZONTAL : Gravity.CENTER;
        message.setLayoutParams(p);
    }

    @Override public void status(String text) {
        post(() -> { status = text; showStatus(); });
    }

    @Override public void welcome(Protocol.Host host, byte[] tag) {
        post(() -> {
            name = host.name;
            ui.remember(target, name, tag);
            if (!active) status = "";
            active = true;
            setControl(host.control);
            showStatus();
        });
    }

    @Override public void frame(byte[] packet) throws IOException {
        desktop.video.accept(packet);
        if (packet[0] == Protocol.DISPLAY) {
            int w = VideoTiles.u16(packet, 3), h = VideoTiles.u16(packet, 5);
            post(() -> desktop.size(w, h));
        }
    }

    @Override public void cursor(boolean visible, int x, int y) {
        post(() -> desktop.pointer(visible, x, y));
    }

    @Override public void monitors(int current, String[] names) {
        post(() -> { monitor = current; screens = names; });
    }

    @Override public void lost() {
        post(() -> {
            active = false;
            setControl(false);
        });
    }

    @Override public void finished(String reason) {
        desktop.video.close();
        post(() -> ui.end(this, reason));
    }

    boolean handle(KeyEvent event) {
        return control && event.getKeyCode() != KeyEvent.KEYCODE_BACK && keyboard.handle(event);
    }

    void release() {
        desktop.cancelGesture();
        session.release();
    }

    void close() {
        if (dialog != null) dialog.dismiss();
        if (full) fullscreen(false);
        keyboard.toggle(false);
        release();
        session.close();
    }

    void back() {
        if (full) fullscreen(false);
        else if (ui.imeVisible) keyboard.toggle(false);
        else if (keys.getVisibility() == View.VISIBLE) toggleKeys();
        else disconnect();
    }

    private void disconnect() {
        if (!active) { ui.end(this, ""); return; }
        dialog = new AlertDialog.Builder(ui).setTitle("¿Desconectar de " + name + "?")
                .setNegativeButton("Continuar", null)
                .setPositiveButton("Desconectar", (d, which) -> ui.end(this, "")).show();
    }

    private void menu() {
        String[] choices = {"Gestos y controles", light ? "Usar calidad automática" : "Ahorrar datos · 15 fps",
                "Cambiar de pantalla", "Actualizar imagen", "Pantalla completa"};
        dialog = new AlertDialog.Builder(ui).setTitle(active ? name : "Puente")
                .setItems(active ? choices : new String[]{choices[0]}, (d, i) -> {
                    switch (i) {
                        case 0: help(); break;
                        case 1:
                            light = !light;
                            session.settings(monitor, light);
                            Toast.makeText(ui, light ? "Ahorro de datos activado" : "Calidad automática", Toast.LENGTH_SHORT).show();
                            break;
                        case 2: pickMonitor(); break;
                        case 3: session.needKey(); break;
                        case 4: fullscreen(true); break;
                    }
                }).show();
    }

    private void pickMonitor() {
        if (screens.length < 2) {
            Toast.makeText(ui, "El PC tiene una sola pantalla.", Toast.LENGTH_SHORT).show();
            return;
        }
        dialog = new AlertDialog.Builder(ui).setTitle("Pantalla del PC")
                .setSingleChoiceItems(screens, monitor, (d, i) -> {
                    d.dismiss();
                    release();
                    desktop.fit();
                    session.settings(i, light);
                }).show();
    }

    private void help() {
        dialog = new AlertDialog.Builder(ui).setTitle("Gestos y controles")
                .setMessage("Un toque hace clic. Toca dos veces para abrir y mantén pulsado para hacer clic derecho.\n\n"
                        + "Arrastra con un dedo para mover ventanas o seleccionar. Desliza dos dedos para usar la rueda.\n\n"
                        + "Pulsa el ratón para usar el celular como panel táctil. Desliza para mover el puntero, toca para hacer clic o mantén el dedo y muévelo tras la vibración para arrastrar.\n\n"
                        + "Separa dos dedos para ampliar. Con la imagen ampliada, desplázala con dos dedos. Pulsa el icono de las cuatro esquinas para volver al tamaño inicial.\n\n"
                        + "Usa el teclado para escribir y la flecha de la barra para ver atajos. Gira el celular para aprovechar el ancho.")
                .setPositiveButton("Listo", null).show();
    }
}
