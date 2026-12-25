package es.puente;

import android.app.Activity;
import android.content.res.ColorStateList;
import android.graphics.*;
import android.graphics.drawable.*;
import android.os.*;
import android.view.*;
import android.widget.*;

abstract class UiActivity extends Activity {
    static final int BG = 0xfff4f6f9, BLUE = 0xff0f62d6, INK = 0xff17202e,
            MUTED = 0xff556172, BORDER = 0xffdce3ee, SOFT = 0xffe3edfc,
            DARK = 0xff141d2b, WHITE = Color.WHITE, ERROR = 0xffb92c25;
    static final int MATCH = -1, WRAP = -2;
    FrameLayout root;
    boolean imeVisible;

    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        if (Build.VERSION.SDK_INT >= 33) setRecentsScreenshotEnabled(false);
        root = new FrameLayout(this);
        if (Build.VERSION.SDK_INT >= 30) {
            getWindow().setDecorFitsSystemWindows(false);
            root.setOnApplyWindowInsetsListener((v, insets) -> {
                Insets edge = insets.getInsets(WindowInsets.Type.systemBars() | WindowInsets.Type.displayCutout()
                        | WindowInsets.Type.ime());
                root.setPadding(edge.left, edge.top, edge.right, edge.bottom);
                imeVisible = insets.isVisible(WindowInsets.Type.ime());
                return insets;
            });
        } else {
            root.setFitsSystemWindows(true);
            root.getViewTreeObserver().addOnGlobalLayoutListener(() -> {
                Rect box = new Rect();
                root.getWindowVisibleDisplayFrame(box);
                imeVisible = root.getRootView().getHeight() - box.bottom > dp(100);
            });
        }
        setContentView(root);
    }

    void appearance(boolean dark) {
        root.setBackgroundColor(dark ? DARK : BG);
        Window window = getWindow();
        int flags = WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON;
        if (dark) window.addFlags(flags); else window.clearFlags(flags);
        window.setStatusBarColor(dark ? DARK : BG);
        window.setNavigationBarColor(dark ? DARK : BG);
        if (Build.VERSION.SDK_INT >= 30) {
            int light = WindowInsetsController.APPEARANCE_LIGHT_STATUS_BARS
                    | WindowInsetsController.APPEARANCE_LIGHT_NAVIGATION_BARS;
            window.getInsetsController().setSystemBarsAppearance(dark ? 0 : light, light);
        } else {
            window.getDecorView().setSystemUiVisibility(dark ? 0 :
                    View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR | View.SYSTEM_UI_FLAG_LIGHT_NAVIGATION_BAR);
        }
    }

    void fullScreen(boolean full) {
        Window window = getWindow();
        if (Build.VERSION.SDK_INT >= 30) {
            WindowInsetsController controller = window.getInsetsController();
            if (full) {
                controller.setSystemBarsBehavior(WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
                controller.hide(WindowInsets.Type.systemBars());
            } else controller.show(WindowInsets.Type.systemBars());
        } else {
            window.getDecorView().setSystemUiVisibility(full
                    ? View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY | View.SYSTEM_UI_FLAG_FULLSCREEN | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION
                    : 0);
        }
    }

    int dp(float n) { return Math.round(n * getResources().getDisplayMetrics().density); }

    LinearLayout line(boolean vertical) {
        LinearLayout v = new LinearLayout(this);
        v.setOrientation(vertical ? LinearLayout.VERTICAL : LinearLayout.HORIZONTAL);
        if (!vertical) v.setGravity(Gravity.CENTER_VERTICAL);
        return v;
    }

    LinearLayout.LayoutParams params(int w, int h, float weight) {
        return new LinearLayout.LayoutParams(w > 0 ? dp(w) : w, h > 0 ? dp(h) : h, weight);
    }

    void row(LinearLayout parent, View child, int top) {
        LinearLayout.LayoutParams p = params(MATCH, WRAP, 0);
        p.topMargin = dp(top);
        parent.addView(child, p);
    }

    TextView text(String value, float size, int color, boolean bold) {
        TextView t = new TextView(this);
        t.setText(value);
        t.setTextSize(size);
        t.setTextColor(color);
        t.setTypeface(Typeface.create(bold ? "sans-serif-medium" : "sans-serif", Typeface.NORMAL));
        t.setIncludeFontPadding(false);
        t.setLineSpacing(dp(2), 1f);
        return t;
    }

    GradientDrawable box(int color, int line, int radius) {
        GradientDrawable shape = new GradientDrawable();
        shape.setColor(color);
        if (line != 0) shape.setStroke(dp(1), line);
        shape.setCornerRadius(dp(radius));
        return shape;
    }

    void action(View view, int fill, int line, int radius, Runnable click) {
        view.setBackground(new RippleDrawable(ColorStateList.valueOf(0x338baaf0),
                box(fill, line, radius), box(WHITE, 0, radius)));
        view.setOnClickListener(v -> click.run());
    }

    ImageButton icon(int image, String label, int color, Runnable click) {
        ImageButton b = new ImageButton(this);
        b.setImageResource(image);
        b.setColorFilter(color);
        b.setContentDescription(label);
        if (click != null) {
            b.setTooltipText(label);
            action(b, 0, 0, 12, click);
        } else {
            b.setBackground(null);
            b.setClickable(false);
            b.setFocusable(false);
        }
        return b;
    }

    TextView button(String title, int fill, int ink, Runnable click) {
        TextView b = text(title, 16, ink, true);
        b.setMinHeight(dp(50));
        b.setGravity(Gravity.CENTER);
        action(b, fill, 0, 12, click);
        b.setPadding(dp(12), dp(10), dp(12), dp(10));
        return b;
    }
}
