package com.colorfly.chat;

import android.content.ActivityNotFoundException;
import android.content.Intent;
import android.net.Uri;
import android.os.Bundle;
import android.view.Gravity;
import android.view.Menu;
import android.view.MenuItem;
import android.view.View;
import android.view.ViewGroup;
import android.webkit.MimeTypeMap;
import android.widget.EditText;
import android.widget.ImageButton;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;
import androidx.appcompat.app.AppCompatActivity;
import androidx.core.content.FileProvider;
import androidx.core.graphics.Insets;
import androidx.core.view.ViewCompat;
import androidx.core.view.WindowCompat;
import androidx.core.view.WindowInsetsCompat;
import com.colorfly.chat.core.Answer;
import com.colorfly.chat.core.Block;
import com.colorfly.chat.net.AgentClient;
import com.colorfly.chat.net.AgentException;
import java.io.File;
import java.util.HashMap;
import java.util.HashSet;
import java.util.Locale;
import java.util.Map;
import java.util.Set;

/** The chat screen of the widget. The host app has signed the user in; this screen only chats. */
public final class ChatActivity extends AppCompatActivity implements ChatStore.Listener, BlockViews.Actions {

    private ChatStore store;
    private BlockViews views;

    private ScrollView messagesScroll;
    private LinearLayout messagesView;
    private EditText input;
    private ImageButton send;

    /** The view of each answer on screen, so a streaming answer redraws only itself. */
    private final Map<Answer, AnswerView> answerViews = new HashMap<>();
    private final Set<Answer> dirty = new HashSet<>();
    private boolean renderPending;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        store = ChatStore.get(this);
        if (store.config() == null) {
            // The process was restarted without the host's ColorflyChat.init, or the host never called it.
            Toast.makeText(this, R.string.colorfly_chat_not_set_up, Toast.LENGTH_LONG).show();
            finish();
            return;
        }

        setContentView(R.layout.colorfly_chat_activity);
        setSupportActionBar(findViewById(R.id.colorfly_chat_toolbar));
        if (getSupportActionBar() != null) {
            getSupportActionBar().setDisplayHomeAsUpEnabled(true);
            getSupportActionBar().setTitle(store.config().title);
            getSupportActionBar().setSubtitle(store.config().subtitle);
        }
        // Android 15+ draws the app behind the status bar, the gesture bar and the keyboard: keep clear of them.
        WindowCompat.setDecorFitsSystemWindows(getWindow(), false);
        ViewCompat.setOnApplyWindowInsetsListener(findViewById(R.id.colorfly_chat_root), (root, insets) -> {
            Insets bars = insets.getInsets(WindowInsetsCompat.Type.systemBars() | WindowInsetsCompat.Type.displayCutout());
            Insets keyboard = insets.getInsets(WindowInsetsCompat.Type.ime());
            root.setPadding(bars.left, bars.top, bars.right, Math.max(bars.bottom, keyboard.bottom));
            return WindowInsetsCompat.CONSUMED;
        });

        views = new BlockViews(this, this);
        messagesScroll = findViewById(R.id.colorfly_chat_scroll);
        messagesView = findViewById(R.id.colorfly_chat_messages);
        input = findViewById(R.id.colorfly_chat_input);
        send = findViewById(R.id.colorfly_chat_send);
        send.setOnClickListener(v -> sendOrStop());
        input.addTextChangedListener(new android.text.TextWatcher() {
            @Override
            public void beforeTextChanged(CharSequence s, int start, int count, int after) {
            }

            @Override
            public void onTextChanged(CharSequence s, int start, int before, int count) {
            }

            @Override
            public void afterTextChanged(android.text.Editable s) {
                updateComposer();
            }
        });

