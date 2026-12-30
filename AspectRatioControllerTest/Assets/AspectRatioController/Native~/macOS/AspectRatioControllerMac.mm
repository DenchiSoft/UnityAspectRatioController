// Native AppKit aspect-ratio plugin for macOS Standalone (Universal arm64 + x86_64, macOS 11.0+).
// Preserves NSWindow.delegate; px = Unity render pixels, pts = AppKit points (build via Native~/macOS/build_macos_plugin.sh).

#import <Cocoa/Cocoa.h>
#import <Foundation/Foundation.h>

#include <atomic>
#include <cmath>
#include <cstdint>

// MARK: - Tunables

static const double kARCDefaultAspectW = 16.0;
static const double kARCDefaultAspectH = 9.0;

// Sentinel upper bound when caller passes non-positive max size.
static const double kARCUnlimitedPixels = 100000.0;

static const double kARCFullscreenMinContentSize = 100.0;
static const double kARCFullscreenMaxContentSize = 100000.0;

// macOS 15+ edge tiling can bypass contentAspectRatio; 1.5% ignores pixel-rounding noise.
static const double kARCRatioDeviationThreshold = 0.015;

// Skip setFrame: within 0.01 pt to prevent synchronous AppKit resize feedback loops.
static const double kARCFrameEpsilon = 0.01;

// Positive floor in points so extreme aspect ratios never hand zero bounds to AppKit.
static const double kARCMinContentPoints = 1.0e-6;

// changedFlags bits reported through ARC_Mac_GetWindowMetrics.
enum {
    kARCChangeSize                   = 1 << 0, // 1 - content size and/or scale changed
    kARCChangeBackingProperties      = 1 << 1, // 2 - backing scale / screen changed
    kARCChangeExitedNativeFullScreen = 1 << 2, // 4 - left native fullscreen
    kARCChangeEnteredNativeFullScreen = 1 << 3 // 8 - entered native fullscreen
};

// MARK: - Small C helpers

static inline bool ARCIsMainThread(void) {
    return [NSThread isMainThread] ? true : false;
}

// AppKit mutations must execute on the main thread.
static void ARCRunOnMainThread(dispatch_block_t block) {
    if (block == nil) {
        return;
    }
    if (ARCIsMainThread()) {
        block();
    } else {
        dispatch_async(dispatch_get_main_queue(), block);
    }
}

// Content size bounds expressed in AppKit points.
struct ARCContentBounds {
    double aspect;        // aspectW / aspectH
    double minWidth;      // points
    double maxWidth;      // points
    double minHeight;     // points (always width / aspect)
    double maxHeight;     // points (always width / aspect)
};

// MARK: - Plugin singleton

@interface ARCMacPlugin : NSObject {
@private
    NSRecursiveLock *_lock;

    BOOL _configured;
    double _aspectW;
    double _aspectH;
    double _minWidthPx;
    double _minHeightPx;
    double _maxWidthPx;
    double _maxHeightPx;
    int _allowResize;
    int _allowFullscreen;

    int _unityPixelW;
    int _unityPixelH;

    __weak NSWindow *_window;
    NSMutableArray<id> *_observerTokens;
    BOOL _inTransition;
    BOOL _isNativeFullScreen;
    BOOL _isUnityFullScreen;
    BOOL _isApplyingFrame;
    BOOL _pendingInitialSnap;
    NSSize _savedWindowedContentSize;
    NSUInteger _savedStyleMask;
    CGFloat _currentScale;
    double _stickyUnityScale;

    std::atomic<int> _changedFlags;
    std::atomic<bool> _resnapScheduled;
}
+ (instancetype)sharedPlugin;

- (void)configureAspectW:(double)aspectW
                 aspectH:(double)aspectH
               minWidthPx:(int)minWidthPx
              minHeightPx:(int)minHeightPx
               maxWidthPx:(int)maxWidthPx
              maxHeightPx:(int)maxHeightPx
              allowResize:(int)allowResize
          allowFullscreen:(int)allowFullscreen
                 snapNow:(int)snapNow;
- (void)setUnityPixelWidth:(int)unityWidthPx height:(int)unityHeightPx;
- (void)setUnityFullScreen:(int)isUnityFullScreen;
- (int)readMetricsPixelW:(int *)outPixelW
                  pixelH:(int *)outPixelH
      nativeFullScreen:(int *)outNativeFullScreen
                   scale:(double *)outScale
            changedFlags:(int *)outChangedFlags;
- (void)shutdown;

@end

@implementation ARCMacPlugin

+ (instancetype)sharedPlugin {
    static ARCMacPlugin *instance = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        instance = [[ARCMacPlugin alloc] init];
    });
    return instance;
}

- (instancetype)init {
    self = [super init];
    if (self != nil) {
        _lock = [[NSRecursiveLock alloc] init];
        _lock.name = @"com.aspectratiocontroller.macos.state";

        _configured = NO;
        _aspectW = kARCDefaultAspectW;
        _aspectH = kARCDefaultAspectH;
        _minWidthPx = 1.0;
        _minHeightPx = 1.0;
        _maxWidthPx = kARCUnlimitedPixels;
        _maxHeightPx = kARCUnlimitedPixels;
        _allowResize = 1;
        _allowFullscreen = 1;

        _unityPixelW = 0;
        _unityPixelH = 0;

        _window = nil;
        _observerTokens = [NSMutableArray array];
        _inTransition = NO;
        _isNativeFullScreen = NO;
        _isUnityFullScreen = NO;
        _isApplyingFrame = NO;
        _pendingInitialSnap = NO;
        _savedWindowedContentSize = NSZeroSize;
        _savedStyleMask = 0;
        _currentScale = 0.0;
        _stickyUnityScale = 0.0;

        _changedFlags.store(0);
        _resnapScheduled.store(false);
    }
    return self;
}

