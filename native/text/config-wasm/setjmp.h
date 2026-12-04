/* Shadows wasi-libc's setjmp.h, which needs the exception-handling proposal. FreeType only
 * longjmps out of its cmap validator on a malformed font, so a malformed font traps the module
 * instead of failing its load. */
#ifndef ICICLE_SETJMP_H
#define ICICLE_SETJMP_H

typedef int jmp_buf[1];
#define setjmp(buffer) 0
#define longjmp(buffer, value) __builtin_trap()

#endif
