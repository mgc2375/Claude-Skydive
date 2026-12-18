// libskydive implementation. Built on macOS with:
//   clang -fobjc-arc -dynamiclib -O2 -Wall -Wextra -Werror -Wno-unused-parameter
//         -framework Cocoa -framework ApplicationServices -framework ScreenCaptureKit
//         -framework Vision -framework ImageIO -framework UniformTypeIdentifiers -framework IOKit
//         -o libskydive.dylib skydive_mac.m
#import <Cocoa/Cocoa.h>
#import <ApplicationServices/ApplicationServices.h>
#import <ScreenCaptureKit/ScreenCaptureKit.h>
#import <Vision/Vision.h>
#import <ImageIO/ImageIO.h>
#import <UniformTypeIdentifiers/UniformTypeIdentifiers.h>
#import <AVFoundation/AVFoundation.h>
#import <QuartzCore/QuartzCore.h>
#include <dlfcn.h>
#include <math.h>
#include <stdatomic.h>
#include <IOKit/IOKitLib.h>
#include <IOKit/hid/IOHIDManager.h>
#include "skydive_mac.h"
#include "../../driver/mac/Shared/SkydiveHIDShared.h"

static __thread char g_err[512];
static void set_err(NSString *s) { strlcpy(g_err, s.UTF8String ?: "error", sizeof g_err); }
static void clear_err(void) { g_err[0] = 0; }

SD_API int sd_version(void) { return 1; }
SD_API void sd_free(void *p) { free(p); }
SD_API const char *sd_last_error(void) { return g_err; }

static char *dup_json(id obj) {
    if (!obj) return NULL;
    NSError *e = nil;
    NSData *d = [NSJSONSerialization dataWithJSONObject:obj options:0 error:&e];
    if (!d) { set_err(e.localizedDescription ?: @"json"); return NULL; }
    char *out = malloc(d.length + 1);
    memcpy(out, d.bytes, d.length);
    out[d.length] = 0;
    return out;
}

static id parse_json(const char *s) {
    if (!s) return nil;
    NSData *d = [NSData dataWithBytes:s length:strlen(s)];
    return [NSJSONSerialization JSONObjectWithData:d options:0 error:nil];
}

// ============================================================== permissions

SD_API int sd_ax_trusted(int prompt) {
    NSDictionary *o = @{ (__bridge NSString *)kAXTrustedCheckOptionPrompt : @(prompt != 0) };
    return AXIsProcessTrustedWithOptions((__bridge CFDictionaryRef)o) ? 1 : 0;
}

SD_API int sd_screen_access(int request) {
    if (CGPreflightScreenCaptureAccess()) return 1;
    return request ? (CGRequestScreenCaptureAccess() ? 1 : 0) : 0;
}

// ============================================================== screen

SD_API int sd_displays(double *out, int max) {
    CGDirectDisplayID ids[32];
    uint32_t n = 0;
    if (CGGetActiveDisplayList(32, ids, &n) != kCGErrorSuccess) return 0;
    CGDirectDisplayID main = CGMainDisplayID();
    int k = 0;
    for (int pass = 0; pass < 2; pass++)
        for (uint32_t i = 0; i < n && k < max; i++) {
            if ((pass == 0) != (ids[i] == main)) continue;
            CGRect b = CGDisplayBounds(ids[i]);
            out[k * 4] = b.origin.x; out[k * 4 + 1] = b.origin.y; out[k * 4 + 2] = b.size.width; out[k * 4 + 3] = b.size.height;
            k++;
        }
    return k;
}

static int g_exclude_self = 0;
SD_API void sd_capture_exclude_self(int exclude) { g_exclude_self = exclude; }

static SCShareableContent *g_content;
static NSDate *g_contentAt;
static NSObject *g_contentLock;

static SCShareableContent *shareable(void) API_AVAILABLE(macos(14.0)) {
    if (!g_contentLock) g_contentLock = [NSObject new];
    @synchronized (g_contentLock) {
        if (g_content && g_contentAt && -[g_contentAt timeIntervalSinceNow] < 2.0) return g_content;
        dispatch_semaphore_t sem = dispatch_semaphore_create(0);
        __block SCShareableContent *got = nil;
        [SCShareableContent getShareableContentExcludingDesktopWindows:NO onScreenWindowsOnly:YES
                                                     completionHandler:^(SCShareableContent *c, NSError *e) {
            got = c;
            if (e) set_err(e.localizedDescription);
            dispatch_semaphore_signal(sem);
        }];
        if (dispatch_semaphore_wait(sem, dispatch_time(DISPATCH_TIME_NOW, 2 * NSEC_PER_SEC)) != 0) return g_content;
        if (got) { g_content = got; g_contentAt = [NSDate date]; }
        return g_content;
    }
}

/// Draw a CGImage into the caller's BGRA buffer at outW x outH.
static int draw_bgra(CGImageRef img, int outW, int outH, uint8_t *bgra) {
    CGColorSpaceRef cs = CGColorSpaceCreateDeviceRGB();
    CGContextRef ctx = CGBitmapContextCreate(bgra, outW, outH, 8, outW * 4, cs,
                                             kCGImageAlphaPremultipliedFirst | kCGBitmapByteOrder32Little);
    CGColorSpaceRelease(cs);
    if (!ctx) { set_err(@"no bitmap context"); return 3; }
    CGContextSetInterpolationQuality(ctx, kCGInterpolationMedium);
    CGContextDrawImage(ctx, CGRectMake(0, 0, outW, outH), img);
    CGContextRelease(ctx);
    return 0;
}

typedef CGImageRef (*ListImageFn)(CGRect, uint32_t, uint32_t, uint32_t);

SD_API int sd_capture(double x, double y, double w, double h, int outW, int outH, uint8_t *bgra) {
    clear_err();
    if (outW <= 0 || outH <= 0 || w <= 0 || h <= 0) { set_err(@"empty region"); return 1; }
    CGRect want = CGRectMake(x, y, w, h);
    if (@available(macOS 14.0, *)) {
        SCShareableContent *content = shareable();
        if (!content) { set_err(@"screen recording is not allowed for this app (System Settings > Privacy & Security > Screen Recording)"); return 2; }
        // The display holding the region's centre; the region is clipped to it.
        SCDisplay *display = nil;
        CGPoint c = CGPointMake(CGRectGetMidX(want), CGRectGetMidY(want));
        for (SCDisplay *d in content.displays)
            if (CGRectContainsPoint(CGDisplayBounds(d.displayID), c)) { display = d; break; }
        if (!display) display = content.displays.firstObject;
        if (!display) { set_err(@"no display"); return 2; }
        CGRect bounds = CGDisplayBounds(display.displayID);
        CGRect src = CGRectIntersection(want, bounds);
        if (CGRectIsEmpty(src)) { set_err(@"region is off screen"); return 1; }
        NSMutableArray<SCRunningApplication *> *skip = [NSMutableArray array];
        if (g_exclude_self)
            for (SCRunningApplication *a in content.applications)
                if (a.processID == getpid()) [skip addObject:a];
        SCContentFilter *filter = [[SCContentFilter alloc] initWithDisplay:display excludingApplications:skip exceptingWindows:@[]];
        SCStreamConfiguration *cfg = [SCStreamConfiguration new];
        cfg.sourceRect = CGRectOffset(src, -bounds.origin.x, -bounds.origin.y);
        cfg.width = (size_t)outW;
        cfg.height = (size_t)outH;
        cfg.showsCursor = NO;
        cfg.pixelFormat = 'BGRA';
        dispatch_semaphore_t sem = dispatch_semaphore_create(0);
        __block CGImageRef shot = NULL;
        [SCScreenshotManager captureImageWithFilter:filter configuration:cfg completionHandler:^(CGImageRef img, NSError *e) {
            if (img) shot = CGImageRetain(img);
            if (e) set_err(e.localizedDescription);
            dispatch_semaphore_signal(sem);
        }];
        if (dispatch_semaphore_wait(sem, dispatch_time(DISPATCH_TIME_NOW, 3 * NSEC_PER_SEC)) != 0) { set_err(@"screen capture timed out"); return 4; }
        if (!shot) return 2;
        int r = draw_bgra(shot, outW, outH, bgra);
        CGImageRelease(shot);
        return r;
    }
    // macOS 13: the older window-list capture, looked up at run time (newer SDKs no longer declare it).
    ListImageFn fn = (ListImageFn)dlsym(RTLD_DEFAULT, "CGWindowListCreateImage");
    if (!fn) { set_err(@"no screen capture on this macOS"); return 2; }
    CGImageRef img = fn(want, 1 /* kCGWindowListOptionOnScreenOnly */, 0, 0);
    if (!img) { set_err(@"screen recording is not allowed for this app"); return 2; }
    int r = draw_bgra(img, outW, outH, bgra);
    CGImageRelease(img);
    return r;
}

static CGImageRef image_from_bgra(const uint8_t *bgra, int w, int h) {
    CGColorSpaceRef cs = CGColorSpaceCreateDeviceRGB();
    CFDataRef data = CFDataCreate(NULL, bgra, (CFIndex)w * h * 4);
    CGDataProviderRef p = CGDataProviderCreateWithCFData(data);
    CGImageRef img = CGImageCreate(w, h, 8, 32, w * 4, cs, kCGImageAlphaNoneSkipFirst | kCGBitmapByteOrder32Little, p, NULL, false, kCGRenderingIntentDefault);
    CGDataProviderRelease(p);
    CFRelease(data);
    CGColorSpaceRelease(cs);
    return img;
}

SD_API int sd_encode(const uint8_t *bgra, int w, int h, int png, int quality, uint8_t **out, int *outLen) {
    clear_err();
    CGImageRef img = image_from_bgra(bgra, w, h);
    if (!img) { set_err(@"bad image"); return 1; }
    NSMutableData *d = [NSMutableData data];
    CFStringRef type = (__bridge CFStringRef)(png ? UTTypePNG.identifier : UTTypeJPEG.identifier);
    CGImageDestinationRef dest = CGImageDestinationCreateWithData((__bridge CFMutableDataRef)d, type, 1, NULL);
    NSDictionary *props = png ? @{} : @{ (__bridge NSString *)kCGImageDestinationLossyCompressionQuality : @(quality / 100.0) };
    CGImageDestinationAddImage(dest, img, (__bridge CFDictionaryRef)props);
    bool ok = CGImageDestinationFinalize(dest);
    CFRelease(dest);
    CGImageRelease(img);
    if (!ok) { set_err(@"encode failed"); return 2; }
    *out = malloc(d.length);
    memcpy(*out, d.bytes, d.length);
    *outLen = (int)d.length;
    return 0;
}

SD_API char *sd_ocr(const uint8_t *bgra, int w, int h) {
    clear_err();
    @autoreleasepool {
        CGImageRef img = image_from_bgra(bgra, w, h);
        if (!img) { set_err(@"bad image"); return NULL; }
        VNRecognizeTextRequest *req = [VNRecognizeTextRequest new];
        req.recognitionLevel = VNRequestTextRecognitionLevelAccurate;
        req.usesLanguageCorrection = YES;
        VNImageRequestHandler *handler = [[VNImageRequestHandler alloc] initWithCGImage:img options:@{}];
        NSError *e = nil;
        BOOL ok = [handler performRequests:@[ req ] error:&e];
        CGImageRelease(img);
        if (!ok) { set_err(e.localizedDescription ?: @"text recognition failed"); return NULL; }
        NSMutableArray *lines = [NSMutableArray array];
        for (VNRecognizedTextObservation *o in req.results) {
            VNRecognizedText *t = [o topCandidates:1].firstObject;
            if (!t) continue;
            CGRect b = o.boundingBox; // normalised, origin bottom-left
            [lines addObject:@{ @"t" : t.string,
                                @"x" : @((int)lround(b.origin.x * w)),
                                @"y" : @((int)lround((1 - b.origin.y - b.size.height) * h)),
                                @"w" : @((int)lround(b.size.width * w)),
                                @"h" : @((int)lround(b.size.height * h)) }];
        }
        return dup_json(lines);
    }
}

