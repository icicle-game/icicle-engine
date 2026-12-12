cmake_minimum_required(VERSION 3.20)
project(icicle_host_desktop LANGUAGES C CXX)

if(APPLE)
  enable_language(OBJCXX)
endif()

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)

include(FetchContent)

FetchContent_Declare(
  miniaudio
  GIT_REPOSITORY https://github.com/mackron/miniaudio.git
  # v0.11.26 (includes WAV BEXT metadata bounds fix); its extras/stb_vorbis.c (v1.22) decodes Ogg Vorbis
  GIT_TAG 877ea4a7c2601c7b0f2a44e83dfac42e6470fea6
)
FetchContent_Populate(miniaudio)

if(ANDROID OR CMAKE_SYSTEM_NAME STREQUAL "iOS" OR ICICLE_MOBILE_AUDIO_ONLY)
  if(CMAKE_SYSTEM_NAME STREQUAL "iOS")
    add_library(icicle_mobile_audio STATIC Src/audio_miniaudio.cpp)
    set_source_files_properties(Src/audio_miniaudio.cpp PROPERTIES LANGUAGE OBJCXX)
  else()
    add_library(icicle_mobile_audio SHARED Src/audio_miniaudio.cpp)
    target_link_libraries(icicle_mobile_audio PRIVATE m dl)
    if(ANDROID)
      target_link_libraries(icicle_mobile_audio PRIVATE log)
    endif()
  endif()
  target_include_directories(icicle_mobile_audio PRIVATE "${miniaudio_SOURCE_DIR}")
  target_compile_definitions(icicle_mobile_audio PRIVATE ICICLE_MOBILE_AUDIO)
  return()
endif()

set(GLFW_BUILD_DOCS OFF CACHE BOOL "" FORCE)
set(GLFW_BUILD_TESTS OFF CACHE BOOL "" FORCE)
set(GLFW_BUILD_EXAMPLES OFF CACHE BOOL "" FORCE)
set(GLFW_INSTALL OFF CACHE BOOL "" FORCE)
set(BUILD_SHARED_LIBS OFF CACHE BOOL "" FORCE)
if(UNIX AND NOT APPLE)
  set(GLFW_BUILD_X11 ON CACHE BOOL "" FORCE)
  set(GLFW_BUILD_WAYLAND OFF CACHE BOOL "" FORCE)
endif()

FetchContent_Declare(
  glfw
  GIT_REPOSITORY https://github.com/glfw/glfw.git
  # v3.4
  GIT_TAG 7b6aead9fb88b3623e3b3725ebb42670cbe4c579
)
FetchContent_MakeAvailable(glfw)

