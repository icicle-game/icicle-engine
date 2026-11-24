/**
 * Switches for a test run: no Chromium sandbox (it needs a setuid helper); the real GPU through
 * ANGLE on Vulkan, with the page rasterized on the CPU (on Intel's Mesa Vulkan driver, rasterizing
 * a rounded box with a blurred shadow, such as a menu, crashes the GPU process and every WebGPU
 * device with it), or with WEBGPU_ADAPTER=swiftshader Chromium's CPU fallback, whose own Vulkan
 * must be SwiftShader too (on the system driver, lavapipe without a GPU, the compositor never
 * shows the viewport's frames); and without a display, headless with a real screen size (it is
 * 1×1 otherwise). The UI is in en-US, the language the tests read it in.
 */
export function electronTestArgs(): string[] {
  return [
    "--no-sandbox",
    "--lang=en-US",
    ...(process.env.WEBGPU_ADAPTER === "swiftshader"
      ? ["--use-angle=swiftshader", "--use-vulkan=swiftshader", "--enable-unsafe-webgpu"]
      : ["--use-angle=vulkan", "--disable-gpu-rasterization"]),
    ...(process.env.DISPLAY
      ? []
      : ["--ozone-platform=headless", "--ozone-override-screen-size=1280,800"]),
  ];
}
