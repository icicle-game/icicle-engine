/**
 * Switches for a test run: no Chromium sandbox (it needs a setuid helper); the real GPU through
 * ANGLE on Vulkan, or with WEBGPU_ADAPTER=swiftshader Chromium's CPU fallback, whose own Vulkan
 * must be SwiftShader too (on the system driver, lavapipe without a GPU, the compositor never
 * shows the viewport's frames); and without a display, headless with a real screen size (it is
 * 1×1 otherwise).
 */
export function electronTestArgs(): string[] {
  return [
    "--no-sandbox",
    ...(process.env.WEBGPU_ADAPTER === "swiftshader"
      ? ["--use-angle=swiftshader", "--use-vulkan=swiftshader", "--enable-unsafe-webgpu"]
      : ["--use-angle=vulkan"]),
    ...(process.env.DISPLAY
      ? []
      : ["--ozone-platform=headless", "--ozone-override-screen-size=1280,800"]),
  ];
}