- (void)dealloc {
    [self teardownObserversLocked];
}

#pragma mark - Window discovery

// Require a titled, non-panel, non-sheet NSWindow with a contentView.
static BOOL ARCIsPlayerWindowCandidate(NSWindow *window, BOOL requireVisible) {
    if (window == nil) {
        return NO;
    }
    if ([window isKindOfClass:[NSPanel class]]) {
        return NO;
    }
    if (window.contentView == nil) {
        return NO;
    }
    if ((window.styleMask & NSWindowStyleMaskTitled) == 0) {
        return NO;
    }
    if (window.sheetParent != nil || window.isSheet) {
        return NO;
    }
    if (requireVisible && !window.isVisible) {
        return NO;
    }
    return YES;
}

// Main thread only.
static NSWindow *ARCFindPlayerWindow(void) {
    NSApplication *app = [NSApplication sharedApplication];
    if (app == nil) {
        return nil;
    }

    NSWindow *candidate = app.mainWindow;
    if (ARCIsPlayerWindowCandidate(candidate, NO)) {
        return candidate;
    }
    candidate = app.keyWindow;
    if (ARCIsPlayerWindowCandidate(candidate, NO)) {
        return candidate;
    }

    NSArray<NSWindow *> *windows = app.windows;

    // Skip closed/hidden windows that may linger in NSApp.windows before release.
    for (NSWindow *window in windows) {
        if (ARCIsPlayerWindowCandidate(window, YES)) {
            return window;
        }
    }

    return nil;
}

#pragma mark - Lock helpers

- (void)lock { [_lock lock]; }
- (void)unlock { [_lock unlock]; }

#pragma mark - Observers

- (void)teardownObserversLocked {
    NSNotificationCenter *center = [NSNotificationCenter defaultCenter];
    for (id token in _observerTokens) {
        [center removeObserver:token];
    }
    [_observerTokens removeAllObjects];

    _inTransition = NO;
    _isNativeFullScreen = NO;
    _isUnityFullScreen = NO;
    _isApplyingFrame = NO;
    _savedWindowedContentSize = NSZeroSize;
    _savedStyleMask = 0;
}

// Observe AppKit events via NSNotificationCenter without replacing window.delegate.
- (void)registerObserversForWindowLocked:(NSWindow *)window {
    if (window == nil) {
        return;
    }
    if (_observerTokens == nil) {
        _observerTokens = [NSMutableArray array];
    }
    [_observerTokens removeAllObjects];

    NSNotificationCenter *center = [NSNotificationCenter defaultCenter];
    __weak ARCMacPlugin *weakSelf = self;

    // queue:nil delivers synchronously on the posting thread; handlers re-verify main thread.
    void (^add)(NSString *, void (^)(ARCMacPlugin *, NSNotification *)) =
        ^(NSString *name, void (^body)(ARCMacPlugin *, NSNotification *)) {
            id token = [center addObserverForName:name
                                          object:window
                                           queue:nil
                                      usingBlock:^(NSNotification *note) {
                ARCMacPlugin *strongSelf = weakSelf;
                if (strongSelf == nil) {
                    return;
                }
                body(strongSelf, note);
            }];
            if (token != nil) {
                [_observerTokens addObject:token];
            }
        };

    add(NSWindowWillEnterFullScreenNotification, ^(ARCMacPlugin *p, NSNotification *n) { [p handleWillEnterFullScreen:n]; });
    add(@"NSWindowDidFailToEnterFullScreenNotification", ^(ARCMacPlugin *p, NSNotification *n) { [p handleDidFailToEnterFullScreen:n]; });
    add(NSWindowDidEnterFullScreenNotification, ^(ARCMacPlugin *p, NSNotification *n) { [p handleDidEnterFullScreen:n]; });
    add(NSWindowWillExitFullScreenNotification, ^(ARCMacPlugin *p, NSNotification *n) { [p handleWillExitFullScreen:n]; });
    add(@"NSWindowDidFailToExitFullScreenNotification", ^(ARCMacPlugin *p, NSNotification *n) { [p handleDidFailToExitFullScreen:n]; });
    add(NSWindowDidExitFullScreenNotification, ^(ARCMacPlugin *p, NSNotification *n) { [p handleDidExitFullScreen:n]; });
    add(NSWindowDidChangeBackingPropertiesNotification, ^(ARCMacPlugin *p, NSNotification *n) { [p handleDidChangeBackingProperties:n]; });
    add(NSWindowDidChangeScreenNotification, ^(ARCMacPlugin *p, NSNotification *n) { [p handleDidChangeScreen:n]; });
    add(NSWindowDidResizeNotification, ^(ARCMacPlugin *p, NSNotification *n) { [p handleDidResize:n]; });
    add(NSWindowDidEndLiveResizeNotification, ^(ARCMacPlugin *p, NSNotification *n) { [p handleDidEndLiveResize:n]; });
    add(NSWindowWillCloseNotification, ^(ARCMacPlugin *p, NSNotification *n) { [p handleWillClose:n]; });
}

// Reject stale notifications from previously tracked windows.
- (NSWindow *)windowForNotificationLocked:(NSNotification *)note {
    NSWindow *tracked = _window;
    if (tracked == nil) {
        return nil;
    }
    id object = note.object;
    if (object != nil && object != (id)tracked) {
        return nil;
    }
    return tracked;
}

#pragma mark - Scale

