package com.colorfly.chat;

import android.Manifest;
import android.content.ActivityNotFoundException;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.graphics.PorterDuff;
import android.graphics.drawable.Drawable;
import android.net.Uri;
import android.os.Bundle;
import android.view.Gravity;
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
import com.colorfly.chat.core.Transcript;
import com.colorfly.chat.net.AgentClient;
import com.colorfly.chat.net.AgentException;
import java.io.File;
import java.util.Arrays;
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
    private ImageButton mic;
    private Drawable micBackground;
    private TextView note;
    private ImageButton latest;
    /** Messages already on screen once; newer ones fade in. */
    private int shown;

    private static final int MIC_REQUEST = 7301;
    private VoiceRecorder recorder;
    private boolean transcribing;
    /** Set while the input holds a transcript, so the question is sent as a spoken one. */
    private String draftTranscriptionId;
    private final Runnable listeningTick = this::listeningTick;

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
        // Android 15+ draws the app behind the status bar, the gesture bar and the keyboard: keep clear of them.
        WindowCompat.setDecorFitsSystemWindows(getWindow(), false);
        // Dark status and gesture bar icons on the light page; light ones in dark mode.
        boolean night = (getResources().getConfiguration().uiMode & android.content.res.Configuration.UI_MODE_NIGHT_MASK)
                == android.content.res.Configuration.UI_MODE_NIGHT_YES;
        androidx.core.view.WindowInsetsControllerCompat systemBars = WindowCompat.getInsetsController(getWindow(), getWindow().getDecorView());
        systemBars.setAppearanceLightStatusBars(!night);
        systemBars.setAppearanceLightNavigationBars(!night);
        ViewCompat.setOnApplyWindowInsetsListener(findViewById(R.id.colorfly_chat_root), (root, insets) -> {
            Insets bars = insets.getInsets(WindowInsetsCompat.Type.systemBars() | WindowInsetsCompat.Type.displayCutout());
            Insets keyboard = insets.getInsets(WindowInsetsCompat.Type.ime());
            root.setPadding(bars.left, bars.top, bars.right, Math.max(bars.bottom, keyboard.bottom));
            return WindowInsetsCompat.CONSUMED;
        });

        views = new BlockViews(this, this);
        header();
        messagesScroll = findViewById(R.id.colorfly_chat_scroll);
        messagesView = findViewById(R.id.colorfly_chat_messages);
        input = findViewById(R.id.colorfly_chat_input);
        send = findViewById(R.id.colorfly_chat_send);
        send.setOnClickListener(v -> sendOrStop());
        findViewById(R.id.colorfly_chat_composer).setBackground(views.round(R.color.colorfly_chat_bg, R.color.colorfly_chat_border, 26));
        note = findViewById(R.id.colorfly_chat_note);
        mic = findViewById(R.id.colorfly_chat_mic);
        micBackground = mic.getBackground();
        mic.setVisibility(store.config().voice && microphoneDeclared() ? View.VISIBLE : View.GONE);
        mic.setOnClickListener(v -> micTapped());
        input.addTextChangedListener(new android.text.TextWatcher() {
            @Override
            public void beforeTextChanged(CharSequence s, int start, int count, int after) {
            }

            @Override
            public void onTextChanged(CharSequence s, int start, int before, int count) {
            }

            @Override
            public void afterTextChanged(android.text.Editable s) {
                if (s.toString().trim().isEmpty()) {
                    draftTranscriptionId = null; // the transcript was deleted: what follows is typed
                }
                updateComposer();
            }
        });

        latest = findViewById(R.id.colorfly_chat_latest);
        latest.setBackground(views.ripple(views.round(R.color.colorfly_chat_bg, R.color.colorfly_chat_border, 18)));
        latest.setOnClickListener(v -> messagesScroll.post(() -> messagesScroll.smoothScrollTo(0, messagesView.getHeight())));
        messagesScroll.setOnScrollChangeListener((v, x, y, oldX, oldY) -> updateLatest());

        store.setListener(this);
        shown = store.messages.size(); // reopening the chat: what was there does not fade in again
        renderAll();
    }

    @Override
    protected void onStop() {
        super.onStop();
        // Never record in the background: leaving the chat throws the clip away.
        if (recorder != null && recorder.recording()) {
            recorder.cancel();
            hideNote();
            updateMic();
        }
    }

    @Override
    protected void onDestroy() {
        super.onDestroy();
        if (recorder != null) {
            recorder.cancel();
        }
        if (note != null) {
            note.removeCallbacks(listeningTick);
        }
        if (store != null) {
            store.setListener(null);
        }
    }

    /** Back, the assistant's mark, the title with the host's subtitle (e.g. who is signed in), and New chat. */
    private void header() {
        ColorflyChat.Config config = store.config();
        ImageButton close = findViewById(R.id.colorfly_chat_close);
        close.setImageTintList(android.content.res.ColorStateList.valueOf(views.color(R.color.colorfly_chat_text)));
        close.setOnClickListener(v -> finish());
        android.widget.ImageView mark = findViewById(R.id.colorfly_chat_mark);
        mark.setBackground(views.round(R.color.colorfly_chat_accent, 0, 10));
        mark.setImageTintList(android.content.res.ColorStateList.valueOf(views.color(R.color.colorfly_chat_on_accent)));
        ((TextView) findViewById(R.id.colorfly_chat_title)).setText(config.title);
        TextView subtitle = findViewById(R.id.colorfly_chat_subtitle);
        subtitle.setText(config.subtitle);
        subtitle.setVisibility(config.subtitle == null || config.subtitle.isEmpty() ? View.GONE : View.VISIBLE);
        ImageButton newChat = findViewById(R.id.colorfly_chat_new);
        newChat.setImageTintList(android.content.res.ColorStateList.valueOf(views.color(R.color.colorfly_chat_muted)));
        newChat.setOnClickListener(v -> store.newChat());
    }

    // --- conversation ---

    private void renderAll() {
        messagesView.removeAllViews();
        answerViews.clear();
        dirty.clear();
        if (store.messages.isEmpty()) {
            messagesView.addView(emptyState(), views.matchWrap());
        }
        for (int i = 0; i < store.messages.size(); i++) {
            View view = addMessageView(store.messages.get(i));
            if (i >= shown) {
                fadeIn(view);
            }
        }
        shown = store.messages.size();
        updateComposer();
        scrollToBottom();
    }

    private void fadeIn(View view) {
        view.setAlpha(0f);
        view.setTranslationY(views.dp(8));
        view.animate().alpha(1f).translationY(0f).setDuration(180).start();
    }

    /** The jump-to-latest button, while the latest message is out of sight. */
    private void updateLatest() {
        View content = messagesScroll.getChildAt(0);
        boolean scrollable = content != null && content.getHeight() > messagesScroll.getHeight();
        latest.setVisibility(scrollable && !isNearBottom() ? View.VISIBLE : View.GONE);
    }

    /** A short welcome and example questions as cards; a tap asks one. */
    private View emptyState() {
        ColorflyChat.Config config = store.config();
        LinearLayout column = views.vertical();
        column.setPadding(views.dp(6), views.dp(28), views.dp(6), views.dp(16));

        android.widget.ImageView mark = views.icon(R.drawable.colorfly_ic_assistant, 28, R.color.colorfly_chat_on_accent);
        mark.setScaleType(android.widget.ImageView.ScaleType.FIT_CENTER);
        mark.setPadding(views.dp(13), views.dp(13), views.dp(13), views.dp(13));
        mark.setBackground(views.round(R.color.colorfly_chat_accent, 0, 16));
        LinearLayout.LayoutParams markParams = new LinearLayout.LayoutParams(views.dp(56), views.dp(56));
        markParams.bottomMargin = views.dp(20);
        column.addView(mark, markParams);

        TextView heading = views.text(config.emptyTitle, 24, R.color.colorfly_chat_text);
        heading.setTypeface(android.graphics.Typeface.create("sans-serif-medium", android.graphics.Typeface.NORMAL));
        heading.setLetterSpacing(-0.01f);
        column.addView(heading);
        TextView hint = views.text(config.emptyHint, 15, R.color.colorfly_chat_muted);
        hint.setLineSpacing(0, 1.25f);
        hint.setPadding(0, views.dp(8), 0, views.dp(28));
        column.addView(hint);

        if (!config.suggestions.isEmpty()) {
            column.addView(views.label(getString(R.string.colorfly_chat_try_asking)));
        }
        int[] icons = {R.drawable.colorfly_ic_trend, R.drawable.colorfly_ic_rank, R.drawable.colorfly_ic_compare, R.drawable.colorfly_ic_warning};
        for (int i = 0; i < config.suggestions.size(); i++) {
            String question = config.suggestions.get(i);
            LinearLayout row = views.horizontal();
            row.setGravity(Gravity.CENTER_VERTICAL);
            row.setBackground(views.ripple(views.round(R.color.colorfly_chat_bg, R.color.colorfly_chat_border, 14)));
            row.setPadding(views.dp(12), views.dp(12), views.dp(14), views.dp(12));
            row.setClickable(true);
            row.setFocusable(true);

            android.widget.ImageView icon = views.icon(icons[i % icons.length], 18, R.color.colorfly_chat_accent);
            icon.setScaleType(android.widget.ImageView.ScaleType.FIT_CENTER);
            icon.setPadding(views.dp(8), views.dp(8), views.dp(8), views.dp(8));
            icon.setBackground(views.round(R.color.colorfly_chat_accent_soft, 0, 10));
            LinearLayout.LayoutParams iconParams = new LinearLayout.LayoutParams(views.dp(34), views.dp(34));
            iconParams.rightMargin = views.dp(12);
            row.addView(icon, iconParams);

            TextView text = views.text(question, 14, R.color.colorfly_chat_text);
            text.setLineSpacing(0, 1.15f);
            row.addView(text, views.weighted());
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

    private View addMessageView(ChatStore.Message message) {
        if (message.answer == null) {
            LinearLayout column = views.vertical();
            column.setGravity(Gravity.END);
            TextView bubble = views.text(message.userText, 15, R.color.colorfly_chat_on_accent);
            bubble.setLineSpacing(0, 1.2f);
            views.selectable(bubble);
            android.graphics.drawable.GradientDrawable shape = views.round(R.color.colorfly_chat_accent, 0, 20);
            float r = views.dp(20);
            float tail = views.dp(6);
            shape.setCornerRadii(new float[] {r, r, r, r, tail, tail, r, r}); // the corner near the sender is tighter
            bubble.setBackground(shape);
            bubble.setPadding(views.dp(16), views.dp(10), views.dp(16), views.dp(10));
            bubble.setMaxWidth((int) (getResources().getDisplayMetrics().widthPixels * 0.8));
            column.addView(bubble, views.wrap());
            TextView time = views.text(message.time, 11, R.color.colorfly_chat_muted);
            time.setPadding(0, views.dp(4), views.dp(2), 0);
            column.addView(time, views.wrap());
            LinearLayout.LayoutParams params = views.matchWrap();
            params.topMargin = views.dp(2);
            params.bottomMargin = views.dp(12);
            messagesView.addView(column, params);
            return column;
        }
        AnswerView answerView = new AnswerView(views);
        LinearLayout.LayoutParams params = views.matchWrap();
        params.bottomMargin = views.dp(16);
        messagesView.addView(answerView, params);
        answerViews.put(message.answer, answerView);
        answerView.bind(message.answer, message.time, store.decisions, store.ratings);
        return answerView;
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
        if (!text.isEmpty() && store.ask(text, null, null, draftTranscriptionId)) {
            input.setText("");
            draftTranscriptionId = null;
            hideNote();
        }
    }

    // --- voice ---

    /** False when the host app removed RECORD_AUDIO from its manifest: it does not want voice. */
    private boolean microphoneDeclared() {
        try {
            String[] requested = getPackageManager().getPackageInfo(getPackageName(), PackageManager.GET_PERMISSIONS).requestedPermissions;
            return requested != null && Arrays.asList(requested).contains(Manifest.permission.RECORD_AUDIO);
        } catch (PackageManager.NameNotFoundException e) {
            return false;
        }
    }

    /** Starts a recording, or finishes the one that runs. */
    private void micTapped() {
        if (recorder != null && recorder.recording()) {
            stopVoice();
            return;
        }
        if (transcribing) {
            return;
        }
        if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[] {Manifest.permission.RECORD_AUDIO}, MIC_REQUEST);
            return;
        }
        startVoice();
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != MIC_REQUEST) {
            return;
        }
        if (grantResults.length > 0 && grantResults[0] == PackageManager.PERMISSION_GRANTED) {
            startVoice();
        } else if (!shouldShowRequestPermissionRationale(Manifest.permission.RECORD_AUDIO)) {
            showNote(getString(R.string.colorfly_chat_mic_settings), true); // denied for good: only Settings can allow it
        } else {
            showNote(getString(R.string.colorfly_chat_mic_denied), true);
        }
    }

    private void startVoice() {
        if (recorder == null) {
            recorder = new VoiceRecorder(this);
        }
        try {
            recorder.start();
        } catch (java.io.IOException e) {
            showNote(getString(R.string.colorfly_chat_mic_busy), true);
            return;
        }
        updateMic();
        listeningTick();
    }

    /** Shows the time spoken; stops at the agent's limit. */
    private void listeningTick() {
        if (recorder == null || !recorder.recording()) {
            return;
        }
        long elapsed = recorder.elapsed();
        if (elapsed >= VoiceRecorder.MAX_MS) {
            stopVoice();
            return;
        }
        long seconds = elapsed / 1000;
        showNote(getString(R.string.colorfly_chat_listening, String.format(Locale.ROOT, "%d:%02d", seconds / 60, seconds % 60)), false);
        note.postDelayed(listeningTick, 250);
    }

    /** Ends the recording and sends the clip for text. The text goes into the input box; nothing is sent. */
    private void stopVoice() {
        note.removeCallbacks(listeningTick);
        byte[] clip;
        try {
            clip = recorder.stop();
        } catch (VoiceRecorder.NoClip e) {
            showNote(getString(e.tooShort ? R.string.colorfly_chat_too_short : R.string.colorfly_chat_voice_failed), true);
            updateMic();
            return;
        }
        transcribing = true;
        showNote(getString(R.string.colorfly_chat_transcribing), false);
        updateMic();

        String thread = store.messages.isEmpty() ? null : store.threadId;
        AgentClient client = store.client();
        store.background(() -> {
            try {
                Transcript transcript = client.transcribe(clip, VoiceRecorder.FILE_NAME, VoiceRecorder.CONTENT_TYPE, thread);
                store.onMain(() -> transcribed(transcript));
            } catch (AgentException e) {
                store.onMain(() -> transcriptionFailed(e));
            }
        });
    }

    private void transcribed(Transcript transcript) {
        if (isDestroyed()) {
            return;
        }
        transcribing = false;
        updateMic();
        if (!transcript.heard()) {
            showNote(transcript.message() != null ? transcript.message() : getString(R.string.colorfly_chat_nothing_heard), false);
            return;
        }
        String typed = input.getText().toString().trim();
        String text = typed.isEmpty() ? transcript.text() : typed + " " + transcript.text();
        input.setText(text);
        input.setSelection(input.length());
        input.requestFocus();
        draftTranscriptionId = transcript.transcriptionId();
        if (transcript.lowConfidence()) {
            showNote(getString(R.string.colorfly_chat_low_confidence), false);
        } else {
            hideNote();
        }
    }

    private void transcriptionFailed(AgentException e) {
        if (isDestroyed()) {
            return;
        }
        transcribing = false;
        updateMic();
        String message = e.getMessage();
        showNote(message == null || message.isEmpty() ? getString(R.string.colorfly_chat_voice_failed) : message, true);
    }

    /** The microphone while idle; a square to finish while recording; faded while the text is being written. */
    private void updateMic() {
        boolean recording = recorder != null && recorder.recording();
        if (recording) {
            mic.setImageResource(R.drawable.colorfly_ic_chat_stop);
            mic.setColorFilter(getColor(R.color.colorfly_chat_accent), PorterDuff.Mode.SRC_IN);
            mic.setBackground(views.round(R.color.colorfly_chat_accent_soft, 0, 22));
            mic.setContentDescription(getString(R.string.colorfly_chat_mic_stop));
        } else {
            mic.setImageResource(R.drawable.colorfly_ic_mic);
            mic.clearColorFilter();
            mic.setBackground(micBackground);
            mic.setContentDescription(getString(R.string.colorfly_chat_mic));
        }
        mic.setEnabled(!transcribing);
        mic.setAlpha(transcribing ? 0.4f : 1f);
    }

    private void showNote(String text, boolean error) {
        note.setText(text);
        note.setTextColor(getColor(error ? R.color.colorfly_chat_error : R.color.colorfly_chat_muted));
        note.setVisibility(View.VISIBLE);
    }

    private void hideNote() {
        note.setText(null);
        note.setVisibility(View.GONE);
    }

    /** Send is grey until there is text; while an answer streams it becomes Stop. */
    private void updateComposer() {
        boolean running = store.running != null;
        boolean ready = running || input.getText().toString().trim().length() > 0;
        send.setImageResource(running ? R.drawable.colorfly_ic_chat_stop : R.drawable.colorfly_ic_chat_send);
        send.setContentDescription(getString(running ? R.string.colorfly_chat_stop : R.string.colorfly_chat_send));
        send.setBackground(views.round(ready ? R.color.colorfly_chat_accent : R.color.colorfly_chat_disabled, 0, 20));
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
        messagesScroll.post(() -> {
            // Scroll without moving focus: fullScroll would focus the last selectable text and jump the keyboard.
            messagesScroll.scrollTo(0, messagesView.getHeight());
            updateLatest();
        });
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