SD_API void sd_draw_text(uint8_t *bgra, int w, int h, int x, int y, const char *utf8, int rgb, double size) {
    @autoreleasepool {
        CGColorSpaceRef cs = CGColorSpaceCreateDeviceRGB();
        CGContextRef ctx = CGBitmapContextCreate(bgra, w, h, 8, w * 4, cs, kCGImageAlphaPremultipliedFirst | kCGBitmapByteOrder32Little);
        CGColorSpaceRelease(cs);
        if (!ctx) return;
        // The buffer's first row is the top: flip so text draws upright at (x, y) from the top-left.
        CGContextTranslateCTM(ctx, 0, h);
        CGContextScaleCTM(ctx, 1, -1);
        NSGraphicsContext *g = [NSGraphicsContext graphicsContextWithCGContext:ctx flipped:YES];
        [NSGraphicsContext saveGraphicsState];
        NSGraphicsContext.currentContext = g;
        NSColor *c = [NSColor colorWithSRGBRed:((rgb >> 16) & 255) / 255.0 green:((rgb >> 8) & 255) / 255.0 blue:(rgb & 255) / 255.0 alpha:1];
        NSDictionary *attrs = @{ NSFontAttributeName : [NSFont boldSystemFontOfSize:size], NSForegroundColorAttributeName : c };
        [[NSString stringWithUTF8String:utf8 ?: ""] drawAtPoint:NSMakePoint(x, y) withAttributes:attrs];
        [NSGraphicsContext restoreGraphicsState];
        CGContextRelease(ctx);
    }
}

// ============================================================== apps and input

SD_API int sd_pid_at(double x, double y, int64_t *window, char *name, int nameLen) {
    if (window) *window = 0;
    if (name && nameLen > 0) name[0] = 0;
    CFArrayRef list = CGWindowListCopyWindowInfo(kCGWindowListOptionOnScreenOnly | kCGWindowListExcludeDesktopElements, kCGNullWindowID);
    if (!list) return 0;
    int pid = 0;
    NSArray *windows = CFBridgingRelease(list);
    for (NSDictionary *w in windows) { // front to back
        int owner = [w[(__bridge NSString *)kCGWindowOwnerPID] intValue];
        if (owner == getpid()) continue;
        if ([w[(__bridge NSString *)kCGWindowAlpha] doubleValue] <= 0.01) continue;
        CGRect r;
        if (!CGRectMakeWithDictionaryRepresentation((__bridge CFDictionaryRef)w[(__bridge NSString *)kCGWindowBounds], &r)) continue;
        if (!CGRectContainsPoint(r, CGPointMake(x, y))) continue;
        pid = owner;
        if (window) *window = [w[(__bridge NSString *)kCGWindowNumber] longLongValue];
        NSString *n = w[(__bridge NSString *)kCGWindowOwnerName];
        if (name && nameLen > 0 && n) strlcpy(name, n.UTF8String, nameLen);
        break;
    }
    return pid;
}

SD_API int sd_secure_input(void) {
    // Secure input (a password field anywhere) blocks synthetic key events.
    typedef Boolean (*Fn)(void);
    Fn f = (Fn)dlsym(RTLD_DEFAULT, "IsSecureEventInputEnabled");
    return f && f() ? 1 : 0;
}

SD_API void sd_cursor(double *x, double *y) {
    CGEventRef e = CGEventCreate(NULL);
    CGPoint p = CGEventGetLocation(e);
    CFRelease(e);
    *x = p.x; *y = p.y;
}

static CGEventFlags flags_of(int mods) {
    CGEventFlags f = 0;
    if (mods & 1) f |= kCGEventFlagMaskShift;
    if (mods & 2) f |= kCGEventFlagMaskControl;
    if (mods & 4) f |= kCGEventFlagMaskAlternate;
    if (mods & 8) f |= kCGEventFlagMaskCommand;
    return f;
}

static CGEventSourceRef source(void) {
    static CGEventSourceRef s;
    static dispatch_once_t once;
    dispatch_once(&once, ^{ s = CGEventSourceCreate(kCGEventSourceStatePrivate); });
    return s;
}

static void post(int pid, CGEventRef e, int64_t marker) {
    CGEventSetIntegerValueField(e, kCGEventSourceUserData, marker);
    if (pid > 0) CGEventPostToPid(pid, e);
    else CGEventPost(kCGHIDEventTap, e);
    CFRelease(e);
}

SD_API void sd_mouse(int pid, int64_t window, int kind, double x, double y, int button, int clicks, int mods, int64_t marker) {
    // 0 left, 1 right, 2 middle, 3/4 the side buttons: the same numbers CoreGraphics uses.
    CGMouseButton b = (CGMouseButton)(button < 0 || button > 31 ? 0 : button);
    CGEventType t;
    switch (kind) {
        case 1: t = button == 0 ? kCGEventLeftMouseDown : button == 1 ? kCGEventRightMouseDown : kCGEventOtherMouseDown; break;
        case 2: t = button == 0 ? kCGEventLeftMouseUp : button == 1 ? kCGEventRightMouseUp : kCGEventOtherMouseUp; break;
        case 3: t = button == 0 ? kCGEventLeftMouseDragged : button == 1 ? kCGEventRightMouseDragged : kCGEventOtherMouseDragged; break;
        default: t = kCGEventMouseMoved; break;
    }
    CGEventRef e = CGEventCreateMouseEvent(source(), t, CGPointMake(x, y), b);
    if (!e) return;
    if (clicks > 0) CGEventSetIntegerValueField(e, kCGMouseEventClickState, clicks);
    if (mods) CGEventSetFlags(e, flags_of(mods));
    if (pid > 0 && window > 0) {
        // Events sent to a process are not hit-tested by the window server: say which window they are for.
        CGEventSetIntegerValueField(e, kCGMouseEventWindowUnderMousePointer, window);
        CGEventSetIntegerValueField(e, kCGMouseEventWindowUnderMousePointerThatCanHandleThisEvent, window);
    }
    post(pid, e, marker);
}

SD_API void sd_scroll(int pid, int64_t window, double x, double y, int dy, int dx, int mods, int64_t marker) {
    CGEventRef e = CGEventCreateScrollWheelEvent2(source(), kCGScrollEventUnitLine, 2, dy, dx, 0);
    if (!e) return;
    CGEventSetLocation(e, CGPointMake(x, y));
    if (mods) CGEventSetFlags(e, flags_of(mods));
    if (pid > 0 && window > 0) CGEventSetIntegerValueField(e, kCGMouseEventWindowUnderMousePointer, window);
    post(pid, e, marker);
}

SD_API void sd_scroll_px(double x, double y, int dy, int dx, int mods, int64_t marker) {
    CGEventRef e = CGEventCreateScrollWheelEvent2(source(), kCGScrollEventUnitPixel, 2, dy, dx, 0);
    if (!e) return;
    CGEventSetIntegerValueField(e, kCGScrollWheelEventIsContinuous, 1); // as from a trackpad: apps do not round it to lines
    CGEventSetLocation(e, CGPointMake(x, y));
    if (mods) CGEventSetFlags(e, flags_of(mods));
    post(0, e, marker);
}

SD_API void sd_key(int pid, int keycode, int down, int mods, int64_t marker) {
    CGEventRef e = CGEventCreateKeyboardEvent(source(), (CGKeyCode)keycode, down != 0);
    if (!e) return;
    CGEventSetFlags(e, flags_of(mods));
    post(pid, e, marker);
}

static void text_run(int pid, NSString *s, int64_t marker) {
    // Up to 20 UTF-16 units per event (the limit apps reliably read).
    for (NSUInteger i = 0; i < s.length; i += 20) {
        NSString *part = [s substringWithRange:NSMakeRange(i, MIN(20, s.length - i))];
        unichar buf[20];
        [part getCharacters:buf range:NSMakeRange(0, part.length)];
        for (int down = 1; down >= 0; down--) {
            CGEventRef e = CGEventCreateKeyboardEvent(source(), 0, down != 0);
            if (!e) return;
            CGEventKeyboardSetUnicodeString(e, part.length, buf);
            CGEventSetFlags(e, 0);
            post(pid, e, marker);
        }
    }
}

SD_API void sd_text(int pid, const char *utf8, int64_t marker) {
    NSString *s = [[NSString stringWithUTF8String:utf8 ?: ""] stringByReplacingOccurrencesOfString:@"\r\n" withString:@"\n"];
    // A new line is the Return key (a "\n" character is not a new line to every app).
    NSArray<NSString *> *lines = [s componentsSeparatedByString:@"\n"];
    for (NSUInteger l = 0; l < lines.count; l++) {
        if (l > 0) { sd_key(pid, 36 /* return */, 1, 0, marker); sd_key(pid, 36, 0, 0, marker); }
        text_run(pid, lines[l], marker);
    }
}

// ============================================================== accessibility

static NSMutableDictionary<NSString *, id> *g_elements;   // id -> AXUIElementRef (bridged)
static NSMutableArray<NSString *> *g_elementOrder;
static long g_nextElement;
static NSObject *g_axLock;

static void ax_init(void) {
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        g_elements = [NSMutableDictionary dictionary];
        g_elementOrder = [NSMutableArray array];
        g_axLock = [NSObject new];
        // An app that does not answer is given a second, then skipped, instead of hanging a hand.
        AXUIElementRef sys = AXUIElementCreateSystemWide();
        AXUIElementSetMessagingTimeout(sys, 1.0f);
        CFRelease(sys);
    });
}

static NSString *remember(AXUIElementRef e) {
    @synchronized (g_axLock) {
        pid_t pid = 0;
        AXUIElementGetPid(e, &pid);
        NSString *key = [NSString stringWithFormat:@"%d.%lx", pid, ++g_nextElement];
        g_elements[key] = (__bridge id)e;
        [g_elementOrder addObject:key];
        while (g_elementOrder.count > 8192) {
            [g_elements removeObjectForKey:g_elementOrder.firstObject];
            [g_elementOrder removeObjectAtIndex:0];
        }
        return key;
    }
}

static AXUIElementRef known(NSString *key) {
    @synchronized (g_axLock) { return (__bridge AXUIElementRef)g_elements[key]; }
}

static id attr(AXUIElementRef e, CFStringRef name) {
    CFTypeRef v = NULL;
    if (AXUIElementCopyAttributeValue(e, name, &v) != kAXErrorSuccess || !v) return nil;
    return CFBridgingRelease(v);
}

static BOOL settable(AXUIElementRef e, CFStringRef name) {
    Boolean s = false;
    return AXUIElementIsAttributeSettable(e, name, &s) == kAXErrorSuccess && s;
}

static NSString *str(id v) {
    if ([v isKindOfClass:NSString.class]) return [(NSString *)v length] ? v : nil;
    if ([v isKindOfClass:NSNumber.class]) return [v stringValue];
    if ([v isKindOfClass:NSAttributedString.class]) return [(NSAttributedString *)v string];
    return nil;
}

static NSString *trim(NSString *s, NSUInteger max) {
    if (!s.length) return nil;
    return s.length > max ? [[s substringToIndex:max] stringByAppendingString:@"..."] : s;
}