static CGFloat ARCBackingScaleForWindow(NSWindow *window) {
    CGFloat backing = 0.0;
    NSView *contentView = window.contentView;
    if (contentView != nil) {
        NSSize onePoint = [contentView convertSizeToBacking:NSMakeSize(1.0, 1.0)];
        if (onePoint.width > 0.0001) {
            backing = onePoint.width;
        }
    }
    if (backing <= 0.0001) {
        CGFloat factor = window.backingScaleFactor;
        backing = (factor > 0.0001) ? factor : 1.0;
    }
    return backing;
}

// Reconcile AppKit backing scale with Unity render size so pixel bounds hold even when Mac Retina Support is off.
- (CGFloat)computeScaleForWindowLocked:(NSWindow *)window updateSticky:(BOOL)updateSticky {
    CGFloat backing = ARCBackingScaleForWindow(window);
    CGFloat result = backing;

    int unityW = _unityPixelW;
    int unityH = _unityPixelH;

    if (window == nil || unityW <= 0 || unityH <= 0) {
        return result;
    }
    if (_isNativeFullScreen || _isUnityFullScreen || _inTransition) {
        // Screen.width is mid-flight while AppKit animates the transition.
        return result;
    }
    if (window.contentView == nil) {
        return result;
    }

    NSRect contentRect = [window contentRectForFrameRect:window.frame];
    double pointW = (double)contentRect.size.width;
    double pointH = (double)contentRect.size.height;
    if (pointW < 8.0 || pointH < 8.0) {
        return result;
    }

    double ratioW = (double)unityW / pointW;
    double ratioH = (double)unityH / pointH;

    // Width and height must agree, otherwise the hint is stale or bogus.
    double ratioTolerance = 0.15 * fmax(1.0, fmax(ratioW, ratioH));
    if (fabs(ratioW - ratioH) > ratioTolerance) {
        return result;
    }

    BOOL nearOne = (fabs(ratioW - 1.0) <= 0.05);
    BOOL nearBacking = (backing > 1.5 && fabs(ratioW - (double)backing) <= 0.15 * (double)backing);

    if (nearOne) {
        // Unity renders 1:1 with points -> "Mac Retina Support" is off.
        if (updateSticky) {
            _stickyUnityScale = 1.0;
        }
        result = 1.0;
    } else if (nearBacking) {
        if (updateSticky) {
            _stickyUnityScale = (double)backing;
        }
        result = backing;
    } else if (_stickyUnityScale > 0.0001) {
        // Keep prior scale across frames where Unity's Screen size lags behind AppKit resize.
        result = (CGFloat)_stickyUnityScale;
    }

    return result;
}

#pragma mark - Bounds

// Invariant: minWidth <= maxWidth and minHeight <= maxHeight before handing bounds to AppKit.
- (ARCContentBounds)computeBoundsForWindowLocked:(NSWindow *)window scale:(CGFloat)scale {
    ARCContentBounds bounds;

    double aspectW = (_aspectW > 0.0) ? _aspectW : kARCDefaultAspectW;
    double aspectH = (_aspectH > 0.0) ? _aspectH : kARCDefaultAspectH;
    double aspect = aspectW / aspectH;
    if (!(aspect > 0.0) || !std::isfinite(aspect)) {
        aspectW = kARCDefaultAspectW;
        aspectH = kARCDefaultAspectH;
        aspect = aspectW / aspectH;
    }
    bounds.aspect = aspect;

    double minWpx = (_minWidthPx > 1.0) ? _minWidthPx : 1.0;
    double minHpx = (_minHeightPx > 1.0) ? _minHeightPx : 1.0;
    double maxWpx = (_maxWidthPx > 0.0) ? _maxWidthPx : kARCUnlimitedPixels;
    double maxHpx = (_maxHeightPx > 0.0) ? _maxHeightPx : kARCUnlimitedPixels;
    if (maxWpx < minWpx) {
        maxWpx = minWpx;
    }
    if (maxHpx < minHpx) {
        maxHpx = minHpx;
    }

    // Cap width/height bounds together through the target aspect ratio.
    double effectiveMinW = fmax(minWpx, minHpx * aspect);
    double effectiveMaxW = fmin(maxWpx, maxHpx * aspect);

    if (effectiveMinW > effectiveMaxW) {
        // Contradictory min/max at extreme ratios: keep the primary axis range valid.
        if (aspect >= 1.0) {
            effectiveMinW = minWpx;
            effectiveMaxW = maxWpx;
        } else {
            effectiveMinW = minHpx * aspect;
            effectiveMaxW = maxHpx * aspect;
        }
    }
    if (effectiveMaxW < effectiveMinW) {
        effectiveMaxW = effectiveMinW;
    }

    double s = ((double)scale > 0.0001) ? (double)scale : 1.0;
    double minWpt = effectiveMinW / s;
    double maxWpt = effectiveMaxW / s;

    // Cap the maximum against the content area that actually fits on screen.
    NSScreen *screen = window.screen;
    if (screen == nil) {
        screen = [NSScreen mainScreen];
    }
    if (screen != nil) {
        NSRect visible = screen.visibleFrame;
        NSRect fittingContent = [window contentRectForFrameRect:NSMakeRect(NSMinX(visible), NSMinY(visible),
                                                                           visible.size.width, visible.size.height)];
        double fitW = (double)fittingContent.size.width;
        double fitH = (double)fittingContent.size.height;
        if (fitW > 1.0 && fitH > 1.0) {
            double capW = fmin(fitW, fitH * aspect);
            if (capW > 1.0 && maxWpt > capW) {
                maxWpt = capW;
            }
        }
    }

    // Floor minWpt first (at least 1 pt) before lifting maxWpt so sub-point caps (e.g. 1 px at 2x) never invert min > max.
    if (minWpt < 1.0) {
        minWpt = 1.0;
    }
    if (maxWpt < minWpt) {
        maxWpt = minWpt;
    }

    // Derive strictly positive bounded heights from the floored width pair.
    double minHpt = fmax(minWpt / aspect, kARCMinContentPoints);
    double maxHpt = fmax(maxWpt / aspect, minHpt);

    bounds.minWidth = minWpt;
    bounds.maxWidth = maxWpt;
    bounds.minHeight = minHpt;
    bounds.maxHeight = maxHpt;
    return bounds;
}

