/** The discriminated message protocol between the Page Bridge and each App Worker. */
import type {
  AppMode,
  AudioBackendState,
  AudioFormat,
  AudioListenerPose,
  AudioVoiceParams,
  AudioVoiceUpdate,
  ExecutorAddress,
  HostImeState,
  HostInputEvent,
  Nullable,
  Optional,
} from "@icicle-engine/core";

/** Commands an App Worker sends to the Page Bridge's Web Audio host. */
export type AudioCommand =
  | {
      readonly op: "load-clip";
      readonly clipId: number;
      readonly bytes: Uint8Array;
      readonly format: AudioFormat;
    }
  | { readonly op: "unload-clip"; readonly clipId: number }
  | { readonly op: "play"; readonly voiceId: number; readonly params: AudioVoiceParams }
  | { readonly op: "update"; readonly voiceId: number; readonly params: AudioVoiceUpdate }
  | { readonly op: "stop"; readonly voiceId: number }
  | { readonly op: "listener"; readonly pose: AudioListenerPose }
  | { readonly op: "resume" }
  | { readonly op: "dispose" };

export type Executor = "auto" | "single" | "parallel" | ExecutorAddress;

/** The directories of a Project its Assets are in. */
export type ProjectDirs = readonly [assets: string, code: string];

/** Asset Ids by path from the Project root. */
export type AssetIds = readonly (readonly [path: string, id: string])[];

/** What an App Worker or the Page Bridge asks of the Project's files under the Project root. */
export type FileRequest =
  | { readonly op: "write"; readonly path: string; readonly base64: string }
  | { readonly op: "move"; readonly path: string; readonly to: string }
  | { readonly op: "remove"; readonly path: string }
  | { readonly op: "list"; readonly path: string }
  /** The Asset Ids of the files in the Project's directories, those of authored files by their endings. */
  | { readonly op: "ids"; readonly authored: readonly string[] };

/** The page's or dev server's answer to one FileRequest. */
export interface FileReply {
  readonly id: number;
  readonly paths?: Optional<readonly string[]>;
  readonly ids?: Optional<AssetIds>;
  /** With `ids`, whether agents may only read, so no App gives files ids. */
  readonly readOnly?: Optional<boolean>;
  readonly error?: Optional<string>;
  /** "NotFoundError" when the file is missing. */
  readonly name?: Optional<string>;
}

/** What an App Worker asks of the browser page's `localStorage`. */
export type StorageRequest =
  | { readonly op: "get"; readonly key: string }
  | { readonly op: "set"; readonly key: string; readonly value: string }
  | { readonly op: "remove"; readonly key: string }
  | { readonly op: "keys"; readonly prefix: string };

export interface StorageReply {
  readonly value?: Optional<string>;
  readonly keys?: Optional<readonly string[]>;
  readonly error?: Optional<string>;
}

/** The page's answer, on the port of a `clipboard` message. */
export interface ClipboardReply {
  readonly text?: Optional<string>;
  readonly error?: Optional<string>;
}

export interface StartMessage {
  readonly kind: "start";
  /** An absolute URL, so Task Pool Workers import the same module. */
  readonly game: string;
  readonly inspect: boolean;
  readonly mode: AppMode;
  /** The URL of the Project root, which Host IO paths are relative to. */
  readonly root: string;
  /** The directories of the Project's assets and code, each served as an Asset Source. */
  readonly dirs?: Optional<ProjectDirs>;
  /** Whether the Project was baked: its `baked/` is served instead. */
  readonly baked?: Optional<boolean>;
  readonly canvas?: Optional<OffscreenCanvas>;
  /** Whether the App gives files without an Asset Id one. */
  readonly assignIds?: Optional<boolean>;
  readonly workers?: Optional<number>;
  readonly paused?: Optional<boolean>;
  /** An address's module is an absolute URL. */
  readonly executor?: Optional<Executor>;
}

/** Every message the Page Bridge sends to an App Worker. */
export type PageToWorker =
  | StartMessage
  | { readonly kind: "open-port"; readonly readOnly: boolean; readonly push: boolean }
  | { readonly kind: "add-window"; readonly window: string; readonly canvas: OffscreenCanvas }
  | { readonly kind: "remove-window"; readonly window: string }
  | ({ readonly kind: "file-reply" } & FileReply)
  | { readonly kind: "files-changed"; readonly paths: readonly string[] }
  | { readonly kind: "input-events"; readonly events: readonly HostInputEvent[] }
  /** A paste by the keyboard, whose key comes in `input-events`. */
  | { readonly kind: "pasted"; readonly text: string }
  /** How wide the page shows the Window's canvas, in CSS pixels. */
  | { readonly kind: "window-shown"; readonly window: string; readonly width: number }
  | {
      readonly kind: "audio-state";
      readonly state: AudioBackendState;
      readonly sampleRate: number;
    };

/** Every message the Page Bridge sends on a port it opened with `open-port`; `end` is the last. */
export type PageToPort =
  | { readonly seq: number; readonly message: string }
  | { readonly end: true };

/**
 * Every message an App Worker sends on such a port: what it answered a call, why it serves no call
 * of the port's, or a notification.
 */
export type PortToPage =
  | { readonly seq: number; readonly response: Optional<string> }
  | { readonly seq: number; readonly refused: string }
  | { readonly notification: string };

/** Every message an App Worker sends to the Page Bridge. */
export type WorkerToPage =
  | { readonly kind: "started"; readonly executor: string; readonly instance: string }
  | {
      readonly kind: "start-failed";
      readonly error: string;
      readonly badExecutor?: Optional<boolean>;
    }
  | {
      readonly kind: "status";
      readonly paused?: Optional<boolean>;
      readonly lastError?: Optional<string>;
    }
  | { readonly kind: "file-request"; readonly id: number; readonly request: FileRequest }
  | { readonly kind: "ime-state"; readonly window: string; readonly state: Nullable<HostImeState> }
  /** Reads the system clipboard, or writes `write` to it. */
  | { readonly kind: "clipboard"; readonly write?: Optional<string> }
  | { readonly kind: "cursor"; readonly window: string; readonly cursor: string }
  | { readonly kind: "pointer-lock"; readonly window: string; readonly locked: boolean }
  | { readonly kind: "audio"; readonly command: AudioCommand }
  | { readonly kind: "storage"; readonly request: StorageRequest };
