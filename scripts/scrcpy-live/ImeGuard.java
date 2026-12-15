// SPDX-License-Identifier: Apache-2.0
package com.genymobile.scrcpy.wrappers;

import android.graphics.Rect;
import android.os.Build;
import android.os.IBinder;
import android.os.SystemClock;
import android.view.WindowInsets;

import com.genymobile.scrcpy.util.Ln;

import java.lang.reflect.Method;

/** Session-local IME visibility. Never issue a Back key, change IMEs or read editor contents. */
public final class ImeGuard {
    private volatile boolean local;
    private volatile long lastInput;
    private Thread worker;
    private boolean unsupported;

    // A virtual display belongs to this session and goes away when capture stops.
    // A phone's default display always uses LOCAL regardless of setDisplayImePolicy.
    public synchronized void setLocal(boolean enabled, int displayId, boolean ownDisplay) {
        local = enabled;
        if ((!enabled || ownDisplay || displayId != 0) && worker != null) {
            worker.interrupt();
            worker = null;
        }
        if (ownDisplay) {
            if (displayId > 0 && Build.VERSION.SDK_INT >= 31) {
                try {
                    ServiceManager.getWindowManager().setDisplayImePolicy(displayId, enabled
                            ? WindowManager.DISPLAY_IME_POLICY_HIDE : WindowManager.DISPLAY_IME_POLICY_LOCAL);
                } catch (RuntimeException | LinkageError | AssertionError ignored) {
                    Ln.w("Display keyboard policy unavailable");
                }
            }
            return;
        }
        if (enabled && displayId == 0 && Build.VERSION.SDK_INT >= 30 && !unsupported) {
            lastInput = SystemClock.uptimeMillis();
            notifyAll();
            if (worker == null) {
                worker = new Thread(this::observe, "mirror-ime");
                worker.setDaemon(true);
                worker.start();
            }
        }
    }

    public synchronized void displayReady(int displayId) {
        if (local) setLocal(true, displayId, true);
    }

    public void input() {
        if (!local) return;
        long now = SystemClock.uptimeMillis();
        boolean idle = now - lastInput > 400;
        lastInput = now;
        if (idle) {
            synchronized (this) {
                notifyAll();
            }
        }
    }

    // Read the actual IME inset on display 0. A hardware keyboard and a successful
    // preference write do not prove the IME honored the user's preference.
    private static final class Mirror {
        private final Object wm = ServiceManager.getService("window", "android.view.IWindowManager");
        private final Object state;
        private final Method insets;
        private final Method visible;
        private final Object[] insetArgs;
        private final Object[] visibilityArgs;
        private final Method imeDisplay;
        private Object ime;
        private Method direct;
        private Object status;
        private Method hide;
        private Object tracker;
        private Method pending;

        private static Method optional(Class<?> cls, String method, Class<?>... args) {
            try {
                return cls.getMethod(method, args);
            } catch (NoSuchMethodException ignored) {
                return null;
            }
        }

        Mirror() throws ReflectiveOperationException {
            Class<?> iwm = Class.forName("android.view.IWindowManager");
            Class<?> stateClass = Class.forName("android.view.InsetsState");
            state = stateClass.getConstructor().newInstance();
            imeDisplay = optional(iwm, "getImeDisplayId");
            // Check the interface that shipped on the device. Vendors sometimes
            // backport system features without changing the reported API level.
            Method modern = optional(iwm, "getWindowInsets", int.class, IBinder.class, stateClass);
            if (modern != null) {
                insetArgs = new Object[]{0, null, state};
                insets = modern;
                visible = stateClass.getMethod("isSourceOrDefaultVisible", int.class, int.class);
                int id = Class.forName("android.view.InsetsSource").getField("ID_IME").getInt(null);
                visibilityArgs = new Object[]{id, WindowInsets.Type.ime()};
            } else {
                android.view.WindowManager.LayoutParams attrs = new android.view.WindowManager.LayoutParams();
                Method legacy = optional(iwm, "getWindowInsets", attrs.getClass(), int.class, stateClass);
                if (legacy != null) {
                    insets = legacy;
                    insetArgs = new Object[]{attrs, 0, state};
                } else {
                    // Android 11 also returns two rectangles and the display cutout.
                    Class<?> cutout = Class.forName("android.view.DisplayCutout$ParcelableWrapper");
                    insets = iwm.getMethod("getWindowInsets", attrs.getClass(), int.class,
                            Rect.class, Rect.class, cutout, stateClass);
                    insetArgs = new Object[]{attrs, 0, new Rect(), new Rect(), cutout.getConstructor().newInstance(), state};
                }
                visible = stateClass.getMethod("getSourceOrDefaultVisibility", int.class);
                visibilityArgs = new Object[]{stateClass.getField("ITYPE_IME").getInt(null)};
            }

            // Prefer the IME service's direct request. When only the SystemUI
            // bubbles operation is present, require a visible primary inset.
            try {
                String service = "com.android.internal.view.IInputMethodManager";
                Class<?> im = Class.forName(service);
                direct = optional(im, "hideSoftInputFromServerForTest");
                if (direct != null) ime = ServiceManager.getService("input_method", service);
                if (ime != null && imeDisplay != null) {
                    tracker = im.getMethod("getImeTrackerService").invoke(ime);
                    pending = Class.forName("com.android.internal.inputmethod.IImeTracker")
                            .getMethod("hasPendingImeVisibilityRequests");
                }
            } catch (ReflectiveOperationException | RuntimeException | LinkageError | AssertionError ignored) {
                // A missing tracker does not disable the window visibility path.
            }
            if (ime == null) direct = null;
            try {
                String service = "com.android.internal.statusbar.IStatusBarService";
                Class<?> bar = Class.forName(service);
                hide = optional(bar, "hideCurrentInputMethodForBubbles", int.class);
                if (hide == null) hide = optional(bar, "hideCurrentInputMethodForBubbles");
                if (hide != null) status = ServiceManager.getService("statusbar", service);
            } catch (ReflectiveOperationException | RuntimeException | LinkageError | AssertionError ignored) {
                // Optional service on devices without a standard status bar.
            }
            if (direct == null && status == null) throw new NoSuchMethodException("No IME dismissal");
        }