- (double)aspectLocked {
    double aspectW = (_aspectW > 0.0) ? _aspectW : kARCDefaultAspectW;
    double aspectH = (_aspectH > 0.0) ? _aspectH : kARCDefaultAspectH;
    double aspect = aspectW / aspectH;
    if (!(aspect > 0.0) || !std::isfinite(aspect)) {
        aspect = kARCDefaultAspectW / kARCDefaultAspectH;
    }
    return aspect;
}

#pragma mark - Applying constraints

// Fullscreen style mask or transition active: avoid mutating size constraints.
- (BOOL)isEffectivelyFullscreenLocked:(NSWindow *)window {
    if (_isNativeFullScreen || _isUnityFullScreen) {
        return YES;
    }
    if (window != nil && (window.styleMask & NSWindowStyleMaskFullScreen) != 0) {
        return YES;
    }
    return NO;
}

- (void)applyFullscreenControlsToWindowLocked:(NSWindow *)window {
    if (window == nil) {
        return;
    }

    NSWindowCollectionBehavior behavior = window.collectionBehavior;
    if (_allowFullscreen) {
        NSWindowCollectionBehavior desired = behavior | NSWindowCollectionBehaviorFullScreenPrimary;
        desired &= ~NSWindowCollectionBehaviorFullScreenAuxiliary;
        if (desired != behavior) {
            window.collectionBehavior = desired;
        }
        if (![self isEffectivelyFullscreenLocked:window] && !_inTransition &&
            (window.styleMask & NSWindowStyleMaskTitled) != 0) {
            NSButton *zoomButton = [window standardWindowButton:NSWindowZoomButton];
            if (zoomButton != nil && !zoomButton.isEnabled) {
                zoomButton.enabled = YES;
            }
        }
    } else {
        NSWindowCollectionBehavior desired = behavior & ~NSWindowCollectionBehaviorFullScreenPrimary;
        if (desired != behavior) {
            window.collectionBehavior = desired;
        }
        if (![self isEffectivelyFullscreenLocked:window] && !_inTransition &&
            (window.styleMask & NSWindowStyleMaskTitled) != 0) {
            NSButton *zoomButton = [window standardWindowButton:NSWindowZoomButton];
            if (zoomButton != nil && zoomButton.isEnabled) {
                zoomButton.enabled = NO;
            }
        }
    }
}

// Main thread only, _lock held.
- (void)applyConstraintsToWindowLocked:(NSWindow *)window {
    if (window == nil || !ARCIsMainThread()) {
        return;
    }

    CGFloat scale = [self computeScaleForWindowLocked:window updateSticky:YES];
    _currentScale = scale;

    if ([self isEffectivelyFullscreenLocked:window] || _inTransition ||
        (window.styleMask & NSWindowStyleMaskTitled) == 0) {
        // AppKit or Unity owns sizing in fullscreen/borderless modes; only update collectionBehavior.
        [self applyFullscreenControlsToWindowLocked:window];
        return;
    }

    ARCContentBounds bounds = [self computeBoundsForWindowLocked:window scale:scale];

    NSUInteger styleMask = window.styleMask;
    if (_allowResize) {
        if ((styleMask & NSWindowStyleMaskResizable) == 0) {
            window.styleMask = styleMask | NSWindowStyleMaskResizable;
        }
        // Non-zero contentAspectRatio enables drag locking and clears resizeIncrements.
        NSRect currentContent = [window contentRectForFrameRect:window.frame];
        if (currentContent.size.width > 0.0 && currentContent.size.height > 0.0) {
            window.contentAspectRatio = NSMakeSize(_aspectW, _aspectH);
        }
    } else {
        if ((styleMask & NSWindowStyleMaskResizable) != 0) {
            window.styleMask = styleMask & ~NSWindowStyleMaskResizable;
        }
        // resizeIncrements=(1,1) clears contentAspectRatio so programmatic Screen.SetResolution works when locked.
        window.resizeIncrements = NSMakeSize(1.0, 1.0);
    }

    window.contentMinSize = NSMakeSize(bounds.minWidth, bounds.minHeight);
    window.contentMaxSize = NSMakeSize(bounds.maxWidth, bounds.maxHeight);

    [self applyFullscreenControlsToWindowLocked:window];
}

#pragma mark - Snapping

