// Records one spoken question with the browser's MediaRecorder, for the agent's speech service (E12).

/** The agent takes clips of at most 30 s; stopping a little earlier leaves room for the recorder's own timing. */
export const maxRecordingMs = 29_000;

/** Formats the agent reads, best first, with the file name each is sent under. */
const formats = [
  { mimeType: "audio/webm;codecs=opus", fileName: "question.webm" },
  { mimeType: "audio/webm", fileName: "question.webm" },
  { mimeType: "audio/ogg;codecs=opus", fileName: "question.ogg" },
  { mimeType: "audio/mp4", fileName: "question.m4a" },
] as const;

/** Why the microphone cannot be used here, or null when it can. */
export function microphoneUnavailable(): string | null {
  if (!globalThis.isSecureContext) {
    // The dev server serves https (compose mounts a certificate, src/dev/tls.ts), so the same address over https works.
    return `The browser allows the microphone only on https or localhost. To speak here, open https://${location.host}${location.pathname}`;
  }
  if (typeof globalThis.MediaRecorder !== "function" || !navigator.mediaDevices?.getUserMedia) {
    return "This browser cannot record audio.";
  }
  return null;
}

export interface Clip {
  audio: Blob;
  fileName: string;
}

export interface Recording {
  /** Stops the recording and gives the clip. */
  stop: () => Promise<Clip>;
  /** Stops the recording and throws the clip away. */
  cancel: () => void;
}

/** Thrown when the user or the browser refuses the microphone. */
export class MicrophoneBlocked extends Error {
  constructor() {
    super("The microphone is blocked. Allow it in the browser to speak a question.");
  }
}

/**
 * Asks for the microphone and starts recording. onLimit is called once when the recording reaches maxRecordingMs;
 * the caller then stops it as if the user had.
 */
export async function startRecording(onLimit: () => void): Promise<Recording> {
  let stream: MediaStream;
  try {
    stream = await navigator.mediaDevices.getUserMedia({ audio: true });
  } catch (error) {
    if (error instanceof DOMException && (error.name === "NotAllowedError" || error.name === "SecurityError")) {
      throw new MicrophoneBlocked();
    }
    throw new Error("No microphone was found.");
  }

  const format = formats.find((f) => MediaRecorder.isTypeSupported(f.mimeType));
  const recorder = format ? new MediaRecorder(stream, { mimeType: format.mimeType }) : new MediaRecorder(stream);
  const fileName = format?.fileName ?? "question.webm";
  const chunks: Blob[] = [];
  recorder.ondataavailable = (event) => {
    if (event.data.size > 0) {
      chunks.push(event.data);
    }
  };

  // Turns the browser's recording light off.
  const release = () => stream.getTracks().forEach((track) => track.stop());
  const limit = setTimeout(onLimit, maxRecordingMs);
  recorder.start();

  return {
    stop: () =>
      new Promise<Clip>((resolve) => {
        clearTimeout(limit);
        recorder.onstop = () => {
          release();
          resolve({ audio: new Blob(chunks, { type: recorder.mimeType || format?.mimeType || "audio/webm" }), fileName });
        };
        recorder.stop();
      }),
    cancel: () => {
      clearTimeout(limit);
      recorder.onstop = release;
      recorder.stop();
    },
  };
}
