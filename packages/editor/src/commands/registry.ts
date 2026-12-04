import type {
  Applied,
  InspectionMethods,
  JsonValue,
  Nullable,
  Optional,
  Schema,
} from "@icicle-engine/core";
import type { IconName } from "@icicle-engine/ui";
import type { CallParams } from "../app-session.ts";
import { enUS, type Messages } from "../i18n/en-US/index.ts";
import type { Selection } from "../selection/selection.ts";
import type { UndoLabel, UndoRecorder, UndoStack } from "../undo.ts";
import { DEFAULT_KEYMAP, parseChord } from "./keymap.ts";
import { parseWhen } from "./when.ts";

/** Where a run of an Editor Command came from. */
export type CommandSource =
  | "key"
  | "menu"
  | "context-menu"
  | "palette"
  | "button"
  | "drop"
  | "protocol";

/** The Selection: Scene Ids, so it holds across the Edit and Play Apps and their rebuilds. */
export interface SelectionStore {
  readonly current: Selection;
  set(next: Selection): void;
}

/** One choice of a Quick Pick. */
export interface QuickPickItem<T> {
  readonly id: string;
  readonly value: T;
  /** A data name as it is, or a UI name from the Message Catalog. */
  readonly label: string | ((msg: Messages) => string);
  readonly icon?: Optional<IconName>;
  /** Shown right-aligned, such as a Shortcut, or what tells it from another of its label. */
  readonly keys?: Optional<string | ((msg: Messages) => Optional<string>)>;
  /** Its accessible name, such as with a type only its icon shows; its label by default. */
  readonly name?: Optional<(msg: Messages) => string>;
  /** Whether a search finds it although its label does not match, such as by an Asset Id. */
  readonly matches?: Optional<(text: string) => boolean>;
  /** Why it cannot be picked; it shows greyed with the reason instead of its keys. */
  readonly disabledReason?: Optional<(msg: Messages) => string>;
  /** The Tooltip of its row, such as what is wrong with a broken Theme file. */
  readonly tooltip?: Optional<(msg: Messages) => string>;
  /** The title of the group it starts or continues. */
  readonly group?: Optional<(msg: Messages) => string>;
  /** A rule above it sets it and the items after it apart, as a group without a title. */
  readonly separator?: Optional<boolean>;
}

/** What a command asks the user to choose from, in the Palette's overlay. */
export interface QuickPickSpec<T> {
  readonly placeholder: (msg: Messages) => string;
  readonly items: readonly QuickPickItem<T>[];
  /** The id of the item highlighted first, such as the current Theme. */
  readonly activeId?: Optional<string>;
  /** The node it opens below, such as the button that asked; centred under the header by default. */
  readonly anchor?: Optional<string>;
  /** The item the text entered names, when none listed matches it. */
  readonly resolve?: Optional<(text: string) => Promise<Optional<QuickPickItem<T>>>>;
  /** Called as the highlight moves, for a live preview such as of a Theme. */
  readonly onActive?: Optional<(value: T) => void>;
  /** Called when the user closes it without picking, to undo the preview. */
  readonly onCancel?: Optional<() => void>;
}

/** A line of text a command asks the user for, in the Palette's overlay. */
export interface InputBoxSpec {
  readonly placeholder: (msg: Messages) => string;
  readonly value?: Optional<string>;
  /** Why the text cannot be entered as it is; Enter does nothing while it answers one. */
  readonly validate?: Optional<(text: string) => Optional<(msg: Messages) => string>>;
}

/** A Toast: only for failures, background results the user must know of, and choices. */
export interface Toast {
  readonly kind: "info" | "warning" | "error";
  /** A full sentence. */
  readonly text: (msg: Messages) => string;
  /** Data shown as it is, such as a protocol error's message, or a text from the catalog. */
  readonly detail?: Optional<string | ((msg: Messages) => string)>;
  /** Ids of the Editor Commands its buttons run; two at most. */
  readonly actions?: Optional<readonly string[]>;
  /** A Toast with the key of one shown less than 10 s ago takes its place; its text by default. */
  readonly key?: Optional<string>;
}

