# Conventions

## Source text

Code comments, log and error messages, and test names describe behavior directly. They never cite a document, ADR, issue or PR (no `See docs/...`, `Fixes #42`, `issue_42_...`).

Commit messages and PR descriptions may reference issues (e.g. `Fixes #42`).

## Optional and Nullable types

Prefer `Optional<T>` (`T | undefined`) and `Nullable<T>` (`T | null`) over raw `| undefined` and `| null` unions — for return types, variables, required parameters, type arguments, and optional properties under `exactOptionalPropertyTypes` (`prop?: Optional<T>`). Use `Optional<Nullable<T>>` when both apply; keep plain optional function parameters as `(x?: T)`.

Import paths:
- `packages/core` and `packages/gpu` import `type { Nullable, Optional }` from `@icicle-engine/types` (`packages/core` re-exports them).
- All other packages and Projects import them from `@icicle-engine/core` (or `@icicle-engine/core/protocol-client`).

Keep raw `undefined` / `null` only at three boundaries:
- Conditional types and type guards (`T extends undefined`, `T extends null`).
- Multi-branch value unions where `null` is a peer branch (e.g. `JsonValue`).
- Third-party, DOM, or WebGPU `declare` / `override` signatures that require an exact match.