/// AX roles to the names the rest of the system uses (the UI Automation ones, snake case).
static NSString *role_of(NSString *role, NSString *subrole) {
    static NSDictionary *map;
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        map = @{ @"AXButton" : @"button", @"AXTextField" : @"edit", @"AXTextArea" : @"edit", @"AXSearchField" : @"edit",
                 @"AXComboBox" : @"combo_box", @"AXPopUpButton" : @"combo_box", @"AXCheckBox" : @"check_box",
                 @"AXRadioButton" : @"radio_button", @"AXMenuItem" : @"menu_item", @"AXMenuBarItem" : @"menu_item",
                 @"AXMenu" : @"menu", @"AXMenuBar" : @"menu_bar", @"AXStaticText" : @"text", @"AXWindow" : @"window",
                 @"AXSheet" : @"window", @"AXDialog" : @"window", @"AXSlider" : @"slider", @"AXRow" : @"list_item",
                 @"AXCell" : @"data_item", @"AXList" : @"list", @"AXTable" : @"table", @"AXOutline" : @"tree",
                 @"AXTabGroup" : @"tab", @"AXToolbar" : @"tool_bar", @"AXGroup" : @"group", @"AXScrollArea" : @"pane",
                 @"AXImage" : @"image", @"AXLink" : @"hyperlink", @"AXIncrementor" : @"spinner", @"AXSplitGroup" : @"pane",
                 @"AXApplication" : @"application", @"AXProgressIndicator" : @"progress_bar", @"AXDisclosureTriangle" : @"button",
                 @"AXColorWell" : @"button", @"AXValueIndicator" : @"thumb", @"AXHeading" : @"header", @"AXWebArea" : @"document" };
    });
    if ([subrole isEqualToString:@"AXTabButton"]) return @"tab_item";
    if ([subrole isEqualToString:@"AXOutlineRow"]) return @"tree_item";
    if ([subrole isEqualToString:@"AXSecureTextField"]) return @"edit";
    NSString *r = map[role ?: @""];
    if (r) return r;
    if ([role hasPrefix:@"AX"]) return [[role substringFromIndex:2] lowercaseString];
    return role.lowercaseString ?: @"control";
}

static NSArray *bounds_of(AXUIElementRef e) {
    id pos = attr(e, kAXPositionAttribute), size = attr(e, kAXSizeAttribute);
    CGPoint p; CGSize s;
    if (!pos || !size) return nil;
    if (!AXValueGetValue((__bridge AXValueRef)pos, kAXValueTypeCGPoint, &p)) return nil;
    if (!AXValueGetValue((__bridge AXValueRef)size, kAXValueTypeCGSize, &s)) return nil;
    return @[ @((int)lround(p.x)), @((int)lround(p.y)), @((int)lround(s.width)), @((int)lround(s.height)) ];
}

static NSString *window_title(AXUIElementRef e) {
    id w = attr(e, kAXWindowAttribute);
    if (w) return trim(str(attr((__bridge AXUIElementRef)w, kAXTitleAttribute)), 120);
    return nil;
}

static NSMutableDictionary *describe(AXUIElementRef e, NSString *window) {
    NSString *role = str(attr(e, kAXRoleAttribute)), *subrole = str(attr(e, kAXSubroleAttribute));
    NSString *r = role_of(role, subrole);
    BOOL secure = [subrole isEqualToString:@"AXSecureTextField"];
    id rawValue = attr(e, kAXValueAttribute);
    NSString *value = secure ? @"(hidden)" : trim(str(rawValue), 500);
    NSString *name = str(attr(e, kAXTitleAttribute));
    if (!name) name = str(attr(e, kAXDescriptionAttribute));
    if (!name && [r isEqualToString:@"text"]) name = value;
    if (!name) {
        id titleEl = attr(e, kAXTitleUIElementAttribute);
        if (titleEl) name = str(attr((__bridge AXUIElementRef)titleEl, kAXValueAttribute));
    }
    if (!name) name = str(attr(e, kAXPlaceholderValueAttribute));
    if (!name) name = str(attr(e, kAXHelpAttribute));

    NSMutableArray *actions = [NSMutableArray array];
    CFArrayRef names = NULL;
    NSArray *acts = @[];
    if (AXUIElementCopyActionNames(e, &names) == kAXErrorSuccess && names) acts = CFBridgingRelease(names);
    BOOL press = [acts containsObject:(__bridge NSString *)kAXPressAction];
    BOOL toggleLike = [r isEqualToString:@"check_box"] || [r isEqualToString:@"radio_button"];
    if (press) [actions addObject:toggleLike ? @"toggle" : @"invoke"];
    if (settable(e, kAXSelectedAttribute) || [r isEqualToString:@"tab_item"]) [actions addObject:@"select"];
    id disclosing = attr(e, (CFStringRef)@"AXDisclosing");
    id expanded = attr(e, (CFStringRef)@"AXExpanded");
    if (disclosing || expanded) { [actions addObject:@"expand"]; [actions addObject:@"collapse"]; }
    BOOL valueSettable = settable(e, kAXValueAttribute);
    BOOL numeric = [rawValue isKindOfClass:NSNumber.class] && !toggleLike;
    if (valueSettable && !secure) [actions addObject:numeric ? @"set_range" : @"set_value"];
    if (settable(e, kAXFocusedAttribute) || [acts containsObject:(__bridge NSString *)kAXRaiseAction]) [actions addObject:@"focus"];
    if ([acts containsObject:@"AXScrollToVisible"]) [actions addObject:@"scroll_into_view"];

    NSMutableDictionary *d = [NSMutableDictionary dictionary];
    d[@"id"] = remember(e);
    d[@"role"] = r;
    if (trim(name, 120)) d[@"name"] = trim(name, 120);
    NSString *ident = str(attr(e, (CFStringRef)@"AXIdentifier"));
    if (ident) d[@"automation_id"] = trim(ident, 120);
    NSString *win = window ?: window_title(e);
    if (win) d[@"window"] = win;
    NSArray *b = bounds_of(e);
    if (b) d[@"bounds"] = b;
    if (value && !toggleLike) d[@"value"] = value;
    d[@"actions"] = actions;
    id enabled = attr(e, kAXEnabledAttribute);
    d[@"enabled"] = @(enabled ? [enabled boolValue] : YES);
    d[@"focused"] = @([attr(e, kAXFocusedAttribute) boolValue]);
    d[@"read_only"] = @(!valueSettable && rawValue != nil && !toggleLike);
    if (toggleLike && [rawValue isKindOfClass:NSNumber.class]) {
        int v = [rawValue intValue];
        if (v != 2) d[@"toggled"] = @(v == 1);
    }
    id selected = attr(e, kAXSelectedAttribute);
    if (selected) d[@"selected"] = @([selected boolValue]);
    if (disclosing) d[@"expanded"] = @([disclosing boolValue]);
    else if (expanded) d[@"expanded"] = @([expanded boolValue]);
    if (numeric) {
        id mn = attr(e, kAXMinValueAttribute), mx = attr(e, kAXMaxValueAttribute);
        if ([mn isKindOfClass:NSNumber.class]) d[@"min"] = mn;
        if ([mx isKindOfClass:NSNumber.class]) d[@"max"] = mx;
    }
    return d;
}

SD_API char *sd_ax_at(double x, double y) {
    clear_err();
    ax_init();
    @autoreleasepool {
        AXUIElementRef sys = AXUIElementCreateSystemWide();
        AXUIElementRef e = NULL;
        AXError err = AXUIElementCopyElementAtPosition(sys, (float)x, (float)y, &e);
        CFRelease(sys);
        if (err != kAXErrorSuccess || !e) { set_err(err == kAXErrorAPIDisabled ? @"accessibility is not allowed for this app" : @"no control there"); return NULL; }
        char *out = dup_json(describe(e, nil));
        CFRelease(e);
        return out;
    }
}

/// The apps to search: the frontmost first, then every other ordinary app.
static NSArray<NSRunningApplication *> *apps_in_order(void) {
    NSMutableArray *list = [NSMutableArray array];
    NSRunningApplication *front = NSWorkspace.sharedWorkspace.frontmostApplication;
    if (front) [list addObject:front];
    for (NSRunningApplication *a in NSWorkspace.sharedWorkspace.runningApplications)
        if (a.activationPolicy == NSApplicationActivationPolicyRegular && a.processIdentifier != front.processIdentifier && a.processIdentifier != getpid())
            [list addObject:a];
    return list;
}

static BOOL overlaps(NSArray *b, NSArray *region) {
    if (!region || region.count != 4) return YES;
    if (!b) return NO;
    double ax = [b[0] doubleValue], ay = [b[1] doubleValue], aw = [b[2] doubleValue], ah = [b[3] doubleValue];
    double rx = [region[0] doubleValue], ry = [region[1] doubleValue], rw = [region[2] doubleValue], rh = [region[3] doubleValue];
    return ax < rx + rw && rx < ax + aw && ay < ry + rh && ry < ay + ah;
}

static BOOL contains(NSString *hay, NSString *needle) {
    return hay && [hay rangeOfString:needle options:NSCaseInsensitiveSearch].location != NSNotFound;
}

static BOOL matches(NSDictionary *d, NSDictionary *q) {
    NSString *role = q[@"role"], *name = q[@"name"], *aid = q[@"automation_id"];
    if ([role isKindOfClass:NSString.class] && ![d[@"role"] isEqualToString:role]) return NO;
    if ([aid isKindOfClass:NSString.class] && [(NSString *)(d[@"automation_id"] ?: @"") caseInsensitiveCompare:aid] != NSOrderedSame) return NO;
    if ([name isKindOfClass:NSString.class]) {
        NSString *n = d[@"name"];
        if (!n) return NO;
        NSString *want = [name stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceCharacterSet];
        if ([q[@"exact"] boolValue]) { if ([[n stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceCharacterSet] caseInsensitiveCompare:want] != NSOrderedSame) return NO; }
        else if (!contains(n, want)) return NO;
    }
    return YES;
}

/// Depth-first walk under one element; calls visit(element, depth) until it returns NO.
static void walk(AXUIElementRef root, int maxDepth, int *budget, BOOL (^visit)(AXUIElementRef, int)) {
    NSMutableArray *stack = [NSMutableArray arrayWithObject:@[ (__bridge id)root, @0 ]];
    while (stack.count && *budget > 0) {
        NSArray *top = stack.lastObject;
        [stack removeLastObject];
        AXUIElementRef e = (__bridge AXUIElementRef)top[0];
        int depth = [top[1] intValue];
        (*budget)--;
        if (!visit(e, depth)) return;
        if (depth >= maxDepth) continue;
        NSArray *kids = attr(e, kAXChildrenAttribute);
        for (NSInteger i = (NSInteger)kids.count - 1; i >= 0; i--) [stack addObject:@[ kids[i], @(depth + 1) ]];
    }
}