// Main thread only, _lock held. Snaps content size to bounds (NSZeroSize uses current width).
- (void)snapWindowLocked:(NSWindow *)window toRequestedContentSize:(NSSize)requested {
    if (window == nil || !ARCIsMainThread()) {
        return;
    }
    if (_isApplyingFrame || _inTransition || [self isEffectivelyFullscreenLocked:window] ||
        (window.styleMask & NSWindowStyleMaskTitled) == 0) {
        return;
    }
    if (window.contentView == nil) {
        return;
    }

    CGFloat scale = (_currentScale > 0.0) ? _currentScale
                                          : [self computeScaleForWindowLocked:window updateSticky:NO];
    ARCContentBounds bounds = [self computeBoundsForWindowLocked:window scale:scale];

    NSRect frame = window.frame;
    NSRect contentRect = [window contentRectForFrameRect:frame];

    double targetWidth = (requested.width > 1.0) ? (double)requested.width : (double)contentRect.size.width;
    if (!(targetWidth > 1.0)) {
        targetWidth = bounds.minWidth;
    }

    targetWidth = fmin(fmax(targetWidth, bounds.minWidth), bounds.maxWidth);
    double targetHeight = targetWidth / bounds.aspect;

    if (targetHeight > bounds.maxHeight) {
        targetHeight = bounds.maxHeight;
        targetWidth = targetHeight * bounds.aspect;
    }
    if (targetHeight < bounds.minHeight) {
        targetHeight = bounds.minHeight;
        targetWidth = targetHeight * bounds.aspect;
    }

    NSRect targetContent = NSMakeRect(0.0, 0.0, targetWidth, targetHeight);
    NSRect targetFrame = [window frameRectForContentRect:targetContent];

    if (fabs((double)targetFrame.size.width - (double)frame.size.width) < kARCFrameEpsilon &&
        fabs((double)targetFrame.size.height - (double)frame.size.height) < kARCFrameEpsilon) {
        // Skip no-op frames to prevent synchronous setFrame:/DidResize feedback loops.
        return;
    }

    // Anchor top-left corner and clamp frame inside visible screen bounds.
    NSPoint origin = NSMakePoint(NSMinX(frame), NSMaxY(frame) - targetFrame.size.height);

    NSScreen *screen = window.screen;
    if (screen == nil) {
        screen = [NSScreen mainScreen];
    }
    if (screen != nil) {
        NSRect visible = screen.visibleFrame;
        if (targetFrame.size.width <= visible.size.width) {
            if (origin.x < NSMinX(visible)) {
                origin.x = NSMinX(visible);
            }
            if (origin.x + targetFrame.size.width > NSMaxX(visible)) {
                origin.x = NSMaxX(visible) - targetFrame.size.width;
            }
        }
        if (targetFrame.size.height <= visible.size.height) {
            if (origin.y < NSMinY(visible)) {
                origin.y = NSMinY(visible);
            }
            if (origin.y + targetFrame.size.height > NSMaxY(visible)) {
                origin.y = NSMaxY(visible) - targetFrame.size.height;
            }
        }
    }

    targetFrame.origin = origin;

    _isApplyingFrame = YES;
    [window setFrame:targetFrame display:YES animate:NO];
    _isApplyingFrame = NO;

    // Flag size change explicitly in case DidResize is coalesced.
    _changedFlags.fetch_or(kARCChangeSize);
}

// Coalesce async re-snaps queued from resize notifications.
- (void)scheduleResnapLocked {
    bool expected = false;
    if (!_resnapScheduled.compare_exchange_strong(expected, true)) {
        return; // already queued
    }
    __weak ARCMacPlugin *weakSelf = self;
    dispatch_async(dispatch_get_main_queue(), ^{
        ARCMacPlugin *strongSelf = weakSelf;
        if (strongSelf == nil) {
            return;
        }
        @autoreleasepool {
            [strongSelf->_lock lock];
            strongSelf->_resnapScheduled.store(false);
            NSWindow *window = strongSelf->_window;
            if (window != nil &&
                strongSelf->_allowResize != 0 &&
                !strongSelf->_isNativeFullScreen &&
                !strongSelf->_isUnityFullScreen &&
                !strongSelf->_inTransition &&
                !strongSelf->_isApplyingFrame) {
                [strongSelf snapWindowLocked:window toRequestedContentSize:NSZeroSize];
            }
            [strongSelf->_lock unlock];
        }
    });
}

- (BOOL)isContentSizeOffTargetLocked:(NSWindow *)window {
    if (window == nil) {
        return NO;
    }
    NSRect contentRect = [window contentRectForFrameRect:window.frame];
    double width = (double)contentRect.size.width;
    double height = (double)contentRect.size.height;
    if (width < 1.0 || height < 1.0) {
        return NO;
    }

    double aspect = [self aspectLocked];
    double currentRatio = width / height;
    double deviation = fabs(currentRatio - aspect) / aspect;
    if (deviation > kARCRatioDeviationThreshold) {
        return YES;
    }

    CGFloat scale = (_currentScale > 0.0) ? _currentScale
                                          : [self computeScaleForWindowLocked:window updateSticky:NO];
    ARCContentBounds bounds = [self computeBoundsForWindowLocked:window scale:scale];
    if (width < bounds.minWidth - 0.5 || width > bounds.maxWidth + 0.5) {
        return YES;
    }
    if (height < bounds.minHeight - 0.5 || height > bounds.maxHeight + 0.5) {
        return YES;
    }
    return NO;
}

#pragma mark - Window tracking

// Main thread only, _lock held.
- (NSWindow *)ensureWindowLocked {
    if (!ARCIsMainThread()) {
        return _window;
    }

    NSWindow *found = ARCFindPlayerWindow();
    NSWindow *tracked = _window;

    if (found == nil) {
        if (tracked != nil) {
            [self teardownObserversLocked];
            _window = nil;
        }
        return nil;
    }

    if (tracked != found) {
        [self teardownObserversLocked];
        _window = found;
        _currentScale = 0.0;
        _stickyUnityScale = 0.0;
        [self registerObserversForWindowLocked:found];
        _changedFlags.fetch_or(kARCChangeSize);

        if (_configured) {
            [self applyConstraintsToWindowLocked:found];
            if (_pendingInitialSnap) {
                _pendingInitialSnap = NO;
                [self snapWindowLocked:found toRequestedContentSize:NSZeroSize];
            }
        }
    }
    return found;
}

#pragma mark - Notification handlers