/** A failure that tells the user with its own Toast rather than the generic one. */
export class CommandError extends Error {
  readonly toast: Toast;
  constructor(message: string, toast: Toast) {
    super(message);
    this.toast = toast;
  }
}

/** What every Editor Command can reach, whoever runs it. */
export interface EditorServices {
  readonly selection: SelectionStore;
  /** The App whose World the Panels show and edit: the edited App, or the Play App while playing. */
  readonly world: string;
  /** Calls an Inspection or Host Method of the App `appId`, as its session's `call` does. */
  call<M extends keyof InspectionMethods>(
    appId: string,
    method: M,
    ...params: CallParams<M>
  ): Promise<InspectionMethods[M]["result"]>;
  /** The item the user picks; nothing when they close the Quick Pick. */
  quickPick<T>(spec: QuickPickSpec<T>): Promise<Optional<T>>;
  /** The text the user enters; nothing when they close the input box. */
  inputBox(spec: InputBoxSpec): Promise<Optional<string>>;
  /** Shows a past-tense receipt in the status bar, for an effect not visible on screen. */
  status(receipt: (msg: Messages) => string): void;
  toast(toast: Toast): void;
}

export interface CommandContext extends EditorServices {
  /**
   * The run's Undo Group, which the World writes of `call` go in: the run records its writes
   * outside the World. Nothing but the run's own writes is in it, however long it takes.
   */
  readonly group: UndoRecorder;
  readonly source: CommandSource;
  /** Whether the command may ask the user, such as with a Quick Pick. */
  readonly interactive: boolean;
}

/** A named action of the Editor; its effect on a Game App is only a series of protocol calls. */
export interface EditorCommand<A = undefined> {
  /** `<namespace>.<verb>[-<object>]`, such as `scene.save-as`; a third segment only for a family of commands. */
  readonly id: string;
  readonly title: (msg: Messages) => string;
  readonly description?: Optional<(msg: Messages) => Optional<string>>;
  /** Its icon in menus, the Palette and toolbars. */
  readonly icon?: Optional<IconName>;
  /**
   * Default Shortcuts, written canonically, such as `Ctrl+Shift+S`; the default Keymap's when
   * left out.
   */
  readonly keys?: Optional<readonly string[]>;
  /**
   * When its Shortcuts work and it shows in the Palette; it does not stop `editor.run_command`.
   * The default Keymap's when left out.
   */
  readonly when?: Optional<string>;
  /** Whether a held key's repeats run it again, such as Undo; the default Keymap's when left out. */
  readonly repeat?: Optional<boolean>;
  /** False keeps it out of the Palette, such as a command only an agent or a gesture runs. */
  readonly palette?: Optional<boolean>;
  /** Runs whose burst keys are the same join one Undo Group while each follows within `delay.keyBurst`. */
  burst?(ctx: CommandContext): string;
  /** The args `editor.run_command` passes. */
  readonly params?: Optional<Schema<A>>;
  /**
   * Asks the user for the args, such as with `ctx.quickPick`, when the command runs
   * interactively without any; nothing when they cancel.
   */
  ask?(ctx: CommandContext): Promise<Optional<A>>;
  /** Nothing when it can run; otherwise why it cannot. */
  enabled?(ctx: CommandContext): Optional<(msg: Messages) => string>;
  /** Whether a toggle or choice shows as on. */
  checked?(ctx: CommandContext): boolean;
  run(ctx: CommandContext, args: A): Optional<JsonValue> | Promise<Optional<JsonValue>>;
}

export type CommandOutcome =
  | { readonly ok: true; readonly result?: Optional<JsonValue> }
  | {
      readonly ok: false;
      readonly code:
        | "editor.unknown_command"
        | "editor.command_disabled"
        | "editor.invalid_args"
        | "editor.command_failed";
      readonly message: string;
    };

