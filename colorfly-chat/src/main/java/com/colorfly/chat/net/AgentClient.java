package com.colorfly.chat.net;

import com.colorfly.chat.ColorflyChat;
import com.colorfly.chat.core.Multipart;
import com.colorfly.chat.core.SseParser;
import com.colorfly.chat.core.Transcript;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.io.Reader;
import java.net.ConnectException;
import java.net.HttpURLConnection;
import java.net.SocketTimeoutException;
import java.net.URL;
import java.net.URLEncoder;
import java.net.UnknownHostException;
import java.nio.charset.StandardCharsets;
import java.security.cert.CertificateException;
import java.util.Map;
import java.util.UUID;
import java.util.function.Consumer;
import javax.net.ssl.SSLException;
import javax.net.ssl.SSLPeerUnverifiedException;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

/**
 * Calls of the host's backend, which forwards them to the Colorfly agent as the signed-in user. Every call carries the
 * host's auth headers; when the backend refuses them, the host may refresh them once. Every method blocks: call them
 * off the main thread.
 */
public final class AgentClient {

    /**
     * A question for the agent. clarificationId and optionId answer a question back; both may be null.
     * transcriptionId is set when the text came from a spoken question; null for typed text.
     */
    public record Question(String threadId, String runId, String text, String clarificationId, String optionId,
            String transcriptionId) {
    }

    /** The open stream of a run, so another thread can stop it. */
    public static final class RunHandle {
        private volatile HttpURLConnection connection;
        private volatile boolean stopped;

        public void stop() {
            stopped = true;
            HttpURLConnection open = connection;
            if (open != null) {
                open.disconnect();
            }
        }

        public boolean stopped() {
            return stopped;
        }
    }

    public static final String SIGNED_OUT = "You are signed out of the assistant. Sign in to the app again.";
    private static final String UNREACHABLE = "The assistant cannot be reached right now. Try again in a moment.";
    private static final int CONNECT_TIMEOUT_MS = 15_000;
    // The agent sends a heartbeat every 15 seconds on an open stream.
    private static final int STREAM_READ_TIMEOUT_MS = 90_000;
    private static final int READ_TIMEOUT_MS = 30_000;

    private final String baseUrl;
    private final ColorflyChat.Auth auth;

    public AgentClient(String baseUrl, ColorflyChat.Auth auth) {
        this.baseUrl = baseUrl;
        this.auth = auth;
    }

    public static String newId() {
        return UUID.randomUUID().toString();
    }

    /** True when the backend did not accept who the user is. */
    public static boolean unauthorized(AgentException e) {
        // 401 from any backend; the Colorfly dev relay answers a missing session with 400 RELAY_UNKNOWN_TENANT.
        return e.status() == 401 || "RELAY_NOT_SIGNED_IN".equals(e.code()) || "RELAY_UNKNOWN_TENANT".equals(e.code());
    }

    private interface Call<T> {
        T run() throws AgentException;
    }

    /** Runs a call; when the backend refuses the user, lets the host refresh its headers and tries once more. */
    private <T> T authorized(Call<T> call) throws AgentException {
        try {
            return call.run();
        } catch (AgentException e) {
            if (!unauthorized(e)) {
                throw e;
            }
        }
        auth.onUnauthorized();
        try {
            return call.run();
        } catch (AgentException e) {
            throw unauthorized(e) ? new AgentException(401, "UNAUTHORIZED", SIGNED_OUT) : e;
        }
    }

    /**
     * Asks a question and calls onEvent for every event of the answer, in order, on this thread. Returns when the
     * stream closes, which may be before RUN_FINISHED when the connection drops. Throws when the run is refused.
     */
    public void run(Question question, RunHandle handle, Consumer<JSONObject> onEvent) throws AgentException {
        JSONObject body = runBody(question);

        HttpURLConnection connection = authorized(() -> {
            HttpURLConnection open = open("POST", "/v1/agent/runs", STREAM_READ_TIMEOUT_MS);
            handle.connection = open;
            open.setRequestProperty("Accept", "text/event-stream");
            try {
                send(open, body);
                int status = open.getResponseCode();
                if (status < 200 || status >= 300) {
                    AgentException refused = problem(status, readAll(open.getErrorStream()));
                    open.disconnect();
                    throw refused;
                }
                return open;
            } catch (IOException e) {
                open.disconnect();
                throw handle.stopped() ? new AgentException(0, "STOPPED", "Stopped.") : unreachable(e);
            }
        });

        SseParser parser = new SseParser(data -> {
            try {
                onEvent.accept(new JSONObject(data));
            } catch (JSONException ignored) {
                // A frame that is not JSON is skipped; the rest of the answer still counts.
            }
        });
        try (Reader reader = new InputStreamReader(connection.getInputStream(), StandardCharsets.UTF_8)) {
            char[] buffer = new char[4096];
            int n;
            while ((n = reader.read(buffer)) >= 0) {
                parser.feed(new String(buffer, 0, n));
            }
            parser.finish();
        } catch (IOException e) {
            if (!handle.stopped()) {
                throw unreachable(e);
            }
        } finally {
            connection.disconnect();
        }
    }

