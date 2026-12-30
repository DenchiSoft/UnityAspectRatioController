# UnityAspectRatioController
Unity script to enforce window aspect ratio for standalone **Windows** (32/64-bit) and **macOS** (Apple Silicon `arm64` + Intel `x86_64` Universal, macOS `11.0+`) builds.

<img src="https://raw.githubusercontent.com/DenchiSoft/UnityAspectRatioController/master/images/ex1.gif" width="372" > <img src="https://raw.githubusercontent.com/DenchiSoft/UnityAspectRatioController/master/images/ex2.gif" width="415" >

## How to use?
Add the MonoBehaviour `AspectRatioController.cs` to any GameObject in your scene (see included example scene). Copy the whole `Assets/AspectRatioController/` folder **including `.meta` files** so Unity preserves the macOS plugin import settings (`Plugins/macOS/AspectRatioControllerMac.bundle.meta`). Then set the desired aspect ratio and min/max resolution values in the Inspector.

## What does this do?
This script enforces the set aspect ratio for the Unity game window. That means that you can resize the window but it will always keep the aspect ratio you set.

You can also set min/max width and height in render pixels (`Screen.width` x `Screen.height`) for the game area (excluding the window title bar and borders).

- **Windows:** Intercepts window resize events (`WindowProc` callback via `user32.dll`) and resizes fullscreen via `Screen.SetResolution` with black bars if the monitor ratio differs. Supports configurable maximize behavior (`win32MaximizeBehavior` / `MaximizeBehavior` / `SetWin32MaximizeBehavior(Win32MaximizeBehavior)`: `NativeMaximize` or `EnterFullscreen`). Tested on Windows 10.
- **macOS:** Uses the precompiled Universal native AppKit plugin `AspectRatioControllerMac.bundle` (`NSWindow` properties + `NSNotificationCenter`, never replacing Unity's `NSWindow.delegate`) for live drag-locking, Retina/non-Retina backing-scale conversion, optional non-resizable lock (`allowWindowResize` / `SetWindowResizable(bool)`), and green-button/fullscreen control (`allowFullscreen` / `SetAllowFullscreen(bool)`). During macOS Spaces fullscreen or notch safe-area insets, `Camera.rect` letterboxes/pillarboxes cleanly with a solid-color backdrop camera (`letterboxOnAspectMismatch` / `LetterboxOnAspectMismatch` / `SetLetterboxEnabled(bool)`, `letterboxColor` / `LetterboxColor` / `SetLetterboxColor(Color)`, optional `targetCamera` / `TargetCamera` / `SetTargetCamera(Camera)`) while keeping the display at native resolution. `RenderedViewportSize` (and macOS fullscreen `resolutionChangedEvent` callbacks) reports the active letterboxed viewport pixels, and `RenderedViewportRect` exposes the matching normalized `[0..1]` viewport rectangle (`(0, 0, 1, 1)` when not letterboxed) for fitting overlay UI or custom masks.
- **Events:** Subscribe to `resolutionChangedEvent(int width, int height, bool isFullscreen)`, `viewportRectChangedEvent(Rect normalizedViewport)`, `fullscreenChangedEvent(bool isFullscreen)`, and `aspectRatioChangedEvent(float aspectWidth, float aspectHeight)`.

Make sure you activate "Resizable Window" in Player Settings if you want the window to be resizable. You might also want to uncheck unsupported aspect ratios under "Supported Aspect Ratios" in Player Settings.

## Building & Packaging Notes
- **Plug and play:** `Assets/AspectRatioController/Plugins/macOS/AspectRatioControllerMac.bundle` is precompiled (`x86_64` + `arm64`, min macOS `11.0`) and enabled only for `Standalone: OSXUniversal` (`Win`, `Win64`, `Linux`, `Linux64`, and `Editor` disabled). Windows builds ignore the bundle completely.
- **Windows vs macOS builds:** Direct macOS `.app` builds work on macOS (Mono and IL2CPP) and Mono-only from Windows (with `Mac Build Support`; set `chmod +x` on macOS). Unity does not cross-compile macOS IL2CPP from Windows.
- **Create Xcode Project:** Unity's **Create Xcode Project** export automatically places `AspectRatioControllerMac.bundle` in `PlugIns/`. On Unity `2021.3.x` with modern Xcode (e.g., Xcode `27.3`), raise the exported target's **macOS Deployment Target** from `10.13` to `12.0+` (or build `.app` directly from Unity).
- **Rebuilding the macOS plugin:** Source lives in `Assets/AspectRatioController/Native~/macOS/` (ignored by Unity due to trailing `~`). Rebuild with Xcode Command Line Tools via:
  ```bash
  bash AspectRatioControllerTest/Assets/AspectRatioController/Native~/macOS/build_macos_plugin.sh
  ```
- **Unity version compatibility:** The sample project targets **Unity `2021.3.45f1` LTS** and has also been verified building cleanly on **Unity `6000.7.0f1`**.
