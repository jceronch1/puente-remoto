package es.puente;

import android.content.Context;
import android.graphics.*;
import android.view.*;
import android.widget.FrameLayout;

/** El vídeo, el puntero y el tacto comparten la misma transformación, incluso al rotar. */
final class Desktop extends FrameLayout {
    private final Session session;
    final Video video;
    private final float dp;
    private final int slop;
    private final Paint pen = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Path arrow = new Path();
    private int width, height, cursorX, cursorY;
    private boolean visible, single, drag, right, two, scaling;
    private float left, top, zoom = 1, startX, startY, lastX, lastY, lastSpan, initialSpan, wheel;
    private int downX, downY, x, y;
    private boolean control, touchpad, moving;
    private float padX, padY;

    Desktop(Context context, Session session) {
        super(context);
        this.session = session;
        dp = getResources().getDisplayMetrics().density;
        slop = ViewConfiguration.get(context).getScaledTouchSlop();
        setBackgroundColor(0xFF0C1017);
        video = new Video(context, session::needKey);
        video.setPivotX(0);
        video.setPivotY(0);
        addView(video);
        arrow.moveTo(0, 0);
        arrow.lineTo(0, 17);
        arrow.lineTo(4, 13);
        arrow.lineTo(7, 20);
        arrow.lineTo(10, 19);
        arrow.lineTo(7, 12);
        arrow.lineTo(13, 12);
        arrow.close();
        pen.setStrokeJoin(Paint.Join.ROUND);
    }

    void size(int w, int h) {
        if (width == w && height == h) return;
        cancelGesture();
        width = w;
        height = h;
        if (!visible) { cursorX = w / 2; cursorY = h / 2; }
        zoom = 1;
        requestLayout();
    }

    void pointer(boolean on, int x, int y) {
        if (touchpad && single && moving) return;
        cursorX = x;
        cursorY = y;
        visible = on;
        postInvalidateOnAnimation();
    }

    void allow(boolean enabled) {
        cancelGesture();
        control = enabled;
    }

    void useTouchpad(boolean enabled) {
        cancelGesture();
        touchpad = enabled;
        if (enabled) pointer(true, cursorX, cursorY);
    }

    @Override protected void onMeasure(int ws, int hs) {
        int w = MeasureSpec.getSize(ws), h = MeasureSpec.getSize(hs);
        setMeasuredDimension(w, h);
        if (width > 0 && height > 0) {
            float fit = Math.min((float) w / width, (float) h / height);
            w = Math.round(width * fit);
            h = Math.round(height * fit);
        }
        video.measure(MeasureSpec.makeMeasureSpec(w, MeasureSpec.EXACTLY),
                MeasureSpec.makeMeasureSpec(h, MeasureSpec.EXACTLY));
    }

    @Override protected void onLayout(boolean changed, int l, int t, int r, int b) {
        int w = video.getMeasuredWidth(), h = video.getMeasuredHeight();
        if (w != video.getWidth() || h != video.getHeight()) {
            cancelGesture();
            zoom = 1;
        }
        video.layout(0, 0, w, h);
        transform();
    }

    private static float bound(float offset, float space) {
        return space >= 0 ? space / 2 : Math.min(0, Math.max(offset, space));
    }

    private void transform() {
        left = bound(left, getWidth() - video.getWidth() * zoom);
        top = bound(top, getHeight() - video.getHeight() * zoom);
        video.setScaleX(zoom);
        video.setScaleY(zoom);
        video.setTranslationX(left);
        video.setTranslationY(top);
        invalidate();
    }

    void fit() {
        zoom = 1;
        transform();
    }

    @Override protected void dispatchDraw(Canvas c) {
        super.dispatchDraw(c);
        if (!visible || width == 0 || height == 0) return;
        c.save();
        c.translate(left + cursorX * video.getWidth() * zoom / width,
                top + cursorY * video.getHeight() * zoom / height);
        c.scale(dp, dp);
        pen.setStyle(Paint.Style.STROKE);
        pen.setStrokeWidth(2f);
        pen.setColor(0xFF101725);
        c.drawPath(arrow, pen);
        pen.setStyle(Paint.Style.FILL);
        pen.setColor(Color.WHITE);
        c.drawPath(arrow, pen);
        c.restore();
    }

    private boolean locate(float sx, float sy) {
        float rx = (sx - left) / (video.getWidth() * zoom);
        float ry = (sy - top) / (video.getHeight() * zoom);
        x = Math.max(0, Math.min(width - 1, (int) (rx * width)));
        y = Math.max(0, Math.min(height - 1, (int) (ry * height)));
        return rx >= 0 && ry >= 0 && rx < 1 && ry < 1;
    }

    private final Runnable hold = () -> {
        if (single && !drag && !moving) {
            right = true;
            performHapticFeedback(HapticFeedbackConstants.LONG_PRESS);
        }
    };

