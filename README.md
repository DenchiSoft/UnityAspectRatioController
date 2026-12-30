# UnityAspectRatioController

A Unity MonoBehaviour that locks your standalone game window to a target aspect ratio on Windows (32/64-bit) and macOS (Apple Silicon `arm64` + Intel `x86_64`, macOS 11.0+).

### Windows preview

<img src="https://raw.githubusercontent.com/DenchiSoft/UnityAspectRatioController/master/images/ex1.gif" width="372" alt="Windows standalone window resizing while locked to 16:9"> <img src="https://raw.githubusercontent.com/DenchiSoft/UnityAspectRatioController/master/images/ex2.gif" width="415" alt="Windows standalone window switching aspect ratio from 16:9 to 20:9">

### macOS preview

| Aspect-locked resize (16:9) | Live aspect ratio changes |
|---|---|
| ![macOS window resizing smoothly while locked to 16:9](https://github.com/user-attachments/assets/cb5e012b-0039-4cc0-93ae-7857ce489fd4) | ![macOS window switching live between 20:9, 15:9, 4:3, and 16:9](https://github.com/user-attachments/assets/49be861e-374d-4361-9c8e-a358d1c71ab5) |

Fullscreen letterboxing and pillarboxing on a notched 16:10 display:

![macOS Spaces fullscreen switching from 16:9 to 15:6 letterbox and 4:3 pillarbox, then exiting to windowed mode](https://github.com/user-attachments/assets/f173d952-9fef-4adc-a539-c8c853460f51)

## How to use

Copy the whole `Assets/AspectRatioController/` folder into your project, including its `.meta` files so Unity keeps the macOS bundle import settings (`Plugins/macOS/AspectRatioControllerMac.bundle.meta`). Drop `AspectRatioController.cs` onto any GameObject in your scene, or open `Assets/AspectRatioController/Examples/AspectRatioControllerExample.unity` to try it out.

Turn on Resizable Window in Player Settings if you want players to drag-resize the window, and consider unchecking unsupported ratios under Supported Aspect Ratios.

## Custom Inspector

On Unity 2021.3 and newer, `Assets/AspectRatioController/Editor/AspectRatioControllerEditor.cs` replaces the default Inspector with a single-file UI Toolkit layout. Because it sits inside an `Editor/` folder, Unity leaves it out of player builds.

![Aspect Ratio Controller custom Inspector in Unity 2021.3 showing Aspect Ratio presets, Window Size Bounds, Window and Fullscreen, Windows, and macOS sections](https://github.com/user-attachments/assets/d278d291-846f-4ba1-9495-04b98a825077)

Generic settings live together at the top: aspect width and height (with a decimal/fraction readout, a swap button, and presets from `16:9` to `9:16`), min/max pixel bounds for the game area, and Allow Fullscreen. Platform-specific settings sit under their own Windows and macOS headers, and the Events foldout holds all four `UnityEvent` callbacks. During Play Mode, a status box shows the current screen size, fullscreen state, and active rendered viewport, with an Apply Ratio Now button.

## How it works on each platform

On Windows, the script subclasses the Unity window procedure (`GWLP_WNDPROC` via `user32.dll`) using static `StdCall` delegates marked with `[AOT.MonoPInvokeCallback]` so it works under both Mono and IL2CPP. Resizing clamps the client area (title bar and borders excluded) against both pixel limits intersected with the target ratio, and `DelayedQuit` restores the original `WindowProc` outside `WM_CLOSE` to avoid 32-bit shutdown crashes. You can pick what the maximize button does with `Win32MaximizeBehavior`: `NativeMaximize` (the default) lets Windows maximize normally via `IsZoomed` while still correcting off-aspect Aero Snap resizes, and `EnterFullscreen` maps `SC_MAXIMIZE` to `Screen.fullScreen = true` (deferred to `Update`) and hides `WS_MAXIMIZEBOX` when fullscreen is disallowed.

On macOS, it talks to a precompiled Universal AppKit plugin (`AspectRatioControllerMac.bundle`) using `NSWindow` properties and `NSNotificationCenter`, leaving Unity's `NSWindow.delegate` intact. That handles live drag-locking, Retina (2x) and non-Retina (1x) scaling, optional non-resizable locking, and green-button fullscreen control. In Spaces fullscreen or around notch safe-area insets, it leaves the display at native resolution and fits `Camera.rect` over a solid-color backdrop camera. Screen size tracking reads `Display.main.systemWidth` / `systemHeight` first and falls back to `Screen.currentResolution`.

Linux standalone is not implemented yet.

## Runtime API

| Member | Platform | What it does |
|---|---|---|
| `SetAspectRatio(float width, float height, bool apply)` | All | Updates the target ratio (finite values `> 0`) and optionally snaps the window right away. |
| `SetAllowFullscreen(bool allow)` | All | Allows or blocks fullscreen, exits immediately if blocked, and updates macOS zoom / Windows `WS_MAXIMIZEBOX`. |
| `SetWindowResizable(bool resizable)` | macOS | Locks or unlocks window dragging while keeping the ratio (Windows uses Player Settings). |
| `MaximizeBehavior` / `SetWin32MaximizeBehavior(Win32MaximizeBehavior)` | Windows | Switches between `NativeMaximize` and `EnterFullscreen`. |
| `LetterboxOnAspectMismatch` / `SetLetterboxEnabled(bool)` | macOS | Toggles fullscreen camera letterboxing and refreshes the viewport right away. |
| `LetterboxColor` / `SetLetterboxColor(Color)` | macOS | Sets the letterbox/pillarbox bar color. |
| `TargetCamera` / `SetTargetCamera(Camera)` | macOS | Picks which camera to letterbox. Passing `null` restores the old camera's `rect` and falls back to `Camera.main` or an active camera. |
| `RenderedViewportSize` (`Vector2Int`) | All | Active rendered pixels inside macOS fullscreen bars; matches `Screen.width x Screen.height` elsewhere. |
| `RenderedViewportRect` (`Rect`) | All | Normalized `[0..1]` rect matching `RenderedViewportSize`, or `(0, 0, 1, 1)` when not letterboxed. |

### Events

| Event | Signature | When it fires |
|---|---|---|
| `resolutionChangedEvent` | `UnityEvent<int, int, bool>` | Window or viewport size changes, or fullscreen toggles. Wrapped in `try/catch` inside Windows `WndProc` so a throwing listener logs instead of crashing. |
| `viewportRectChangedEvent` | `UnityEvent<Rect>` | Normalized viewport rect changes beyond `0.0001f`. Handy for UI Toolkit (`PanelSettings`) or `ScreenSpaceOverlay` canvases, which ignore `Camera.rect`. |
| `fullscreenChangedEvent` | `UnityEvent<bool>` | Fullscreen state changes on Windows, macOS, or in the Editor (deduped). |
| `aspectRatioChangedEvent` | `UnityEvent<float, float>` | Target width or height changes, or falls back from invalid serialized values. |

## Building and packaging notes

`AspectRatioControllerMac.bundle` is already compiled for `x86_64` and `arm64` (minimum macOS 11.0) and is enabled only for `Standalone: OSXUniversal`. Windows, Linux, and Editor builds ignore it. You can build macOS `.app` players on macOS with Mono or IL2CPP, or Mono-only from Windows with Mac Build Support (run `chmod +x` on the executable on macOS). Unity does not cross-compile macOS IL2CPP from Windows.

When you export a `.unitypackage`, Unity skips folders ending in `~`, so `Native~/` will not be inside the package while the compiled bundle is. If you use Create Xcode Project on macOS, Unity places the bundle in `PlugIns/` automatically, though on Unity 2021.3 with newer Xcode (tested with Xcode 27.3) you will need to raise the exported target's macOS Deployment Target from `10.13` to `12.0+` or build the `.app` directly from Unity.

The native source lives under `Assets/AspectRatioController/Native~/macOS/`. With Xcode Command Line Tools installed, you can rebuild the Universal bundle with:

```bash
bash AspectRatioControllerTest/Assets/AspectRatioController/Native~/macOS/build_macos_plugin.sh
```

The example project targets Unity `2021.3.45f1` LTS and also builds cleanly on Unity `6000.7.0f1` (including URP `17.7.0` Camera Stacks).

## Known caveats

If you use a URP Camera Stack and `Main Camera` is untagged, assign `Target Camera` explicitly so letterboxing does not pick up an Overlay camera. During macOS fullscreen letterboxing, UI Toolkit (`PanelSettings`) and `ScreenSpaceOverlay` canvases ignore `Camera.rect`, so listen to `viewportRectChangedEvent` or read `RenderedViewportRect` to keep HUD elements inside the active frame.

The macOS side has been tested live on Unity `2021.3.45f1` (Mono and IL2CPP, `macRetinaSupport: 1` and `0`) and `6000.7.0f1` (URP) on a single internal Retina display; dragging between 1x and 2x external monitors has not been tested yet. The original script was tested on Windows 10, while the recent Windows IL2CPP and `Win32MaximizeBehavior` updates have only been compile-checked (Unity `2021.3.45f1` and `6000.7.0f1`) and statically reviewed. See PR #8 for the open Windows hardware test checklist.