export interface CommandRegistry {
  /** Throws on a repeated or malformed id, a When Clause that does not parse, or a malformed Shortcut. */
  register<A>(command: EditorCommand<A>): void;
  get(id: string): Optional<EditorCommand<never>>;
  /** In registration order. */
  list(): readonly EditorCommand<never>[];
  /** The context a command runs in, or is asked whether it is enabled in. */
  context(source: CommandSource, interactive: boolean): CommandContext;
  /** Runs what `body` runs, such as what one drop does, as one Undo Group of the shown World. */
  group(
    label: UndoLabel,
    source: CommandSource,
    body: (
      run: (id: string, args: Optional<JsonValue>) => Promise<CommandOutcome>,
    ) => Promise<void>,
  ): Promise<void>;
  /** `anchor` is the node that ran it, such as a button, which a Quick Pick it asks opens below. */
  run(
    id: string,
    args: Optional<JsonValue>,
    source: CommandSource,
    interactive: boolean,
    anchor?: string,
  ): Promise<CommandOutcome>;
}

const idPattern = /^[a-z][a-z0-9]*(\.[a-z0-9]+(-[a-z0-9]+)*){1,2}$/;

/** The menu, Panel or group each command Namespace belongs to; the Palette shows it as a prefix. */
const categories: Readonly<Record<string, string>> = {
  palette: "help",
  menu: "help",
  help: "help",
  app: "file",
  project: "file",
  scene: "file",
  edit: "edit",
  selection: "edit",
  settings: "edit",
  keymap: "edit",
  entity: "entity",
  view: "view",
  dock: "window",
  panel: "window",
  layout: "window",
  window: "window",
  play: "play",
  tool: "viewport",
  viewport: "viewport",
  game: "game",
  hierarchy: "hierarchy",
  inspector: "inspector",
  assets: "assets",
  console: "console",
  timeline: "timeline",
  vfx: "vfx-graph",
  profiler: "profiler",
  lightmap: "lightmap",
};

/** The category of an Editor Command, from its Namespace; nothing for an unknown Namespace. */
export function commandCategory(id: string): Optional<string> {
  return categories[id.split(".", 1)[0] as string];
}

/** The outcome of a run; a failure also shows as an error Toast, whoever ran the command. */
async function execute(
  command: EditorCommand<never>,
  ctx: CommandContext,
  run: () => Optional<JsonValue> | Promise<Optional<JsonValue>>,
): Promise<CommandOutcome> {
  try {
    const result = await run();
    return result === undefined ? { ok: true } : { ok: true, result };
  } catch (e) {
    const message = e instanceof Error ? e.message : String(e);
    ctx.toast(
      e instanceof CommandError
        ? e.toast
        : {
            kind: "error",
            text: (msg) => msg.commands.failed({ title: command.title(msg) }),
            detail: message,
          },
    );
    return { ok: false, code: "editor.command_failed", message };
  }
}

/**
 * Has `run` run `command` with the args its `ask` gets from the user. It answers as soon as `ask` opens a
 * Quick Pick or input box, so a caller never waits on the user; the run goes on after that.
 */
function ask(
  command: EditorCommand<never>,
  ctx: CommandContext,
  run: (args: never) => Promise<Optional<JsonValue>>,
): Promise<CommandOutcome> {
  let opened: (kind: "quick-pick" | "input") => void = () => {};
  const prompted = new Promise<CommandOutcome>((resolve) => {
    opened = (kind) => resolve({ ok: true, result: { prompted: kind } });
  });
  const asking: CommandContext = {
    ...ctx,
    quickPick(spec) {
      opened("quick-pick");
      return ctx.quickPick(spec);
    },
    inputBox(spec) {
      opened("input");
      return ctx.inputBox(spec);
    },
  };
  const answered = execute(command, ctx, async () => {
    const args = await command.ask?.(asking);
    return args === undefined ? undefined : run(args);
  });
  return Promise.race([prompted, answered]);
}

export interface CommandRegistryOptions {
  /** What a run reaches. */
  readonly services: () => EditorServices;
  /** The Undo of the shown World, which the runs' groups go on. */
  readonly undo: () => UndoStack;
  /**
   * Runs before every command whose When Clause does not read `textInputFocus`, such as to commit
   * a field.
   */
  readonly beforeRun?: Optional<() => void>;
  /** The join key of a command's burst key. */
  readonly joinOf?: Optional<(burst: string) => string>;
}

