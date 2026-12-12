#include <cstdio>
#include <cstring>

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

// The game window and GPU have already been torn down. Only a short ASCII diagnostic code crosses this boundary.
extern "C" ICICLE_API int icicle_desktop_offer_restart(const char* code) {
  if (!code) return 0;
#if defined(_WIN32)
  char message[128];
  std::snprintf(message, sizeof(message), "The game stopped.\n\n%s", code);
  return MessageBoxA(nullptr, message, "Game stopped", MB_RETRYCANCEL | MB_ICONERROR) == IDRETRY;
#elif defined(__APPLE__)
  return 0;
#else
  Display* display = XOpenDisplay(nullptr);
  if (!display) return 0;
  const int screen = DefaultScreen(display);
  const Window win = XCreateSimpleWindow(display, RootWindow(display, screen),
      (DisplayWidth(display, screen) - 332) / 2, (DisplayHeight(display, screen) - 142) / 2,
      332, 142, 1, BlackPixel(display, screen), WhitePixel(display, screen));
  XStoreName(display, win, "Game stopped");
  XSelectInput(display, win, ExposureMask | KeyPressMask | ButtonPressMask);
  Atom close = XInternAtom(display, "WM_DELETE_WINDOW", False);
  XSetWMProtocols(display, win, &close, 1);
  XMapRaised(display, win);
  const auto gc = DefaultGC(display, screen);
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
        event.xbutton.y >= 88 && event.xbutton.y <= 122) {
      const int x = event.xbutton.x;
      if (x >= 92 && x <= 192) { retry = true; break; }
      if (x >= 210 && x <= 310) break;
    }
    if (event.type == Expose) {
      auto label = [&](int x, int y, const char* text) {
        XDrawString(display, win, gc, x, y, text, static_cast<int>(std::strlen(text)));
      };
      label(22, 30, "The game stopped.");
      label(22, 57, code);
      XDrawRectangle(display, win, gc, 92, 88, 100, 34);
      XDrawRectangle(display, win, gc, 210, 88, 100, 34);
      label(120, 109, "Restart");
      label(248, 109, "Quit");
    }
  }
  XDestroyWindow(display, win);
  XCloseDisplay(display);
  return retry;
#endif
}
