/**
 * Copy and paste of Components as Component Snippets on the system clipboard: the engine writes
 * and reads the text, so a snippet copied in one App pastes into another.
 */
import type { Session } from "./app-sessions.ts";
import { entityRef } from "./entity-tree.ts";
import { m } from "./i18n/i18n.ts";
import { state } from "./state.ts";

export interface ComponentClipboard {
  /** Reactive; the Component ids of the snippet last copied, none before the first copy. */
  readonly copied: () => readonly string[] | undefined;
  /** Copies the Active Entity's `components`, else every Component of it a Scene saves. */
  copy(session: Session, components?: readonly string[]): Promise<void>;
  /**
   * Pastes the snippet on the clipboard, or only its `components`, into every selected Entity as
   * one Undo Group, warning of the Entity references it found no target for.
   */
  paste(session: Session, components?: readonly string[]): Promise<void>;
}

export function componentClipboard(
  system: Pick<Clipboard, "readText" | "writeText">,
  warn: (message: string) => void,
): ComponentClipboard {
  const copied = state<readonly string[] | undefined>(undefined);
  return {
    copied: copied.get,
    async copy({ client, inspect }, components) {
      const selected = inspect.selected();
      if (!selected) return;
      const snippet = await client.call("scene.copy_components", {
        entity: entityRef(selected),
        components,
      });
      await system.writeText(snippet.text);
      copied.set(snippet.components);
    },
    async paste({ client, inspect, undo }, components) {
      const entities = inspect.selection().map(entityRef);
      if (entities.length === 0) return;
      const text = await system.readText();
      const pasted = await client.call("scene.paste_components", { entities, text, components });
      undo.record(pasted.inverse);
      if (pasted.unresolved.length > 0)
        warn(m().inspector.pasteUnresolved({ paths: pasted.unresolved.join(", ") }));
    },
  };
}

/**
 * The document commands read the focus in: the one that has the focus among `docs`, or else the
 * one focused last. A window keeps its active element after it lost the focus.
 */
export const focusedDocument = (docs: Iterable<Document>, last: Document): Document =>
  [...docs].find((doc) => doc.hasFocus()) ?? last;

/** The Component whose inspector section holds the focus, if one does. */
export const focusedComponent = (doc: Document): string | undefined =>
  doc.activeElement?.closest<HTMLElement>("[data-component]")?.dataset.component;