SD_API char *sd_ax_find(const char *queryJson, int max) {
    clear_err();
    ax_init();
    if (!AXIsProcessTrusted()) { set_err(@"accessibility is not allowed for this app (System Settings > Privacy & Security > Accessibility)"); return NULL; }
    @autoreleasepool {
        NSDictionary *q = parse_json(queryJson) ?: @{};
        NSString *window = [q[@"window"] isKindOfClass:NSString.class] ? q[@"window"] : nil;
        NSArray *region = [q[@"region"] isKindOfClass:NSArray.class] ? q[@"region"] : nil;
        NSMutableArray *hits = [NSMutableArray array];
        BOOL first = YES;
        for (NSRunningApplication *app in apps_in_order()) {
            AXUIElementRef ax = AXUIElementCreateApplication(app.processIdentifier);
            NSArray *windows = attr(ax, kAXWindowsAttribute) ?: @[];
            for (id w in windows) {
                AXUIElementRef we = (__bridge AXUIElementRef)w;
                NSString *title = trim(str(attr(we, kAXTitleAttribute)), 120) ?: app.localizedName;
                if (window && !contains(title, window) && !contains(app.localizedName, window)) continue;
                if (region && !overlaps(bounds_of(we), region)) continue;
                int budget = 20000;
                walk(we, 40, &budget, ^BOOL(AXUIElementRef e, int depth) {
                    // Cheap checks before the full description.
                    NSString *rr = role_of(str(attr(e, kAXRoleAttribute)), str(attr(e, kAXSubroleAttribute)));
                    if ([q[@"role"] isKindOfClass:NSString.class] && ![rr isEqualToString:q[@"role"]]) return YES;
                    NSMutableDictionary *d = describe(e, title);
                    if (matches(d, q) && overlaps(d[@"bounds"], region)) [hits addObject:d];
                    return hits.count < 500;
                });
            }
            CFRelease(ax);
            // "The OK button" means the one in the app being worked in.
            if (first && !window && !region && hits.count > 0) break;
            first = NO;
        }
        [hits sortUsingComparator:^NSComparisonResult(NSDictionary *a, NSDictionary *b) {
            int ay = [a[@"bounds"][1] intValue] / 8, by = [b[@"bounds"][1] intValue] / 8;
            if (ay != by) return ay < by ? NSOrderedAscending : NSOrderedDescending;
            int ax = [a[@"bounds"][0] intValue], bx = [b[@"bounds"][0] intValue];
            return ax < bx ? NSOrderedAscending : ax > bx ? NSOrderedDescending : NSOrderedSame;
        }];
        if ((int)hits.count > max) [hits removeObjectsInRange:NSMakeRange(max, hits.count - max)];
        return dup_json(hits);
    }
}

static AXUIElementRef focused_window(void) {
    NSRunningApplication *front = NSWorkspace.sharedWorkspace.frontmostApplication;
    if (!front) return NULL;
    AXUIElementRef ax = AXUIElementCreateApplication(front.processIdentifier);
    id w = attr(ax, kAXFocusedWindowAttribute);
    CFRelease(ax);
    return w ? (AXUIElementRef)CFBridgingRetain(w) : NULL;
}

SD_API char *sd_ax_tree(const char *rootId, const char *window, int depth, int max) {
    clear_err();
    ax_init();
    if (!AXIsProcessTrusted()) { set_err(@"accessibility is not allowed for this app"); return NULL; }
    @autoreleasepool {
        AXUIElementRef root = NULL;
        if (rootId) {
            root = known([NSString stringWithUTF8String:rootId]);
            if (root) CFRetain(root);
        } else if (window) {
            NSString *want = [NSString stringWithUTF8String:window];
            for (NSRunningApplication *app in apps_in_order()) {
                AXUIElementRef ax = AXUIElementCreateApplication(app.processIdentifier);
                for (id w in attr(ax, kAXWindowsAttribute) ?: @[])
                    if (!root && (contains(str(attr((__bridge AXUIElementRef)w, kAXTitleAttribute)), want) || contains(app.localizedName, want)))
                        root = (AXUIElementRef)CFBridgingRetain(w);
                CFRelease(ax);
                if (root) break;
            }
        } else root = focused_window();
        if (!root) { set_err(@"no such window or control"); return NULL; }
        NSMutableArray *nodes = [NSMutableArray array];
        __block BOOL truncated = NO;
        int budget = 50000;
        NSString *title = window_title(root) ?: str(attr(root, kAXTitleAttribute));
        walk(root, depth, &budget, ^BOOL(AXUIElementRef e, int d) {
            if ((int)nodes.count >= max) { truncated = YES; return NO; }
            [nodes addObject:@{ @"d" : @(d), @"e" : describe(e, title) }];
            return YES;
        });
        CFRelease(root);
        return dup_json(@{ @"nodes" : nodes, @"truncated" : @(truncated) });
    }
}

SD_API char *sd_ax_focused(void) {
    clear_err();
    ax_init();
    @autoreleasepool {
        AXUIElementRef sys = AXUIElementCreateSystemWide();
        id e = attr(sys, kAXFocusedUIElementAttribute);
        CFRelease(sys);
        if (!e) return NULL;
        return dup_json(describe((__bridge AXUIElementRef)e, nil));
    }
}

SD_API char *sd_ax_parent(const char *idc) {
    clear_err();
    ax_init();
    @autoreleasepool {
        AXUIElementRef e = known([NSString stringWithUTF8String:idc ?: ""]);
        if (!e) { set_err(@"that control is no longer known"); return NULL; }
        id parent = attr(e, kAXParentAttribute);
        if (!parent) return NULL;
        return dup_json(describe((__bridge AXUIElementRef)parent, nil));
    }
}

SD_API char *sd_ax_do(const char *idc, const char *action, const char *value) {
    clear_err();
    ax_init();
    @autoreleasepool {
        AXUIElementRef e = known([NSString stringWithUTF8String:idc ?: ""]);
        if (!e) { set_err(@"that control is no longer known; find it again"); return NULL; }
        NSString *a = [NSString stringWithUTF8String:action ?: ""];
        AXError err = kAXErrorActionUnsupported;
        if ([a isEqualToString:@"invoke"] || [a isEqualToString:@"toggle"]) err = AXUIElementPerformAction(e, kAXPressAction);
        else if ([a isEqualToString:@"select"]) {
            err = AXUIElementSetAttributeValue(e, kAXSelectedAttribute, kCFBooleanTrue);
            if (err != kAXErrorSuccess) err = AXUIElementPerformAction(e, kAXPressAction);
        } else if ([a isEqualToString:@"expand"] || [a isEqualToString:@"collapse"]) {
            CFBooleanRef v = [a isEqualToString:@"expand"] ? kCFBooleanTrue : kCFBooleanFalse;
            err = AXUIElementSetAttributeValue(e, (CFStringRef)@"AXDisclosing", v);
            if (err != kAXErrorSuccess) err = AXUIElementSetAttributeValue(e, (CFStringRef)@"AXExpanded", v);
            if (err != kAXErrorSuccess) err = AXUIElementPerformAction(e, kAXPressAction);
        } else if ([a isEqualToString:@"set_value"]) {
            err = AXUIElementSetAttributeValue(e, kAXValueAttribute, (__bridge CFStringRef)[NSString stringWithUTF8String:value ?: ""]);
        } else if ([a isEqualToString:@"set_range"]) {
            NSNumber *n = @([[NSString stringWithUTF8String:value ?: "0"] doubleValue]);
            err = AXUIElementSetAttributeValue(e, kAXValueAttribute, (__bridge CFNumberRef)n);
        } else if ([a isEqualToString:@"focus"]) {
            err = AXUIElementSetAttributeValue(e, kAXFocusedAttribute, kCFBooleanTrue);
            if (err != kAXErrorSuccess) err = AXUIElementPerformAction(e, kAXRaiseAction);
        } else if ([a isEqualToString:@"scroll_into_view"]) {
            err = AXUIElementPerformAction(e, (CFStringRef)@"AXScrollToVisible");
        }
        if (err != kAXErrorSuccess) {
            set_err(err == kAXErrorCannotComplete ? @"the app did not answer" :
                    err == kAXErrorInvalidUIElement ? @"the control went away" :
                    err == kAXErrorAttributeUnsupported || err == kAXErrorActionUnsupported ? @"the control cannot do that" :
                    [NSString stringWithFormat:@"the app refused (AX error %d)", (int)err]);
            return NULL;
        }
        NSString *role = str(attr(e, kAXRoleAttribute));
        if (!role) return dup_json(@{ @"id" : [NSString stringWithUTF8String:idc], @"gone" : @YES }); // a button that closed its dialog
        return dup_json(describe(e, nil));
    }
}

// ============================================================== UI events

static sd_ui_cb g_uiCb;
static NSMutableDictionary<NSNumber *, id> *g_observers; // pid -> AXObserverRef

static int kind_of(CFStringRef n) {
    if (CFEqual(n, kAXWindowCreatedNotification)) return 1;
    if (CFEqual(n, kAXUIElementDestroyedNotification)) return 2;
    if (CFEqual(n, kAXFocusedUIElementChangedNotification)) return 3;
    if (CFEqual(n, kAXMenuOpenedNotification)) return 4;
    if (CFEqual(n, kAXMenuClosedNotification)) return 5;
    if (CFEqual(n, kAXValueChangedNotification)) return 6;
    return 0;
}

static void on_ax(AXObserverRef obs, AXUIElementRef e, CFStringRef n, void *ctx) {
    int kind = kind_of(n);
    if (!kind || !g_uiCb) return;
    @autoreleasepool {
        if (kind == 2) {
            // Only windows going away are worth an event.
            NSString *role = str(attr(e, kAXRoleAttribute));
            if (role && ![role isEqualToString:@"AXWindow"]) return;
        }
        NSMutableDictionary *d = describe(e, nil);
        if (kind == 6 && [d[@"role"] isEqualToString:@"text"]) return; // labels changing are noise
        NSDictionary *info = @{ @"name" : d[@"name"] ?: [NSNull null], @"control_type" : d[@"role"] ?: [NSNull null],
                                @"automation_id" : d[@"automation_id"] ?: [NSNull null], @"window" : d[@"window"] ?: d[@"name"] ?: [NSNull null],
                                @"bounds" : d[@"bounds"] ?: [NSNull null], @"value" : d[@"value"] ?: [NSNull null] };
        char *json = dup_json(info);
        if (json) { g_uiCb(kind, json); free(json); }
    }
}

static void observe(pid_t pid) {
    if (pid == getpid() || g_observers[@(pid)]) return;
    AXObserverRef obs = NULL;
    if (AXObserverCreate(pid, on_ax, &obs) != kAXErrorSuccess || !obs) return;
    AXUIElementRef app = AXUIElementCreateApplication(pid);
    CFStringRef names[] = { kAXWindowCreatedNotification, kAXUIElementDestroyedNotification, kAXFocusedUIElementChangedNotification,
                            kAXMenuOpenedNotification, kAXMenuClosedNotification, kAXValueChangedNotification };
    for (size_t i = 0; i < sizeof names / sizeof names[0]; i++) AXObserverAddNotification(obs, app, names[i], NULL);
    CFRelease(app);
    CFRunLoopAddSource(CFRunLoopGetCurrent(), AXObserverGetRunLoopSource(obs), kCFRunLoopDefaultMode);
    g_observers[@(pid)] = CFBridgingRelease(obs);
}

SD_API int sd_watch_ui(sd_ui_cb cb) {
    ax_init();
    if (!AXIsProcessTrusted()) { set_err(@"accessibility is not allowed for this app"); return 0; }
    g_uiCb = cb;
    NSThread *t = [[NSThread alloc] initWithBlock:^{
        g_observers = [NSMutableDictionary dictionary];
        for (NSRunningApplication *a in NSWorkspace.sharedWorkspace.runningApplications)
            if (a.activationPolicy == NSApplicationActivationPolicyRegular) observe(a.processIdentifier);
        // Apps started later are watched too (checked every 2 s on this thread's run loop).
        [NSTimer scheduledTimerWithTimeInterval:2.0 repeats:YES block:^(NSTimer *timer) {
            for (NSRunningApplication *a in NSWorkspace.sharedWorkspace.runningApplications)
                if (a.activationPolicy == NSApplicationActivationPolicyRegular) observe(a.processIdentifier);
        }];
        CFRunLoopRun();
    }];
    t.name = @"claude-skydive ui events";
    [t start];
    return 1;
}

// ============================================================== the event tap: people and hotkeys

static sd_tap_cb g_tapCb;
static int64_t g_marker;
static CFMachPortRef g_tap;
static int g_tapIgnoreMouse;

