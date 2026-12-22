package com.colorfly.chat;

import android.app.Activity;
import android.content.Context;
import android.content.Intent;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.FrameLayout;
import android.widget.ImageButton;
import java.util.List;
import java.util.Map;

/**
 * The Colorfly chat widget. The host app signs its users in itself; the widget has no login of its own.
 *
 * <pre>
 * // once, e.g. after your user signed in
 * ColorflyChat.init(context, new ColorflyChat.Config(
 *         "https://api.example.com/colorfly",                       // your backend, which forwards /v1/... to Colorfly
 *         () -&gt; Map.of("Authorization", "Bearer " + session.token()))); // who the user is, for your backend
 *
 * // a round chat button in the corner of a screen
 * ColorflyChat.addFloatingButton(activity);
 * // or open the chat from your own button
 * ColorflyChat.open(context);
 *
 * // when your user signs out
 * ColorflyChat.reset();
 * </pre>
 *
 * Your backend receives the widget's calls under the base address (POST /v1/agent/runs, POST
 * /v1/agent/runs/{runId}/cancel, POST /v1/feedback, POST /v1/confirmations/{id}, GET /v1/files/{id}, POST
 * /v1/voice/transcriptions) with the headers of
 * {@link Auth}. It checks them, and forwards the call to the Colorfly agent with the tenant secret and the user's
 * identity (X-Colorfly-Tenant, X-Colorfly-User, X-Colorfly-Role, X-Colorfly-Client). The tenant secret must never be in
 * the app.
 */
public final class ColorflyChat {

    /** How the widget proves to your backend who the user is. */
    public interface Auth {
        /**
         * The headers that identify the signed-in user to your backend, e.g. Authorization: Bearer &lt;token&gt;. Called
         * off the main thread before every request, so it may refresh a token. Throw when nobody is signed in.
         */
        Map<String, String> headers() throws Exception;

        /** Your backend refused the headers. Drop or refresh your token: the widget calls {@link #headers()} once more. */
        default void onUnauthorized() {
        }
    }

    public static final class Config {
        final String baseUrl;
        final Auth auth;
        String title = "AI assistant";
        String subtitle;
        String emptyTitle = "Ask about your business";
        String emptyHint = "Sales, dealers, stock and targets, in plain words. Answers use the data you are allowed to see.";
        List<String> suggestions = List.of(
                "What were my sales last month?",
                "Top 10 dealers this year",
                "Compare this month with last month",
                "Which dealers have not billed in 30 days?");
        boolean voice = true;

        /**
         * @param baseUrl your backend's address for the widget, e.g. https://api.example.com/colorfly (https only;
         *                plain http only for localhost, for development over USB)
         * @param auth    the signed-in user's headers for your backend
         */
        public Config(String baseUrl, Auth auth) {
            if (!secure(baseUrl)) {
                throw new IllegalArgumentException("baseUrl must be an https address");
            }
            if (auth == null) {
                throw new IllegalArgumentException("auth is required");
            }
            this.baseUrl = baseUrl.endsWith("/") ? baseUrl.substring(0, baseUrl.length() - 1) : baseUrl;
            this.auth = auth;
        }

        private static boolean secure(String baseUrl) {
            if (baseUrl == null) {
                return false;
            }
            if (baseUrl.startsWith("https://")) {
                return true;
            }
            try {
                java.net.URI uri = new java.net.URI(baseUrl);
                return "http".equals(uri.getScheme()) && uri.getUserInfo() == null
                        && ("localhost".equals(uri.getHost()) || "127.0.0.1".equals(uri.getHost()));
            } catch (java.net.URISyntaxException e) {
                return false;
            }
        }

        /** The title of the chat screen. */
        public Config title(String value) {
            title = value;
            return this;
        }

        /** A second line under the title, e.g. the user's name or company. */
        public Config subtitle(String value) {
            subtitle = value;
            return this;
        }

        /** The heading and the text of an empty chat. */
        public Config emptyText(String heading, String hint) {
            emptyTitle = heading;
            emptyHint = hint;
            return this;
        }

        /**
         * Whether the user may speak a question (on by default). The widget asks for the microphone only when the user
         * taps it. Voice is also off when the app's manifest removes the RECORD_AUDIO permission.
         */
        public Config voice(boolean enabled) {
            voice = enabled;
            return this;
        }

        /** Example questions on an empty chat; a tap asks them. None hides them. */
        public Config suggestions(String... questions) {
            suggestions = List.of(questions);
            return this;
        }
    }

    private ColorflyChat() {
    }

    /** Sets up the widget. Call again with a new config when the user or the backend changes; that starts a new chat. */
    public static void init(Context context, Config config) {
        ChatStore.get(context).configure(config);
    }

    /** Opens the chat screen. */
    public static void open(Context context) {
        Intent intent = new Intent(context, ChatActivity.class);
        if (!(context instanceof Activity)) {
            intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
        }
        context.startActivity(intent);
    }

    /** Puts a round chat button in the bottom corner of the activity's screen, above its content. Returns the button. */
    public static View addFloatingButton(Activity activity) {
        ViewGroup content = activity.findViewById(android.R.id.content);
        float density = activity.getResources().getDisplayMetrics().density;
        int size = Math.round(56 * density);
        int margin = Math.round(20 * density);

        ImageButton button = new ImageButton(activity);
        button.setId(R.id.colorfly_chat_button);
        button.setImageResource(R.drawable.colorfly_ic_chat);
        button.setBackgroundResource(R.drawable.colorfly_chat_send_bg);
        button.setContentDescription(activity.getString(R.string.colorfly_chat_open));
        button.setElevation(6 * density);
        button.setOnClickListener(v -> open(activity));

        FrameLayout.LayoutParams params = new FrameLayout.LayoutParams(size, size, Gravity.BOTTOM | Gravity.END);
        params.setMargins(margin, margin, margin, margin);
        // Above the gesture bar on edge-to-edge screens.
        button.setOnApplyWindowInsetsListener((v, insets) -> {
            FrameLayout.LayoutParams p = (FrameLayout.LayoutParams) v.getLayoutParams();
            p.bottomMargin = margin + insets.getSystemWindowInsetBottom();
            p.rightMargin = margin + insets.getSystemWindowInsetRight();
            v.setLayoutParams(p);
            return insets;
        });
        content.addView(button, params);
        return button;
    }

    /** Forgets the conversation, e.g. when your user signs out. The next question starts a new chat. */
    public static void reset() {
        ChatStore store = ChatStore.peek();
        if (store != null) {
            store.newChat();
        }
    }
}