    /** The AG-UI RunAgentInput of a question. */
    static JSONObject runBody(Question question) {
        try {
            JSONObject colorfly = new JSONObject();
            if (question.transcriptionId() != null) {
                // A spoken question: the agent links the run to the transcript in its audit trail (E12).
                colorfly.put("inputMode", "voice").put("transcriptionId", question.transcriptionId());
            } else {
                colorfly.put("inputMode", "text");
            }
            if (question.clarificationId() != null) {
                colorfly.put("clarification", new JSONObject()
                        .put("clarificationId", question.clarificationId())
                        .put("optionId", question.optionId() == null ? JSONObject.NULL : question.optionId()));
            }
            // Only the new message goes out: the agent keeps the history of the thread.
            return new JSONObject()
                    .put("threadId", question.threadId())
                    .put("runId", question.runId())
                    .put("state", new JSONObject())
                    .put("messages", new JSONArray().put(new JSONObject()
                            .put("id", "m-" + newId()).put("role", "user").put("content", question.text())))
                    .put("tools", new JSONArray())
                    .put("context", new JSONArray())
                    .put("forwardedProps", new JSONObject().put("colorfly", colorfly));
        } catch (JSONException e) {
            throw new IllegalStateException(e);
        }
    }

    /**
     * Turns a recorded question into text. Starts no run: the text is for the user to check and send. threadId may be
     * null before the first question.
     */
    public Transcript transcribe(byte[] audio, String fileName, String contentType, String threadId) throws AgentException {
        Multipart form = new Multipart().field("languageHint", "auto");
        if (threadId != null) {
            form.field("threadId", threadId);
        }
        byte[] body = form.file("audio", fileName, contentType, audio).finish();
        String answer = authorized(() -> {
            HttpURLConnection connection = open("POST", "/v1/voice/transcriptions", READ_TIMEOUT_MS);
            connection.setRequestProperty("Accept", "application/json");
            try {
                connection.setDoOutput(true);
                connection.setFixedLengthStreamingMode(body.length);
                connection.setRequestProperty("Content-Type", form.contentType());
                try (OutputStream out = connection.getOutputStream()) {
                    out.write(body);
                }
                int status = connection.getResponseCode();
                if (status < 200 || status >= 300) {
                    throw problem(status, readAll(connection.getErrorStream()));
                }
                return readAll(connection.getInputStream());
            } catch (IOException e) {
                throw unreachable(e);
            } finally {
                connection.disconnect();
            }
        });
        return Transcript.parse(object(answer));
    }

    /** Asks the agent to stop a run. Best effort: the run also stops when its connection closes. */
    public void cancel(String runId) {
        try {
            authorized(() -> call("POST", "/v1/agent/runs/" + encode(runId) + "/cancel", null));
        } catch (AgentException ignored) {
            // best effort
        }
    }

    public void feedback(String runId, String rating) throws AgentException {
        JSONObject body;
        try {
            body = new JSONObject().put("runId", runId).put("rating", rating);
        } catch (JSONException e) {
            throw new IllegalStateException(e);
        }
        authorized(() -> call("POST", "/v1/feedback", body));
    }

    /** Approves or rejects a proposed send. Returns the agent's text for the user. */
    public String decide(String confirmationId, boolean approve) throws AgentException {
        JSONObject body;
        try {
            body = new JSONObject().put("decision", approve ? "approve" : "reject");
        } catch (JSONException e) {
            throw new IllegalStateException(e);
        }
        JSONObject answer = object(authorized(() -> call("POST", "/v1/confirmations/" + encode(confirmationId), body)));
        String message = answer.optString("message", "");
        if (!message.isEmpty()) {
            return message;
        }
        return "rejected".equals(answer.optString("status")) ? "Rejected. Nothing was sent." : "Approved. The report is on its way.";
    }

    /** Downloads a file of an answer into target. */
    public void download(String fileId, File target) throws AgentException {
        authorized(() -> {
            HttpURLConnection connection = open("GET", "/v1/files/" + encode(fileId), READ_TIMEOUT_MS);
            connection.setRequestProperty("Accept", "*/*");
            try {
                int status = connection.getResponseCode();
                if (status < 200 || status >= 300) {
                    throw problem(status, readAll(connection.getErrorStream()));
                }
                try (InputStream in = connection.getInputStream(); OutputStream out = new FileOutputStream(target)) {
                    byte[] buffer = new byte[8192];
                    int n;
                    while ((n = in.read(buffer)) >= 0) {
                        out.write(buffer, 0, n);
                    }
                }
                return null;
            } catch (IOException e) {
                throw unreachable(e);
            } finally {
                connection.disconnect();
            }
        });
    }

