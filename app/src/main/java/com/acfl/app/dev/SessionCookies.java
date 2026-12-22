package com.acfl.app.dev;

import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;

/**
 * The cookies of the chat server, by name. The server's sign-in sets an HttpOnly session cookie that must go along
 * with every later call. Only names and values are kept: the app talks to a single server.
 */
public final class SessionCookies {

    private final Map<String, String> values = new LinkedHashMap<>();

    /** Restores what {@link #save()} returned. */
    public SessionCookies(String saved) {
        if (saved != null && !saved.isEmpty()) {
            for (String pair : saved.split("; ")) {
                put(pair);
            }
        }
    }

    /** Applies the Set-Cookie headers of a response. */
    public synchronized void accept(List<String> setCookieHeaders) {
        if (setCookieHeaders == null) {
            return;
        }
        for (String header : setCookieHeaders) {
            String[] parts = header.split(";");
            int eq = parts[0].indexOf('=');
            if (eq <= 0) {
                continue;
            }
            String name = parts[0].substring(0, eq).trim();
            String value = parts[0].substring(eq + 1).trim();
            if (value.isEmpty() || expired(parts)) {
                values.remove(name);
            } else {
                values.put(name, value);
            }
        }
    }

    private static boolean expired(String[] parts) {
        for (int i = 1; i < parts.length; i++) {
            String attribute = parts[i].trim().toLowerCase(Locale.ROOT);
            if (attribute.startsWith("max-age=")) {
                try {
                    return Long.parseLong(attribute.substring(8).trim()) <= 0;
                } catch (NumberFormatException ignored) {
                    return false;
                }
            }
            if (attribute.startsWith("expires=") && attribute.contains("1970")) {
                return true;
            }
        }
        return false;
    }

    /** The Cookie header for a request, or null when there is none. */
    public synchronized String header() {
        return values.isEmpty() ? null : save();
    }

    public synchronized String save() {
        StringBuilder out = new StringBuilder();
        values.forEach((name, value) -> {
            if (out.length() > 0) {
                out.append("; ");
            }
            out.append(name).append('=').append(value);
        });
        return out.toString();
    }

    public synchronized void clear() {
        values.clear();
    }

    private void put(String pair) {
        int eq = pair.indexOf('=');
        if (eq > 0) {
            values.put(pair.substring(0, eq).trim(), pair.substring(eq + 1).trim());
        }
    }
}