static CGEventRef on_tap(CGEventTapProxy proxy, CGEventType type, CGEventRef e, void *ctx) {
    if (type == kCGEventTapDisabledByTimeout || type == kCGEventTapDisabledByUserInput) {
        if (g_tap) CGEventTapEnable(g_tap, true);
        return e;
    }
    if (CGEventGetIntegerValueField(e, kCGEventSourceUserData) == g_marker) return e; // ours
    if (type == kCGEventKeyDown) {
        CGEventFlags f = CGEventGetFlags(e);
        CGEventFlags want = kCGEventFlagMaskControl | kCGEventFlagMaskAlternate | kCGEventFlagMaskShift;
        if ((f & want) == want) {
            int64_t key = CGEventGetIntegerValueField(e, kCGKeyboardEventKeycode);
            if (key == 35 /* P */) { g_tapCb(2); return e; }
            if (key == 7 /* X */) { g_tapCb(3); return e; }
        }
    }
    if (g_tapIgnoreMouse && type != kCGEventKeyDown) return e; // the HID watch tells people from our mice
    g_tapCb(1);
    return e;
}

SD_API int sd_tap(sd_tap_cb cb, int64_t marker, int ignoreMouse) {
    g_tapCb = cb;
    g_marker = marker;
    g_tapIgnoreMouse = ignoreMouse;
    CGEventMask mask = CGEventMaskBit(kCGEventLeftMouseDown) | CGEventMaskBit(kCGEventRightMouseDown) | CGEventMaskBit(kCGEventOtherMouseDown) |
                       CGEventMaskBit(kCGEventMouseMoved) | CGEventMaskBit(kCGEventLeftMouseDragged) | CGEventMaskBit(kCGEventScrollWheel) |
                       CGEventMaskBit(kCGEventKeyDown);
    g_tap = CGEventTapCreate(kCGSessionEventTap, kCGHeadInsertEventTap, kCGEventTapOptionListenOnly, mask, on_tap, NULL);
    if (!g_tap) { set_err(@"cannot watch the keyboard and mouse (System Settings > Privacy & Security > Input Monitoring)"); return 0; }
    NSThread *t = [[NSThread alloc] initWithBlock:^{
        CFRunLoopSourceRef src = CFMachPortCreateRunLoopSource(NULL, g_tap, 0);
        CFRunLoopAddSource(CFRunLoopGetCurrent(), src, kCFRunLoopCommonModes);
        CFRelease(src);
        CGEventTapEnable(g_tap, true);
        CFRunLoopRun();
    }];
    t.name = @"claude-skydive event tap";
    [t start];
    return 1;
}

// ============================================================== the virtual mouse driver

static io_connect_t g_drv = IO_OBJECT_NULL;

SD_API int sd_drv_open(int count, uint32_t *info) {
    clear_err();
    if (g_drv == IO_OBJECT_NULL) {
        io_service_t service = IOServiceGetMatchingService(kIOMainPortDefault, IOServiceNameMatching(SKYDIVE_HID_SERVICE));
        if (service == IO_OBJECT_NULL) { set_err(@"the Claude Skydive driver is not installed or not running (scripts/install-mac-driver.sh)"); return 1; }
        kern_return_t r = IOServiceOpen(service, mach_task_self(), 0, &g_drv);
        IOObjectRelease(service);
        if (r != KERN_SUCCESS) { set_err([NSString stringWithFormat:@"the driver refused the connection (0x%x)", r]); g_drv = IO_OBJECT_NULL; return 2; }
    }
    uint64_t want = (uint64_t)count;
    kern_return_t r = IOConnectCallScalarMethod(g_drv, kSkydiveHIDCreate, &want, 1, NULL, NULL);
    if (r != KERN_SUCCESS) { set_err([NSString stringWithFormat:@"the driver could not make the virtual mice (0x%x)", r]); return 3; }
    uint64_t out[4] = { 0 };
    uint32_t n = 4;
    r = IOConnectCallScalarMethod(g_drv, kSkydiveHIDInfo, NULL, 0, out, &n);
    if (r != KERN_SUCCESS) { set_err([NSString stringWithFormat:@"the driver did not say what it has (0x%x)", r]); return 4; }
    if (info) for (int i = 0; i < 4; i++) info[i] = (uint32_t)out[i];
    return 0;
}

SD_API int sd_drv_report(uint32_t cursor, uint16_t x, uint16_t y, uint8_t buttons, int8_t wheel, int8_t hwheel) {
    if (g_drv == IO_OBJECT_NULL) { set_err(@"the driver is not open"); return 1; }
    skydive_hid_report rep = { cursor, x, y, buttons, wheel, hwheel, 0 };
    kern_return_t r = IOConnectCallStructMethod(g_drv, kSkydiveHIDReport, &rep, sizeof rep, NULL, NULL);
    if (r != KERN_SUCCESS) { set_err([NSString stringWithFormat:@"the driver refused a report (0x%x)", r]); return 2; }
    return 0;
}

SD_API void sd_drv_close(void) {
    if (g_drv != IO_OBJECT_NULL) { IOServiceClose(g_drv); g_drv = IO_OBJECT_NULL; }
}

SD_API void sd_warp(double x, double y) {
    CGWarpMouseCursorPosition(CGPointMake(x, y));
    CGAssociateMouseAndMouseCursorPosition(true);
}

static sd_tap_cb g_hidCb;
static int g_ourVendor;

static void on_hid(void *ctx, IOReturn result, void *sender, IOHIDValueRef value) {
    IOHIDDeviceRef device = IOHIDElementGetDevice(IOHIDValueGetElement(value));
    CFTypeRef vendor = device ? IOHIDDeviceGetProperty(device, CFSTR(kIOHIDVendorIDKey)) : NULL;
    int v = 0;
    if (vendor && CFGetTypeID(vendor) == CFNumberGetTypeID()) CFNumberGetValue((CFNumberRef)vendor, kCFNumberIntType, &v);
    if (v == g_ourVendor) return; // one of our hands
    if (g_hidCb) g_hidCb(1);
}

SD_API int sd_hid_watch(sd_tap_cb cb, int ourVendor) {
    g_hidCb = cb;
    g_ourVendor = ourVendor;
    NSThread *t = [[NSThread alloc] initWithBlock:^{
        IOHIDManagerRef m = IOHIDManagerCreate(kCFAllocatorDefault, kIOHIDOptionsTypeNone);
        NSArray *match = @[ @{ @kIOHIDDeviceUsagePageKey : @(kHIDPage_GenericDesktop), @kIOHIDDeviceUsageKey : @(kHIDUsage_GD_Mouse) },
                            @{ @kIOHIDDeviceUsagePageKey : @(kHIDPage_GenericDesktop), @kIOHIDDeviceUsageKey : @(kHIDUsage_GD_Pointer) },
                            @{ @kIOHIDDeviceUsagePageKey : @(kHIDPage_Digitizer) } ];
        IOHIDManagerSetDeviceMatchingMultiple(m, (__bridge CFArrayRef)match);
        IOHIDManagerRegisterInputValueCallback(m, on_hid, NULL);
        IOHIDManagerScheduleWithRunLoop(m, CFRunLoopGetCurrent(), kCFRunLoopDefaultMode);
        if (IOHIDManagerOpen(m, kIOHIDOptionsTypeNone) != kIOReturnSuccess) return;
        CFRunLoopRun();
    }];
    t.name = @"claude-skydive real mice";
    [t start];
    return 1;
}

// ============================================================== overlay: a marker per cursor

@interface SDMarkerView : NSView
@property(copy) NSString *label;
@property(strong) NSColor *color;
@property BOOL acting;
@end

@implementation SDMarkerView
- (BOOL)isFlipped { return YES; }
- (void)drawRect:(NSRect)dirty {
    NSBezierPath *arrow = [NSBezierPath bezierPath];
    [arrow moveToPoint:NSMakePoint(1, 1)];
    [arrow lineToPoint:NSMakePoint(1, 19)];
    [arrow lineToPoint:NSMakePoint(6, 14)];
    [arrow lineToPoint:NSMakePoint(10, 22)];
    [arrow lineToPoint:NSMakePoint(13, 21)];
    [arrow lineToPoint:NSMakePoint(9, 13)];
    [arrow lineToPoint:NSMakePoint(15, 13)];
    [arrow closePath];
    [self.color setFill];
    [arrow fill];
    [NSColor.whiteColor setStroke];
    arrow.lineWidth = 1;
    [arrow stroke];
    NSDictionary *attrs = @{ NSFontAttributeName : [NSFont boldSystemFontOfSize:11], NSForegroundColorAttributeName : NSColor.whiteColor };
    NSSize s = [self.label sizeWithAttributes:attrs];
    NSRect box = NSMakeRect(16, 18, s.width + 8, s.height + 2);
    [(self.acting ? self.color : [self.color colorWithAlphaComponent:0.75]) setFill];
    [[NSBezierPath bezierPathWithRoundedRect:box xRadius:3 yRadius:3] fill];
    [self.label drawAtPoint:NSMakePoint(20, 19) withAttributes:attrs];
}
@end

static NSMutableDictionary<NSNumber *, NSPanel *> *g_markers;

static NSColor *color_of(NSString *hex) {
    unsigned v = 0x888888;
    if (hex.length >= 7) [[NSScanner scannerWithString:[hex substringFromIndex:1]] scanHexInt:&v];
    return [NSColor colorWithSRGBRed:((v >> 16) & 255) / 255.0 green:((v >> 8) & 255) / 255.0 blue:(v & 255) / 255.0 alpha:1];
}

SD_API void sd_overlay(const char *cursorsJson) {
    NSArray *cursors = parse_json(cursorsJson);
    if (![cursors isKindOfClass:NSArray.class]) return;
    dispatch_async(dispatch_get_main_queue(), ^{
        if (!g_markers) g_markers = [NSMutableDictionary dictionary];
        double top = NSScreen.screens.firstObject.frame.size.height; // Cocoa's origin is bottom-left of the main screen
        NSMutableSet *seen = [NSMutableSet set];
        for (NSDictionary *c in cursors) {
            NSNumber *cid = c[@"id"];
            [seen addObject:cid];
            NSPanel *p = g_markers[cid];
            if (!p) {
                p = [[NSPanel alloc] initWithContentRect:NSMakeRect(0, 0, 220, 44) styleMask:NSWindowStyleMaskBorderless | NSWindowStyleMaskNonactivatingPanel
                                                 backing:NSBackingStoreBuffered defer:NO];
                p.opaque = NO;
                p.backgroundColor = NSColor.clearColor;
                p.ignoresMouseEvents = YES;
                p.hasShadow = NO;
                p.level = NSScreenSaverWindowLevel;
                p.collectionBehavior = NSWindowCollectionBehaviorCanJoinAllSpaces | NSWindowCollectionBehaviorStationary | NSWindowCollectionBehaviorFullScreenAuxiliary;
                p.contentView = [[SDMarkerView alloc] initWithFrame:NSMakeRect(0, 0, 220, 44)];
                g_markers[cid] = p;
            }
            SDMarkerView *v = (SDMarkerView *)p.contentView;
            v.label = c[@"name"] ?: @"";
            v.color = color_of(c[@"color"]);
            v.acting = [c[@"acting"] boolValue];
            v.needsDisplay = YES;
            double x = [c[@"x"] doubleValue], y = [c[@"y"] doubleValue];
            [p setFrameOrigin:NSMakePoint(x, top - y - 44)];
            // Only when it appears: ordering a window makes Stage Manager go over every window again.
            if (!p.isVisible) [p orderFrontRegardless];
        }
        for (NSNumber *cid in g_markers.allKeys)
            if (![seen containsObject:cid]) { [g_markers[cid] orderOut:nil]; [g_markers removeObjectForKey:cid]; }
    });
}

