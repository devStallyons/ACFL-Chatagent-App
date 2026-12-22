package com.colorfly.chat;

import android.content.Context;
import android.media.MediaRecorder;
import android.os.Build;
import android.os.SystemClock;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.IOException;
import java.io.InputStream;

/**
 * Records one spoken question as an m4a clip (AAC, mono, 16 kHz), a format the agent's speech service reads. The clip
 * lives in the app's cache only until it is read back, and is deleted then (or on cancel).
 */
final class VoiceRecorder {

    /** The agent takes clips of at most 30 s; stopping a little earlier leaves room for the recorder's own timing. */
    static final long MAX_MS = 29_000;
    /** The agent refuses clips shorter than 0.3 s; anything this short was a mis-tap. */
    static final long MIN_MS = 600;
    static final String FILE_NAME = "question.m4a";
    static final String CONTENT_TYPE = "audio/mp4";

    /** Why a recording gave no clip. */
    static final class NoClip extends Exception {
        final boolean tooShort;

        NoClip(boolean tooShort, Throwable cause) {
            super(cause);
            this.tooShort = tooShort;
        }
    }

    private final Context context;
    private final File file;
    private MediaRecorder recorder;
    private long startedAt;

    VoiceRecorder(Context context) {
        this.context = context.getApplicationContext();
        File folder = new File(context.getCacheDir(), "colorfly-chat-voice");
        //noinspection ResultOfMethodCallIgnored
        folder.mkdirs();
        file = new File(folder, FILE_NAME);
    }

    /** Starts recording. Throws when the microphone cannot be opened (for example, another app is using it). */
    void start() throws IOException {
        //noinspection ResultOfMethodCallIgnored
        file.delete();
        MediaRecorder created = Build.VERSION.SDK_INT >= 31 ? new MediaRecorder(context) : new MediaRecorder();
        try {
            created.setAudioSource(MediaRecorder.AudioSource.VOICE_RECOGNITION);
            created.setOutputFormat(MediaRecorder.OutputFormat.MPEG_4);
            created.setAudioEncoder(MediaRecorder.AudioEncoder.AAC);
            created.setAudioChannels(1);
            created.setAudioSamplingRate(16_000);
            created.setAudioEncodingBitRate(32_000); // about 120 KB for 30 s; the agent takes up to 2 MB
            created.setOutputFile(file.getAbsolutePath());
            created.prepare();
            created.start();
        } catch (IOException | RuntimeException e) {
            created.release();
            //noinspection ResultOfMethodCallIgnored
            file.delete();
            throw e instanceof IOException io ? io : new IOException(e);
        }
        recorder = created;
        startedAt = SystemClock.elapsedRealtime();
    }

    boolean recording() {
        return recorder != null;
    }

    /** Milliseconds since the recording started. */
    long elapsed() {
        return recorder == null ? 0 : SystemClock.elapsedRealtime() - startedAt;
    }

    /** Stops the recording and gives the clip's bytes. The file is deleted. */
    byte[] stop() throws NoClip {
        MediaRecorder current = recorder;
        long length = elapsed();
        recorder = null;
        if (current == null) {
            throw new NoClip(true, null);
        }
        try {
            current.stop(); // throws when nothing was recorded yet
        } catch (RuntimeException e) {
            current.release();
            //noinspection ResultOfMethodCallIgnored
            file.delete();
            throw new NoClip(true, e);
        }
        current.release();
        try {
            if (length < MIN_MS) {
                throw new NoClip(true, null);
            }
            return read(file);
        } catch (IOException e) {
            throw new NoClip(false, e);
        } finally {
            //noinspection ResultOfMethodCallIgnored
            file.delete();
        }
    }

    /** Stops the recording and throws the clip away. */
    void cancel() {
        MediaRecorder current = recorder;
        recorder = null;
        if (current != null) {
            try {
                current.stop();
            } catch (RuntimeException ignored) {
                // nothing was recorded
            }
            current.release();
        }
        //noinspection ResultOfMethodCallIgnored
        file.delete();
    }

    private static byte[] read(File source) throws IOException {
        ByteArrayOutputStream bytes = new ByteArrayOutputStream((int) Math.max(0, source.length()));
        try (InputStream in = new FileInputStream(source)) {
            byte[] buffer = new byte[8192];
            int n;
            while ((n = in.read(buffer)) >= 0) {
                bytes.write(buffer, 0, n);
            }
        }
        return bytes.toByteArray();
    }
}
