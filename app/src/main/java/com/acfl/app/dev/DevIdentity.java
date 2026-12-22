package com.acfl.app.dev;

import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.Objects;
import java.util.Set;
import java.util.regex.Pattern;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

/**
 * Development only: the user a tester chats as, chosen in the sample app. The localhost web test client's relay takes
 * the user from X-Relay-* headers and adds the tenant secret itself; the phone never sees the secret.
 */
public final class DevIdentity {

    /** The portal roles the agent knows (E03 §5.1). */
    public static final List<String> ROLES = List.of("ADMIN", "SH", "BM", "ZM", "ZSM", "ASM", "ABM", "SO", "TSE", "MDD", "SMD", "DEALER");
    private static final Set<String> ROLE_SET = Set.copyOf(ROLES);
    /**
     * Full names, from the client's briefing (2 Nov 2026) and the handover glossary. SH is not in the briefing; the
     * glossary reads it as "State Head" or "Sales Head" (unconfirmed). MDD is the area distributor under the SPD.
     */
    private static final Map<String, String> ROLE_NAMES = Map.ofEntries(
            Map.entry("ADMIN", "Administrator"),
            Map.entry("SH", "Sales Head"),
            Map.entry("BM", "Business Manager"),
            Map.entry("ZM", "Zonal Manager"),
            Map.entry("ZSM", "Zonal Sales Manager"),
            Map.entry("ASM", "Area Sales Manager"),
            Map.entry("ABM", "Area Business Manager"),
            Map.entry("SO", "Sales Officer"),
            Map.entry("TSE", "Territory Sales Executive"),
            Map.entry("MDD", "Distributor"),
            Map.entry("SMD", "Sub-distributor"),
            Map.entry("DEALER", "Dealer"));
    private static final Pattern USER_CODE = Pattern.compile("[A-Za-z0-9._:/-]{1,64}");

    /** A company of the relay and the users preset for it. */
    public record Tenant(String key, String name, List<DevIdentity> identities) {
    }

    private final String tenantKey;
    private final String tenantName;
    private final String userCode;
    private final String role;
    private final String label;

    public DevIdentity(String tenantKey, String tenantName, String userCode, String role, String label) {
        if (userCode == null || !USER_CODE.matcher(userCode).matches()) {
            throw new IllegalArgumentException("A user code is 1-64 letters, digits or . _ : / -");
        }
        if (!ROLE_SET.contains(role)) {
            throw new IllegalArgumentException("Unknown role: " + role);
        }
        this.tenantKey = Objects.requireNonNull(tenantKey);
        this.tenantName = tenantName == null ? "" : tenantName;
        this.userCode = userCode;
        this.role = role;
        this.label = label == null || label.isEmpty() ? null : label;
    }

    public String tenantKey() {
        return tenantKey;
    }

    public String tenantName() {
        return tenantName;
    }

    public String userCode() {
        return userCode;
    }

    public String role() {
        return role;
    }

    public String label() {
        return label;
    }

    /** The role's full name, e.g. "Sales Officer" for SO; an unknown role as it is. */
    public static String roleName(String role) {
        return ROLE_NAMES.getOrDefault(role, role);
    }

    /** The relay's identity headers. The relay takes the client type only (android, ios, web). */
    public Map<String, String> headers() {
        return Map.of("X-Relay-Tenant", tenantKey, "X-Relay-User", userCode, "X-Relay-Role", role, "X-Relay-Client", "android");
    }

    /** For lists and the chat's subtitle, e.g. "SH · SH-01 · North". A label that only repeats the code is left out. */
    public String describe() {
        return role + " · " + userCode + (label == null || label.contains(userCode) ? "" : " · " + label);
    }

    public String encode() {
        try {
            return new JSONObject().put("tenant", tenantKey).put("tenantName", tenantName).put("user", userCode)
                    .put("role", role).put("label", label == null ? JSONObject.NULL : label).toString();
        } catch (JSONException e) {
            throw new IllegalStateException(e);
        }
    }

    /** The saved identity, or null when there is none or it is no longer valid. */
    public static DevIdentity decode(String saved) {
        if (saved == null) {
            return null;
        }
        try {
            JSONObject json = new JSONObject(saved);
            return new DevIdentity(json.getString("tenant"), text(json, "tenantName"), json.getString("user"),
                    json.getString("role"), text(json, "label"));
        } catch (JSONException | IllegalArgumentException | NullPointerException e) {
            return null;
        }
    }

    /**
     * Users from a local setting, "ROLE:USER_CODE,ROLE:USER_CODE" (colorfly.dev.users in local.properties). Entries the
     * agent would refuse are skipped.
     */
    public static List<DevIdentity> parseList(String tenantKey, String tenantName, String setting) {
        List<DevIdentity> users = new ArrayList<>();
        for (String entry : setting.split(",")) {
            int colon = entry.indexOf(':');
            if (colon <= 0) {
                continue;
            }
            try {
                users.add(new DevIdentity(tenantKey, tenantName, entry.substring(colon + 1).trim(),
                        entry.substring(0, colon).trim().toUpperCase(java.util.Locale.ROOT), null));
            } catch (IllegalArgumentException skipped) {
                // not a user the agent would take
            }
        }
        return users;
    }

    /** The tenant with this key in the relay's /relay/config answer, with its preset users. */
    public static Tenant tenantOf(String config, String key) {
        try {
            JSONArray tenants = new JSONObject(config).getJSONArray("tenants");
            for (int i = 0; i < tenants.length(); i++) {
                JSONObject tenant = tenants.getJSONObject(i);
                if (!key.equals(tenant.optString("key"))) {
                    continue;
                }
                String name = text(tenant, "displayName");
                List<DevIdentity> identities = new ArrayList<>();
                JSONArray allowed = tenant.optJSONArray("allowedIdentities");
                for (int j = 0; allowed != null && j < allowed.length(); j++) {
                    JSONObject identity = allowed.getJSONObject(j);
                    try {
                        identities.add(new DevIdentity(key, name, text(identity, "userCode"), text(identity, "role"), text(identity, "label")));
                    } catch (IllegalArgumentException skipped) {
                        // a preset the agent would refuse anyway
                    }
                }
                return new Tenant(key, name.isEmpty() ? key : name, identities);
            }
        } catch (JSONException e) {
            throw new IllegalArgumentException("The dev server's answer is not its config", e);
        }
        throw new IllegalArgumentException("The dev server has no company \"" + key + "\"");
    }

    // Android's optString gives the text "null" for a JSON null.
    private static String text(JSONObject json, String key) {
        return json.isNull(key) ? "" : json.optString(key, "");
    }

    @Override
    public boolean equals(Object other) {
        return other instanceof DevIdentity that && tenantKey.equals(that.tenantKey) && tenantName.equals(that.tenantName)
                && userCode.equals(that.userCode) && role.equals(that.role) && Objects.equals(label, that.label);
    }

    @Override
    public int hashCode() {
        return Objects.hash(tenantKey, tenantName, userCode, role, label);
    }

    @Override
    public String toString() {
        return tenantKey + "/" + role + "/" + userCode;
    }
}