- (void)handleWillEnterFullScreen:(NSNotification *)note {
    ARCRunOnMainThread(^{
        @autoreleasepool {
            [self lock];
            NSWindow *window = [self windowForNotificationLocked:note];
            if (window != nil) {
                // Remember the windowed size so leaving fullscreen can restore it.
                NSRect contentRect = [window contentRectForFrameRect:window.frame];
                if (contentRect.size.width > 1.0 && contentRect.size.height > 1.0) {
                    _savedWindowedContentSize = contentRect.size;
                }
                _savedStyleMask = window.styleMask;

                _inTransition = YES;
                _isNativeFullScreen = YES;

                // Relax bounds during AppKit's Space transition; AppKit owns the frame here.
                window.resizeIncrements = NSMakeSize(1.0, 1.0); // clears contentAspectRatio
                window.contentMinSize = NSMakeSize(kARCFullscreenMinContentSize, kARCFullscreenMinContentSize);
                window.contentMaxSize = NSMakeSize(kARCFullscreenMaxContentSize, kARCFullscreenMaxContentSize);

                _changedFlags.fetch_or(kARCChangeEnteredNativeFullScreen);
            }
            [self unlock];
        }
    });
}

- (void)handleDidEnterFullScreen:(NSNotification *)note {
    ARCRunOnMainThread(^{
        @autoreleasepool {
            [self lock];
            NSWindow *window = [self windowForNotificationLocked:note];
            if (window != nil) {
                _inTransition = NO;
                _isNativeFullScreen = YES;
                _changedFlags.fetch_or(kARCChangeSize);
            }
            [self unlock];
        }
    });
}

- (void)handleDidFailToEnterFullScreen:(NSNotification *)note {
    ARCRunOnMainThread(^{
        @autoreleasepool {
            [self lock];
            NSWindow *window = [self windowForNotificationLocked:note];
            if (window != nil) {
                _inTransition = NO;
                _isNativeFullScreen = (window.styleMask & NSWindowStyleMaskFullScreen) != 0;
            }
            [self unlock];

            if (window != nil) {
                dispatch_async(dispatch_get_main_queue(), ^{
                    @autoreleasepool {
                        [self lock];
                        NSWindow *currentWindow = [self ensureWindowLocked];
                        if (currentWindow == window && !_isNativeFullScreen && !_isUnityFullScreen && !_inTransition && _configured) {
                            [self applyConstraintsToWindowLocked:window];
                        } else if (currentWindow == window) {
                            [self applyFullscreenControlsToWindowLocked:window];
                        }
                        [self unlock];
                    }
                });
            }
        }
    });
}

- (void)handleWillExitFullScreen:(NSNotification *)note {
    ARCRunOnMainThread(^{
        @autoreleasepool {
            [self lock];
            NSWindow *window = [self windowForNotificationLocked:note];
            if (window != nil) {
                _inTransition = YES;
            }
            [self unlock];
        }
    });
}

- (void)handleDidFailToExitFullScreen:(NSNotification *)note {
    ARCRunOnMainThread(^{
        @autoreleasepool {
            [self lock];
            NSWindow *window = [self windowForNotificationLocked:note];
            if (window != nil) {
                _inTransition = NO;
                _isNativeFullScreen = (window.styleMask & NSWindowStyleMaskFullScreen) != 0;
                _changedFlags.fetch_or(kARCChangeSize);
            }
            [self unlock];
        }
    });
}

- (void)handleDidExitFullScreen:(NSNotification *)note {
    ARCRunOnMainThread(^{
        @autoreleasepool {
            [self lock];
            NSWindow *window = [self windowForNotificationLocked:note];
            if (window != nil) {
                _inTransition = NO;
                _isNativeFullScreen = NO;
                _changedFlags.fetch_or(kARCChangeExitedNativeFullScreen | kARCChangeSize);

                // Restore pre-fullscreen resizable mask, bounds, and saved content size.
                NSUInteger current = window.styleMask & ~NSWindowStyleMaskFullScreen;
                NSUInteger restored = _savedStyleMask & ~NSWindowStyleMaskFullScreen;
                NSUInteger mask = current | restored;
                if (_allowResize) {
                    mask |= NSWindowStyleMaskResizable;
                } else {
                    mask &= ~NSWindowStyleMaskResizable;
                }
                if (mask != window.styleMask) {
                    window.styleMask = mask;
                }

                if (_configured) {
                    [self applyConstraintsToWindowLocked:window];

                    NSSize requested = _savedWindowedContentSize;
                    if (requested.width > 1.0 && requested.height > 1.0) {
                        double aspect = [self aspectLocked];
                        if (fabs(((double)requested.width / (double)requested.height) - aspect) > 0.001) {
                            requested.height = requested.width / aspect;
                        }
                    } else {
                        requested = NSZeroSize;
                    }
                    [self snapWindowLocked:window toRequestedContentSize:requested];
                } else {
                    [self applyFullscreenControlsToWindowLocked:window];
                }
            }
            [self unlock];
        }
    });
}

- (void)handleDidChangeBackingProperties:(NSNotification *)note {
    ARCRunOnMainThread(^{
        @autoreleasepool {
            [self lock];
            NSWindow *window = [self windowForNotificationLocked:note];
            if (window != nil) {
                _changedFlags.fetch_or(kARCChangeBackingProperties | kARCChangeSize);
                _stickyUnityScale = 0.0; // display changed: re-derive scale
                if (_configured) {
                    [self applyConstraintsToWindowLocked:window];
                    if (!_isNativeFullScreen && !_isUnityFullScreen && !_inTransition && !_isApplyingFrame) {
                        [self snapWindowLocked:window toRequestedContentSize:NSZeroSize];
                    }
                }
            }
            [self unlock];
        }
    });
}