    void cancelGesture() {
        removeCallbacks(hold);
        if (drag) session.button(1, false, x, y);
        single = drag = right = two = scaling = moving = false;
    }

    @Override public boolean onInterceptTouchEvent(MotionEvent event) { return true; }

    @Override public boolean onTouchEvent(MotionEvent e) {
        if (width == 0 || height == 0) return true;
        float sx = e.getX(), sy = e.getY();
        switch (e.getActionMasked()) {
            case MotionEvent.ACTION_DOWN:
                cancelGesture();
                single = control && (touchpad || locate(sx, sy));
                if (touchpad) {
                    x = cursorX; y = cursorY;
                    padX = x; padY = y;
                    lastX = sx; lastY = sy;
                }
                startX = sx; startY = sy;
                downX = x; downY = y;
                right = (e.getButtonState() & MotionEvent.BUTTON_SECONDARY) != 0;
                if (single && !right) postDelayed(hold, ViewConfiguration.getLongPressTimeout());
                break;
            case MotionEvent.ACTION_POINTER_DOWN:
                cancelGesture();
                if (e.getPointerCount() == 2) {
                    two = true;
                    lastX = (sx + e.getX(1)) / 2;
                    lastY = (sy + e.getY(1)) / 2;
                    lastSpan = initialSpan = span(e);
                    wheel = 0;
                    scaling = zoom > 1;
                }
                break;
            case MotionEvent.ACTION_MOVE:
                if (two && e.getPointerCount() == 2) {
                    twoFingers(e);
                } else if (single && touchpad) {
                    glide(sx, sy);
                } else if (single && !right) {
                    if (!drag && Math.hypot(sx - startX, sy - startY) > slop) {
                        removeCallbacks(hold);
                        session.button(1, true, downX, downY);
                        drag = true;
                    }
                    if (drag) {
                        locate(sx, sy);
                        session.move(x, y);
                        pointer(true, x, y);
                    }
                }
                break;
            case MotionEvent.ACTION_UP:
                if (single && !drag && !moving) {
                    int button = right ? 2 : 1;
                    session.button(button, true, downX, downY);
                    session.button(button, false, downX, downY);
                    pointer(true, downX, downY);
                }
                cancelGesture();
                break;
            case MotionEvent.ACTION_POINTER_UP:
            case MotionEvent.ACTION_CANCEL:
                cancelGesture();
                break;
        }
        return true;
    }

    // El panel táctil usa también las franjas negras. Con un movimiento lento
    // permite ajustar de píxel en píxel y con uno rápido recorre el escritorio.
    private void glide(float sx, float sy) {
        if (!moving) {
            if (Math.hypot(sx - startX, sy - startY) <= slop) return;
            removeCallbacks(hold);
            moving = true;
            if (right) {
                drag = true;
                session.button(1, true, downX, downY);
            }
        }
        float dx = (sx - lastX) / dp, dy = (sy - lastY) / dp;
        float gain = (float) Math.min(7, 1 + Math.hypot(dx, dy) * .45);
        padX = Math.max(0, Math.min(width - 1, padX + dx * gain));
        padY = Math.max(0, Math.min(height - 1, padY + dy * gain));
        x = cursorX = Math.round(padX);
        y = cursorY = Math.round(padY);
        visible = true;
        session.move(x, y);
        postInvalidateOnAnimation();
        lastX = sx; lastY = sy;
    }

    private float span(MotionEvent e) {
        return Math.max(1, (float) Math.hypot(e.getX() - e.getX(1), e.getY() - e.getY(1)));
    }

    private void twoFingers(MotionEvent e) {
        float fx = (e.getX() + e.getX(1)) / 2, fy = (e.getY() + e.getY(1)) / 2;
        float distance = span(e);
        if (Math.abs(distance - initialSpan) > 12 * dp) scaling = true;
        if (scaling) {
            float next = Math.max(1, Math.min(6, zoom * distance / lastSpan));
            left = fx - (lastX - left) * next / zoom;
            top = fy - (lastY - top) * next / zoom;
            zoom = next;
            transform();
        } else {
            wheel += fy - lastY;
            int ticks = (int) (wheel / (28 * dp));
            if (ticks != 0) {
                if (!touchpad && locate(fx, fy)) session.move(x, y);
                session.wheel(ticks * 120);
                wheel -= ticks * 28 * dp;
            }
        }
        lastSpan = distance;
        lastX = fx; lastY = fy;
    }

    @Override public boolean onGenericMotionEvent(MotionEvent e) {
        if (width > 0 && locate(e.getX(), e.getY()) && (e.getAction() == MotionEvent.ACTION_SCROLL
                || e.getAction() == MotionEvent.ACTION_HOVER_MOVE)) {
            session.move(x, y);
            if (e.getAction() == MotionEvent.ACTION_SCROLL)
                session.wheel(Math.round(e.getAxisValue(MotionEvent.AXIS_VSCROLL) * 120));
            return true;
        }
        return super.onGenericMotionEvent(e);
    }
}