        boolean pending() {
            if (direct != null && tracker != null && pending != null) {
                try {
                    return (boolean) pending.invoke(tracker);
                } catch (ReflectiveOperationException ignored) {
                    pending = null;
                }
            }
            return false;
        }

        boolean shown() throws ReflectiveOperationException {
            insets.invoke(wm, insetArgs);
            return (boolean) visible.invoke(state, visibilityArgs);
        }

        boolean onMirror() throws ReflectiveOperationException {
            return imeDisplay == null || (int) imeDisplay.invoke(wm) == 0;
        }

        void dismiss(boolean opening, boolean alternate) throws ReflectiveOperationException {
            if (direct != null && (opening || !alternate || status == null)) {
                try {
                    direct.invoke(ime);
                    return;
                } catch (ReflectiveOperationException unavailable) {
                    if (status == null) throw unavailable;
                    direct = null;
                    if (opening) return;  // Wait for a visible window before using SystemUI.
                }
            }
            try {
                if (hide.getParameterTypes().length == 1) hide.invoke(status, 0);
                else hide.invoke(status);
            } catch (ReflectiveOperationException unavailable) {
                if (direct == null) throw unavailable;
                // Some ROMs expose the method but reject this particular
                // caller. Keep the independent working route for the session.
                status = null;
                direct.invoke(ime);
            }
        }
    }

    // Device-local visibility only. No network polling, input-method changes
    // or work on the control/video reader threads.
    private void observe() {
        try {
            Mirror mirror = new Mirror();
            boolean wasPending = false;
            int count = 0;
            long nextTry = 0;
            long previous = 0;
            while (!Thread.currentThread().isInterrupted()) {
                synchronized (this) {
                    if (local && worker == Thread.currentThread() && SystemClock.uptimeMillis() - lastInput > 3000) {
                        // Late IMEs can re-open after the tap has settled. An
                        // idle session only checks the visible primary inset.
                        // The next control event wakes us without this delay.
                        wait(1000);
                        wasPending = false;
                    }
                    if (!local || worker != Thread.currentThread()) return;
                }
                long now = SystemClock.uptimeMillis();
                boolean requested = now - lastInput <= 3000 && mirror.pending();
                // Only the leading edge may pre-empt a cold keyboard. Later
                // probes need a visible window, not our own hide request.
                boolean opening = requested && !wasPending && now - previous > 350;
                wasPending = requested;
                boolean shown = !opening && mirror.shown();
                if (!shown && !requested) {
                    count = 0;
                    nextTry = previous + 100;
                }
                // The first hide can race IME process startup, a deferred
                // animation or an immediate re-show by the same editor. Keep
                // checking the actual window and space retries across the full
                // observation interval. A successful IPC is not confirmation.
                if ((opening || shown) && now >= nextTry && mirror.onMirror()) {
                    synchronized (this) {
                        if (!local || worker != Thread.currentThread()) return;
                        mirror.dismiss(opening, count % 2 == 1);
                    }
                    count++;
                    previous = now;
                    nextTry = now + Math.min(800, count * 150);
                    Ln.d(opening ? "Dismissed pending mirrored IME" : "Dismissed visible mirrored IME");
                }
                Thread.sleep(now - lastInput <= 450 ? 25 : 120);
            }
        } catch (InterruptedException stopped) {
            Thread.currentThread().interrupt();
        } catch (ReflectiveOperationException | RuntimeException | LinkageError | AssertionError ignored) {
            synchronized (this) {
                if (worker == Thread.currentThread()) unsupported = true;
            }
            Ln.w("Optional mirrored IME visibility control unavailable (" + ignored.getClass().getSimpleName() + ")");
        }
    }
}
