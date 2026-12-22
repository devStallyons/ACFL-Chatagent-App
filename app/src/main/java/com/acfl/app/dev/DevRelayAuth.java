package com.acfl.app.dev;

import com.colorfly.chat.ColorflyChat;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.util.Collections;
import java.util.Map;
import org.json.JSONException;
import org.json.JSONObject;

/**
 * Development only: signs in to the Colorfly test relay with a portal login from local.properties, without any
 * screen, and gives the widget the relay's session cookie. In the client's app this is replaced by its own sign-in:
 * the widget then sends the client's own token to the client's backend.
 */
public final class DevRelayAuth implements ColorflyChat.Auth {

    private final String server;
    private final String tenant;
    private final String email;
    private final String password;
    private final SessionCookies cookies = new SessionCookies("");

    public DevRelayAuth(String server, String tenant, String email, String password) {
        this.server = server.endsWith("/") ? server.substring(0, server.length() - 1) : server;
        this.tenant = tenant;
        this.email = email;
        this.password = password;
    }

    /** The widget's base address on the relay. */
    public String baseUrl() {
        return server + "/relay";
    }

    @Override
    public synchronized Map<String, String> headers() throws IOException {
        if (cookies.header() == null) {
            signIn();
        }
        return Collections.singletonMap("Cookie", cookies.header());
    }

    @Override
    public synchronized void onUnauthorized() {
        cookies.clear(); // the next request signs in again
    }

    private void signIn() throws IOException {
        if (tenant.isEmpty() || email.isEmpty() || password.isEmpty()) {
            throw new IOException("set colorfly.dev.tenant, colorfly.dev.email and colorfly.dev.password in local.properties");
        }
        byte[] body;
        try {
            body = new JSONObject().put("tenant", tenant).put("email", email).put("password", password)
                    .toString().getBytes(StandardCharsets.UTF_8);
        } catch (JSONException e) {
            throw new IOException(e);
        }
        HttpURLConnection connection = (HttpURLConnection) new URL(server + "/relay/login").openConnection();
        try {
            connection.setRequestMethod("POST");
            connection.setConnectTimeout(15_000);
            connection.setReadTimeout(30_000);
            connection.setDoOutput(true);
            connection.setFixedLengthStreamingMode(body.length);
            connection.setRequestProperty("Content-Type", "application/json; charset=utf-8");
            connection.setRequestProperty("Accept", "application/json");
            try (OutputStream out = connection.getOutputStream()) {
                out.write(body);
            }
            int status = connection.getResponseCode();
            if (status < 200 || status >= 300) {
                throw new IOException(problem(connection.getErrorStream(), status));
            }
            cookies.accept(connection.getHeaderFields().get("Set-Cookie"));
            if (cookies.header() == null) {
                throw new IOException("the relay set no session cookie");
            }
        } finally {
            connection.disconnect();
        }
    }

    private static String problem(InputStream in, int status) {
        try (InputStream stream = in) {
            if (stream == null) {
                return "dev sign-in failed (" + status + ")";
            }
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            byte[] buffer = new byte[4096];
            int n;
            while ((n = stream.read(buffer)) >= 0) {
                out.write(buffer, 0, n);
            }
            JSONObject error = new JSONObject(out.toString("UTF-8")).optJSONObject("error");
            return error != null ? "dev sign-in: " + error.optString("message") : "dev sign-in failed (" + status + ")";
        } catch (IOException | JSONException e) {
            return "dev sign-in failed (" + status + ")";
        }
    }
}
