using UnityEngine;
using System;
using System.Collections;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine.Events;

/// <summary>
/// This script enforces the set aspect ratio for the Unity game window. That means that you can resize the window but
/// it will always keep the aspect ratio you set.
/// 
/// This is done by intercepting window resize events (WindowProc callback) and modifying them accordingly.
/// You can also set a min/max width and height in pixel for the window.
/// Both the aspect ratio and the min/max resolutions refer to the game area, so, as you'd expect, the window
/// title bar and borders aren't included.
///
/// This script will also enforce the aspect ratio when the application is in fullscreen. When you switch to fullscreen,
/// the application will automatically be set to the maximum possible resolution on the current monitor while still keeping
/// the aspect ratio. If the monitor doesn't have the same aspect ratio, black bars will be added to the left/right or top/bottom.
///
/// Make sure you activate "Resizable Window" in the player settings, otherwise your window won't be resizable.
/// You might also want to uncheck all unsupported aspect ratios under "Supported Aspect Ratios" in the player settings.
/// 
/// NOTE: This uses WinAPI, so it will only work on Windows. Tested on Windows 10, but should work on all recent versions.
///
/// NOTE: On macOS, native NSWindow constraints handle windowed aspect locking, with Camera.rect
/// letterboxing as a fallback during native fullscreen on mismatched or notched displays.
/// </summary>
public class AspectRatioController : MonoBehaviour
{
    /// <summary>
    /// This event gets triggered every time the window resolution changes or the user toggles fullscreen.
    /// The parameters are the new width, height and fullscreen state (true means fullscreen).
    /// </summary>
    public ResolutionChangedEvent resolutionChangedEvent;
    [Serializable]
    public class ResolutionChangedEvent : UnityEvent<int, int, bool> { }

    public ViewportRectChangedEvent viewportRectChangedEvent;
    [Serializable]
    public class ViewportRectChangedEvent : UnityEvent<Rect> { }

    public FullscreenChangedEvent fullscreenChangedEvent;
    [Serializable]
    public class FullscreenChangedEvent : UnityEvent<bool> { }

    public AspectRatioChangedEvent aspectRatioChangedEvent;
    [Serializable]
    public class AspectRatioChangedEvent : UnityEvent<float, float> { }

    public enum Win32MaximizeBehavior
    {
        NativeMaximize = 0,
        EnterFullscreen = 1
    }

    // If false, switching to fullscreen is blocked.
    [SerializeField]
    private bool allowFullscreen = true;

    // macOS only; Windows resizing stays controlled by the Player Settings toggle.
    [SerializeField]
    private bool allowWindowResize = true;

    [SerializeField]
    private Win32MaximizeBehavior win32MaximizeBehavior = Win32MaximizeBehavior.NativeMaximize;

    public Win32MaximizeBehavior MaximizeBehavior => win32MaximizeBehavior;

    // Aspect ratio width and height.
    [SerializeField]
    private float aspectRatioWidth  = 16;
    [SerializeField]
    private float aspectRatioHeight = 9;

    // Minimum and maximum values for window width/height in pixel.
    [SerializeField]
    private int minWidthPixel  = 512;
    [SerializeField]
    private int minHeightPixel = 512;
    [SerializeField]
    private int maxWidthPixel  = 2048;
    [SerializeField]
    private int maxHeightPixel = 2048;

    // macOS fallback letterboxing for fullscreen aspect mismatch or notch safe-area insets.
    [SerializeField]
    private bool letterboxOnAspectMismatch = true;

    [SerializeField]
    private Color letterboxColor = Color.black;

    // Optional camera override when Main Camera is untagged.
    [SerializeField]
    private Camera targetCamera;

    public bool LetterboxOnAspectMismatch => letterboxOnAspectMismatch;
    public Color LetterboxColor => letterboxColor;
    public Camera TargetCamera => targetCamera;

    private const float DEFAULT_ASPECT_WIDTH  = 16f;
    private const float DEFAULT_ASPECT_HEIGHT = 9f;

    // Currently locked aspect ratio.
    private float aspect;

    // Width and height of game area. This does not include borders and the window title bar.
    // The values are set once the window is resized by the user.
    private int setWidth  = -1;
    private int setHeight = -1;

    // Fullscreen state at last frame.
    private bool wasFullscreenLastFrame;

    // Tracks last notified event state to prevent duplicate callbacks.
    private Rect lastNotifiedViewportRect = new Rect(0f, 0f, 1f, 1f);
    private bool hasNotifiedFullscreen;
    private bool lastNotifiedFullscreen;

    // Is the AspectRatioController initialized?
    // Gets set to true once the WindowProc callback is registered.
#pragma warning disable 0169
    private bool started;
#pragma warning restore 0169

    // Width and heigh of active monitor. This is the monitor the window is currently on.
    private int pixelHeightOfCurrentScreen;
    private int pixelWidthOfCurrentScreen;

#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
    // Gets set to true once user requests the appliaction to be terminated.
    private bool quitStarted;
#endif

    // WinAPI related definitions.
    #region WINAPI
#if UNITY_STANDALONE_WIN && !UNITY_EDITOR

    // The WM_SIZING message is sent to a window through the WindowProc callback
    // when the window is resized.
    private const int WM_SIZING = 0x214;
    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_MAXIMIZE = 0xF030;

    // Parameters for WM_SIZING message.
    private const int WMSZ_LEFT    = 1;
    private const int WMSZ_RIGHT   = 2;
    private const int WMSZ_TOP     = 3;
    private const int WMSZ_BOTTOM  = 6;

    // Retreives pointer to WindowProc function.
    private const int GWLP_WNDPROC = -4;
    private const int GWL_STYLE = -16;
    private const int WS_MAXIMIZEBOX = 0x00010000;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    // Retrieves the thread identifier of the calling thread.
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    // Retrieves the name of the class to which the specified window belongs.
    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    // Enumerates all nonchild windows associated with a thread by passing the handle to
    // each window, in turn, to an application-defined callback function.
    [DllImport("user32.dll")]
    private static extern bool EnumThreadWindows(uint dwThreadId, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    // Passes message information to the specified window procedure.
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    // Retrieves the dimensions of the bounding rectangle of the specified window.
    // The dimensions are given in screen coordinates that are relative to the upper-left corner of the screen.
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hwnd, ref RECT lpRect);