    private String call(String method, String path, JSONObject body) throws AgentException {
        HttpURLConnection connection = open(method, path, READ_TIMEOUT_MS);
        connection.setRequestProperty("Accept", "application/json");
        try {
            if (body != null) {
                send(connection, body);
            } else if ("POST".equals(method)) {
                connection.setFixedLengthStreamingMode(0);
                connection.setDoOutput(true);
                connection.getOutputStream().close();
            }
            int status = connection.getResponseCode();
            if (status < 200 || status >= 300) {
                throw problem(status, readAll(connection.getErrorStream()));
            }
            return status == 204 ? "{}" : readAll(connection.getInputStream());
        } catch (IOException e) {
            throw unreachable(e);
        } finally {
            connection.disconnect();
        }
    }

    private HttpURLConnection open(String method, String path, int readTimeoutMs) throws AgentException {
        Map<String, String> headers;
        try {
            headers = auth.headers();
        } catch (Exception e) {
            String reason = e.getMessage() == null || e.getMessage().isEmpty() ? "" : " (" + e.getMessage() + ")";
            throw new AgentException(401, "AUTH", "The app could not sign you in to the assistant" + reason + ".");
        }
        try {
            HttpURLConnection connection = (HttpURLConnection) new URL(baseUrl + path).openConnection();
            connection.setRequestMethod(method);
            connection.setConnectTimeout(CONNECT_TIMEOUT_MS);
            connection.setReadTimeout(readTimeoutMs);
            connection.setUseCaches(false);
            connection.setInstanceFollowRedirects(false);
            connection.setRequestProperty("Cache-Control", "no-store");
            if (headers != null) {
                headers.forEach(connection::setRequestProperty);
            }
            return connection;
        } catch (IOException | IllegalArgumentException e) {
            throw new AgentException(0, "BAD_ADDRESS", "The assistant's server address is not valid: " + baseUrl);
        }
    }

    private static void send(HttpURLConnection connection, JSONObject body) throws IOException {
        byte[] bytes = body.toString().getBytes(StandardCharsets.UTF_8);
        connection.setDoOutput(true);
        connection.setFixedLengthStreamingMode(bytes.length);
        connection.setRequestProperty("Content-Type", "application/json; charset=utf-8");
        try (OutputStream out = connection.getOutputStream()) {
            out.write(bytes);
        }
    }

    private AgentException unreachable(IOException e) {
        if (e instanceof SSLPeerUnverifiedException || hasCause(e, CertificateException.class)) {
            return new AgentException(0, "TLS", "The server's certificate is not trusted, or does not name " + baseUrl + ".");
        }
        if (e instanceof SSLException || e instanceof UnknownHostException || e instanceof ConnectException) {
            return new AgentException(0, "UNREACHABLE", "Cannot reach the assistant at " + baseUrl + ". Check the connection and try again.");
        }
        if (e instanceof SocketTimeoutException) {
            return new AgentException(0, "TIMEOUT", "The assistant took too long to answer. Try again.");
        }
        return new AgentException(0, "UNREACHABLE", UNREACHABLE);
    }

    private static boolean hasCause(Throwable error, Class<? extends Throwable> type) {
        for (Throwable t = error; t != null; t = t.getCause()) {
            if (type.isInstance(t)) {
                return true;
            }
        }
        return false;
    }

    private static AgentException problem(int status, String body) {
        String code = "AGENT_ERROR";
        String message = null;
        try {
            JSONObject error = new JSONObject(body).optJSONObject("error");
            if (error != null) {
                code = error.optString("code", code);
                message = error.optString("message", null);
            }
        } catch (JSONException ignored) {
            // not a problem body
        }
        if (message == null || message.isEmpty()) {
            message = status >= 502 ? UNREACHABLE : "The assistant refused the question (" + status + ").";
        }
        return new AgentException(status, code, message);
    }

    private static JSONObject object(String body) throws AgentException {
        try {
            return new JSONObject(body);
        } catch (JSONException e) {
            throw new AgentException(0, "BAD_RESPONSE", "The server sent an answer the app cannot read.");
        }
    }

    private static String readAll(InputStream in) throws IOException {
        if (in == null) {
            return "";
        }
        try (InputStream stream = in) {
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            byte[] buffer = new byte[4096];
            int n;
            while ((n = stream.read(buffer)) >= 0) {
                out.write(buffer, 0, n);
            }
            return out.toString("UTF-8");
        }
    }

    private static String encode(String value) {
        try {
            return URLEncoder.encode(value, "UTF-8");
        } catch (java.io.UnsupportedEncodingException e) {
            throw new IllegalStateException(e);
        }
    }
}
