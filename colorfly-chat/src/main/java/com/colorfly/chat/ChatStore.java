package com.colorfly.chat;

import android.content.Context;
import android.os.Handler;
import android.os.Looper;
import com.colorfly.chat.core.Answer;
import com.colorfly.chat.core.Block;
import com.colorfly.chat.net.AgentClient;
import com.colorfly.chat.net.AgentException;
import java.text.SimpleDateFormat;
import java.util.ArrayList;
import java.util.Date;
import java.util.HashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/**
 * The widget's state for this app run: the host's config and the open conversation. It outlives the chat screen, so
 * closing and opening the widget keeps the conversation. Touch it on the main thread only.
 */
final class ChatStore {

    /** One message of the conversation: the user's text, or the agent's answer. */
    static final class Message {
        final String userText;
        final Answer answer;
        final String time;

        private Message(String userText, Answer answer, String time) {
            this.userText = userText;
            this.answer = answer;
            this.time = time;
        }
    }

    /** The chat screen, while it is open. Called on the main thread. */
    interface Listener {
        /** An answer changed or a message was added. */
        void changed(Answer answer);
    }

    private static ChatStore instance;

    private final ExecutorService io = Executors.newCachedThreadPool();
    private final Handler main = new Handler(Looper.getMainLooper());
    private ColorflyChat.Config config;
    private AgentClient client;
    private Listener listener;

    String threadId = AgentClient.newId();
    final List<Message> messages = new ArrayList<>();
    /** The run that is streaming now, or null. */
    AgentClient.RunHandle running;
    private String runningRunId;
    /** confirmationId to the agent's answer once Approve or Reject was pressed. */
    final Map<String, String> decisions = new HashMap<>();
    /** runId to "up" or "down". */
    final Map<String, String> ratings = new HashMap<>();

    private ChatStore() {
    }

    static synchronized ChatStore get(Context context) {
        if (instance == null) {
            instance = new ChatStore();
        }
        return instance;
    }

    /** The store, or null when the widget was never set up. */
    static synchronized ChatStore peek() {
        return instance;
    }

    void configure(ColorflyChat.Config value) {
        newChat();
        config = value;
        client = new AgentClient(value.baseUrl, value.auth);
    }

    /** Null until the host called {@link ColorflyChat#init}. */
    ColorflyChat.Config config() {
        return config;
    }

    AgentClient client() {
        return client;
    }

    void setListener(Listener value) {
        listener = value;
    }

    void background(Runnable work) {
        io.execute(work);
    }

    void onMain(Runnable work) {
        main.post(work);
    }

    /** Forgets the conversation; the agent starts a new thread with the next question. */
    void newChat() {
        if (running != null) {
            running.stop();
        }
        running = null;
        runningRunId = null;
        threadId = AgentClient.newId();
        messages.clear();
        decisions.clear();
        ratings.clear();
        if (listener != null) {
            listener.changed(null);
        }
    }

    /** The clarification of the last answer that waits for a typed reply, or null. */
    private Block.Clarification openClarification() {
        if (messages.isEmpty() || messages.get(messages.size() - 1).answer == null) {
            return null;
        }
        List<Block> blocks = messages.get(messages.size() - 1).answer.blocks();
        for (int i = blocks.size() - 1; i >= 0; i--) {
            if (blocks.get(i) instanceof Block.Clarification c) {
                return !c.answered() && c.allowFreeText() ? c : null;
            }
        }
        return null;
    }

    /**
     * Asks the agent. A reply to a question back carries its clarification and the chosen option (null for typed text).
     * Returns false while another answer is still streaming.
     */
    boolean ask(String text, Block.Clarification clarification, Block.Option option) {
        return ask(text, clarification, option, null);
    }

    /** As above; transcriptionId is set when the text came from a spoken question. */
    boolean ask(String text, Block.Clarification clarification, Block.Option option, String transcriptionId) {
        if (running != null || client == null) {
            return false;
        }
        Block.Clarification answering = clarification != null ? clarification : openClarification();
        if (answering != null) {
            answering.markAnswered();
        }

        String runId = AgentClient.newId();
        Answer answer = new Answer(runId);
        messages.add(new Message(text, null, clock()));
        messages.add(new Message(null, answer, clock()));
        AgentClient.RunHandle handle = new AgentClient.RunHandle();
        running = handle;
        runningRunId = runId;
        notifyChanged(answer);

        AgentClient.Question question = new AgentClient.Question(threadId, runId, text,
                answering == null ? null : answering.clarificationId(), option == null ? null : option.id(), transcriptionId);
        AgentClient agent = client;
        io.execute(() -> {
            try {
                agent.run(question, handle, event -> main.post(() -> {
                    if (answer.apply(event)) {
                        notifyChanged(answer);
                    }
                }));
                main.post(() -> finish(handle, answer, handle.stopped() ? "Stopped." : "The connection closed before the answer was complete."));
            } catch (AgentException e) {
                main.post(() -> {
                    if (handle.stopped()) {
                        finish(handle, answer, "Stopped.");
                        return;
                    }
                    answer.fail(e.getMessage());
                    finish(handle, answer, null);
                });
            }
        });
        return true;
    }

    /** Asks the question of a failed answer again. */
    boolean retry(Answer answer) {
        for (int i = 1; i < messages.size(); i++) {
            if (messages.get(i).answer == answer && messages.get(i - 1).userText != null) {
                return ask(messages.get(i - 1).userText, null, null);
            }
        }
        return false;
    }

    /** Stops the streaming answer. */
    void stop() {
        AgentClient.RunHandle handle = running;
        String runId = runningRunId;
        if (handle == null) {
            return;
        }
        handle.stop();
        AgentClient agent = client;
        io.execute(() -> agent.cancel(runId));
    }

    private void finish(AgentClient.RunHandle handle, Answer answer, String reason) {
        if (reason != null) {
            answer.end(reason); // nothing happens when RUN_FINISHED or RUN_ERROR came first
        }
        if (running == handle) {
            running = null;
            runningRunId = null;
        }
        notifyChanged(answer);
    }

    private void notifyChanged(Answer answer) {
        if (listener != null) {
            listener.changed(answer);
        }
    }

    private static String clock() {
        return new SimpleDateFormat("HH:mm", Locale.getDefault()).format(new Date());
    }
}