SD_API void sd_run(void) {
    @autoreleasepool {
        [NSApplication sharedApplication];
        [NSApp setActivationPolicy:NSApplicationActivationPolicyAccessory]; // no Dock icon
        [NSApp run];
    }
}

SD_API void sd_stop(void) {
    dispatch_async(dispatch_get_main_queue(), ^{
        [NSApp stop:nil];
        // stop: only takes effect after the next event.
        NSEvent *e = [NSEvent otherEventWithType:NSEventTypeApplicationDefined location:NSZeroPoint modifierFlags:0 timestamp:0
                                    windowNumber:0 context:nil subtype:0 data1:0 data2:0];
        [NSApp postEvent:e atStart:YES];
    });
}

// ============================================================== the laser pointer

// Shape layers, moved and recoloured: the GPU composites them. (Painting a Retina desktop's worth of
// bitmap for every step of a 32-point dot slowed the whole screen down.)
@interface SDLaserView : NSView
@property CGRect desk; // the display, in CoreGraphics coordinates (top-left origin)
@property(strong) CALayer *dot;
@property(strong) CAShapeLayer *ring;
@property(strong) NSMutableArray<CAShapeLayer *> *lines;
@property NSUInteger used;
- (void)show:(NSDictionary *)f;
@end

static CGColorRef laser_color(double r, double g, double b, double a) CF_RETURNS_RETAINED {
    return CGColorCreateSRGB(r, g, b, a);
}

@implementation SDLaserView
- (BOOL)isFlipped { return YES; }
- (instancetype)initWithFrame:(NSRect)frame {
    if (!(self = [super initWithFrame:frame])) return nil;
    self.wantsLayer = YES;
    self.lines = [NSMutableArray array];
    self.ring = [CAShapeLayer layer];
    self.ring.zPosition = 1;
    [self.layer addSublayer:self.ring];
    self.dot = [CALayer layer];
    self.dot.zPosition = 2;
    const double look[3][5] = { { 16, 1, 0.12, 0.12, 0.35 }, { 8, 1, 0.12, 0.12, 1 }, { 3, 1, 0.9, 0.9, 0.9 } };
    for (int i = 0; i < 3; i++) {
        CALayer *l = [CALayer layer];
        l.bounds = CGRectMake(0, 0, 2 * look[i][0], 2 * look[i][0]);
        l.cornerRadius = look[i][0];
        CGColorRef c = laser_color(look[i][1], look[i][2], look[i][3], look[i][4]);
        l.backgroundColor = c;
        CGColorRelease(c);
        [self.dot addSublayer:l];
    }
    [self.layer addSublayer:self.dot];
    return self;
}
- (CGPoint)at:(NSArray *)p { return CGPointMake([p[0] doubleValue] - self.desk.origin.x, [p[1] doubleValue] - self.desk.origin.y); }
- (void)line:(CGPathRef)path width:(double)width green:(double)green alpha:(double)alpha {
    if (self.used == self.lines.count) {
        CAShapeLayer *made = [CAShapeLayer layer];
        made.fillColor = NULL;
        made.lineCap = kCALineCapRound;
        made.lineJoin = kCALineJoinRound;
        [self.lines addObject:made];
        [self.layer addSublayer:made];
    }
    CAShapeLayer *l = self.lines[self.used++];
    l.hidden = NO;
    l.contentsScale = self.window.backingScaleFactor; // sharp on Retina
    l.path = path;
    l.lineWidth = width;
    CGColorRef c = laser_color(1, green, green, alpha);
    l.strokeColor = c;
    CGColorRelease(c);
}
- (void)show:(NSDictionary *)f {
    [CATransaction begin];
    [CATransaction setDisableActions:YES]; // no easing of our own steps
    self.used = 0;
    self.ring.contentsScale = self.window.backingScaleFactor;
    for (NSDictionary *stroke in f[@"ink"] ?: @[]) {
        NSArray *pts = stroke[@"p"];
        if (pts.count < 2) continue;
        double a = [stroke[@"a"] doubleValue];
        CGMutablePathRef path = CGPathCreateMutable();
        for (NSUInteger i = 0; i < pts.count; i++) {
            CGPoint c = [self at:pts[i]];
            if (i == 0) CGPathMoveToPoint(path, NULL, c.x, c.y); else CGPathAddLineToPoint(path, NULL, c.x, c.y);
        }
        [self line:path width:14 green:0.12 alpha:0.28 * a];
        [self line:path width:5 green:0.16 alpha:0.92 * a];
        CGPathRelease(path);
    }
    NSArray *trail = f[@"trail"] ?: @[];
    for (NSUInteger i = 1; i < trail.count; i++) {
        double a = MIN([trail[i - 1][2] doubleValue], [trail[i][2] doubleValue]);
        CGPoint from = [self at:trail[i - 1]], to = [self at:trail[i]];
        if (CGPointEqualToPoint(from, to)) continue;
        CGMutablePathRef path = CGPathCreateMutable();
        CGPathMoveToPoint(path, NULL, from.x, from.y);
        CGPathAddLineToPoint(path, NULL, to.x, to.y);
        [self line:path width:2 + 9 * a green:0.14 alpha:0.8 * a];
        CGPathRelease(path);
    }
    for (NSUInteger i = self.used; i < self.lines.count; i++) self.lines[i].hidden = YES;

    NSArray *dot = f[@"dot"];
    BOOL pointing = [dot isKindOfClass:NSArray.class];
    // A finger on the glass: a ring closes round the dot; held long enough to pick up, it opens wide.
    int touch = pointing ? [f[@"touch"] intValue] : 0;
    self.dot.hidden = !pointing;
    self.ring.hidden = touch <= 0;
    if (pointing) self.dot.position = [self at:dot];
    if (touch > 0) {
        double r = touch == 1 ? 15 : 26;
        CGPathRef circle = CGPathCreateWithEllipseInRect(CGRectMake(-r, -r, 2 * r, 2 * r), NULL);
        self.ring.path = circle;
        CGPathRelease(circle);
        self.ring.position = [self at:dot];
        self.ring.lineWidth = touch == 1 ? 3 : 4;
        CGColorRef fill = laser_color(1, 0.12, 0.12, touch == 1 ? 0.35 : 0.22), edge = laser_color(1, 1, 1, 0.95);
        self.ring.fillColor = fill;
        self.ring.strokeColor = edge;
        CGColorRelease(fill);
        CGColorRelease(edge);
    }
    [CATransaction commit];
}
@end

// One click-through panel per display (macOS shows a window on one display only), made again when the
// displays change, and on screen only while something of the laser is there.
static NSMutableArray<NSPanel *> *g_lasers;
static _Atomic bool g_lasersStale = true;

static void lasers_changed(CGDirectDisplayID display, CGDisplayChangeSummaryFlags flags, void *info) {
    if (!(flags & kCGDisplayBeginConfigurationFlag)) g_lasersStale = true;
}

static bool laser_touches(NSDictionary *f, CGRect desk) {
    CGRect near = CGRectInset(desk, -30, -30); // the ring reaches past the point
    bool (^in)(NSArray *) = ^bool(NSArray *p) { return CGRectContainsPoint(near, CGPointMake([p[0] doubleValue], [p[1] doubleValue])); };
    if ([f[@"dot"] isKindOfClass:NSArray.class] && in(f[@"dot"])) return true;
    for (NSArray *p in f[@"trail"] ?: @[]) if (in(p)) return true;
    for (NSDictionary *stroke in f[@"ink"] ?: @[]) for (NSArray *p in stroke[@"p"]) if (in(p)) return true;
    return false;
}

SD_API void sd_laser(const char *frameJson) {
    NSDictionary *f = parse_json(frameJson);
    if (![f isKindOfClass:NSDictionary.class]) return;
    dispatch_async(dispatch_get_main_queue(), ^{
        static dispatch_once_t once;
        dispatch_once(&once, ^{ CGDisplayRegisterReconfigurationCallback(lasers_changed, NULL); });
        if (atomic_exchange(&g_lasersStale, false)) {
            for (NSPanel *old in g_lasers) [old orderOut:nil];
            g_lasers = [NSMutableArray array];
            CGDirectDisplayID ids[16]; uint32_t n = 0;
            CGGetActiveDisplayList(16, ids, &n);
            double top = CGDisplayBounds(CGMainDisplayID()).size.height; // Cocoa's origin is bottom-left of the main display
            for (uint32_t i = 0; i < n; i++) {
                CGRect desk = CGDisplayBounds(ids[i]);
                NSRect frame = NSMakeRect(desk.origin.x, top - desk.origin.y - desk.size.height, desk.size.width, desk.size.height);
                NSPanel *p = [[NSPanel alloc] initWithContentRect:frame styleMask:NSWindowStyleMaskBorderless | NSWindowStyleMaskNonactivatingPanel backing:NSBackingStoreBuffered defer:NO];
                p.opaque = NO; p.backgroundColor = NSColor.clearColor; p.ignoresMouseEvents = YES; p.hasShadow = NO;
                p.level = NSScreenSaverWindowLevel;
                p.collectionBehavior = NSWindowCollectionBehaviorCanJoinAllSpaces | NSWindowCollectionBehaviorStationary | NSWindowCollectionBehaviorFullScreenAuxiliary;
                SDLaserView *v = [[SDLaserView alloc] initWithFrame:NSMakeRect(0, 0, frame.size.width, frame.size.height)];
                v.desk = desk;
                p.contentView = v;
                [g_lasers addObject:p];
            }
        }
        for (NSPanel *p in g_lasers) {
            SDLaserView *v = (SDLaserView *)p.contentView;
            if (!laser_touches(f, v.desk)) { if (p.isVisible) [p orderOut:nil]; continue; }
            [v show:f];
            if (!p.isVisible) [p orderFrontRegardless]; // once, not every frame: see sd_overlay
        }
    });
}

// ============================================================== the camera

static _Atomic(sd_face_cb) g_faceCb;
static atomic_bool g_faceBusy;

SD_API void sd_face_track(sd_face_cb cb) { g_faceCb = cb; }

// The biggest face in the frame, through Vision. Revision 3 gives continuous yaw, pitch and roll.
static void sd_face_once(CVPixelBufferRef px, sd_face_cb cb) {
    @autoreleasepool {
        VNDetectFaceRectanglesRequest *req = [VNDetectFaceRectanglesRequest new];
        req.revision = VNDetectFaceRectanglesRequestRevision3;
        VNImageRequestHandler *handler = [[VNImageRequestHandler alloc] initWithCVPixelBuffer:px options:@{}];
        if (![handler performRequests:@[req] error:nil]) return;
        VNFaceObservation *best = nil;
        for (VNFaceObservation *o in req.results)
            if (!best || o.boundingBox.size.width > best.boundingBox.size.width) best = o;
        if (!best) { cb(-1, -1, 0, 0, NAN, NAN, NAN, 0); return; }
        CGRect b = best.boundingBox; // normalised, bottom-left origin
        cb((float)(b.origin.x + b.size.width / 2), (float)(1 - (b.origin.y + b.size.height / 2)),
           (float)b.size.width, (float)b.size.height,
           best.yaw ? best.yaw.floatValue : NAN, best.pitch ? best.pitch.floatValue : NAN,
           best.roll ? best.roll.floatValue : NAN, best.confidence);
    }
}

@interface SDCamera : NSObject <AVCaptureVideoDataOutputSampleBufferDelegate>
@property(nonatomic) sd_frame_cb cb;
@end