export function createCommandRegistry(options: CommandRegistryOptions): CommandRegistry {
  const { services, undo, beforeRun, joinOf } = options;
  const commands = new Map<string, EditorCommand<never>>();
  const context = (source: CommandSource, interactive: boolean): CommandContext => ({
    ...services(),
    source,
    interactive,
    group: { record() {} },
  });
  /** Runs a command in an Undo Group of its own, or in `into` while the World of that still shows. */
  async function run(
    into: Optional<{ readonly stack: UndoStack; readonly group: UndoRecorder }>,
    ...[id, args, source, interactive, anchor]: Parameters<CommandRegistry["run"]>
  ): Promise<CommandOutcome> {
    const command = commands.get(id);
    if (!command) {
      return {
        ok: false,
        code: "editor.unknown_command",
        message: `No Editor Command "${id}"; editor.commands lists them.`,
      };
    }
    if (!command.when?.includes("textInputFocus")) beforeRun?.();
    const base = context(source, interactive);
    const stack = undo();
    const ctx: CommandContext =
      anchor === undefined
        ? base
        : { ...base, quickPick: (spec) => base.quickPick({ anchor, ...spec }) };
    const disabled = command.enabled?.(ctx);
    if (disabled) return { ok: false, code: "editor.command_disabled", message: disabled(enUS) };
    const recorded = (given: never, group: UndoRecorder) =>
      command.run(
        {
          ...ctx,
          group,
          async call(appId, method, ...params) {
            const result = await ctx.call(appId, method, ...params);
            // Another App's writes are no part of the shown World's Undo.
            if (
              appId === ctx.world &&
              Array.isArray((result as Nullable<Partial<Applied>>)?.inverse)
            ) {
              group.record(result as Applied);
            }
            return result;
          },
        },
        given,
      );
    /** Runs it as one Undo Group named by its title. */
    const grouped = async (given: never) =>
      into?.stack === stack
        ? recorded(given, into.group)
        : stack.group(
            (msg) => command.title(msg).replace(/…$/, ""),
            (group) => recorded(given, group),
            command.burst && joinOf?.(command.burst(ctx)),
          );
    if (interactive && args === undefined && command.ask) return ask(command, ctx, grouped);
    const mismatch = command.params?.check(args ?? {}, "args");
    if (mismatch) {
      return {
        ok: false,
        code: "editor.invalid_args",
        message: `${mismatch.path} ${mismatch.message}`,
      };
    }
    return execute(command, ctx, () => grouped((command.params ? (args ?? {}) : args) as never));
  }
  return {
    register(given) {
      const { id } = given;
      const defaults = DEFAULT_KEYMAP[id];
      const command = {
        ...given,
        description: (m: Messages): Optional<string> =>
          given.description?.(m) ?? m.descriptions[id as keyof Messages["descriptions"]],
        keys: given.keys ?? defaults?.keys,
        when: given.when ?? defaults?.when,
        repeat: given.repeat ?? defaults?.repeat,
      };
      if (!idPattern.test(id)) {
        throw new Error(
          `Editor Command id "${id}" must look like <namespace>.<verb>[-<object>], all lowercase.`,
        );
      }
      if (commandCategory(id) === undefined) {
        throw new Error(
          `Editor Command "${id}" is in the Namespace "${id.split(".", 1)[0]}", which has no category.`,
        );
      }
      if (commands.has(id)) throw new Error(`Editor Command "${id}" is already registered.`);
      if (command.when !== undefined) parseWhen(command.when);
      for (const chord of command.keys ?? []) {
        if (parseChord(chord) !== chord) {
          throw new Error(
            `Editor Command "${id}" has the Shortcut "${chord}", which is not written as [Ctrl+][Alt+][Shift+][Meta+]<Key>.`,
          );
        }
      }
      commands.set(id, command as unknown as EditorCommand<never>);
    },
    get: (id) => commands.get(id),
    list: () => [...commands.values()],
    context,
    run: (...args) => run(undefined, ...args),
    async group(label, source, body) {
      const stack = undo();
      await stack.group(label, (group) =>
        body((id, args) => run({ stack, group }, id, args, source, false)),
      );
    },
  };
}
