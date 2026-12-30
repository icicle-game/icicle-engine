#include <algorithm>
#include <string>
#include <vector>

#if defined(_WIN32)
#include <windows.h>
#define ICICLE_API __declspec(dllexport)
#else
#define ICICLE_API __attribute__((visibility("default")))
#if !defined(__APPLE__)
#include <X11/Xlib.h>
#include <X11/keysym.h>
#endif
#endif

// The game window and GPU have already been torn down. The message is UTF-8, in lines.
extern "C" ICICLE_API int icicle_desktop_offer_restart(const char* message) {
  if (!message) return 0;
#if defined(_WIN32)
  std::wstring wide(MultiByteToWideChar(CP_UTF8, 0, message, -1, nullptr, 0), L'\0');
  MultiByteToWideChar(CP_UTF8, 0, message, -1, wide.data(), static_cast<int>(wide.size()));
  return MessageBoxW(nullptr, wide.c_str(), L"Game stopped", MB_RETRYCANCEL | MB_ICONERROR) == IDRETRY;
#elif defined(__APPLE__)
  return 0;
#else
  Display* display = XOpenDisplay(nullptr);
  if (!display) return 0;
  const int screen = DefaultScreen(display);
  const auto gc = DefaultGC(display, screen);
  std::vector<std::string> lines{""};
  for (const char* c = message; *c; ++c) {
    if (*c == '\n') lines.emplace_back();
    else lines.back() += *c;
  }
  int width = 332;
  // shortcut: the font of the X server has no letters beyond Latin, and the game writes the same lines to stderr.
  if (XFontStruct* font = XQueryFont(display, XGContextFromGC(gc))) {
    for (const auto& line : lines) width = std::max(width, XTextWidth(font, line.c_str(), static_cast<int>(line.size())) + 44);
    XFreeFontInfo(nullptr, font, 1);
  }
  const int buttons = 34 + 18 * static_cast<int>(lines.size());
  const int height = buttons + 54, restart = width - 240, quit = width - 122;
  const Window win = XCreateSimpleWindow(display, RootWindow(display, screen),
      (DisplayWidth(display, screen) - width) / 2, (DisplayHeight(display, screen) - height) / 2,
      width, height, 1, BlackPixel(display, screen), WhitePixel(display, screen));
  XStoreName(display, win, "Game stopped");
  XSelectInput(display, win, ExposureMask | KeyPressMask | ButtonPressMask);
  Atom close = XInternAtom(display, "WM_DELETE_WINDOW", False);
  XSetWMProtocols(display, win, &close, 1);
  XMapRaised(display, win);
  bool retry = false;
  for (;;) {
    XEvent event{};
    XNextEvent(display, &event);
    if (event.type == ClientMessage && static_cast<Atom>(event.xclient.data.l[0]) == close) break;
    if (event.type == KeyPress) {
      const auto key = XLookupKeysym(&event.xkey, 0);
      if (key == XK_Escape) break;
      if (key == XK_Return || key == XK_KP_Enter) { retry = true; break; }
    }
    if (event.type == ButtonPress && event.xbutton.button == Button1 &&
        event.xbutton.y >= buttons && event.xbutton.y <= buttons + 34) {
      const int x = event.xbutton.x;
      if (x >= restart && x <= restart + 100) { retry = true; break; }
      if (x >= quit && x <= quit + 100) break;
    }
    if (event.type == Expose) {
      auto label = [&](int x, int y, const std::string& text) {
        XDrawString(display, win, gc, x, y, text.c_str(), static_cast<int>(text.size()));
      };
      for (int i = 0; i < static_cast<int>(lines.size()); ++i) label(22, 30 + 18 * i, lines[i]);
      XDrawRectangle(display, win, gc, restart, buttons, 100, 34);
      XDrawRectangle(display, win, gc, quit, buttons, 100, 34);
      label(restart + 28, buttons + 21, "Restart");
      label(quit + 38, buttons + 21, "Quit");
    }
  }
  XDestroyWindow(display, win);
  XCloseDisplay(display);
  return retry;
#endif
}