# Patch GLFW 3.4 X11 for single-XIC inline IME preedit (XIMPreeditCallbacks + XNSpotLocation),
# FocusIn/FocusOut active gating, Xutf8ResetIC on deactivate/blur, commit routing, and filtered key drop.
set(_glfw_x11_platform "${glfw_SOURCE_DIR}/src/x11_platform.h")
file(READ "${_glfw_x11_platform}" _glfw_x11_plat_src)
if(NOT _glfw_x11_plat_src MATCHES "icicle: x11 ime platform")
  set(_glfw_x11_plat_patched "${_glfw_x11_plat_src}")
  string(REPLACE
    "typedef void (* PFN_XSetICFocus)(XIC);"
    [=[typedef void (* PFN_XSetICFocus)(XIC);
typedef char* (* PFN_XSetICValues)(XIC,...); // icicle: x11 ime platform
typedef XVaNestedList (* PFN_XVaCreateNestedList)(int,...);
typedef char* (* PFN_Xutf8ResetIC)(XIC);]=]
    _glfw_x11_plat_patched "${_glfw_x11_plat_patched}")
  string(REPLACE
    "#define XSetICFocus _glfw.x11.xlib.SetICFocus"
    [=[#define XSetICFocus _glfw.x11.xlib.SetICFocus
#define XSetICValues _glfw.x11.xlib.SetICValues
#define XVaCreateNestedList _glfw.x11.xlib.VaCreateNestedList
#define Xutf8ResetIC _glfw.x11.xlib.utf8ResetIC]=]
    _glfw_x11_plat_patched "${_glfw_x11_plat_patched}")
  string(REPLACE
    "    XIC             ic;"
    [=[    XIC             ic;
    GLFWbool        icicleImeActive;
    int             icicleImeSpotX;
    int             icicleImeSpotY;]=]
    _glfw_x11_plat_patched "${_glfw_x11_plat_patched}")
  string(REPLACE
    "    XIM             im;"
    [=[    XIM             im;
    GLFWbool        icicleImPreeditCallbacks;]=]
    _glfw_x11_plat_patched "${_glfw_x11_plat_patched}")
  string(REPLACE
    "        PFN_XSetICFocus SetICFocus;"
    [=[        PFN_XSetICFocus SetICFocus;
        PFN_XSetICValues SetICValues;
        PFN_XVaCreateNestedList VaCreateNestedList;
        PFN_Xutf8ResetIC utf8ResetIC;]=]
    _glfw_x11_plat_patched "${_glfw_x11_plat_patched}")
  string(FIND "${_glfw_x11_plat_patched}" "icicle: x11 ime platform" _plat_a)
  string(FIND "${_glfw_x11_plat_patched}" "icicleImeActive" _plat_b)
  string(FIND "${_glfw_x11_plat_patched}" "icicleImPreeditCallbacks" _plat_c)
  string(FIND "${_glfw_x11_plat_patched}" "PFN_Xutf8ResetIC utf8ResetIC;" _plat_d)
  if(_plat_a EQUAL -1 OR _plat_b EQUAL -1 OR _plat_c EQUAL -1 OR _plat_d EQUAL -1)
    message(FATAL_ERROR "GLFW x11_platform.h no longer matches the XIM IME patch.")
  endif()
  file(WRITE "${_glfw_x11_platform}" "${_glfw_x11_plat_patched}")
endif()

set(_glfw_x11_init "${glfw_SOURCE_DIR}/src/x11_init.c")
file(READ "${_glfw_x11_init}" _glfw_x11_init_src)
if(NOT _glfw_x11_init_src MATCHES "icicle: x11 ime init")
  set(_glfw_x11_init_patched "${_glfw_x11_init_src}")
  string(REPLACE
    [=[static GLFWbool hasUsableInputMethodStyle(void)
{
    GLFWbool found = GLFW_FALSE;
    XIMStyles* styles = NULL;

    if (XGetIMValues(_glfw.x11.im, XNQueryInputStyle, &styles, NULL) != NULL)
        return GLFW_FALSE;

    for (unsigned int i = 0;  i < styles->count_styles;  i++)
    {
        if (styles->supported_styles[i] == (XIMPreeditNothing | XIMStatusNothing))
        {
            found = GLFW_TRUE;
            break;
        }
    }

    XFree(styles);
    return found;
}]=]
    [=[static GLFWbool hasUsableInputMethodStyle(void) // icicle: x11 ime init
{
    GLFWbool foundNothing = GLFW_FALSE;
    GLFWbool foundCallbacks = GLFW_FALSE;
    XIMStyles* styles = NULL;

    if (XGetIMValues(_glfw.x11.im, XNQueryInputStyle, &styles, NULL) != NULL)
        return GLFW_FALSE;

    for (unsigned int i = 0;  i < styles->count_styles;  i++)
    {
        if (styles->supported_styles[i] == (XIMPreeditCallbacks | XIMStatusNothing))
            foundCallbacks = GLFW_TRUE;
        else if (styles->supported_styles[i] == (XIMPreeditNothing | XIMStatusNothing))
            foundNothing = GLFW_TRUE;
    }

    XFree(styles);
    _glfw.x11.icicleImPreeditCallbacks = foundCallbacks;
    return foundCallbacks || foundNothing;
}]=]
    _glfw_x11_init_patched "${_glfw_x11_init_patched}")
  string(REPLACE
    [=[    _glfw.x11.xlib.SetICFocus = (PFN_XSetICFocus)
        _glfwPlatformGetModuleSymbol(_glfw.x11.xlib.handle, "XSetICFocus");]=]
    [=[    _glfw.x11.xlib.SetICFocus = (PFN_XSetICFocus)
        _glfwPlatformGetModuleSymbol(_glfw.x11.xlib.handle, "XSetICFocus");
    _glfw.x11.xlib.SetICValues = (PFN_XSetICValues)
        _glfwPlatformGetModuleSymbol(_glfw.x11.xlib.handle, "XSetICValues");
    _glfw.x11.xlib.VaCreateNestedList = (PFN_XVaCreateNestedList)
        _glfwPlatformGetModuleSymbol(_glfw.x11.xlib.handle, "XVaCreateNestedList");
    _glfw.x11.xlib.utf8ResetIC = (PFN_Xutf8ResetIC)
        _glfwPlatformGetModuleSymbol(_glfw.x11.xlib.handle, "Xutf8ResetIC");]=]
    _glfw_x11_init_patched "${_glfw_x11_init_patched}")
  string(FIND "${_glfw_x11_init_patched}" "icicle: x11 ime init" _init_a)
  string(FIND "${_glfw_x11_init_patched}" "Xutf8ResetIC" _init_b)
  if(_init_a EQUAL -1 OR _init_b EQUAL -1)
    message(FATAL_ERROR "GLFW x11_init.c no longer matches the XIM IME patch.")
  endif()
  file(WRITE "${_glfw_x11_init}" "${_glfw_x11_init_patched}")
endif()

set(_glfw_x11_window "${glfw_SOURCE_DIR}/src/x11_window.c")
file(READ "${_glfw_x11_window}" _glfw_x11_src)
if(NOT _glfw_x11_src MATCHES "icicle: drop XIM-filtered key presses")
  set(_glfw_x11_patched "${_glfw_x11_src}")
  string(REPLACE
    "if (diff == event->xkey.time || (diff > 0 && diff < ((Time)1 << 31)))"
    "if (!filtered && (diff == event->xkey.time || (diff > 0 && diff < ((Time)1 << 31))))"
    _glfw_x11_patched "${_glfw_x11_patched}")
  string(REPLACE
    "XLookupString(&event->xkey, NULL, 0, &keysym, NULL);"
    "XLookupString(&event->xkey, NULL, 0, &keysym, NULL);\n                if (filtered) // icicle: drop XIM-filtered key presses\n                    return;"
    _glfw_x11_patched "${_glfw_x11_patched}")
  string(FIND "${_glfw_x11_patched}" "!filtered && (diff" _glfw_patch_a)
  string(FIND "${_glfw_x11_patched}" "icicle: drop XIM-filtered key presses" _glfw_patch_b)
  if(_glfw_patch_a EQUAL -1 OR _glfw_patch_b EQUAL -1)
    message(FATAL_ERROR "GLFW x11_window.c no longer matches the XIM key filter patch.")
  endif()
  file(WRITE "${_glfw_x11_window}" "${_glfw_x11_patched}")
  set(_glfw_x11_src "${_glfw_x11_patched}")
endif()

if(NOT _glfw_x11_src MATCHES "icicle: x11 ime window")
  set(_glfw_x11_patched "${_glfw_x11_src}")
  string(REPLACE
    [=[static void inputContextDestroyCallback(XIC ic, XPointer clientData, XPointer callData)
{
    _GLFWwindow* window = (_GLFWwindow*) clientData;
    window->x11.ic = NULL;
}]=]
    [=[// icicle: x11 ime window
typedef struct IcicleX11ImeCallbacks
{
    int  (*preeditStart)(GLFWwindow* window);
    void (*preeditDone)(GLFWwindow* window);
    void (*preeditDraw)(GLFWwindow* window, XIMPreeditDrawCallbackStruct* draw);
    void (*preeditCaret)(GLFWwindow* window, XIMPreeditCaretCallbackStruct* caret);
    int  (*commit)(GLFWwindow* window, unsigned int keycode, int plain, const char* utf8, int length);
    void (*reset)(GLFWwindow* window);
} IcicleX11ImeCallbacks;

static IcicleX11ImeCallbacks g_icicleImeCallbacks;

static int iciclePreeditStartCb(XIC ic, XPointer clientData, XPointer callData)
{
    (void) ic;
    (void) callData;
    if (g_icicleImeCallbacks.preeditStart)
        return g_icicleImeCallbacks.preeditStart((GLFWwindow*) clientData);
    return -1;
}

static void iciclePreeditDoneCb(XIC ic, XPointer clientData, XPointer callData)
{
    (void) ic;
    (void) callData;
    if (g_icicleImeCallbacks.preeditDone)
        g_icicleImeCallbacks.preeditDone((GLFWwindow*) clientData);
}

static void iciclePreeditDrawCb(XIC ic, XPointer clientData, XPointer callData)
{
    (void) ic;
    if (g_icicleImeCallbacks.preeditDraw && callData)
        g_icicleImeCallbacks.preeditDraw((GLFWwindow*) clientData, (XIMPreeditDrawCallbackStruct*) callData);
}

static void iciclePreeditCaretCb(XIC ic, XPointer clientData, XPointer callData)
{
    (void) ic;
    if (g_icicleImeCallbacks.preeditCaret && callData)
        g_icicleImeCallbacks.preeditCaret((GLFWwindow*) clientData, (XIMPreeditCaretCallbackStruct*) callData);
}

static void icicleUpdateSpotX11(_GLFWwindow* window)
{
    if (!window->x11.ic || !XSetICValues || !XVaCreateNestedList)
        return;
    int sx = window->x11.icicleImeSpotX;
    int sy = window->x11.icicleImeSpotY;
    if (sx < -32768) sx = -32768;
    if (sx > 32767) sx = 32767;
    if (sy < -32768) sy = -32768;
    if (sy > 32767) sy = 32767;
    XPoint spot;
    spot.x = (short) sx;
    spot.y = (short) sy;
    XVaNestedList preeditAttr = XVaCreateNestedList(0, XNSpotLocation, &spot, NULL);
    if (preeditAttr)
    {
        XSetICValues(window->x11.ic, XNPreeditAttributes, preeditAttr, NULL);
        XFree(preeditAttr);
    }
}

#if defined(__GNUC__) || defined(__clang__)
__attribute__((visibility("hidden")))
#endif
void icicleGlfwX11SetImeCallbacks(const IcicleX11ImeCallbacks* callbacks)
{
    if (callbacks)
        g_icicleImeCallbacks = *callbacks;
    else
        memset(&g_icicleImeCallbacks, 0, sizeof(g_icicleImeCallbacks));
}

#if defined(__GNUC__) || defined(__clang__)
__attribute__((visibility("hidden")))
#endif
void icicleGlfwX11SetImeState(GLFWwindow* handle, int active, int x, int y, int w, int h)
{
    if (!handle || _glfw.platform.platformID != GLFW_PLATFORM_X11)
        return;
    _GLFWwindow* window = (_GLFWwindow*) handle;
    const GLFWbool wasActive = window->x11.icicleImeActive;
    const GLFWbool nowActive = active ? GLFW_TRUE : GLFW_FALSE;
    const int spotX = x;
    const int spotY = y + h;
    const GLFWbool spotChanged = (spotX != window->x11.icicleImeSpotX || spotY != window->x11.icicleImeSpotY);
    window->x11.icicleImeActive = nowActive;
    window->x11.icicleImeSpotX = spotX;
    window->x11.icicleImeSpotY = spotY;
    (void) w;

    if (!window->x11.ic)
        return;

    if (nowActive)
    {
        if (!wasActive || spotChanged)
            icicleUpdateSpotX11(window);
        if (!wasActive)
            XSetICFocus(window->x11.ic);
    }
    else if (wasActive)
    {
        if (Xutf8ResetIC)
        {
            char* leftover = Xutf8ResetIC(window->x11.ic);
            if (leftover)
                XFree(leftover);
        }
        XUnsetICFocus(window->x11.ic);
    }
}

static void inputContextDestroyCallback(XIC ic, XPointer clientData, XPointer callData)
{
    _GLFWwindow* window = (_GLFWwindow*) clientData;
    window->x11.ic = NULL;
    if (g_icicleImeCallbacks.reset)
        g_icicleImeCallbacks.reset((GLFWwindow*) window);
}]=]
    _glfw_x11_patched "${_glfw_x11_patched}")
  string(REPLACE
    [=[                    if (status == XLookupChars || status == XLookupBoth)
                    {
                        const char* c = chars;
                        chars[count] = '\0';
                        while (c - chars < count)
                            _glfwInputChar(window, decodeUTF8(&c), mods, plain);
                    }]=]
    [=[                    if (status == XLookupChars || status == XLookupBoth)
                    {
                        chars[count] = '\0';
                        if (!g_icicleImeCallbacks.commit ||
                            !g_icicleImeCallbacks.commit((GLFWwindow*) window, (unsigned int) keycode, (int) plain, chars, count))
                        {
                            const char* c = chars;
                            while (c - chars < count)
                                _glfwInputChar(window, decodeUTF8(&c), mods, plain);
                        }
                    }]=]
    _glfw_x11_patched "${_glfw_x11_patched}")
  string(REPLACE
    [=[            if (window->x11.ic)
                XSetICFocus(window->x11.ic);]=]
    [=[            if (window->x11.ic)
            {
                if (window->x11.icicleImeActive)
                    XSetICFocus(window->x11.ic);
                else
                    XUnsetICFocus(window->x11.ic);
            }]=]
    _glfw_x11_patched "${_glfw_x11_patched}")
  string(REPLACE
    [=[            if (window->x11.ic)
                XUnsetICFocus(window->x11.ic);]=]
    [=[            if (window->x11.ic)
            {
                if (window->x11.icicleImeActive && Xutf8ResetIC)
                {
                    char* leftover = Xutf8ResetIC(window->x11.ic);
                    if (leftover)
                        XFree(leftover);
                }
                if (g_icicleImeCallbacks.reset)
                    g_icicleImeCallbacks.reset((GLFWwindow*) window);
                XUnsetICFocus(window->x11.ic);
            }]=]
    _glfw_x11_patched "${_glfw_x11_patched}")
  string(REPLACE
    [=[void _glfwCreateInputContextX11(_GLFWwindow* window)
{
    XIMCallback callback;
    callback.callback = (XIMProc) inputContextDestroyCallback;
    callback.client_data = (XPointer) window;

    window->x11.ic = XCreateIC(_glfw.x11.im,
                               XNInputStyle,
                               XIMPreeditNothing | XIMStatusNothing,
                               XNClientWindow,
                               window->x11.handle,
                               XNFocusWindow,
                               window->x11.handle,
                               XNDestroyCallback,
                               &callback,
                               NULL);

    if (window->x11.ic)
    {
        XWindowAttributes attribs;
        XGetWindowAttributes(_glfw.x11.display, window->x11.handle, &attribs);

        unsigned long filter = 0;
        if (XGetICValues(window->x11.ic, XNFilterEvents, &filter, NULL) == NULL)
        {
            XSelectInput(_glfw.x11.display,
                         window->x11.handle,
                         attribs.your_event_mask | filter);
        }
    }
}]=]
    [=[void _glfwCreateInputContextX11(_GLFWwindow* window)
{
    XIMCallback callback;
    callback.callback = (XIMProc) inputContextDestroyCallback;
    callback.client_data = (XPointer) window;

    window->x11.ic = NULL;

    if (_glfw.x11.icicleImPreeditCallbacks &&
        g_icicleImeCallbacks.preeditDraw &&
        XVaCreateNestedList)
    {
        XIMCallback preeditStartCb;
        XIMCallback preeditDoneCb;
        XIMCallback preeditDrawCb;
        XIMCallback preeditCaretCb;
        preeditStartCb.client_data = (XPointer) window;
        preeditStartCb.callback = (XIMProc) (void (*)(void)) iciclePreeditStartCb;
        preeditDoneCb.client_data = (XPointer) window;
        preeditDoneCb.callback = (XIMProc) iciclePreeditDoneCb;
        preeditDrawCb.client_data = (XPointer) window;
        preeditDrawCb.callback = (XIMProc) iciclePreeditDrawCb;
        preeditCaretCb.client_data = (XPointer) window;
        preeditCaretCb.callback = (XIMProc) iciclePreeditCaretCb;

        XVaNestedList preeditAttr = XVaCreateNestedList(
            0,
            XNPreeditStartCallback, &preeditStartCb,
            XNPreeditDoneCallback, &preeditDoneCb,
            XNPreeditDrawCallback, &preeditDrawCb,
            XNPreeditCaretCallback, &preeditCaretCb,
            NULL);

        if (preeditAttr)
        {
            window->x11.ic = XCreateIC(_glfw.x11.im,
                                       XNInputStyle,
                                       XIMPreeditCallbacks | XIMStatusNothing,
                                       XNClientWindow,
                                       window->x11.handle,
                                       XNFocusWindow,
                                       window->x11.handle,
                                       XNDestroyCallback,
                                       &callback,
                                       XNPreeditAttributes,
                                       preeditAttr,
                                       NULL);
            XFree(preeditAttr);
        }
    }

    if (!window->x11.ic)
    {
        window->x11.ic = XCreateIC(_glfw.x11.im,
                                   XNInputStyle,
                                   XIMPreeditNothing | XIMStatusNothing,
                                   XNClientWindow,
                                   window->x11.handle,
                                   XNFocusWindow,
                                   window->x11.handle,
                                   XNDestroyCallback,
                                   &callback,
                                   NULL);
    }

    if (window->x11.ic)
    {
        XWindowAttributes attribs;
        XGetWindowAttributes(_glfw.x11.display, window->x11.handle, &attribs);

        unsigned long filter = 0;
        if (XGetICValues(window->x11.ic, XNFilterEvents, &filter, NULL) == NULL)
        {
            XSelectInput(_glfw.x11.display,
                         window->x11.handle,
                         attribs.your_event_mask | filter);
        }

        if (window->x11.icicleImeActive)
        {
            icicleUpdateSpotX11(window);
            XSetICFocus(window->x11.ic);
        }
        else
        {
            XUnsetICFocus(window->x11.ic);
        }
    }
}]=]
    _glfw_x11_patched "${_glfw_x11_patched}")
  string(FIND "${_glfw_x11_patched}" "icicle: x11 ime window" _win_a)
  string(FIND "${_glfw_x11_patched}" "g_icicleImeCallbacks.commit" _win_b)
  string(FIND "${_glfw_x11_patched}" "window->x11.icicleImeActive" _win_c)
  string(FIND "${_glfw_x11_patched}" "XIMPreeditCallbacks | XIMStatusNothing" _win_d)
  if(_win_a EQUAL -1 OR _win_b EQUAL -1 OR _win_c EQUAL -1 OR _win_d EQUAL -1)
    message(FATAL_ERROR "GLFW x11_window.c no longer matches the XIM IME patch.")
  endif()
  file(WRITE "${_glfw_x11_window}" "${_glfw_x11_patched}")
  set(_glfw_x11_src "${_glfw_x11_patched}")
endif()

if(NOT _glfw_x11_src MATCHES "int plain, const char\\* utf8")
  set(_glfw_x11_patched "${_glfw_x11_src}")
  string(REPLACE
    "int  (*commit)(GLFWwindow* window, unsigned int keycode, const char* utf8, int length);"
    "int  (*commit)(GLFWwindow* window, unsigned int keycode, int plain, const char* utf8, int length);"
    _glfw_x11_patched "${_glfw_x11_patched}")
  string(REPLACE
    "!g_icicleImeCallbacks.commit((GLFWwindow*) window, (unsigned int) keycode, chars, count)"
    "!g_icicleImeCallbacks.commit((GLFWwindow*) window, (unsigned int) keycode, (int) plain, chars, count)"
    _glfw_x11_patched "${_glfw_x11_patched}")
  string(FIND "${_glfw_x11_patched}" "int plain, const char* utf8" _plain_a)
  string(FIND "${_glfw_x11_patched}" "(int) plain, chars, count" _plain_b)
  if(_plain_a EQUAL -1 OR _plain_b EQUAL -1)
    message(FATAL_ERROR "GLFW x11_window.c no longer matches the XIM commit plain-flag patch.")
  endif()
  file(WRITE "${_glfw_x11_window}" "${_glfw_x11_patched}")
endif()

set(ICICLE_DESKTOP_SOURCES
  Src/ffi_api.cpp
  Src/restart.cpp
  Src/audio_miniaudio.cpp
  Src/window_glfw.cpp
  Src/vulkan_probe.cpp
  Src/vulkan_compute_upscaler.cpp
  Src/upscaler_registry.cpp
  Src/upscaler_xess.cpp
  Src/upscaler_dlss.cpp
  Src/upscaler_fsr.cpp
  Src/upscaler_directsr.cpp
)

if(APPLE)
  list(APPEND ICICLE_DESKTOP_SOURCES Src/upscaler_metalfx.mm)
  set_source_files_properties(Src/upscaler_metalfx.mm PROPERTIES COMPILE_OPTIONS "-fobjc-arc")
endif()

add_library(icicle_desktop SHARED ${ICICLE_DESKTOP_SOURCES})

target_include_directories(icicle_desktop PRIVATE
  "${CMAKE_CURRENT_SOURCE_DIR}/Src"
  "${miniaudio_SOURCE_DIR}"
)

target_compile_definitions(icicle_desktop PRIVATE
  VK_NO_PROTOTYPES
)

set_target_properties(icicle_desktop PROPERTIES
  OUTPUT_NAME "icicle_desktop"
  POSITION_INDEPENDENT_CODE ON
)
if(WIN32)
  set_target_properties(icicle_desktop PROPERTIES PREFIX "")
endif()

if(MSVC)
  target_compile_options(icicle_desktop PRIVATE /W4 /EHsc)
else()
  target_compile_options(icicle_desktop PRIVATE -Wall -Wextra -Wpedantic)
  set_source_files_properties(Src/audio_miniaudio.cpp PROPERTIES COMPILE_OPTIONS "-Wno-unused-function;-Wno-pedantic;-Wno-missing-field-initializers")
endif()

target_link_libraries(icicle_desktop PRIVATE glfw)

if(UNIX AND NOT APPLE)
  find_package(X11 REQUIRED)
  find_package(Threads REQUIRED)
  target_link_libraries(icicle_desktop PRIVATE dl m Threads::Threads ${X11_LIBRARIES})
elseif(APPLE)
  target_link_libraries(icicle_desktop PRIVATE
    "-framework Metal"
    "-framework MetalFX"
    "-framework Foundation"
    "-framework CoreAudio"
    "-framework AudioToolbox"
  )
elseif(WIN32)
  target_compile_definitions(icicle_desktop PRIVATE NOMINMAX WIN32_LEAN_AND_MEAN)
  if(MINGW)
    target_link_options(icicle_desktop PRIVATE -static -static-libgcc -static-libstdc++)
  endif()
  target_link_libraries(icicle_desktop PRIVATE d3d12 dxgi ole32 imm32)
endif()