@implementation SDCamera
- (void)captureOutput:(AVCaptureOutput *)output didOutputSampleBuffer:(CMSampleBufferRef)sample fromConnection:(AVCaptureConnection *)connection {
    CVImageBufferRef px = CMSampleBufferGetImageBuffer(sample);
    if (!px) return;
    sd_face_cb face = g_faceCb;
    // Off the camera's queue: finding the face takes longer than a frame has, and the hands need every
    // frame. One at a time; frames that arrive meanwhile are skipped for the face only.
    if (face && !atomic_exchange(&g_faceBusy, true)) {
        static dispatch_queue_t faceQueue;
        static dispatch_once_t once;
        dispatch_once(&once, ^{ faceQueue = dispatch_queue_create("claude-skydive face", DISPATCH_QUEUE_SERIAL); });
        CVPixelBufferRetain(px);
        dispatch_async(faceQueue, ^{
            if (g_faceCb) sd_face_once(px, face);
            CVPixelBufferRelease(px);
            atomic_store(&g_faceBusy, false);
        });
    }
    if (!self.cb) return;
    CVPixelBufferLockBaseAddress(px, kCVPixelBufferLock_ReadOnly);
    self.cb((const uint8_t *)CVPixelBufferGetBaseAddress(px), (int)CVPixelBufferGetWidth(px), (int)CVPixelBufferGetHeight(px), (int)CVPixelBufferGetBytesPerRow(px));
    CVPixelBufferUnlockBaseAddress(px, kCVPixelBufferLock_ReadOnly);
}
@end

static AVCaptureSession *g_session;
static SDCamera *g_camera;
static dispatch_queue_t g_cameraQueue;

SD_API int sd_camera_access(int request) {
    AVAuthorizationStatus s = [AVCaptureDevice authorizationStatusForMediaType:AVMediaTypeVideo];
    if (s == AVAuthorizationStatusAuthorized) return 1;
    if (s != AVAuthorizationStatusNotDetermined || !request) return 0;
    dispatch_semaphore_t sem = dispatch_semaphore_create(0);
    __block BOOL granted = NO;
    [AVCaptureDevice requestAccessForMediaType:AVMediaTypeVideo completionHandler:^(BOOL ok) { granted = ok; dispatch_semaphore_signal(sem); }];
    dispatch_semaphore_wait(sem, dispatch_time(DISPATCH_TIME_NOW, 60 * NSEC_PER_SEC));
    return granted ? 1 : 0;
}

SD_API int sd_camera_start(int width, int height, sd_frame_cb cb) {
    clear_err();
    if (!sd_camera_access(1)) { set_err(@"the camera is not allowed for this app (System Settings > Privacy & Security > Camera)"); return 1; }
    AVCaptureDevice *device = [AVCaptureDevice defaultDeviceWithMediaType:AVMediaTypeVideo];
    if (!device) { set_err(@"no camera found"); return 2; }
    NSError *e = nil;
    AVCaptureDeviceInput *input = [AVCaptureDeviceInput deviceInputWithDevice:device error:&e];
    if (!input) { set_err(e.localizedDescription ?: @"the camera could not be opened"); return 3; }
    g_session = [AVCaptureSession new];
    g_session.sessionPreset = width <= 640 ? AVCaptureSessionPreset640x480 : AVCaptureSessionPreset1280x720;
    if (![g_session canAddInput:input]) { set_err(@"the camera is in use"); return 4; }
    [g_session addInput:input];
    AVCaptureVideoDataOutput *out = [AVCaptureVideoDataOutput new];
    out.videoSettings = @{ (__bridge NSString *)kCVPixelBufferPixelFormatTypeKey : @(kCVPixelFormatType_32BGRA) };
    out.alwaysDiscardsLateVideoFrames = YES; // always the newest frame: no lag building up
    g_camera = [SDCamera new];
    g_camera.cb = cb;
    g_cameraQueue = dispatch_queue_create("claude-skydive camera", DISPATCH_QUEUE_SERIAL);
    [out setSampleBufferDelegate:g_camera queue:g_cameraQueue];
    if (![g_session canAddOutput:out]) { set_err(@"the camera output could not be set up"); return 5; }
    [g_session addOutput:out];
    [g_session startRunning];
    return 0;
}

SD_API void sd_camera_stop(void) {
    g_faceCb = NULL;
    [g_session stopRunning];
    g_session = nil;
    g_camera = nil;
}

// ============================================================== voice: microphone, talk key, caption

static AVAudioEngine *g_audio;
static sd_audio_cb g_audioCb;

SD_API int sd_mic_access(int request) {
    AVAuthorizationStatus s = [AVCaptureDevice authorizationStatusForMediaType:AVMediaTypeAudio];
    if (s == AVAuthorizationStatusAuthorized) return 1;
    if (s != AVAuthorizationStatusNotDetermined || !request) return 0;
    dispatch_semaphore_t sem = dispatch_semaphore_create(0);
    __block BOOL granted = NO;
    [AVCaptureDevice requestAccessForMediaType:AVMediaTypeAudio completionHandler:^(BOOL ok) { granted = ok; dispatch_semaphore_signal(sem); }];
    dispatch_semaphore_wait(sem, dispatch_time(DISPATCH_TIME_NOW, 60 * NSEC_PER_SEC));
    return granted ? 1 : 0;
}

SD_API int sd_mic_start(sd_audio_cb cb) {
    clear_err();
    if (g_audio) return 0;
    if (!sd_mic_access(1)) { set_err(@"the microphone is not allowed for this app (System Settings > Privacy & Security > Microphone)"); return 1; }
    AVAudioEngine *engine = [AVAudioEngine new];
    AVAudioInputNode *input = engine.inputNode;
    AVAudioFormat *inFmt = [input outputFormatForBus:0];
    if (inFmt.sampleRate <= 0 || inFmt.channelCount == 0) { set_err(@"no microphone found"); return 2; }
    // What the speech models take: 16 kHz, mono, 16-bit.
    AVAudioFormat *speech = [[AVAudioFormat alloc] initWithCommonFormat:AVAudioPCMFormatInt16 sampleRate:16000 channels:1 interleaved:YES];
    AVAudioConverter *conv = [[AVAudioConverter alloc] initFromFormat:inFmt toFormat:speech];
    if (!conv) { set_err(@"the microphone's sound cannot be converted for speech"); return 3; }
    g_audioCb = cb;
    // About 100 ms a block.
    AVAudioFrameCount block = (AVAudioFrameCount)(inFmt.sampleRate / 10);
    [input installTapOnBus:0 bufferSize:block format:inFmt block:^(AVAudioPCMBuffer *buf, AVAudioTime *when) {
        AVAudioFrameCount cap = (AVAudioFrameCount)(buf.frameLength * 16000.0 / inFmt.sampleRate) + 32;
        AVAudioPCMBuffer *out = [[AVAudioPCMBuffer alloc] initWithPCMFormat:speech frameCapacity:cap];
        __block BOOL given = NO;
        NSError *err = nil;
        [conv convertToBuffer:out error:&err withInputFromBlock:^AVAudioBuffer *(AVAudioPacketCount n, AVAudioConverterInputStatus *status) {
            if (given) { *status = AVAudioConverterInputStatus_NoDataNow; return nil; }
            given = YES;
            *status = AVAudioConverterInputStatus_HaveData;
            return buf;
        }];
        sd_audio_cb f = g_audioCb;
        if (out.frameLength > 0 && f) f(out.int16ChannelData[0], (int)out.frameLength);
    }];
    [engine prepare];
    NSError *e = nil;
    if (![engine startAndReturnError:&e]) {
        [input removeTapOnBus:0];
        set_err(e.localizedDescription ?: @"the microphone could not be started");
        return 4;
    }
    g_audio = engine;
    return 0;
}

SD_API void sd_mic_stop(void) {
    if (!g_audio) return;
    [g_audio.inputNode removeTapOnBus:0];
    [g_audio stop];
    g_audio = nil;
    g_audioCb = NULL;
}

// Each talk key with its own callback and whether it is down.
typedef struct { int key; int held; sd_tap_cb cb; } SDTalkKey;
static SDTalkKey g_talk[4];
static _Atomic int g_talkCount;
static CFMachPortRef g_talkTap;

/// The device-specific flag of a modifier key (left and right told apart), or 0 for an ordinary key.
static CGEventFlags talk_flag(int keycode) {
    switch (keycode) {
        case 63: return kCGEventFlagMaskSecondaryFn; // fn / globe
        case 61: return 0x40;    // right option
        case 58: return 0x20;    // left option
        case 54: return 0x10;    // right command
        case 62: return 0x2000;  // right control
        case 60: return 0x04;    // right shift
        default: return 0;
    }
}

static CGEventRef on_talk(CGEventTapProxy proxy, CGEventType type, CGEventRef e, void *ctx) {
    if (type == kCGEventTapDisabledByTimeout || type == kCGEventTapDisabledByUserInput) {
        if (g_talkTap) CGEventTapEnable(g_talkTap, true);
        return e;
    }
    if (CGEventGetIntegerValueField(e, kCGEventSourceUserData) == g_marker && g_marker != 0) return e; // our own typing
    int key = (int)CGEventGetIntegerValueField(e, kCGKeyboardEventKeycode);
    if (type != kCGEventFlagsChanged && CGEventGetIntegerValueField(e, kCGKeyboardEventAutorepeat)) return e;
    int count = g_talkCount;
    for (int i = 0; i < count; i++) {
        SDTalkKey *t = &g_talk[i];
        CGEventFlags flag = talk_flag(t->key);
        if (key == t->key && (flag != 0) == (type == kCGEventFlagsChanged)) {
            int down = flag ? (CGEventGetFlags(e) & flag) != 0 : type == kCGEventKeyDown;
            if (down != t->held) { t->held = down; t->cb(down ? 1 : 0); }
        } else if (t->held && key != t->key && type != kCGEventKeyUp) {
            t->cb(2); // another key with it: a shortcut, not talking
        }
    }
    return e;
}

SD_API int sd_talk_key(int keycode, sd_tap_cb cb) {
    clear_err();
    if (g_talkCount >= 4) { set_err(@"too many talk keys"); return 0; }
    g_talk[g_talkCount] = (SDTalkKey){ .key = keycode, .held = 0, .cb = cb };
    g_talkCount++;
    if (g_talkTap) return 1; // already watching
    CGEventMask mask = CGEventMaskBit(kCGEventFlagsChanged) | CGEventMaskBit(kCGEventKeyDown) | CGEventMaskBit(kCGEventKeyUp);
    g_talkTap = CGEventTapCreate(kCGSessionEventTap, kCGHeadInsertEventTap, kCGEventTapOptionListenOnly, mask, on_talk, NULL);
    if (!g_talkTap) { g_talkCount--; set_err(@"cannot watch the keyboard (System Settings > Privacy & Security > Input Monitoring)"); return 0; }
    NSThread *t = [[NSThread alloc] initWithBlock:^{
        CFRunLoopSourceRef src = CFMachPortCreateRunLoopSource(NULL, g_talkTap, 0);
        CFRunLoopAddSource(CFRunLoopGetCurrent(), src, kCFRunLoopCommonModes);
        CFRelease(src);
        CGEventTapEnable(g_talkTap, true);
        CFRunLoopRun();
    }];
    t.name = @"claude-skydive talk key";
    [t start];
    return 1;
}

@interface SDCaptionView : NSView
@property(copy) NSString *text;
@property int state;
@end

