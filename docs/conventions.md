# Conventions

## Source text

Code comments, log and error messages, and test names describe behavior directly. They never cite a document, ADR, issue or PR (no `See docs/...`, `Fixes #42`, `issue_42_...`, `ADR-0076`).

Commit messages and PR descriptions may reference issues (e.g. `Fixes #42`).

## Optional and Nullable types

All projects compile with `<Nullable>enable</Nullable>`, `<IsAotCompatible>true</IsAotCompatible>`, and `<IsTrimmable>true</IsTrimmable>` (outside test and WebAssembly projects).

- Use standard C# nullable annotations (`T?`) for ordinary optional values and parameters.
- When wire protocols or component/schema patches must distinguish **omitted** from **explicit `null`**, use `Optional<T>` and `NullableValue<T>` from `Icicle.Types` (referenced by `Icicle.Core`, `Icicle.Gpu`, and re-used across `Icicle.*`).
- Native interop uses source-generated `[LibraryImport]` only (never `[DllImport]`).
- JSON serialization is zero-reflection (`Utf8JsonWriter`, `JsonDocument`, `JsonNode`/`JsonObject`/`JsonArray`; never reflection `JsonSerializer`).
