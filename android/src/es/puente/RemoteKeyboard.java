package es.puente;

import android.content.Context;
import android.text.InputType;
import android.view.KeyEvent;
import android.view.View;
import android.view.inputmethod.*;

/** El teclado de Android escribe directamente en Windows. No guardamos un segundo documento local. */
final class RemoteKeyboard extends View {
    private final Session session;

    RemoteKeyboard(Context context, Session session) {
        super(context);
        this.session = session;
        setFocusableInTouchMode(true);
        setImportantForAutofill(IMPORTANT_FOR_AUTOFILL_NO);
        setContentDescription("Escribir en el PC");
    }

    @Override public boolean onCheckIsTextEditor() { return true; }

    @Override public InputConnection onCreateInputConnection(EditorInfo info) {
        info.inputType = InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_VISIBLE_PASSWORD
                | InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS;
        info.imeOptions = EditorInfo.IME_FLAG_NO_EXTRACT_UI | EditorInfo.IME_FLAG_NO_FULLSCREEN
                | EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING | EditorInfo.IME_ACTION_NONE;
        info.initialSelStart = info.initialSelEnd = 0;
        return new BaseInputConnection(this, false) {
            @Override public boolean deleteSurroundingText(int before, int after) {
                for (int i = 0; i < Math.min(50, before); i++) session.shortcut(8);
                for (int i = 0; i < Math.min(50, after); i++) session.shortcut(46);
                return true;
            }

            @Override public boolean deleteSurroundingTextInCodePoints(int before, int after) {
                return deleteSurroundingText(before, after);
            }

            @Override public boolean performEditorAction(int action) {
                session.shortcut(13);
                return true;
            }
        };
    }

    void toggle(boolean show) {
        InputMethodManager ime = getContext().getSystemService(InputMethodManager.class);
        if (show) {
            requestFocus();
            post(() -> ime.showSoftInput(this, InputMethodManager.SHOW_IMPLICIT));
        } else {
            ime.hideSoftInputFromWindow(getWindowToken(), 0);
            clearFocus();
        }
    }

    boolean handle(KeyEvent event) {
        if (event.getAction() == KeyEvent.ACTION_MULTIPLE && event.getCharacters() != null) {
            session.text(event.getCharacters());
            return true;
        }
        int code = event.getKeyCode();
        int vk = virtualKey(code);
        if (vk != 0) {
            session.key(vk, event.getAction() == KeyEvent.ACTION_DOWN);
            return true;
        }
        if (code >= KeyEvent.KEYCODE_A && code <= KeyEvent.KEYCODE_Z &&
                (event.getAction() == KeyEvent.ACTION_UP || event.isCtrlPressed() ||
                        event.isAltPressed() || event.isMetaPressed())) {
            session.key('A' + code - KeyEvent.KEYCODE_A, event.getAction() == KeyEvent.ACTION_DOWN);
            return true;
        }
        int character = event.getUnicodeChar();
        if (character > 0 && Character.isValidCodePoint(character)) {
            if (event.getAction() == KeyEvent.ACTION_DOWN) session.text(new String(Character.toChars(character)));
            return true;
        }
        return false;
    }

    private int virtualKey(int key) {
        switch (key) {
            case KeyEvent.KEYCODE_DEL: return 8;
            case KeyEvent.KEYCODE_TAB: return 9;
            case KeyEvent.KEYCODE_ENTER: case KeyEvent.KEYCODE_NUMPAD_ENTER: return 13;
            case KeyEvent.KEYCODE_SHIFT_LEFT: case KeyEvent.KEYCODE_SHIFT_RIGHT: return 16;
            case KeyEvent.KEYCODE_CTRL_LEFT: case KeyEvent.KEYCODE_CTRL_RIGHT: return 17;
            case KeyEvent.KEYCODE_ALT_LEFT: case KeyEvent.KEYCODE_ALT_RIGHT: return 18;
            case KeyEvent.KEYCODE_ESCAPE: return 27;
            case KeyEvent.KEYCODE_PAGE_UP: return 33;
            case KeyEvent.KEYCODE_PAGE_DOWN: return 34;
            case KeyEvent.KEYCODE_MOVE_END: return 35;
            case KeyEvent.KEYCODE_MOVE_HOME: return 36;
            case KeyEvent.KEYCODE_DPAD_LEFT: return 37;
            case KeyEvent.KEYCODE_DPAD_UP: return 38;
            case KeyEvent.KEYCODE_DPAD_RIGHT: return 39;
            case KeyEvent.KEYCODE_DPAD_DOWN: return 40;
            case KeyEvent.KEYCODE_FORWARD_DEL: return 46;
            case KeyEvent.KEYCODE_META_LEFT: case KeyEvent.KEYCODE_META_RIGHT: return 91;
            default: return key >= KeyEvent.KEYCODE_F1 && key <= KeyEvent.KEYCODE_F12
                    ? 112 + key - KeyEvent.KEYCODE_F1 : 0;
        }
    }
}
