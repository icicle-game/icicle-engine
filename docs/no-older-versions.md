# No code for older versions

The engine is in development. Nothing is kept for earlier versions of it or of its files.

- **No migrations.** A Component, a Resource, a material or a file format has one form: the one of now.
- **No second name.** What is renamed has only its new name, in C#, in the protocol, on the command line and in environment variables.
- **No reader for an old form.** A file of another version is refused with an error. It is never converted, and never skipped in silence.
- **Change it everywhere.** Whoever changes a form changes every use of it in the same commit: the engine, the Templates, the Examples, the tests and the documents. Then the old form is deleted.

This also holds for code that is already there: delete it where you meet it.

## What this is not about

These look alike, but are not about older versions of the engine, and stay:

- **Saves of a published Game.** Players keep their saves when a Game is updated, so a Game can convert its own with `SaveStore<T>`.
- **Formats and protocols of others.** An old encoding inside a Radiance `.hdr` file, or the version an MCP client asks for, is theirs to choose.
