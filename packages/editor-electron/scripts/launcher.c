/*
 * `icicle-editor` on Linux: runs the Editor's Electron, `icicle-editor-bin` beside it, with
 * `--no-sandbox` first and the user's arguments after. Chromium's sandbox needs a setuid-root
 * `chrome-sandbox` or unprivileged user namespaces; an unpacked tarball has no root-owned file, and
 * distributions that restrict user namespaces with AppArmor make Electron exit before its main
 * process runs any JS. exec keeps the PID and stdio, so whoever started this sees Electron itself.
 * Built static, so that it does not depend on the build machine's glibc version.
 */
#include <limits.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

int main(int argc, char **argv) {
  static const char electron[] = "icicle-editor-bin";
  char path[PATH_MAX];
  ssize_t n = readlink("/proc/self/exe", path, sizeof path - sizeof electron);
  if (n < 0) {
    perror("icicle-editor: /proc/self/exe");
    return 127;
  }
  path[n] = 0;
  strcpy(strrchr(path, '/') + 1, electron);
  char **args = calloc(argc + 2, sizeof *args);
  if (!args) return 127;
  args[0] = path;
  args[1] = "--no-sandbox";
  for (int i = 1; i < argc; i++) args[i + 1] = argv[i];
  execv(path, args);
  fprintf(stderr, "icicle-editor: cannot run ");
  perror(path);
  return 127;
}
