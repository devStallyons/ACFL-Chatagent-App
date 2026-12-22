import { useEffect, useImperativeHandle, useLayoutEffect, useRef, useState, type FormEvent, type KeyboardEvent, type Ref } from "react";
import { transcribe } from "../lib/agent";
import { microphoneUnavailable, startRecording, type Recording } from "../lib/recorder";
import { RelayError } from "../lib/relay";
import { ArrowUpIcon, MicIcon, StopIcon } from "./Icons";

interface ComposerProps {
  value: string;
  busy: boolean;
  /** The thread of the open chat, sent with a voice clip; null before the first question. */
  threadId: string | null;
  onChange: (value: string) => void;
  /** A transcript to put in the box. It is never sent without the user. */
  onTranscript: (text: string) => void;
  onSend: (text: string) => void;
  onStop: () => void;
  ref?: Ref<ComposerHandle>;
}

type Voice = "idle" | "starting" | "recording" | "transcribing";

interface Note {
  text: string;
  kind: "info" | "error";
}

export interface ComposerHandle {
  focus: () => void;
}

const maxHeight = 200;
const maxLength = 2000;

export function Composer({ value, busy, threadId, onChange, onTranscript, onSend, onStop, ref }: ComposerProps) {
  const box = useRef<HTMLTextAreaElement>(null);
  const recording = useRef<Recording | null>(null);
  const mounted = useRef(true);
  const [voice, setVoice] = useState<Voice>("idle");
  const [note, setNote] = useState<Note | null>(null);
  const micUnavailable = microphoneUnavailable();
  const canSend = value.trim().length > 0 && !busy;
  const nearLimit = value.length > maxLength - 200;

  useImperativeHandle(ref, () => ({ focus: () => box.current?.focus() }), []);

  // Grows with the text up to a limit, then scrolls.
  useLayoutEffect(() => {
    const el = box.current;
    if (!el) {
      return;
    }
    el.style.height = "auto";
    el.style.height = `${Math.min(el.scrollHeight, maxHeight)}px`;
  }, [value]);

  // A recording left running when the page closes the chat.
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
      recording.current?.cancel();
      recording.current = null;
    };
  }, []);

  function submit(event?: FormEvent) {
    event?.preventDefault();
    if (canSend) {
      setNote(null);
      onSend(value.trim());
    }
  }

  async function startVoice() {
    setNote(null);
    setVoice("starting");
    try {
      const started = await startRecording(() => void stopVoice());
      if (!mounted.current) {
        started.cancel(); // the permission came after the chat was left
        return;
      }
      recording.current = started;
      setVoice("recording");
    } catch (error) {
      if (!mounted.current) {
        return;
      }
      setVoice("idle");
      setNote({ text: error instanceof Error ? error.message : "The microphone cannot be used.", kind: "error" });
    }
  }

  async function stopVoice() {
    const current = recording.current;
    if (!current) {
      return;
    }
    recording.current = null;
    setVoice("transcribing");
    try {
      const clip = await current.stop();
      const transcript = await transcribe(clip.audio, clip.fileName, threadId ?? undefined);
      if (transcript.text.trim().length === 0) {
        setNote({ text: transcript.message ?? "Nothing was heard. Try again, closer to the microphone.", kind: "info" });
      } else {
        onTranscript(transcript.text.trim());
        if (transcript.lowConfidence) {
          setNote({ text: "Check the text before sending: it may not be what you said.", kind: "info" });
        }
        box.current?.focus();
      }
    } catch (error) {
      setNote({ text: error instanceof RelayError ? error.message : "The question could not be turned into text. Try again or type it.", kind: "error" });
    } finally {
      setVoice("idle");
    }
  }

  function handleKeyDown(event: KeyboardEvent<HTMLTextAreaElement>) {
    if (event.key === "Enter" && !event.shiftKey && !event.nativeEvent.isComposing) {
      submit(event);
    }
  }

  return (
    <form className="composer" onSubmit={submit}>
      <div className="composer-box">
        <textarea
          ref={box}
          rows={1}
          value={value}
          placeholder="Ask about sales, dealers, products…"
          aria-label="Message"
          onChange={(e) => onChange(e.target.value)}
          onKeyDown={handleKeyDown}
          maxLength={maxLength}
          autoFocus
        />
        <div className="composer-side">
          {nearLimit && (
            <span className="composer-count">
              {value.length}/{maxLength}
            </span>
          )}
          {voice === "recording" && <span className="composer-voice">Listening…</span>}
          {voice === "transcribing" && <span className="composer-voice">Writing it down…</span>}
          {voice === "recording" ? (
            <button type="button" className="mic-button recording" onClick={() => void stopVoice()} aria-label="Stop voice input" title="Stop and write it down">
              <StopIcon />
            </button>
          ) : (
            <button
              type="button"
              className="mic-button"
              onClick={() => void startVoice()}
              disabled={micUnavailable !== null || voice !== "idle"}
              aria-label="Start voice input"
              title={micUnavailable ?? "Speak your question"}
            >
              <MicIcon />
            </button>
          )}
          {busy ? (
            <button type="button" className="send-button stop" onClick={onStop} aria-label="Stop answer" title="Stop">
              <StopIcon />
            </button>
          ) : (
            <button type="submit" className="send-button" disabled={!canSend} aria-label="Send message" title="Send">
              <ArrowUpIcon />
            </button>
          )}
        </div>
      </div>
      {note && (
        <p className={`composer-note ${note.kind}`} role={note.kind === "error" ? "alert" : "status"}>
          {note.text}
        </p>
      )}
      <p className="composer-hint">
        <kbd>Enter</kbd> to send · <kbd>Shift</kbd> + <kbd>Enter</kbd> for a new line · Answers can be wrong: check
        important figures
      </p>
    </form>
  );
}
