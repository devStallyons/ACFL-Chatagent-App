package com.acfl.app.dev;

import android.app.Activity;
import android.content.Context;
import android.content.SharedPreferences;
import android.os.Handler;
import android.os.Looper;
import android.widget.Toast;
import com.colorfly.chat.ColorflyChat;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.util.List;

/**
 * Development only: before the chat opens, asks which user to chat as: the last one, a preset user of the company,
 * or any role with a typed USER_CODE. Changing the user starts a new chat, so answers of one user never show for
 * another.
 */
public final class IdentityPicker {

    private static final String PREFS = "colorfly_dev";
    private static final String SAVED = "identity";
    /** The identity the widget is set up with now, or null. */
    private static DevIdentity applied;

    private final Activity activity;
    private final String server;
    private final String tenantKey;
    private final String localUsers;
    private final Handler main = new Handler(Looper.getMainLooper());

    /** localUsers: "ROLE:USER_CODE,…" of local.properties; when set, they replace the relay's preset users. */
    public IdentityPicker(Activity activity, String server, String tenantKey, String localUsers) {
        this.activity = activity;
        this.localUsers = localUsers == null ? "" : localUsers;
        this.server = server.endsWith("/") ? server.substring(0, server.length() - 1) : server;
        this.tenantKey = tenantKey;
    }

    /** The user chosen last time, or null. */
    public static DevIdentity saved(Context context) {
        return DevIdentity.decode(context.getSharedPreferences(PREFS, Context.MODE_PRIVATE).getString(SAVED, null));
    }

    /** Sets the widget up for this user. A different user than now starts a new chat. */
    public static void apply(Context context, String server, DevIdentity identity) {
        SharedPreferences prefs = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE);
        prefs.edit().putString(SAVED, identity.encode()).apply();
        if (identity.equals(applied)) {
            return;
        }
        applied = identity;
        String base = (server.endsWith("/") ? server.substring(0, server.length() - 1) : server) + "/relay";
        ColorflyChat.init(context.getApplicationContext(), new ColorflyChat.Config(base, identity::headers)
                .subtitle(DevIdentity.roleName(identity.role()) + " · " + identity.userCode()));
    }

    /** Loads the company's preset users, then asks. */
    public void show() {
        new Thread(() -> {
            DevIdentity.Tenant tenant;
            String problem = null;
            try {
                tenant = DevIdentity.tenantOf(get(server + "/relay/config"), tenantKey);
            } catch (IOException | IllegalArgumentException e) {
                DevIdentity last = saved(activity);
                tenant = new DevIdentity.Tenant(tenantKey, last == null ? tenantKey : last.tenantName(), List.of());
                problem = "Cannot load the users from " + server + " (" + e.getMessage() + "). On USB run: adb reverse tcp:8300 tcp:8300";
            }
            DevIdentity.Tenant loaded = tenant;
            String shown = problem;
            main.post(() -> {
                if (activity.isFinishing() || activity.isDestroyed()) {
                    return;
                }
                if (shown != null) {
                    Toast.makeText(activity, shown, Toast.LENGTH_LONG).show();
                }
                ask(loaded);
            });
        }, "colorfly-dev-users").start();
    }

    private void ask(DevIdentity.Tenant tenant) {
        DevIdentity last = saved(activity);
        if (last != null && !last.tenantKey().equals(tenant.key())) {
            last = null; // chosen for another company
        }
        List<DevIdentity> presets = DevIdentity.parseList(tenant.key(), tenant.name(), localUsers);
        if (presets.isEmpty()) {
            presets = tenant.identities();
        }
        DevIdentity previous = last;
        IdentitySheet sheet = new IdentitySheet(activity);
        sheet.showUsers(tenant, last, presets, this::open, () -> sheet.showAnother(tenant, previous, this::open));
    }

    private void open(DevIdentity identity) {
        apply(activity, server, identity);
        ColorflyChat.open(activity);
    }

    private static String get(String address) throws IOException {
        HttpURLConnection connection = (HttpURLConnection) new URL(address).openConnection();
        try {
            connection.setConnectTimeout(10_000);
            connection.setReadTimeout(10_000);
            connection.setRequestProperty("Accept", "application/json");
            int status = connection.getResponseCode();
            if (status != 200) {
                throw new IOException("HTTP " + status);
            }
            try (InputStream in = connection.getInputStream()) {
                ByteArrayOutputStream bytes = new ByteArrayOutputStream();
                byte[] buffer = new byte[8192];
                int n;
                while ((n = in.read(buffer)) >= 0) {
                    bytes.write(buffer, 0, n);
                }
                return bytes.toString(StandardCharsets.UTF_8.name());
            }
        } finally {
            connection.disconnect();
        }
    }
}