- (void)handleDidChangeScreen:(NSNotification *)note {
    ARCRunOnMainThread(^{
        @autoreleasepool {
            [self lock];
            NSWindow *window = [self windowForNotificationLocked:note];
            if (window != nil) {
                _changedFlags.fetch_or(kARCChangeBackingProperties | kARCChangeSize);
                _stickyUnityScale = 0.0;
                if (_configured) {
                    [self applyConstraintsToWindowLocked:window];
                    if (!_isNativeFullScreen && !_isUnityFullScreen && !_inTransition && !_isApplyingFrame) {
                        [self snapWindowLocked:window toRequestedContentSize:NSZeroSize];
                    }
                }
            }
            [self unlock];
        }
    });
}

- (void)handleResizeNotification:(NSNotification *)note liveResizeEnded:(BOOL)liveResizeEnded {
    ARCRunOnMainThread(^{
        @autoreleasepool {
            [self lock];
            NSWindow *window = [self windowForNotificationLocked:note];
            if (window != nil) {
                _changedFlags.fetch_or(kARCChangeSize);

                if (_configured &&
                    _allowResize != 0 &&
                    !_isNativeFullScreen &&
                    !_isUnityFullScreen &&
                    !_inTransition &&
                    !_isApplyingFrame &&
                    ![self isEffectivelyFullscreenLocked:window]) {

                    // Wait for live drag end; re-snap non-live programmatic resizes (e.g. macOS 15+ edge tiling).
                    BOOL isLiveDragging = !liveResizeEnded && window.inLiveResize;
                    if (!isLiveDragging && [self isContentSizeOffTargetLocked:window]) {
                        [self scheduleResnapLocked];
                    }
                }
            }
            [self unlock];
        }
    });
}

- (void)handleDidResize:(NSNotification *)note {
    [self handleResizeNotification:note liveResizeEnded:NO];
}

- (void)handleDidEndLiveResize:(NSNotification *)note {
    [self handleResizeNotification:note liveResizeEnded:YES];
}

- (void)handleWillClose:(NSNotification *)note {
    ARCRunOnMainThread(^{
        @autoreleasepool {
            [self lock];
            NSWindow *window = [self windowForNotificationLocked:note];
            if (window != nil) {
                [self teardownObserversLocked];
                _window = nil;
            }
            [self unlock];
        }
    });
}

#pragma mark - C entry point bridges

- (void)configureAspectW:(double)aspectW
                 aspectH:(double)aspectH
               minWidthPx:(int)minWidthPx
              minHeightPx:(int)minHeightPx
               maxWidthPx:(int)maxWidthPx
              maxHeightPx:(int)maxHeightPx
              allowResize:(int)allowResize
          allowFullscreen:(int)allowFullscreen
                 snapNow:(int)snapNow {
    [self lock];
    if (!(aspectW > 0.0) || !std::isfinite(aspectW)) {
        aspectW = kARCDefaultAspectW;
    }
    if (!(aspectH > 0.0) || !std::isfinite(aspectH)) {
        aspectH = kARCDefaultAspectH;
    }
    _aspectW = aspectW;
    _aspectH = aspectH;

    _minWidthPx = (minWidthPx > 0) ? (double)minWidthPx : 1.0;
    _minHeightPx = (minHeightPx > 0) ? (double)minHeightPx : 1.0;
    _maxWidthPx = (maxWidthPx > 0) ? (double)maxWidthPx : kARCUnlimitedPixels;
    _maxHeightPx = (maxHeightPx > 0) ? (double)maxHeightPx : kARCUnlimitedPixels;

    _allowResize = (allowResize != 0) ? 1 : 0;
    _allowFullscreen = (allowFullscreen != 0) ? 1 : 0;
    _configured = YES;
    if (snapNow != 0) {
        _pendingInitialSnap = YES;
    }
    [self unlock];

    ARCRunOnMainThread(^{
        @autoreleasepool {
            [self lock];
            NSWindow *window = [self ensureWindowLocked];
            if (window != nil) {
                [self applyConstraintsToWindowLocked:window];
                if (snapNow != 0) {
                    _pendingInitialSnap = NO;
                    [self snapWindowLocked:window toRequestedContentSize:NSZeroSize];
                }
            }
            [self unlock];
        }
    });
}

- (void)setUnityPixelWidth:(int)unityWidthPx height:(int)unityHeightPx {
    [self lock];
    int newW = (unityWidthPx > 0) ? unityWidthPx : 0;
    int newH = (unityHeightPx > 0) ? unityHeightPx : 0;
    BOOL changed = (newW != _unityPixelW) || (newH != _unityPixelH);
    _unityPixelW = newW;
    _unityPixelH = newH;
    BOOL configured = _configured;
    [self unlock];

    if (!changed || !configured) {
        return;
    }

    // Recompute Retina vs 1x scale when Unity's pixel size changes relative to window points.
    ARCRunOnMainThread(^{
        @autoreleasepool {
            [self lock];
            NSWindow *window = [self ensureWindowLocked];
            if (window != nil && !_isNativeFullScreen && !_isUnityFullScreen && !_inTransition) {
                CGFloat previousScale = _currentScale;
                CGFloat scale = [self computeScaleForWindowLocked:window updateSticky:YES];
                if (fabs((double)scale - (double)previousScale) > 0.01) {
                    _currentScale = scale;
                    [self applyConstraintsToWindowLocked:window];
                    _changedFlags.fetch_or(kARCChangeBackingProperties | kARCChangeSize);
                }
            }
            [self unlock];
        }
    });
}