@implementation SDCaptionView
- (void)drawRect:(NSRect)dirty {
    NSRect r = NSInsetRect(self.bounds, 1, 1);
    [[NSColor colorWithSRGBRed:0.08 green:0.08 blue:0.1 alpha:0.88] setFill];
    [[NSBezierPath bezierPathWithRoundedRect:r xRadius:r.size.height / 2 yRadius:r.size.height / 2] fill];
    NSColor *dot = self.state == 0 ? [NSColor colorWithSRGBRed:1 green:0.25 blue:0.25 alpha:1]
                 : self.state == 1 ? [NSColor colorWithSRGBRed:1 green:0.75 blue:0.2 alpha:1]
                 : self.state == 3 ? [NSColor colorWithSRGBRed:0.85 green:0.47 blue:0.34 alpha:1]
                                   : [NSColor colorWithSRGBRed:0.7 green:0.7 blue:0.7 alpha:1];
    [dot setFill];
    CGFloat mid = NSMidY(r);
    [[NSBezierPath bezierPathWithOvalInRect:NSMakeRect(r.origin.x + 16, mid - 6, 12, 12)] fill];
    NSDictionary *a = @{ NSFontAttributeName : [NSFont systemFontOfSize:17 weight:NSFontWeightMedium],
                         NSForegroundColorAttributeName : self.state == 2 ? [NSColor colorWithSRGBRed:1 green:0.6 blue:0.6 alpha:1] : NSColor.whiteColor };
    NSString *t = self.text.length ? self.text : (self.state == 0 ? @"Listening…" : @"…");
    NSSize sz = [t sizeWithAttributes:a];
    [t drawAtPoint:NSMakePoint(r.origin.x + 40, mid - sz.height / 2) withAttributes:a];
}
@end

static NSPanel *g_caption;

SD_API void sd_caption(const char *utf8, int state) {
    NSString *text = utf8 ? [NSString stringWithUTF8String:utf8] : nil;
    dispatch_async(dispatch_get_main_queue(), ^{
        if (!text) { [g_caption orderOut:nil]; return; }
        NSScreen *screen = NSScreen.mainScreen ?: NSScreen.screens.firstObject;
        NSRect vis = screen.visibleFrame;
        NSDictionary *a = @{ NSFontAttributeName : [NSFont systemFontOfSize:17 weight:NSFontWeightMedium] };
        // The end of what was said: the newest words stay in view.
        NSString *shown = text;
        CGFloat maxW = vis.size.width * 0.6;
        while (shown.length > 1 && [shown sizeWithAttributes:a].width > maxW - 64) shown = [@"…" stringByAppendingString:[shown substringFromIndex:MIN(shown.length - 1, (NSUInteger)8)]];
        CGFloat w = MAX(220, MIN(maxW, [(shown.length ? shown : @"Listening…") sizeWithAttributes:a].width + 64)), h = 44;
        NSRect frame = NSMakeRect(NSMidX(vis) - w / 2, vis.origin.y + 60, w, h);
        if (!g_caption) {
            g_caption = [[NSPanel alloc] initWithContentRect:frame styleMask:NSWindowStyleMaskBorderless | NSWindowStyleMaskNonactivatingPanel backing:NSBackingStoreBuffered defer:NO];
            g_caption.opaque = NO; g_caption.backgroundColor = NSColor.clearColor; g_caption.ignoresMouseEvents = YES; g_caption.hasShadow = YES;
            g_caption.level = NSScreenSaverWindowLevel;
            g_caption.collectionBehavior = NSWindowCollectionBehaviorCanJoinAllSpaces | NSWindowCollectionBehaviorStationary | NSWindowCollectionBehaviorFullScreenAuxiliary;
            g_caption.contentView = [[SDCaptionView alloc] initWithFrame:NSMakeRect(0, 0, w, h)];
        }
        [g_caption setFrame:frame display:NO];
        SDCaptionView *v = (SDCaptionView *)g_caption.contentView;
        v.frame = NSMakeRect(0, 0, w, h);
        v.text = shown;
        v.state = state;
        v.needsDisplay = YES;
        if (!g_caption.isVisible) [g_caption orderFrontRegardless]; // once, not for every word: see sd_overlay
    });
}

// ============================================================== a message to a chat app

static NSString *label_of(AXUIElementRef e) { return str(attr(e, kAXDescriptionAttribute)) ?: str(attr(e, kAXTitleAttribute)) ?: @""; }

/// The chat's message box and its Send button, in the app's windows, front one first.
static id chat_part(AXUIElementRef app, BOOL wantBox) {
    __block id found = nil;
    for (id w in attr(app, kAXWindowsAttribute) ?: @[]) {
        int budget = 30000;
        walk((__bridge AXUIElementRef)w, 80, &budget, ^BOOL(AXUIElementRef e, int depth) {
            NSString *role = str(attr(e, kAXRoleAttribute));
            if (wantBox ? [role isEqualToString:@"AXTextArea"] && [label_of(e) isEqualToString:@"Prompt"]
                        : [role isEqualToString:@"AXButton"] && [label_of(e) hasPrefix:@"Send"] && [attr(e, kAXEnabledAttribute) boolValue])
                found = (__bridge id)e;
            return found == nil;
        });
        if (found) break;
    }
    return found;
}

static id wait_part(AXUIElementRef app, BOOL wantBox, double seconds) {
    NSDate *until = [NSDate dateWithTimeIntervalSinceNow:seconds];
    for (;;) {
        id p = chat_part(app, wantBox);
        if (p || until.timeIntervalSinceNow <= 0) return p;
        usleep(60000);
    }
}

/// Put text in a running chat app's message box and press Send, through the app itself: it need not be in
/// front and no key is typed. A draft already in the box is put back afterwards. 1 = sent.
SD_API int sd_chat_send_pid(int pid, const char *utf8) {
    clear_err();
    ax_init();
    if (!AXIsProcessTrusted()) { set_err(@"accessibility is not allowed for this app"); return 0; }
    @autoreleasepool {
        NSString *text = [NSString stringWithUTF8String:utf8 ?: ""];
        if (!text.length) { set_err(@"nothing to send"); return 0; }
        AXUIElementRef app = AXUIElementCreateApplication(pid);
        AXUIElementSetMessagingTimeout(app, 3);
        id keep = CFBridgingRelease(app);
        // Chromium apps describe their page only when asked to.
        AXUIElementSetAttributeValue(app, CFSTR("AXManualAccessibility"), kCFBooleanTrue);
        id box = wait_part(app, YES, 5);
        if (!box) { set_err(@"no chat with a message box is open in it"); (void)keep; return 0; }
        AXUIElementRef b = (__bridge AXUIElementRef)box;
        NSString *draft = str(attr(b, kAXValueAttribute)) ?: @"";
        if (![draft stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet].length) draft = @"";
        if (AXUIElementSetAttributeValue(b, kAXValueAttribute, (__bridge CFStringRef)text) != kAXErrorSuccess) { set_err(@"its message box took no text"); return 0; }
        BOOL sent = NO;
        id send = wait_part(app, NO, 3);
        if (send && [str(attr(b, kAXValueAttribute)) containsString:[text substringToIndex:MIN(text.length, (NSUInteger)12)]]
            && AXUIElementPerformAction((__bridge AXUIElementRef)send, kAXPressAction) == kAXErrorSuccess) {
            // Sent once the box has let go of it.
            NSDate *until = [NSDate dateWithTimeIntervalSinceNow:4];
            NSString *start = [text substringToIndex:MIN(text.length, (NSUInteger)12)];
            while (!sent && until.timeIntervalSinceNow > 0) {
                id now = chat_part(app, YES); // a new chat may put up a new box
                if (now) { box = now; b = (__bridge AXUIElementRef)box; }
                sent = now && ![str(attr(b, kAXValueAttribute)) containsString:start];
                if (!sent) usleep(60000);
            }
        }
        if (!sent) set_err(send ? @"it did not take the message" : @"it has no Send button now");
        if (draft.length || !sent) AXUIElementSetAttributeValue(b, kAXValueAttribute, (__bridge CFStringRef)draft);
        return sent;
    }
}

/// The same, by the app's bundle id.
SD_API int sd_chat_send(const char *bundleId, const char *utf8) {
    NSString *bid = [NSString stringWithUTF8String:bundleId ?: ""];
    NSRunningApplication *a = [NSRunningApplication runningApplicationsWithBundleIdentifier:bid].firstObject;
    if (!a) { set_err(@"the app is not open"); return 0; }
    return sd_chat_send_pid(a.processIdentifier, utf8);
}

// ============================================================== self test window

@interface SDTestTarget : NSObject
@property int presses;
- (void)press:(id)sender;
@end
@implementation SDTestTarget
- (void)press:(id)sender { self.presses++; }
@end

static NSWindow *g_testWindow;
static NSTextField *g_testLabel, *g_testField1, *g_testField2;
static NSButton *g_testButton;
static NSSlider *g_testSlider;
static SDTestTarget *g_testTarget;

SD_API void sd_test_window(void) {
    dispatch_sync(dispatch_get_main_queue(), ^{
        [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
        g_testWindow = [[NSWindow alloc] initWithContentRect:NSMakeRect(120, 200, 700, 360)
                                                   styleMask:NSWindowStyleMaskTitled | NSWindowStyleMaskClosable backing:NSBackingStoreBuffered defer:NO];
        g_testWindow.title = @"claude-skydive self test";
        g_testWindow.releasedWhenClosed = NO;
        NSView *v = g_testWindow.contentView;
        g_testLabel = [NSTextField labelWithString:@"CLAUDE SKYDIVE SELF TEST"];
        g_testLabel.font = [NSFont boldSystemFontOfSize:24];
        g_testLabel.frame = NSMakeRect(20, 300, 600, 36);
        g_testField1 = [NSTextField textFieldWithString:@""];
        g_testField1.frame = NSMakeRect(20, 240, 600, 28);
        g_testField1.placeholderString = @"first field";
        g_testField2 = [NSTextField textFieldWithString:@""];
        g_testField2.frame = NSMakeRect(20, 190, 600, 28);
        g_testField2.placeholderString = @"second field";
        g_testTarget = [SDTestTarget new];
        g_testButton = [NSButton buttonWithTitle:@"Press me" target:g_testTarget action:@selector(press:)];
        g_testButton.frame = NSMakeRect(20, 130, 200, 40);
        g_testSlider = [NSSlider sliderWithValue:10 minValue:0 maxValue:100 target:nil action:nil];
        g_testSlider.frame = NSMakeRect(20, 70, 600, 30);
        for (NSView *c in @[ g_testLabel, g_testField1, g_testField2, g_testButton, g_testSlider ]) [v addSubview:c];
        [g_testWindow makeKeyAndOrderFront:nil];
        [NSApp activateIgnoringOtherApps:YES];
    });
}

static NSArray *screen_rect(NSView *c) {
    NSRect r = [c.window convertRectToScreen:[c convertRect:c.bounds toView:nil]];
    double top = NSScreen.screens.firstObject.frame.size.height;
    return @[ @((int)lround(r.origin.x)), @((int)lround(top - r.origin.y - r.size.height)), @((int)lround(r.size.width)), @((int)lround(r.size.height)) ];
}

SD_API char *sd_test_state(void) {
    __block char *out = NULL;
    dispatch_sync(dispatch_get_main_queue(), ^{
        if (!g_testWindow) return;
        out = dup_json(@{ @"pid" : @(getpid()), @"window" : @(g_testWindow.windowNumber),
                          @"label" : @{ @"rect" : screen_rect(g_testLabel), @"text" : g_testLabel.stringValue },
                          @"t1" : @{ @"rect" : screen_rect(g_testField1), @"text" : g_testField1.stringValue },
                          @"t2" : @{ @"rect" : screen_rect(g_testField2), @"text" : g_testField2.stringValue },
                          @"button" : @{ @"rect" : screen_rect(g_testButton), @"presses" : @(g_testTarget.presses) },
                          @"slider" : @{ @"rect" : screen_rect(g_testSlider), @"value" : @(g_testSlider.doubleValue) } });
    });
    return out;
}