    // Retrieves the coordinates of a window's client area. The client coordinates specify the upper-left
    // and lower-right corners of the client area. Because client coordinates are relative to the upper-left
    // corner of a window's client area, the coordinates of the upper-left corner are (0,0).
    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, ref RECT lpRect);

    // Changes an attribute of the specified window. The function also sets the 32-bit (long) value
    // at the specified offset into the extra window memory.
    [DllImport("user32.dll", EntryPoint = "SetWindowLong", CharSet = CharSet.Auto)]
    private static extern IntPtr SetWindowLong32(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    // Changes an attribute of the specified window. The function also sets a value at the specified
    // offset in the extra window memory. 
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", CharSet = CharSet.Auto)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    // GWL_STYLE is a 32-bit slot on both 32-bit and 64-bit Windows.
    [DllImport("user32.dll", EntryPoint = "GetWindowLong", CharSet = CharSet.Auto)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong", CharSet = CharSet.Auto)]
    private static extern int SetWindowLongStyle(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    // Name of the Unity window class used to find the window handle.
    private const string UNITY_WND_CLASSNAME = "UnityWndClass";

    // Cached static delegates are required for IL2CPP reverse P/Invoke marshaling.
    private static readonly EnumWindowsProc s_enumWindowsDelegate = EnumWindowsCallback;
    private static readonly WndProcDelegate s_wndProcDelegate = WndProcCallback;

    private static AspectRatioController s_instance;
    private static IntPtr s_foundHWnd;
    private static IntPtr s_lastOldWndProcPtr;

    private IntPtr unityHWnd;
    private IntPtr oldWndProcPtr;
    private IntPtr newWndProcPtr;
    private bool wndProcHooked;
    private bool maximizeBoxDisabledByPlugin;
    private bool pendingFullscreenFromMaximize;
    private bool lastAllowFullscreen;
    private Win32MaximizeBehavior lastMaximizeBehavior;

    /// <summary>
    /// WinAPI RECT definition.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

#endif
    #endregion

    // macOS native plugin related definitions.
    #region MACOS_NATIVE
#if UNITY_STANDALONE_OSX && !UNITY_EDITOR

    private const string MAC_PLUGIN_NAME = "AspectRatioControllerMac";

    [DllImport(MAC_PLUGIN_NAME)]
    private static extern void ARC_Mac_Configure(double aspectW, double aspectH, int minWidthPx, int minHeightPx, int maxWidthPx, int maxHeightPx, int allowResize, int allowFullscreen, int snapNow);

    [DllImport(MAC_PLUGIN_NAME)]
    private static extern void ARC_Mac_SetUnityPixelSize(int unityWidthPx, int unityHeightPx);

    [DllImport(MAC_PLUGIN_NAME)]
    private static extern void ARC_Mac_SetUnityFullScreen(int isUnityFullScreen);

    [DllImport(MAC_PLUGIN_NAME)]
    private static extern int ARC_Mac_GetWindowMetrics(out int outPixelW, out int outPixelH, out int outNativeFullScreen, out double outScale, out int outChangedFlags);

    [DllImport(MAC_PLUGIN_NAME)]
    private static extern void ARC_Mac_Shutdown();

    // outChangedFlags bits from ARC_Mac_GetWindowMetrics.
    private const int MAC_CHANGED_FLAG_FULLSCREEN_EXITED  = 4;
    private const int MAC_CHANGED_FLAG_FULLSCREEN_ENTERED = 8;

    private bool macNativeFullScreen;
    private int macLastFullscreenWidth  = -1;
    private int macLastFullscreenHeight = -1;
    private Vector2Int macRenderedViewportSize;
    private Rect macRenderedViewportRect = new Rect(0f, 0f, 1f, 1f);

    // Throttle disallowed-fullscreen exits to avoid per-frame Screen API chatter mid-transition.
    private float macNextFullscreenBlockAttemptTime = -1f;

    private Camera macLetterboxCamera;
    private Camera macLetterboxedCamera;
    private Rect macOriginalCameraRect;
    private bool macCameraRectSaved;
    private bool macShutdownDone;

#endif
    #endregion

    /// <summary>
    /// Active rendered viewport size in pixels. On macOS fullscreen letterboxing this reflects
    /// the Camera.rect viewport inside the black bars; elsewhere it matches Screen.width x Screen.height.
    /// </summary>
    public Vector2Int RenderedViewportSize
    {
        get
        {
#if UNITY_STANDALONE_OSX && !UNITY_EDITOR
            if (macRenderedViewportSize.x > 0 && macRenderedViewportSize.y > 0)
            {
                return macRenderedViewportSize;
            }
#endif
            return new Vector2Int(Screen.width, Screen.height);
        }
    }

    /// <summary>
    /// Normalized [0..1] active viewport rectangle matching RenderedViewportSize.
    /// Returns (0, 0, 1, 1) when letterboxing is inactive.
    /// </summary>
    public Rect RenderedViewportRect
    {
        get
        {
#if UNITY_STANDALONE_OSX && !UNITY_EDITOR
            if (macRenderedViewportRect.width > 0f && macRenderedViewportRect.height > 0f)
            {
                return macRenderedViewportRect;
            }
#endif
            return new Rect(0f, 0f, 1f, 1f);
        }
    }

    /// <summary>
    /// Called by Unity.
    /// </summary>
    void Start()
    {
        // Don't register WindowProc callback in Unity editor, because it would refer to the
        // Unity editor window, not the actual game window.
        if (Application.isEditor)
        {
            return;
        }

#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
        s_foundHWnd = IntPtr.Zero;
        EnumThreadWindows(GetCurrentThreadId(), s_enumWindowsDelegate, IntPtr.Zero);
        unityHWnd = s_foundHWnd;
        s_foundHWnd = IntPtr.Zero;

        if (unityHWnd == IntPtr.Zero)
        {
            Debug.LogWarning("AspectRatioController: could not locate Unity window handle.");
            return;
        }

        RefreshAspectRatio();

        if (s_instance != null && s_instance != this)
        {
            s_instance.UnhookWndProc();
        }

        Application.wantsToQuit += ApplicationWantsToQuit;

        SetAspectRatio(aspectRatioWidth, aspectRatioHeight, true);
        wasFullscreenLastFrame = Screen.fullScreen;
        if (!Screen.fullScreen)
        {
            setWidth = Screen.width;
            setHeight = Mathf.Max(1, Mathf.RoundToInt(Screen.width / aspect));
        }

        s_instance = this;

        if (!wndProcHooked && oldWndProcPtr == IntPtr.Zero)
        {
            newWndProcPtr = Marshal.GetFunctionPointerForDelegate(s_wndProcDelegate);
            IntPtr previousWndProc = SetWindowLong(unityHWnd, GWLP_WNDPROC, newWndProcPtr);
            if (previousWndProc != IntPtr.Zero && previousWndProc != newWndProcPtr)
            {
                oldWndProcPtr = previousWndProc;
                s_lastOldWndProcPtr = previousWndProc;
                wndProcHooked = true;
            }
            else
            {
                // Avoid storing our own callback as oldWndProcPtr, which would recurse infinitely.
                s_instance = null;
                Application.wantsToQuit -= ApplicationWantsToQuit;
                Debug.LogWarning("AspectRatioController: failed to subclass Unity window procedure.");
                return;
            }
        }

        SyncMaximizeBoxStyle();
        hasNotifiedFullscreen = true;
        lastNotifiedFullscreen = Screen.fullScreen;
        started = true;
#elif UNITY_STANDALONE_OSX && !UNITY_EDITOR
        RefreshAspectRatio();

        wasFullscreenLastFrame = Screen.fullScreen;
        UpdateMacCurrentScreenSize();
        macRenderedViewportSize = new Vector2Int(Screen.width, Screen.height);
        macRenderedViewportRect = new Rect(0f, 0f, 1f, 1f);
        lastNotifiedViewportRect = new Rect(0f, 0f, 1f, 1f);

        if (!Screen.fullScreen)
        {
            setWidth = Screen.width;
            setHeight = Screen.height;
        }

        // Push initial pixel dimensions and snap the windowed frame once.
        ARC_Mac_SetUnityFullScreen(Screen.fullScreen ? 1 : 0);
        ARC_Mac_SetUnityPixelSize(Screen.width, Screen.height);
        ARC_Mac_Configure(aspectRatioWidth, aspectRatioHeight, minWidthPixel, minHeightPixel, maxWidthPixel, maxHeightPixel, allowWindowResize ? 1 : 0, allowFullscreen ? 1 : 0, Screen.fullScreen ? 0 : 1);

        Application.wantsToQuit += ApplicationWantsToQuit;

        int nativePixelWidth;
        int nativePixelHeight;
        int nativeFullScreen;
        double nativeScale;
        int changedFlags;
        if (ARC_Mac_GetWindowMetrics(out nativePixelWidth, out nativePixelHeight, out nativeFullScreen, out nativeScale, out changedFlags) != 0)
        {
            macNativeFullScreen = nativeFullScreen != 0;
        }

        hasNotifiedFullscreen = true;
        lastNotifiedFullscreen = Screen.fullScreen || macNativeFullScreen;
        started = true;
#endif
    }

    /// <summary>
    /// Sets the target aspect ratio to the given aspect ratio.
    /// </summary>
    /// <param name="newAspectWidth">New width of the aspect ratio.</param>
    /// <param name="newAspectHeight">New height of the aspect ratio.</param>
    /// <param name="apply">If true, the current window resolution is immediately adjusted to match the new
    /// aspect ratio. If false, this is only done the next time the window is resized manually.</param>
    public void SetAspectRatio(float newAspectWidth, float newAspectHeight, bool apply)
    {
        float newAspect = newAspectWidth / newAspectHeight;
        if (!IsValidAspectValue(newAspectWidth) || !IsValidAspectValue(newAspectHeight) || !IsValidAspectValue(newAspect))
        {
            Debug.LogWarning("[AspectRatioController] SetAspectRatio was called with an invalid aspect ratio (" + newAspectWidth + ":" + newAspectHeight + "). The aspect ratio width and height must be greater than zero.");
            return;
        }

        bool changed = Mathf.Abs(newAspectWidth - aspectRatioWidth) > 0.0001f
            || Mathf.Abs(newAspectHeight - aspectRatioHeight) > 0.0001f;

        // Calculate new aspect ratio.
        aspectRatioWidth = newAspectWidth;
        aspectRatioHeight = newAspectHeight;
        aspect = newAspect;

#if UNITY_STANDALONE_OSX && !UNITY_EDITOR
        // Snap via the native plugin only while windowed and requested.
        if (started)
        {
            ARC_Mac_Configure(aspectRatioWidth, aspectRatioHeight, minWidthPixel, minHeightPixel, maxWidthPixel, maxHeightPixel, allowWindowResize ? 1 : 0, allowFullscreen ? 1 : 0, (apply && !Screen.fullScreen && !macNativeFullScreen) ? 1 : 0);
        }
#else
        // If requested, adjust resolution to match aspect ratio (this triggers WindowProc callback).
        if (apply)
        {
            Screen.SetResolution(Screen.width, Mathf.RoundToInt(Screen.width / aspect), Screen.fullScreen);
        }
#endif

        if (changed)
        {
            RaiseAspectRatioChanged(aspectRatioWidth, aspectRatioHeight);
        }
    }

    /// <summary>
    /// Allows or disallows window resizing on macOS while keeping the target aspect ratio.
    /// </summary>
    public void SetWindowResizable(bool resizable)
    {
        allowWindowResize = resizable;

#if UNITY_STANDALONE_OSX && !UNITY_EDITOR
        if (started)
        {
            ARC_Mac_Configure(aspectRatioWidth, aspectRatioHeight, minWidthPixel, minHeightPixel, maxWidthPixel, maxHeightPixel, allowWindowResize ? 1 : 0, allowFullscreen ? 1 : 0, 0);
        }
#endif
    }

    /// <summary>
    /// Allows or disallows fullscreen switching; exits fullscreen immediately if disallowed.
    /// </summary>
    public void SetAllowFullscreen(bool allow)
    {
        allowFullscreen = allow;

        if (!allowFullscreen && Screen.fullScreen)
        {
            Screen.fullScreen = false;
        }

#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
        if (started)
        {
            SyncMaximizeBoxStyle();
        }
#elif UNITY_STANDALONE_OSX && !UNITY_EDITOR
        if (started)
        {
            ARC_Mac_Configure(aspectRatioWidth, aspectRatioHeight, minWidthPixel, minHeightPixel, maxWidthPixel, maxHeightPixel, allowWindowResize ? 1 : 0, allowFullscreen ? 1 : 0, 0);
        }
#endif
    }

    public void SetWin32MaximizeBehavior(Win32MaximizeBehavior behavior)
    {
        win32MaximizeBehavior = behavior;
#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
        if (behavior != Win32MaximizeBehavior.EnterFullscreen)
        {
            pendingFullscreenFromMaximize = false;
        }
        SyncMaximizeBoxStyle();
#endif
    }

    public void SetLetterboxEnabled(bool enabled)
    {
        letterboxOnAspectMismatch = enabled;
#if UNITY_STANDALONE_OSX && !UNITY_EDITOR
        if (started)
        {
            UpdateCameraLetterbox();
        }
#endif
    }

    public void SetLetterboxColor(Color color)
    {
        letterboxColor = color;
#if UNITY_STANDALONE_OSX && !UNITY_EDITOR
        if (started)
        {
            UpdateCameraLetterbox();
        }
#endif
    }

    public void SetTargetCamera(Camera camera)
    {
        targetCamera = camera;
#if UNITY_STANDALONE_OSX && !UNITY_EDITOR
        if (started)
        {
            UpdateCameraLetterbox();
        }
#endif
    }

    private static bool IsValidAspectValue(float value)
    {
        return value > 0f && !float.IsNaN(value) && !float.IsInfinity(value);
    }

    private void RefreshAspectRatio()
    {
        float candidateAspect = aspectRatioWidth / aspectRatioHeight;
        if (!IsValidAspectValue(aspectRatioWidth) || !IsValidAspectValue(aspectRatioHeight) || !IsValidAspectValue(candidateAspect))
        {
            Debug.LogWarning("[AspectRatioController] The aspect ratio width and height must be greater than zero. Falling back to " + DEFAULT_ASPECT_WIDTH + ":" + DEFAULT_ASPECT_HEIGHT + ".");
            aspectRatioWidth = DEFAULT_ASPECT_WIDTH;
            aspectRatioHeight = DEFAULT_ASPECT_HEIGHT;
            aspect = aspectRatioWidth / aspectRatioHeight;
            RaiseAspectRatioChanged(aspectRatioWidth, aspectRatioHeight);
            return;
        }

        aspect = candidateAspect;
    }

    private void GetEffectiveWidthBounds(out int effectiveMinWidth, out int effectiveMaxWidth)
    {
        int minW = Mathf.Max(1, minWidthPixel);
        int minH = Mathf.Max(1, minHeightPixel);
        int maxW = Mathf.Max(minW, maxWidthPixel);
        int maxH = Mathf.Max(minH, maxHeightPixel);

        effectiveMinWidth = Mathf.Max(1, Mathf.RoundToInt(Mathf.Max(minW, minH * aspect)));
        effectiveMaxWidth = Mathf.RoundToInt(Mathf.Min(maxW, maxH * aspect));
        if (effectiveMinWidth > effectiveMaxWidth)
        {
            effectiveMinWidth = Mathf.Max(1, aspect >= 1f ? minW : Mathf.RoundToInt(minH * aspect));
            effectiveMaxWidth = aspect >= 1f ? maxW : Mathf.RoundToInt(maxH * aspect);
        }
        effectiveMaxWidth = Mathf.Max(effectiveMinWidth, effectiveMaxWidth);
    }

    // Clamps and refits a cached window resolution to the active aspect ratio.
    private void FitResolutionToAspect(ref int width, ref int height)
    {
        if (!IsValidAspectValue(aspect))
        {
            return;
        }

        int effectiveMinW;
        int effectiveMaxW;
        GetEffectiveWidthBounds(out effectiveMinW, out effectiveMaxW);

        width = Mathf.Clamp(width, effectiveMinW, effectiveMaxW);
        height = Mathf.Max(1, Mathf.RoundToInt(width / aspect));
    }

    private void RaiseResolutionChanged(int width, int height, bool fullscreen)
    {
        resolutionChangedEvent?.Invoke(width, height, fullscreen);
    }

    private void RaiseViewportRectChanged(Rect viewport)
    {
        if (Mathf.Abs(viewport.x - lastNotifiedViewportRect.x) <= 0.0001f
            && Mathf.Abs(viewport.y - lastNotifiedViewportRect.y) <= 0.0001f
            && Mathf.Abs(viewport.width - lastNotifiedViewportRect.width) <= 0.0001f
            && Mathf.Abs(viewport.height - lastNotifiedViewportRect.height) <= 0.0001f)
        {
            return;
        }

        lastNotifiedViewportRect = viewport;
        viewportRectChangedEvent?.Invoke(viewport);
    }

    private void RaiseFullscreenChanged(bool isFullscreen)
    {
        if (hasNotifiedFullscreen && lastNotifiedFullscreen == isFullscreen)
        {
            return;
        }

        hasNotifiedFullscreen = true;
        lastNotifiedFullscreen = isFullscreen;
        fullscreenChangedEvent?.Invoke(isFullscreen);
    }

    private void RaiseAspectRatioChanged(float width, float height)
    {
        aspectRatioChangedEvent?.Invoke(width, height);
    }

#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
    [AOT.MonoPInvokeCallback(typeof(EnumWindowsProc))]
    private static bool EnumWindowsCallback(IntPtr hWnd, IntPtr lParam)
    {
        var classText = new StringBuilder(256);
        int length = GetClassName(hWnd, classText, classText.Capacity);

        if (length > 0 && classText.ToString() == UNITY_WND_CLASSNAME)
        {
            s_foundHWnd = hWnd;
            return false;
        }
        return true;
    }

    [AOT.MonoPInvokeCallback(typeof(WndProcDelegate))]
    private static IntPtr WndProcCallback(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        AspectRatioController instance = s_instance;
        IntPtr prevWndProc = instance != null && instance.oldWndProcPtr != IntPtr.Zero
            ? instance.oldWndProcPtr
            : s_lastOldWndProcPtr;

        if (msg == WM_SYSCOMMAND
            && ((wParam.ToInt64() & 0xFFF0) == SC_MAXIMIZE)
            && instance != null
            && instance.win32MaximizeBehavior == Win32MaximizeBehavior.EnterFullscreen)
        {
            // Defer Screen.fullScreen change to Update() instead of calling Unity APIs from WndProc.
            if (instance.allowFullscreen)
            {
                instance.pendingFullscreenFromMaximize = true;
            }
            return IntPtr.Zero;
        }

        if (msg == WM_SIZING && instance != null)
        {
            instance.HandleSizingMessage(lParam, wParam);
        }

        return prevWndProc != IntPtr.Zero
            ? CallWindowProc(prevWndProc, hWnd, msg, wParam, lParam)
            : IntPtr.Zero;
    }

    private void HandleSizingMessage(IntPtr lParam, IntPtr wParam)
    {
        if (lParam == IntPtr.Zero || unityHWnd == IntPtr.Zero || !IsValidAspectValue(aspect))
        {
            return;
        }

        RECT rc = Marshal.PtrToStructure<RECT>(lParam);

        RECT windowRect = new RECT();
        GetWindowRect(unityHWnd, ref windowRect);

        RECT clientRect = new RECT();
        GetClientRect(unityHWnd, ref clientRect);

        int borderWidth = windowRect.Right - windowRect.Left - (clientRect.Right - clientRect.Left);
        int borderHeight = windowRect.Bottom - windowRect.Top - (clientRect.Bottom - clientRect.Top);

        rc.Right -= borderWidth;
        rc.Bottom -= borderHeight;

        int effectiveMinW;
        int effectiveMaxW;
        GetEffectiveWidthBounds(out effectiveMinW, out effectiveMaxW);

        int effectiveMinH = Mathf.Max(1, Mathf.RoundToInt(effectiveMinW / aspect));
        int effectiveMaxH = Mathf.Max(effectiveMinH, Mathf.RoundToInt(effectiveMaxW / aspect));

        int newWidth = Mathf.Clamp(rc.Right - rc.Left, effectiveMinW, effectiveMaxW);
        int newHeight = Mathf.Clamp(rc.Bottom - rc.Top, effectiveMinH, effectiveMaxH);

        switch (wParam.ToInt32())
        {
            case WMSZ_LEFT:
                rc.Left = rc.Right - newWidth;
                rc.Bottom = rc.Top + Mathf.RoundToInt(newWidth / aspect);
                break;
            case WMSZ_RIGHT:
                rc.Right = rc.Left + newWidth;
                rc.Bottom = rc.Top + Mathf.RoundToInt(newWidth / aspect);
                break;
            case WMSZ_TOP:
                rc.Top = rc.Bottom - newHeight;
                rc.Right = rc.Left + Mathf.RoundToInt(newHeight * aspect);
                break;
            case WMSZ_BOTTOM:
                rc.Bottom = rc.Top + newHeight;
                rc.Right = rc.Left + Mathf.RoundToInt(newHeight * aspect);
                break;
            case WMSZ_RIGHT + WMSZ_BOTTOM:
                rc.Right = rc.Left + newWidth;
                rc.Bottom = rc.Top + Mathf.RoundToInt(newWidth / aspect);
                break;
            case WMSZ_RIGHT + WMSZ_TOP:
                rc.Right = rc.Left + newWidth;
                rc.Top = rc.Bottom - Mathf.RoundToInt(newWidth / aspect);
                break;
            case WMSZ_LEFT + WMSZ_BOTTOM:
                rc.Left = rc.Right - newWidth;
                rc.Bottom = rc.Top + Mathf.RoundToInt(newWidth / aspect);
                break;
            case WMSZ_LEFT + WMSZ_TOP:
                rc.Left = rc.Right - newWidth;
                rc.Top = rc.Bottom - Mathf.RoundToInt(newWidth / aspect);
                break;
        }

        setWidth = rc.Right - rc.Left;
        setHeight = rc.Bottom - rc.Top;

        rc.Right += borderWidth;
        rc.Bottom += borderHeight;

        // Prevent managed listener exceptions from unwinding across native WndProc frames.
        try
        {
            RaiseResolutionChanged(setWidth, setHeight, Screen.fullScreen);
        }
        catch (Exception e)
        {
            Debug.LogException(e);
        }

        // lParam points to an OS-owned RECT buffer, so never free existing data.
        Marshal.StructureToPtr(rc, lParam, false);
    }
#endif

    /// <summary>
    /// Called by Unity.
    /// </summary>
    void Update()
    {
#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
        if (!started || unityHWnd == IntPtr.Zero)
        {
            return;
        }

        if (allowFullscreen != lastAllowFullscreen || win32MaximizeBehavior != lastMaximizeBehavior)
        {
            SyncMaximizeBoxStyle();
        }

        if (pendingFullscreenFromMaximize)
        {
            pendingFullscreenFromMaximize = false;
            if (allowFullscreen && !Screen.fullScreen)
            {
                Screen.fullScreen = true;
            }
        }

        if (!allowFullscreen && Screen.fullScreen)
        {
            Screen.fullScreen = false;
        }

        if (Screen.fullScreen && !wasFullscreenLastFrame)
        {
            if (pixelWidthOfCurrentScreen <= 0 || pixelHeightOfCurrentScreen <= 0)
            {
                pixelWidthOfCurrentScreen = Screen.currentResolution.width;
                pixelHeightOfCurrentScreen = Screen.currentResolution.height;
            }

            if (pixelWidthOfCurrentScreen > 0 && pixelHeightOfCurrentScreen > 0 && IsValidAspectValue(aspect))
            {
                int height;
                int width;
                bool blackBarsLeftRight = aspect < (float) pixelWidthOfCurrentScreen / pixelHeightOfCurrentScreen;

                if (blackBarsLeftRight)
                {
                    height = pixelHeightOfCurrentScreen;
                    width = Mathf.RoundToInt(pixelHeightOfCurrentScreen * aspect);
                }
                else
                {
                    width = pixelWidthOfCurrentScreen;
                    height = Mathf.RoundToInt(pixelWidthOfCurrentScreen / aspect);
                }

                Screen.SetResolution(width, height, true);
                RaiseResolutionChanged(width, height, true);
            }
        }
        else if (!Screen.fullScreen && wasFullscreenLastFrame)
        {
            if (setWidth > 0 && setHeight > 0 && IsValidAspectValue(aspect))
            {
                FitResolutionToAspect(ref setWidth, ref setHeight);
                Screen.SetResolution(setWidth, setHeight, false);
                RaiseResolutionChanged(setWidth, setHeight, false);
            }
        }
        else if (!Screen.fullScreen && !IsZoomed(unityHWnd) && setWidth != -1 && setHeight != -1 && (Screen.width != setWidth || Screen.height != setHeight))
        {
            // Skip Aero Snap correction while maximized so native maximize stays intact.
            if (!IsAspectRatioValid(Screen.width, Screen.height))
            {
                setWidth = Mathf.RoundToInt(Screen.height * aspect);
                FitResolutionToAspect(ref setWidth, ref setHeight);
                Screen.SetResolution(setWidth, setHeight, Screen.fullScreen);
                RaiseResolutionChanged(setWidth, setHeight, Screen.fullScreen);
            }

            bool IsAspectRatioValid(int screenWidth, int screenHeight)
            {
                if (screenHeight <= 0 || !IsValidAspectValue(aspect))
                {
                    return true;
                }

                float currentAspectRatio = (float)screenWidth / screenHeight;
                float tolerance = 0.01f;
                return Mathf.Abs(currentAspectRatio - aspect) <= tolerance;
            }
        }
        else if (!Screen.fullScreen)
        {
            pixelHeightOfCurrentScreen = Screen.currentResolution.height;
            pixelWidthOfCurrentScreen = Screen.currentResolution.width;
        }

        wasFullscreenLastFrame = Screen.fullScreen;
        RaiseFullscreenChanged(Screen.fullScreen);
#elif UNITY_STANDALONE_OSX && !UNITY_EDITOR
        UpdateMacOS();
#else
        if (!allowFullscreen && Screen.fullScreen)
        {
            Screen.fullScreen = false;
        }

        if (Screen.fullScreen && !wasFullscreenLastFrame)
        {
            if (pixelWidthOfCurrentScreen <= 0 || pixelHeightOfCurrentScreen <= 0)
            {
                pixelWidthOfCurrentScreen = Screen.currentResolution.width;
                pixelHeightOfCurrentScreen = Screen.currentResolution.height;
            }

            if (pixelWidthOfCurrentScreen > 0 && pixelHeightOfCurrentScreen > 0 && IsValidAspectValue(aspect))
            {
                int height;
                int width;
                bool blackBarsLeftRight = aspect < (float) pixelWidthOfCurrentScreen / pixelHeightOfCurrentScreen;

                if (blackBarsLeftRight)
                {
                    height = pixelHeightOfCurrentScreen;
                    width = Mathf.RoundToInt(pixelHeightOfCurrentScreen * aspect);
                }
                else
                {
                    width = pixelWidthOfCurrentScreen;
                    height = Mathf.RoundToInt(pixelWidthOfCurrentScreen / aspect);
                }

                Screen.SetResolution(width, height, true);
                RaiseResolutionChanged(width, height, true);
            }
        }
        else if (!Screen.fullScreen && wasFullscreenLastFrame)
        {
            if (setWidth > 0 && setHeight > 0)
            {
                Screen.SetResolution(setWidth, setHeight, false);
                RaiseResolutionChanged(setWidth, setHeight, false);
            }
        }
        else if (!Screen.fullScreen)
        {
            pixelHeightOfCurrentScreen = Screen.currentResolution.height;
            pixelWidthOfCurrentScreen = Screen.currentResolution.width;
        }

        wasFullscreenLastFrame = Screen.fullScreen;

        if (!hasNotifiedFullscreen)
        {
            hasNotifiedFullscreen = true;
            lastNotifiedFullscreen = Screen.fullScreen;
        }
        else if (Screen.fullScreen != lastNotifiedFullscreen)
        {
            RaiseFullscreenChanged(Screen.fullScreen);
        }

        // Trigger resolution changed event in the editor when the game window is resized.
        #if UNITY_EDITOR
        if (Screen.width != setWidth || Screen.height != setHeight)
        {
            setWidth = Screen.width;
            setHeight = Screen.height;
            RaiseResolutionChanged(setWidth, setHeight, Screen.fullScreen);
        }
        #endif
#endif
    }

    // macOS native plugin runtime.
    #region MACOS_RUNTIME
#if UNITY_STANDALONE_OSX && !UNITY_EDITOR

    private void UpdateMacOS()
    {
        if (!started)
        {
            return;
        }

        int nativePixelWidth;
        int nativePixelHeight;
        int nativeFullScreenState;
        double nativeScale;
        int changedFlags;
        bool metricsValid = ARC_Mac_GetWindowMetrics(out nativePixelWidth, out nativePixelHeight, out nativeFullScreenState, out nativeScale, out changedFlags) != 0;

        if (metricsValid)
        {
            macNativeFullScreen = nativeFullScreenState != 0;
        }
        else
        {
            // Plugin window not tracked yet; fall back to Screen state and suppress stale flags.
            macNativeFullScreen = false;
            changedFlags = 0;
        }

        bool unityFullScreen = Screen.fullScreen;
        bool nativeFullScreen = macNativeFullScreen;
        ARC_Mac_SetUnityFullScreen(unityFullScreen ? 1 : 0);

        if (!unityFullScreen && !nativeFullScreen)
        {
            ARC_Mac_SetUnityPixelSize(Screen.width, Screen.height);
        }

        // Update letterbox viewport first so fullscreen events report rendered viewport pixels.
        UpdateCameraLetterbox();

        bool unityFullScreenEntered  = allowFullscreen && unityFullScreen && !wasFullscreenLastFrame && !nativeFullScreen;
        bool unityFullScreenExited   = !unityFullScreen && wasFullscreenLastFrame;
        bool nativeFullScreenEntered = (changedFlags & MAC_CHANGED_FLAG_FULLSCREEN_ENTERED) != 0;
        bool nativeFullScreenExited  = (changedFlags & MAC_CHANGED_FLAG_FULLSCREEN_EXITED) != 0;

        if (unityFullScreenExited || nativeFullScreenExited)
        {
            macNextFullscreenBlockAttemptTime = -1f;
        }

        if (!allowFullscreen && unityFullScreen)
        {
            // Throttle disallowed-fullscreen exits; windowed bounds restore when unityFullScreenExited fires.
            if (Time.unscaledTime >= macNextFullscreenBlockAttemptTime)
            {
                macNextFullscreenBlockAttemptTime = Time.unscaledTime + 0.25f;
                Screen.fullScreen = false;
            }
        }
        else if (unityFullScreenEntered)
        {
            int height;
            int width;

            if (pixelWidthOfCurrentScreen <= 0 || pixelHeightOfCurrentScreen <= 0)
            {
                UpdateMacCurrentScreenSize();
            }

            if (pixelWidthOfCurrentScreen > 0 && pixelHeightOfCurrentScreen > 0 && aspect > 0f)
            {
                bool blackBarsLeftRight = aspect < (float) pixelWidthOfCurrentScreen / pixelHeightOfCurrentScreen;

                if (blackBarsLeftRight)
                {
                    height = pixelHeightOfCurrentScreen;
                    width = Mathf.RoundToInt(pixelHeightOfCurrentScreen * aspect);
                }
                else
                {
                    width = pixelWidthOfCurrentScreen;
                    height = Mathf.RoundToInt(pixelWidthOfCurrentScreen / aspect);
                }

                Screen.SetResolution(width, height, true);
                macLastFullscreenWidth = width;
                macLastFullscreenHeight = height;
                RaiseResolutionChanged(width, height, true);
            }
        }
        else if (unityFullScreenExited || nativeFullScreenExited)
        {
            bool hasStoredWindowResolution = setWidth > 0 && setHeight > 0;

            if (unityFullScreenExited && hasStoredWindowResolution)
            {
                FitResolutionToAspect(ref setWidth, ref setHeight);
                Screen.SetResolution(setWidth, setHeight, false);
                ARC_Mac_Configure(aspectRatioWidth, aspectRatioHeight, minWidthPixel, minHeightPixel, maxWidthPixel, maxHeightPixel, allowWindowResize ? 1 : 0, allowFullscreen ? 1 : 0, 1);
            }
            else
            {
                ARC_Mac_Configure(aspectRatioWidth, aspectRatioHeight, minWidthPixel, minHeightPixel, maxWidthPixel, maxHeightPixel, allowWindowResize ? 1 : 0, allowFullscreen ? 1 : 0, 1);
            }

            macLastFullscreenWidth = -1;
            macLastFullscreenHeight = -1;

            if (hasStoredWindowResolution)
            {
                RaiseResolutionChanged(setWidth, setHeight, false);
            }
            else
            {
                RaiseResolutionChanged(Screen.width, Screen.height, false);
            }
        }
        else if (!unityFullScreen && !nativeFullScreen)
        {
            UpdateMacCurrentScreenSize();

            if (Screen.width != setWidth || Screen.height != setHeight)
            {
                setWidth = Screen.width;
                setHeight = Screen.height;
                RaiseResolutionChanged(setWidth, setHeight, false);
            }
        }
        else if (unityFullScreen || nativeFullScreen)
        {
            int viewportWidth = macRenderedViewportSize.x > 0 ? macRenderedViewportSize.x : Screen.width;
            int viewportHeight = macRenderedViewportSize.y > 0 ? macRenderedViewportSize.y : Screen.height;
            if (nativeFullScreenEntered || viewportWidth != macLastFullscreenWidth || viewportHeight != macLastFullscreenHeight)
            {
                macLastFullscreenWidth = viewportWidth;
                macLastFullscreenHeight = viewportHeight;
                RaiseResolutionChanged(viewportWidth, viewportHeight, true);
            }
        }

        wasFullscreenLastFrame = Screen.fullScreen;
        RaiseFullscreenChanged(Screen.fullScreen || macNativeFullScreen);
    }

    // Prefer Display.main system size over Screen.currentResolution, keeping the last valid size on zeros.
    private void UpdateMacCurrentScreenSize()
    {
        Display mainDisplay = Display.main;
        if (mainDisplay != null && mainDisplay.systemWidth > 0 && mainDisplay.systemHeight > 0)
        {
            pixelWidthOfCurrentScreen = mainDisplay.systemWidth;
            pixelHeightOfCurrentScreen = mainDisplay.systemHeight;
            return;
        }

        Resolution currentResolution = Screen.currentResolution;
        if (currentResolution.width > 0 && currentResolution.height > 0)
        {
            pixelWidthOfCurrentScreen = currentResolution.width;
            pixelHeightOfCurrentScreen = currentResolution.height;
        }
    }

    // Fit Camera.rect inside Screen.safeArea during fullscreen when aspect or notch insets differ.
    private void UpdateCameraLetterbox()
    {
        if (!letterboxOnAspectMismatch || aspect <= 0f || (!Screen.fullScreen && !macNativeFullScreen))
        {
            RestoreCameraLetterbox();
            return;
        }

        int screenWidth = Screen.width;
        int screenHeight = Screen.height;
        if (screenWidth <= 0 || screenHeight <= 0)
        {
            return;
        }

#if UNITY_2019_1_OR_NEWER
        Rect safeArea = Screen.safeArea;
#else
        Rect safeArea = new Rect(0f, 0f, screenWidth, screenHeight);
#endif
        if (float.IsNaN(safeArea.width) || float.IsNaN(safeArea.height) || float.IsInfinity(safeArea.width) || float.IsInfinity(safeArea.height) || safeArea.width <= 0f || safeArea.height <= 0f)
        {
            safeArea = new Rect(0f, 0f, screenWidth, screenHeight);
        }

        float safeXMin = Mathf.Clamp(safeArea.xMin, 0f, screenWidth);
        float safeYMin = Mathf.Clamp(safeArea.yMin, 0f, screenHeight);
        float safeXMax = Mathf.Clamp(safeArea.xMax, 0f, screenWidth);
        float safeYMax = Mathf.Clamp(safeArea.yMax, 0f, screenHeight);
        float safeWidth  = safeXMax - safeXMin;
        float safeHeight = safeYMax - safeYMin;

        if (safeWidth <= 0f || safeHeight <= 0f)
        {
            RestoreCameraLetterbox();
            return;
        }

        float safeAspect = safeWidth / safeHeight;
        bool aspectMismatch = Mathf.Abs(safeAspect - aspect) > 0.01f;
        // Gate safe-area letterboxing to fullscreen so screen-relative notch insets don't shrink windowed mode.
        bool hasSafeAreaInset = (Screen.fullScreen || macNativeFullScreen) && (safeWidth < screenWidth - 0.5f || safeHeight < screenHeight - 0.5f);

        if (!aspectMismatch && !hasSafeAreaInset)
        {
            RestoreCameraLetterbox();
            return;
        }

        Camera mainCamera = ResolveLetterboxCamera();
        if (mainCamera == null)
        {
            RestoreCameraLetterbox();
            return;
        }

        float viewWidth;
        float viewHeight;
        if (safeAspect > aspect)
        {
            viewHeight = safeHeight;
            viewWidth = safeHeight * aspect;
        }
        else
        {
            viewWidth = safeWidth;
            viewHeight = safeWidth / aspect;
        }

        float viewXMin = safeXMin + (safeWidth - viewWidth) * 0.5f;
        float viewYMin = safeYMin + (safeHeight - viewHeight) * 0.5f;

        float normalizedXMin = Mathf.Clamp01(viewXMin / screenWidth);
        float normalizedYMin = Mathf.Clamp01(viewYMin / screenHeight);
        float normalizedXMax = Mathf.Clamp01((viewXMin + viewWidth) / screenWidth);
        float normalizedYMax = Mathf.Clamp01((viewYMin + viewHeight) / screenHeight);

        Rect viewport = Rect.MinMaxRect(normalizedXMin, normalizedYMin, normalizedXMax, normalizedYMax);
        macRenderedViewportRect = viewport;
        macRenderedViewportSize = new Vector2Int(
            Mathf.Max(1, Mathf.RoundToInt(viewWidth)),
            Mathf.Max(1, Mathf.RoundToInt(viewHeight))
        );
        ApplyCameraLetterbox(mainCamera, viewport);
        RaiseViewportRectChanged(viewport);
    }

    // Fallback to active screen camera when Main Camera is untagged.
    private Camera ResolveLetterboxCamera()
    {
        if (targetCamera != null && targetCamera != macLetterboxCamera && targetCamera.enabled && targetCamera.gameObject.activeInHierarchy && targetCamera.targetTexture == null)
        {
            return targetCamera;
        }

        Camera primary = Camera.main;
        if (primary != null && primary != macLetterboxCamera && primary.targetTexture == null)
        {
            return primary;
        }

        Camera[] allCameras = Camera.allCameras;
        for (int i = 0; i < allCameras.Length; i++)
        {
            Camera candidate = allCameras[i];
            if (candidate != null && candidate != macLetterboxCamera && candidate.enabled && candidate.targetTexture == null)
            {
                return candidate;
            }
        }

        return null;
    }

    private void ApplyCameraLetterbox(Camera mainCamera, Rect viewport)
    {
        if (!macCameraRectSaved || macLetterboxedCamera != mainCamera)
        {
            if (macCameraRectSaved && macLetterboxedCamera != null)
            {
                macLetterboxedCamera.rect = macOriginalCameraRect;
            }

            macOriginalCameraRect = mainCamera.rect;
            macLetterboxedCamera = mainCamera;
            macCameraRectSaved = true;
        }

        mainCamera.rect = viewport;

        if (macLetterboxCamera == null)
        {
            CreateLetterboxCamera();
        }

        if (macLetterboxCamera != null)
        {
            macLetterboxCamera.backgroundColor = letterboxColor;
            if (!macLetterboxCamera.enabled)
            {
                macLetterboxCamera.enabled = true;
            }
        }
    }

    private void CreateLetterboxCamera()
    {
        GameObject backdropObject = new GameObject("AspectRatioController Letterbox Camera");
        backdropObject.hideFlags = HideFlags.HideAndDontSave;

        Camera backdropCamera = backdropObject.AddComponent<Camera>();
        backdropCamera.hideFlags = HideFlags.HideAndDontSave;
        backdropCamera.depth = -1000;
        backdropCamera.cullingMask = 0;
        backdropCamera.clearFlags = CameraClearFlags.SolidColor;
        backdropCamera.backgroundColor = letterboxColor;
        backdropCamera.rect = new Rect(0f, 0f, 1f, 1f);
        backdropCamera.enabled = true;

        macLetterboxCamera = backdropCamera;
    }

    private void RestoreCameraLetterbox()
    {
        if (macCameraRectSaved && macLetterboxedCamera != null)
        {
            macLetterboxedCamera.rect = macOriginalCameraRect;
        }

        macCameraRectSaved = false;
        macLetterboxedCamera = null;

        if (macLetterboxCamera != null && macLetterboxCamera.enabled)
        {
            macLetterboxCamera.enabled = false;
        }

        macRenderedViewportSize = new Vector2Int(Screen.width, Screen.height);
        macRenderedViewportRect = new Rect(0f, 0f, 1f, 1f);
        RaiseViewportRectChanged(macRenderedViewportRect);
    }

    private void ShutdownMacOS()
    {
        Application.wantsToQuit -= ApplicationWantsToQuit;

        if (macShutdownDone)
        {
            return;
        }
        macShutdownDone = true;

        RestoreCameraLetterbox();
        if (macLetterboxCamera != null)
        {
            Destroy(macLetterboxCamera.gameObject);
            macLetterboxCamera = null;
        }

        if (started)
        {
            ARC_Mac_Shutdown();
        }

        started = false;
    }

#endif
    #endregion

    void OnValidate()
    {
        if (!IsValidAspectValue(aspectRatioWidth))
        {
            aspectRatioWidth = DEFAULT_ASPECT_WIDTH;
        }
        if (!IsValidAspectValue(aspectRatioHeight))
        {
            aspectRatioHeight = DEFAULT_ASPECT_HEIGHT;
        }

        minWidthPixel = Mathf.Max(1, minWidthPixel);
        minHeightPixel = Mathf.Max(1, minHeightPixel);
        maxWidthPixel = Mathf.Max(minWidthPixel, maxWidthPixel);
        maxHeightPixel = Mathf.Max(minHeightPixel, maxHeightPixel);

#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
        if (started && Application.isPlaying)
        {
            RefreshAspectRatio();
            SyncMaximizeBoxStyle();
        }
#elif UNITY_STANDALONE_OSX && !UNITY_EDITOR
        if (started && Application.isPlaying)
        {
            RefreshAspectRatio();
            ARC_Mac_SetUnityFullScreen(Screen.fullScreen ? 1 : 0);
            ARC_Mac_SetUnityPixelSize(Screen.width, Screen.height);
            ARC_Mac_Configure(aspectRatioWidth, aspectRatioHeight, minWidthPixel, minHeightPixel, maxWidthPixel, maxHeightPixel, allowWindowResize ? 1 : 0, allowFullscreen ? 1 : 0, 0);
        }
#endif
    }

    void OnDestroy()
    {
#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
        Application.wantsToQuit -= ApplicationWantsToQuit;
        UnhookWndProc();
        if (s_instance == this)
        {
            s_instance = null;
        }
#elif UNITY_STANDALONE_OSX && !UNITY_EDITOR
        ShutdownMacOS();
#endif
    }

#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
    private static IntPtr SetWindowLong(IntPtr hWnd, int nIndex, IntPtr dwNewLong)
    {
        if (IntPtr.Size == 4)
        {
            return SetWindowLong32(hWnd, nIndex, dwNewLong);
        }
        return SetWindowLongPtr64(hWnd, nIndex, dwNewLong);
    }

    private void SyncMaximizeBoxStyle()
    {
        lastAllowFullscreen = allowFullscreen;
        lastMaximizeBehavior = win32MaximizeBehavior;

        if (unityHWnd == IntPtr.Zero)
        {
            return;
        }

        bool shouldDisableMaximizeBox = win32MaximizeBehavior == Win32MaximizeBehavior.EnterFullscreen && !allowFullscreen;
        if (shouldDisableMaximizeBox)
        {
            if (maximizeBoxDisabledByPlugin)
            {
                return;
            }

            int style = GetWindowLong32(unityHWnd, GWL_STYLE);
            if (style != 0 && (style & WS_MAXIMIZEBOX) != 0)
            {
                SetWindowLongStyle(unityHWnd, GWL_STYLE, style & ~WS_MAXIMIZEBOX);
                SetWindowPos(unityHWnd, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                maximizeBoxDisabledByPlugin = true;
            }
        }
        else
        {
            RestoreMaximizeBoxStyle();
        }
    }

    private void RestoreMaximizeBoxStyle()
    {
        if (!maximizeBoxDisabledByPlugin || unityHWnd == IntPtr.Zero)
        {
            return;
        }

        int style = GetWindowLong32(unityHWnd, GWL_STYLE);
        if (style != 0)
        {
            SetWindowLongStyle(unityHWnd, GWL_STYLE, style | WS_MAXIMIZEBOX);
            SetWindowPos(unityHWnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }
        maximizeBoxDisabledByPlugin = false;
    }

    private void UnhookWndProc()
    {
        RestoreMaximizeBoxStyle();

        if (!wndProcHooked || unityHWnd == IntPtr.Zero || oldWndProcPtr == IntPtr.Zero)
        {
            return;
        }

        wndProcHooked = false;
        IntPtr prev = oldWndProcPtr;
        SetWindowLong(unityHWnd, GWLP_WNDPROC, prev);
        oldWndProcPtr = IntPtr.Zero;
    }
#endif

    /// <summary>
    /// Called by Unity once application wants to quit.
    /// Returning false will abort and keep application alive. True will allow it to quit.
    /// </summary>
    private bool ApplicationWantsToQuit()
    {
#if UNITY_STANDALONE_OSX && !UNITY_EDITOR
        // Synchronous cleanup on macOS (unlike Win32 DelayedQuit).
        ShutdownMacOS();
        return true;
#elif UNITY_STANDALONE_WIN && !UNITY_EDITOR
        if (!started)
            return true;

        if (!quitStarted)
        {
            StartCoroutine(DelayedQuit());
            return false;
        }

        return true;
#else
        // No platform specific cleanup needed.
        return true;
#endif
    }

#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
    /// <summary>
    /// Restores old WindowProc callback, then quits.
    /// </summary>
    IEnumerator DelayedQuit()
    {
        // Unhook outside WndProc (WM_CLOSE) because restoring GWLP_WNDPROC there crashes 32-bit builds.
        UnhookWndProc();
        yield return new WaitForEndOfFrame();

        quitStarted = true;
        Application.Quit();
    }
#endif
}