- (void)setUnityFullScreen:(int)isUnityFullScreen {
    [self lock];
    BOOL nextState = (isUnityFullScreen != 0);
    BOOL changed = (nextState != _isUnityFullScreen);
    _isUnityFullScreen = nextState;
    [self unlock];

    if (!changed) {
        return;
    }

    ARCRunOnMainThread(^{
        @autoreleasepool {
            [self lock];
            NSWindow *window = [self ensureWindowLocked];
            if (window != nil && !_isNativeFullScreen && !_inTransition &&
                (window.styleMask & NSWindowStyleMaskFullScreen) == 0) {
                if (_isUnityFullScreen) {
                    window.resizeIncrements = NSMakeSize(1.0, 1.0);
                    window.contentMinSize = NSMakeSize(kARCFullscreenMinContentSize, kARCFullscreenMinContentSize);
                    window.contentMaxSize = NSMakeSize(kARCFullscreenMaxContentSize, kARCFullscreenMaxContentSize);
                } else if (_configured) {
                    [self applyConstraintsToWindowLocked:window];
                } else {
                    [self applyFullscreenControlsToWindowLocked:window];
                }
            }
            [self unlock];
        }
    });
}

- (int)readMetricsPixelW:(int *)outPixelW
                  pixelH:(int *)outPixelH
        nativeFullScreen:(int *)outNativeFullScreen
                   scale:(double *)outScale
            changedFlags:(int *)outChangedFlags {
    int result = 0;

    [self lock];
    NSWindow *window = _window;
    BOOL onMainThread = ARCIsMainThread();
    if (onMainThread) {
        window = [self ensureWindowLocked];
    }

    if (window != nil && window.contentView != nil) {
        CGFloat scale = [self computeScaleForWindowLocked:window updateSticky:YES];
        if (fabs((double)scale - (double)_currentScale) > 0.01) {
            _currentScale = scale;
            if (onMainThread && _configured && !_isNativeFullScreen && !_isUnityFullScreen && !_inTransition) {
                // Refresh point bounds without snapping when scale stabilizes.
                [self applyConstraintsToWindowLocked:window];
                _changedFlags.fetch_or(kARCChangeBackingProperties | kARCChangeSize);
            }
        }
        if (scale <= 0.0001) {
            scale = 1.0;
        }

        NSRect contentRect = [window contentRectForFrameRect:window.frame];
        double pixelW = (double)contentRect.size.width * (double)scale;
        double pixelH = (double)contentRect.size.height * (double)scale;

        // Read and clear the pending flags in one atomic operation.
        int flags = _changedFlags.exchange(0);

        if (outPixelW != NULL) {
            *outPixelW = (pixelW > 0.0) ? (int)llround(pixelW) : 0;
        }
        if (outPixelH != NULL) {
            *outPixelH = (pixelH > 0.0) ? (int)llround(pixelH) : 0;
        }
        if (outNativeFullScreen != NULL) {
            *outNativeFullScreen = (_isNativeFullScreen ||
                                    (window.styleMask & NSWindowStyleMaskFullScreen) != 0) ? 1 : 0;
        }
        if (outScale != NULL) {
            *outScale = (double)scale;
        }
        if (outChangedFlags != NULL) {
            *outChangedFlags = flags;
        }
        result = 1;
    }

    [self unlock];
    return result;
}

- (void)shutdown {
    [self lock];
    [self teardownObserversLocked];
    _window = nil;
    _resnapScheduled.store(false);
    _pendingInitialSnap = NO;
    _configured = NO;
    _changedFlags.store(0);
    _unityPixelW = 0;
    _unityPixelH = 0;
    _currentScale = 0.0;
    _stickyUnityScale = 0.0;
    [self unlock];
}

@end

// MARK: - Exported C ABI

#define ARC_EXPORT extern "C" __attribute__((visibility("default")))

// Configures constraints and optionally snaps immediately (marshals AppKit work to main thread).
ARC_EXPORT void ARC_Mac_Configure(double aspectW, double aspectH,
                                  int minWidthPx, int minHeightPx,
                                  int maxWidthPx, int maxHeightPx,
                                  int allowResize, int allowFullscreen,
                                  int snapNow) {
    @autoreleasepool {
        [[ARCMacPlugin sharedPlugin] configureAspectW:aspectW
                                              aspectH:aspectH
                                            minWidthPx:minWidthPx
                                           minHeightPx:minHeightPx
                                            maxWidthPx:maxWidthPx
                                           maxHeightPx:maxHeightPx
                                           allowResize:allowResize
                                       allowFullscreen:allowFullscreen
                                              snapNow:snapNow];
    }
}

// Reports non-fullscreen render size so Retina vs 1x point scale is resolved accurately.
ARC_EXPORT void ARC_Mac_SetUnityPixelSize(int unityWidthPx, int unityHeightPx) {
    @autoreleasepool {
        [[ARCMacPlugin sharedPlugin] setUnityPixelWidth:unityWidthPx height:unityHeightPx];
    }
}

// Keeps windowed aspect/max-size bounds relaxed across Unity FullScreenWindow transitions.
ARC_EXPORT void ARC_Mac_SetUnityFullScreen(int isUnityFullScreen) {
    @autoreleasepool {
        [[ARCMacPlugin sharedPlugin] setUnityFullScreen:isUnityFullScreen];
    }
}

// Returns 1 when a player window is active and populates metrics; outChangedFlags clears atomically (bits: 1=size, 2=backing, 4=exitedFS, 8=enteredFS).
ARC_EXPORT int ARC_Mac_GetWindowMetrics(int *outPixelW, int *outPixelH,
                                        int *outNativeFullScreen, double *outScale,
                                        int *outChangedFlags) {
    @autoreleasepool {
        return [[ARCMacPlugin sharedPlugin] readMetricsPixelW:outPixelW
                                                       pixelH:outPixelH
                                             nativeFullScreen:outNativeFullScreen
                                                        scale:outScale
                                                 changedFlags:outChangedFlags];
    }
}

// Removes all observers and clears tracked window state.
ARC_EXPORT void ARC_Mac_Shutdown(void) {
    @autoreleasepool {
        [[ARCMacPlugin sharedPlugin] shutdown];
    }
}