        store.setListener(this);
        renderAll();
    }

    @Override
    protected void onDestroy() {
        super.onDestroy();
        if (store != null) {
            store.setListener(null);
        }
    }

    @Override
    public boolean onCreateOptionsMenu(Menu menu) {
        getMenuInflater().inflate(R.menu.colorfly_chat, menu);
        return true;
    }

    @Override
    public boolean onOptionsItemSelected(MenuItem item) {
        int id = item.getItemId();
        if (id == android.R.id.home) {
            finish();
            return true;
        }
        if (id == R.id.colorfly_chat_new) {
            store.newChat();
            return true;
        }
        return super.onOptionsItemSelected(item);
    }

    // --- conversation ---

    private void renderAll() {
        messagesView.removeAllViews();
        answerViews.clear();
        dirty.clear();
        if (store.messages.isEmpty()) {
            messagesView.addView(emptyState(), views.matchWrap());
        }
        for (ChatStore.Message message : store.messages) {
            addMessageView(message);
        }
        updateComposer();
        scrollToBottom();
    }

    /** A short welcome and example questions; a tap asks one. */
    private View emptyState() {
        ColorflyChat.Config config = store.config();
        LinearLayout column = views.vertical();
        column.setPadding(views.dp(8), views.dp(32), views.dp(8), views.dp(16));

        android.widget.ImageView icon = views.icon(R.drawable.colorfly_ic_chat, 26, R.color.colorfly_chat_accent);
        icon.setScaleType(android.widget.ImageView.ScaleType.CENTER);
        icon.setBackground(views.round(R.color.colorfly_chat_accent_soft, 0, 28));
        LinearLayout.LayoutParams iconParams = new LinearLayout.LayoutParams(views.dp(56), views.dp(56));
        iconParams.bottomMargin = views.dp(16);
        column.addView(icon, iconParams);

        TextView heading = views.text(config.emptyTitle, 20, R.color.colorfly_chat_text);
        heading.setTypeface(android.graphics.Typeface.create("sans-serif-medium", android.graphics.Typeface.NORMAL));
        column.addView(heading);
        TextView hint = views.text(config.emptyHint, 14, R.color.colorfly_chat_muted);
        hint.setLineSpacing(0, 1.2f);
        hint.setPadding(0, views.dp(6), 0, views.dp(20));
        column.addView(hint);

        for (String question : config.suggestions) {
            LinearLayout row = views.horizontal();
            row.setGravity(Gravity.CENTER_VERTICAL);
            row.setBackground(views.ripple(views.round(R.color.colorfly_chat_bg, R.color.colorfly_chat_border, 12)));
            views.padding(row, 14, 12);
            row.setClickable(true);
            row.setFocusable(true);
            row.addView(views.text(question, 14, R.color.colorfly_chat_text), views.weighted());
            android.widget.ImageView arrow = views.icon(R.drawable.colorfly_ic_arrow, 16, R.color.colorfly_chat_muted);
            LinearLayout.LayoutParams arrowParams = new LinearLayout.LayoutParams(views.dp(16), views.dp(16));
            arrowParams.leftMargin = views.dp(8);
            row.addView(arrow, arrowParams);
            row.setOnClickListener(v -> store.ask(question, null, null));
            LinearLayout.LayoutParams params = views.matchWrap();
            params.bottomMargin = views.dp(8);
            column.addView(row, params);
        }
        return column;
    }

    private void addMessageView(ChatStore.Message message) {
        if (message.answer == null) {
            LinearLayout column = views.vertical();
            column.setGravity(Gravity.END);
            TextView bubble = views.text(message.userText, 15, R.color.colorfly_chat_on_accent);
            bubble.setLineSpacing(0, 1.2f);
            bubble.setTextIsSelectable(true);
            android.graphics.drawable.GradientDrawable shape = views.round(R.color.colorfly_chat_accent, 0, 18);
            float r = views.dp(18);
            float tail = views.dp(4);
            shape.setCornerRadii(new float[] {r, r, r, r, tail, tail, r, r}); // the corner near the sender is tighter
            bubble.setBackground(shape);
            bubble.setPadding(views.dp(14), views.dp(9), views.dp(14), views.dp(9));
            bubble.setMaxWidth((int) (getResources().getDisplayMetrics().widthPixels * 0.78));
            column.addView(bubble, views.wrap());
            TextView time = views.text(message.time, 11, R.color.colorfly_chat_muted);
            time.setPadding(0, views.dp(4), views.dp(2), 0);
            column.addView(time, views.wrap());
            LinearLayout.LayoutParams params = views.matchWrap();
            params.topMargin = views.dp(4);
            params.bottomMargin = views.dp(14);
            messagesView.addView(column, params);
            return;
        }
        AnswerView answerView = new AnswerView(views);
        LinearLayout.LayoutParams params = views.matchWrap();
        params.bottomMargin = views.dp(18);
        messagesView.addView(answerView, params);
        answerViews.put(message.answer, answerView);
        answerView.bind(message.answer, message.time, store.decisions, store.ratings);
    }

    /** answer is null when the whole conversation changed (a new chat). */
    @Override
    public void changed(Answer answer) {
        if (answer == null || !answerViews.containsKey(answer)) {
            renderAll();
            return;
        }
        // Text streams in many small pieces: redraw at most every 50 ms.
        dirty.add(answer);
        updateComposer();
        if (!renderPending) {
            renderPending = true;
            messagesView.postDelayed(this::renderDirty, 50);
        }
    }

    private void renderDirty() {
        renderPending = false;
        boolean atBottom = isNearBottom();
        for (Answer answer : dirty) {
            AnswerView view = answerViews.get(answer);
            if (view != null) {
                view.bind(answer, timeOf(answer), store.decisions, store.ratings);
            }
        }
        dirty.clear();
        if (atBottom) {
            scrollToBottom();
        }
    }

    private void sendOrStop() {
        if (store.running != null) {
            store.stop();
            return;
        }
        String text = input.getText().toString().trim();
        if (!text.isEmpty() && store.ask(text, null, null)) {
            input.setText("");
        }
    }

    /** Send is grey until there is text; while an answer streams it becomes Stop. */
    private void updateComposer() {
        boolean running = store.running != null;
        boolean ready = running || input.getText().toString().trim().length() > 0;
        send.setImageResource(running ? R.drawable.colorfly_ic_chat_stop : R.drawable.colorfly_ic_chat_send);
        send.setContentDescription(getString(running ? R.string.colorfly_chat_stop : R.string.colorfly_chat_send));
        send.setBackground(views.round(ready ? R.color.colorfly_chat_accent : R.color.colorfly_chat_disabled, 0, 22));
        send.setEnabled(ready);
    }

    private String timeOf(Answer answer) {
        for (ChatStore.Message message : store.messages) {
            if (message.answer == answer) {
                return message.time;
            }
        }
        return null;
    }

    private boolean isNearBottom() {
        View content = messagesScroll.getChildAt(0);
        return content == null || content.getBottom() - (messagesScroll.getHeight() + messagesScroll.getScrollY()) < views.dp(120);
    }

    private void scrollToBottom() {
        messagesScroll.post(() -> messagesScroll.fullScroll(View.FOCUS_DOWN));
    }

    // --- actions of the answer blocks ---

    @Override
    public void choose(Block.Clarification clarification, Block.Option option) {
        store.ask(option.label(), clarification, option);
    }

    @Override
    public void decide(Block.Confirmation confirmation, boolean approve) {
        AgentClient client = store.client();
        store.background(() -> {
            String result;
            try {
                result = client.decide(confirmation.confirmationId(), approve);
            } catch (AgentException e) {
                result = e.status() == 404 ? getString(R.string.colorfly_chat_confirmation_gone) : e.getMessage();
            }
            String shown = result;
            store.onMain(() -> {
                store.decisions.put(confirmation.confirmationId(), shown);
                renderAll();
            });
        });
    }

    @Override
    public void download(Block.File file) {
        Toast.makeText(this, getString(R.string.colorfly_chat_downloading, file.fileName()), Toast.LENGTH_SHORT).show();
        AgentClient client = store.client();
        File folder = new File(getCacheDir(), "colorfly-chat-files");
        store.background(() -> {
            try {
                if (!folder.isDirectory() && !folder.mkdirs()) {
                    throw new AgentException(0, "DISK", getString(R.string.colorfly_chat_download_failed));
                }
                File target = new File(folder, safeName(file.fileName()));
                client.download(file.fileId(), target);
                store.onMain(() -> open(target));
            } catch (AgentException e) {
                store.onMain(() -> Toast.makeText(this, e.getMessage(), Toast.LENGTH_LONG).show());
            }
        });
    }

    private void open(File target) {
        Uri uri = FileProvider.getUriForFile(this, getPackageName() + ".colorflychat.files", target);
        String extension = MimeTypeMap.getFileExtensionFromUrl(target.getName()).toLowerCase(Locale.ROOT);
        String type = MimeTypeMap.getSingleton().getMimeTypeFromExtension(extension);
        Intent view = new Intent(Intent.ACTION_VIEW)
                .setDataAndType(uri, type == null ? "application/octet-stream" : type)
                .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
        try {
            startActivity(Intent.createChooser(view, target.getName()));
        } catch (ActivityNotFoundException e) {
            Toast.makeText(this, getString(R.string.colorfly_chat_no_app, target.getName()), Toast.LENGTH_LONG).show();
        }
    }

    /** A file name without folders or odd characters. */
    private static String safeName(String name) {
        String cleaned = name.replaceAll("[^A-Za-z0-9._ -]", "_").trim();
        return cleaned.isEmpty() || cleaned.startsWith(".") ? "file" + cleaned : cleaned;
    }

    @Override
    public void retry(Answer answer) {
        store.retry(answer);
    }

    @Override
    public void copy(Answer answer) {
        android.content.ClipboardManager clipboard = (android.content.ClipboardManager) getSystemService(CLIPBOARD_SERVICE);
        clipboard.setPrimaryClip(android.content.ClipData.newPlainText(store.config().title, answer.plainText()));
        if (android.os.Build.VERSION.SDK_INT < 33) { // newer Android shows its own confirmation
            Toast.makeText(this, R.string.colorfly_chat_copied, Toast.LENGTH_SHORT).show();
        }
    }

    @Override
    public void rate(String runId, String rating) {
        store.ratings.put(runId, rating);
        renderAll();
        AgentClient client = store.client();
        store.background(() -> {
            try {
                client.feedback(runId, rating);
            } catch (AgentException e) {
                store.onMain(() -> {
                    store.ratings.remove(runId);
                    Toast.makeText(this, e.getMessage(), Toast.LENGTH_LONG).show();
                    renderAll();
                });
            }
        });
    }
}
