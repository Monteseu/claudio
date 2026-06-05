/*
 * ClaudioNative - macOS native backend for the Claudio desktop pet agent.
 *
 * Exposes a flat C ABI (callable from Unity via DllImport("ClaudioNative")) for:
 *   - TCC permission checks (Screen Recording, Accessibility)
 *   - Whole-display screenshots (PNG bytes + retina scale)
 *   - Synthetic mouse / keyboard events (global, top-left point coordinates)
 *   - On-screen window enumeration + move/resize/focus via Accessibility
 *   - A menu-bar (status) item and a global hotkey for show/hide, exposed
 *     to C# through a poll-once "toggle requested" flag.
 *
 * Coordinate model: all mouse coordinates are GLOBAL POINTS with a top-left
 * origin (CGEvent convention). The C# layer is responsible for converting
 * screenshot pixels -> points using the scale returned by Claudio_CaptureDisplay.
 */

#import <Foundation/Foundation.h>
#import <AppKit/AppKit.h>
#import <ApplicationServices/ApplicationServices.h>
#import <CoreGraphics/CoreGraphics.h>
#import <ImageIO/ImageIO.h>
#import <Carbon/Carbon.h>   // virtual key codes (kVK_*)
#import <objc/runtime.h>

#pragma mark - Drag when unfocused

// Make the Unity window accept the first mouse click even when the app isn't focused,
// so the pet can be dragged in a single gesture (no focus-click first). Done by forcing
// acceptsFirstMouse: -> YES on the content view's class.
static BOOL Claudio_AcceptsFirstMouseIMP(id self, SEL _cmd, NSEvent *event) { return YES; }

// Native window dragging: a local mouse monitor moves the window itself, so it works
// whether or not the app is focused and doesn't depend on Unity processing input. Gated by
// g_dragEnabled (Unity turns it off while a UI panel is open so the panel stays interactive).
static id g_dragMonitor = nil;
static NSWindow *g_dragWindow = nil;
static NSPoint g_dragStartMouse;
static NSPoint g_dragStartOrigin;
static BOOL g_potentialDrag = NO;
static BOOL g_dragging = NO;
static BOOL g_dragEnabled = YES;

void Claudio_SetWindowDragEnabled(bool enabled) { g_dragEnabled = enabled ? YES : NO; }

// True while the user is actively dragging the pet window (native drag in progress). Used to
// drive the "Fly" animation reliably — the Unity mouse delta is unreliable because the window
// follows the cursor during a drag, so the in-window cursor position barely moves.
bool Claudio_IsWindowDragging(void) { return g_dragging ? true : false; }

void Claudio_EnableDragWhenUnfocused(void) {
    dispatch_async(dispatch_get_main_queue(), ^{
        // Accept the first click on an unfocused window (Unity uses subviews, so swizzle the base class).
        Class cls = [NSView class];
        SEL sel = @selector(acceptsFirstMouse:);
        Method m = class_getInstanceMethod(cls, sel);
        if (m) method_setImplementation(m, (IMP)Claudio_AcceptsFirstMouseIMP);
        else class_addMethod(cls, sel, (IMP)Claudio_AcceptsFirstMouseIMP, "c@:@");

        if (g_dragMonitor) return;
        NSEventMask mask = NSEventMaskLeftMouseDown | NSEventMaskLeftMouseDragged | NSEventMaskLeftMouseUp;
        g_dragMonitor = [NSEvent addLocalMonitorForEventsMatchingMask:mask handler:^NSEvent *(NSEvent *e) {
            switch (e.type) {
                case NSEventTypeLeftMouseDown:
                    g_dragWindow = (g_dragEnabled ? e.window : nil);
                    if (g_dragWindow) {
                        g_dragStartMouse = [NSEvent mouseLocation];
                        g_dragStartOrigin = g_dragWindow.frame.origin;
                        g_potentialDrag = YES;
                        g_dragging = NO;
                    }
                    break;
                case NSEventTypeLeftMouseDragged:
                    if (g_potentialDrag && g_dragWindow) {
                        NSPoint cur = [NSEvent mouseLocation];
                        CGFloat dx = cur.x - g_dragStartMouse.x;
                        CGFloat dy = cur.y - g_dragStartMouse.y;
                        if (!g_dragging && (dx * dx + dy * dy) > 16.0) g_dragging = YES; // ~4px threshold
                        if (g_dragging)
                            [g_dragWindow setFrameOrigin:NSMakePoint(g_dragStartOrigin.x + dx, g_dragStartOrigin.y + dy)];
                    }
                    break;
                case NSEventTypeLeftMouseUp:
                    g_potentialDrag = NO; g_dragging = NO; g_dragWindow = nil;
                    break;
                default: break;
            }
            return e; // never consume — taps still reach Unity for the prompt/UI
        }];
    });
}

#pragma mark - Permissions

bool Claudio_HasScreenPermission(void) {
    if (@available(macOS 10.15, *)) {
        return CGPreflightScreenCaptureAccess();
    }
    return true;
}

void Claudio_RequestScreenPermission(void) {
    if (@available(macOS 10.15, *)) {
        CGRequestScreenCaptureAccess();
    }
}

bool Claudio_HasAccessibilityPermission(void) {
    return AXIsProcessTrusted();
}

void Claudio_RequestAccessibilityPermission(void) {
    NSDictionary *opts = @{ (__bridge id)kAXTrustedCheckOptionPrompt : @YES };
    AXIsProcessTrustedWithOptions((__bridge CFDictionaryRef)opts);
}

#pragma mark - Memory helpers

void Claudio_FreeBuffer(unsigned char *buf) { if (buf) free(buf); }
void Claudio_FreeString(char *s) { if (s) free(s); }

static char *Claudio_CopyCString(NSString *s) {
    const char *utf8 = [s UTF8String];
    if (!utf8) return NULL;
    size_t len = strlen(utf8) + 1;
    char *out = (char *)malloc(len);
    memcpy(out, utf8, len);
    return out;
}

#pragma mark - Displays / screenshots

int Claudio_GetDisplayCount(void) {
    uint32_t count = 0;
    CGGetActiveDisplayList(0, NULL, &count);
    return (int)count;
}

static CGDirectDisplayID Claudio_DisplayForIndex(int index) {
    uint32_t count = 0;
    CGGetActiveDisplayList(0, NULL, &count);
    if (count == 0) return CGMainDisplayID();
    if (index < 0 || (uint32_t)index >= count) index = 0;
    CGDirectDisplayID *ids = (CGDirectDisplayID *)malloc(sizeof(CGDirectDisplayID) * count);
    CGGetActiveDisplayList(count, ids, &count);
    CGDirectDisplayID chosen = ids[index];
    free(ids);
    return chosen;
}

void Claudio_GetDisplayBounds(int index, double *x, double *y, double *w, double *h) {
    CGRect r = CGDisplayBounds(Claudio_DisplayForIndex(index));
    if (x) *x = r.origin.x;
    if (y) *y = r.origin.y;
    if (w) *w = r.size.width;
    if (h) *h = r.size.height;
}

// Capture a display to PNG. Returns a malloc'd buffer (free with Claudio_FreeBuffer).
// outWidthPx/outHeightPx are pixel dimensions; outScale = pixels / points.
unsigned char *Claudio_CaptureDisplay(int displayIndex, int *outLen,
                                      int *outWidthPx, int *outHeightPx, float *outScale) {
    if (outLen) *outLen = 0;
    CGDirectDisplayID disp = Claudio_DisplayForIndex(displayIndex);

    CGImageRef image = CGDisplayCreateImage(disp);
    if (!image) return NULL;

    size_t wpx = CGImageGetWidth(image);
    size_t hpx = CGImageGetHeight(image);
    CGRect bounds = CGDisplayBounds(disp);
    float scale = (bounds.size.width > 0) ? (float)((double)wpx / bounds.size.width) : 1.0f;
    if (outWidthPx) *outWidthPx = (int)wpx;
    if (outHeightPx) *outHeightPx = (int)hpx;
    if (outScale) *outScale = scale;

    CFMutableDataRef data = CFDataCreateMutable(NULL, 0);
    CGImageDestinationRef dest = CGImageDestinationCreateWithData(data, CFSTR("public.png"), 1, NULL);
    if (!dest) { CGImageRelease(image); CFRelease(data); return NULL; }
    CGImageDestinationAddImage(dest, image, NULL);
    bool ok = CGImageDestinationFinalize(dest);
    CFRelease(dest);
    CGImageRelease(image);
    if (!ok) { CFRelease(data); return NULL; }

    CFIndex len = CFDataGetLength(data);
    unsigned char *buf = (unsigned char *)malloc((size_t)len);
    CFDataGetBytes(data, CFRangeMake(0, len), buf);
    CFRelease(data);
    if (outLen) *outLen = (int)len;
    return buf;
}

// Capture a single window by its id (kCGWindowNumber), even if it's on another Space
// or display. Returns PNG bytes; outScale = px/point; outOrigin* = window's global point origin.
unsigned char *Claudio_CaptureWindow(long windowId, int *outLen, int *outWidthPx, int *outHeightPx,
                                     float *outScale, double *outOriginX, double *outOriginY) {
    if (outLen) *outLen = 0;
    CGWindowID wid = (CGWindowID)windowId;

    CGRect bounds = CGRectZero;
    CFArrayRef info = CGWindowListCopyWindowInfo(kCGWindowListOptionIncludingWindow, wid);
    if (info) {
        if (CFArrayGetCount(info) > 0) {
            NSDictionary *d = (__bridge NSDictionary *)CFArrayGetValueAtIndex(info, 0);
            NSDictionary *b = d[(__bridge id)kCGWindowBounds];
            if (b) CGRectMakeWithDictionaryRepresentation((__bridge CFDictionaryRef)b, &bounds);
        }
        CFRelease(info);
    }

    CGImageRef image = CGWindowListCreateImage(CGRectNull, kCGWindowListOptionIncludingWindow,
                                               wid, kCGWindowImageBoundsIgnoreFraming);
    if (!image) return NULL;

    size_t wpx = CGImageGetWidth(image);
    size_t hpx = CGImageGetHeight(image);
    float scale = (bounds.size.width > 0) ? (float)((double)wpx / bounds.size.width) : 1.0f;
    if (outWidthPx) *outWidthPx = (int)wpx;
    if (outHeightPx) *outHeightPx = (int)hpx;
    if (outScale) *outScale = scale;
    if (outOriginX) *outOriginX = bounds.origin.x;
    if (outOriginY) *outOriginY = bounds.origin.y;

    CFMutableDataRef data = CFDataCreateMutable(NULL, 0);
    CGImageDestinationRef dest = CGImageDestinationCreateWithData(data, CFSTR("public.png"), 1, NULL);
    if (!dest) { CGImageRelease(image); CFRelease(data); return NULL; }
    CGImageDestinationAddImage(dest, image, NULL);
    bool ok = CGImageDestinationFinalize(dest);
    CFRelease(dest);
    CGImageRelease(image);
    if (!ok) { CFRelease(data); return NULL; }

    CFIndex len = CFDataGetLength(data);
    unsigned char *buf = (unsigned char *)malloc((size_t)len);
    CFDataGetBytes(data, CFRangeMake(0, len), buf);
    CFRelease(data);
    if (outLen) *outLen = (int)len;
    return buf;
}

#pragma mark - Mouse

static void Claudio_PostMouse(CGEventType type, CGPoint pt, CGMouseButton button, int clickState) {
    CGEventRef ev = CGEventCreateMouseEvent(NULL, type, pt, button);
    if (clickState > 1) CGEventSetIntegerValueField(ev, kCGMouseEventClickState, clickState);
    CGEventPost(kCGHIDEventTap, ev);
    CFRelease(ev);
}

void Claudio_MouseMove(double x, double y) {
    Claudio_PostMouse(kCGEventMouseMoved, CGPointMake(x, y), kCGMouseButtonLeft, 1);
}

// button: 0 = left, 1 = right. clickCount: 1 = single, 2 = double.
void Claudio_MouseClick(double x, double y, int button, int clickCount) {
    CGPoint pt = CGPointMake(x, y);
    CGEventType downT = (button == 1) ? kCGEventRightMouseDown : kCGEventLeftMouseDown;
    CGEventType upT   = (button == 1) ? kCGEventRightMouseUp   : kCGEventLeftMouseUp;
    CGMouseButton b   = (button == 1) ? kCGMouseButtonRight    : kCGMouseButtonLeft;
    if (clickCount < 1) clickCount = 1;
    for (int i = 1; i <= clickCount; i++) {
        Claudio_PostMouse(downT, pt, b, i);
        Claudio_PostMouse(upT, pt, b, i);
    }
}

void Claudio_MouseDrag(double x1, double y1, double x2, double y2, int button) {
    CGPoint a = CGPointMake(x1, y1);
    CGPoint c = CGPointMake(x2, y2);
    CGEventType downT = (button == 1) ? kCGEventRightMouseDown    : kCGEventLeftMouseDown;
    CGEventType dragT = (button == 1) ? kCGEventRightMouseDragged : kCGEventLeftMouseDragged;
    CGEventType upT   = (button == 1) ? kCGEventRightMouseUp      : kCGEventLeftMouseUp;
    CGMouseButton b   = (button == 1) ? kCGMouseButtonRight       : kCGMouseButtonLeft;

    Claudio_PostMouse(downT, a, b, 1);
    // Interpolate so apps register the drag.
    const int steps = 20;
    for (int i = 1; i <= steps; i++) {
        double t = (double)i / steps;
        CGPoint p = CGPointMake(a.x + (c.x - a.x) * t, a.y + (c.y - a.y) * t);
        Claudio_PostMouse(dragT, p, b, 1);
    }
    Claudio_PostMouse(upT, c, b, 1);
}

// dx/dy are in scroll "lines" (wheel notches); positive dy scrolls UP. Line units are
// what physical wheels emit and are handled more reliably by apps than pixel units.
void Claudio_Scroll(double x, double y, int dx, int dy) {
    Claudio_MouseMove(x, y);
    CGEventRef ev = CGEventCreateScrollWheelEvent(NULL, kCGScrollEventUnitLine, 2, dy, dx);
    CGEventPost(kCGHIDEventTap, ev);
    CFRelease(ev);
}

#pragma mark - Keyboard

void Claudio_TypeText(const char *utf8) {
    if (!utf8) return;
    NSString *s = [NSString stringWithUTF8String:utf8];
    NSUInteger n = [s length];
    for (NSUInteger i = 0; i < n; i++) {
        unichar c = [s characterAtIndex:i];
        CGEventRef down = CGEventCreateKeyboardEvent(NULL, 0, true);
        CGEventKeyboardSetUnicodeString(down, 1, &c);
        CGEventPost(kCGHIDEventTap, down);
        CFRelease(down);
        CGEventRef up = CGEventCreateKeyboardEvent(NULL, 0, false);
        CGEventKeyboardSetUnicodeString(up, 1, &c);
        CGEventPost(kCGHIDEventTap, up);
        CFRelease(up);
    }
}

static CGKeyCode Claudio_KeyCodeFor(NSString *key) {
    static NSDictionary *map = nil;
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        map = @{
            @"a":@(kVK_ANSI_A),@"b":@(kVK_ANSI_B),@"c":@(kVK_ANSI_C),@"d":@(kVK_ANSI_D),
            @"e":@(kVK_ANSI_E),@"f":@(kVK_ANSI_F),@"g":@(kVK_ANSI_G),@"h":@(kVK_ANSI_H),
            @"i":@(kVK_ANSI_I),@"j":@(kVK_ANSI_J),@"k":@(kVK_ANSI_K),@"l":@(kVK_ANSI_L),
            @"m":@(kVK_ANSI_M),@"n":@(kVK_ANSI_N),@"o":@(kVK_ANSI_O),@"p":@(kVK_ANSI_P),
            @"q":@(kVK_ANSI_Q),@"r":@(kVK_ANSI_R),@"s":@(kVK_ANSI_S),@"t":@(kVK_ANSI_T),
            @"u":@(kVK_ANSI_U),@"v":@(kVK_ANSI_V),@"w":@(kVK_ANSI_W),@"x":@(kVK_ANSI_X),
            @"y":@(kVK_ANSI_Y),@"z":@(kVK_ANSI_Z),
            @"0":@(kVK_ANSI_0),@"1":@(kVK_ANSI_1),@"2":@(kVK_ANSI_2),@"3":@(kVK_ANSI_3),
            @"4":@(kVK_ANSI_4),@"5":@(kVK_ANSI_5),@"6":@(kVK_ANSI_6),@"7":@(kVK_ANSI_7),
            @"8":@(kVK_ANSI_8),@"9":@(kVK_ANSI_9),
            @"return":@(kVK_Return),@"enter":@(kVK_Return),@"tab":@(kVK_Tab),
            @"space":@(kVK_Space),@"delete":@(kVK_Delete),@"backspace":@(kVK_Delete),
            @"escape":@(kVK_Escape),@"esc":@(kVK_Escape),
            @"left":@(kVK_LeftArrow),@"right":@(kVK_RightArrow),
            @"up":@(kVK_UpArrow),@"down":@(kVK_DownArrow),
            @"home":@(kVK_Home),@"end":@(kVK_End),
            @"pageup":@(kVK_PageUp),@"pagedown":@(kVK_PageDown),
            @"f1":@(kVK_F1),@"f2":@(kVK_F2),@"f3":@(kVK_F3),@"f4":@(kVK_F4),
            @"f5":@(kVK_F5),@"f6":@(kVK_F6),@"f7":@(kVK_F7),@"f8":@(kVK_F8),
            @"f9":@(kVK_F9),@"f10":@(kVK_F10),@"f11":@(kVK_F11),@"f12":@(kVK_F12),
        };
    });
    NSNumber *n = map[[key lowercaseString]];
    return n ? (CGKeyCode)[n unsignedShortValue] : (CGKeyCode)0xFFFF;
}

// combo like "cmd+shift+c". Modifiers: cmd/command/meta, shift, alt/option, ctrl/control.
void Claudio_PressKeys(const char *combo) {
    if (!combo) return;
    NSString *s = [[NSString stringWithUTF8String:combo] lowercaseString];
    NSArray<NSString *> *parts = [s componentsSeparatedByString:@"+"];
    CGEventFlags flags = 0;
    CGKeyCode keyCode = 0xFFFF;
    for (NSString *raw in parts) {
        NSString *p = [raw stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceCharacterSet]];
        if ([p isEqualToString:@"cmd"] || [p isEqualToString:@"command"] || [p isEqualToString:@"meta"]) flags |= kCGEventFlagMaskCommand;
        else if ([p isEqualToString:@"shift"]) flags |= kCGEventFlagMaskShift;
        else if ([p isEqualToString:@"alt"] || [p isEqualToString:@"option"]) flags |= kCGEventFlagMaskAlternate;
        else if ([p isEqualToString:@"ctrl"] || [p isEqualToString:@"control"]) flags |= kCGEventFlagMaskControl;
        else keyCode = Claudio_KeyCodeFor(p);
    }
    if (keyCode == 0xFFFF) return;
    CGEventRef down = CGEventCreateKeyboardEvent(NULL, keyCode, true);
    CGEventSetFlags(down, flags);
    CGEventPost(kCGHIDEventTap, down);
    CFRelease(down);
    CGEventRef up = CGEventCreateKeyboardEvent(NULL, keyCode, false);
    CGEventSetFlags(up, flags);
    CGEventPost(kCGHIDEventTap, up);
    CFRelease(up);
}

#pragma mark - Windows

// Returns malloc'd JSON array string (free with Claudio_FreeString):
// [{"pid":123,"app":"Safari","title":"...","x":..,"y":..,"w":..,"h":..,"id":42}, ...]
char *Claudio_ListWindows(void) {
    CFArrayRef windows = CGWindowListCopyWindowInfo(
        kCGWindowListOptionOnScreenOnly | kCGWindowListExcludeDesktopElements, kCGNullWindowID);
    NSMutableArray *out = [NSMutableArray array];
    if (windows) {
        CFIndex count = CFArrayGetCount(windows);
        for (CFIndex i = 0; i < count; i++) {
            NSDictionary *info = (__bridge NSDictionary *)CFArrayGetValueAtIndex(windows, i);
            NSNumber *layer = info[(__bridge id)kCGWindowLayer];
            if (layer && [layer intValue] != 0) continue;  // skip menu bar / dock / overlays
            NSString *owner = info[(__bridge id)kCGWindowOwnerName] ?: @"";
            NSString *name = info[(__bridge id)kCGWindowName] ?: @"";
            NSNumber *pid = info[(__bridge id)kCGWindowOwnerPID] ?: @(0);
            NSNumber *wid = info[(__bridge id)kCGWindowNumber] ?: @(0);
            NSDictionary *boundsDict = info[(__bridge id)kCGWindowBounds];
            CGRect bounds = CGRectZero;
            if (boundsDict) CGRectMakeWithDictionaryRepresentation((__bridge CFDictionaryRef)boundsDict, &bounds);
            if (bounds.size.width < 1 || bounds.size.height < 1) continue;
            [out addObject:@{
                @"pid": pid, @"app": owner, @"title": name, @"id": wid,
                @"x": @(bounds.origin.x), @"y": @(bounds.origin.y),
                @"w": @(bounds.size.width), @"h": @(bounds.size.height)
            }];
        }
        CFRelease(windows);
    }
    NSData *json = [NSJSONSerialization dataWithJSONObject:out options:0 error:nil];
    NSString *str = [[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding];
    return Claudio_CopyCString(str ?: @"[]");
}

static AXUIElementRef Claudio_NthWindow(long pid, int windowIndex) {
    AXUIElementRef app = AXUIElementCreateApplication((pid_t)pid);
    if (!app) return NULL;
    CFArrayRef windows = NULL;
    AXError err = AXUIElementCopyAttributeValues(app, kAXWindowsAttribute, 0, 100, &windows);
    AXUIElementRef result = NULL;
    if (err == kAXErrorSuccess && windows) {
        CFIndex count = CFArrayGetCount(windows);
        if (windowIndex >= 0 && windowIndex < count) {
            result = (AXUIElementRef)CFRetain(CFArrayGetValueAtIndex(windows, windowIndex));
        }
        CFRelease(windows);
    }
    CFRelease(app);
    return result;
}

bool Claudio_SetWindowBounds(long pid, int windowIndex, double x, double y, double w, double h) {
    AXUIElementRef win = Claudio_NthWindow(pid, windowIndex);
    if (!win) return false;
    bool ok = true;
    CGPoint pos = CGPointMake(x, y);
    AXValueRef posVal = AXValueCreate(kAXValueCGPointType, &pos);
    ok &= (AXUIElementSetAttributeValue(win, kAXPositionAttribute, posVal) == kAXErrorSuccess);
    CFRelease(posVal);
    if (w > 0 && h > 0) {
        CGSize size = CGSizeMake(w, h);
        AXValueRef sizeVal = AXValueCreate(kAXValueCGSizeType, &size);
        ok &= (AXUIElementSetAttributeValue(win, kAXSizeAttribute, sizeVal) == kAXErrorSuccess);
        CFRelease(sizeVal);
    }
    AXUIElementPerformAction(win, kAXRaiseAction);
    CFRelease(win);
    return ok;
}

bool Claudio_FocusApp(long pid) {
    NSRunningApplication *appRef = [NSRunningApplication runningApplicationWithProcessIdentifier:(pid_t)pid];
    if (!appRef) return false;
    return [appRef activateWithOptions:NSApplicationActivateAllWindows | NSApplicationActivateIgnoringOtherApps];
}

// Gracefully quit an application by pid (sends the standard Quit request).
bool Claudio_QuitApp(long pid) {
    NSRunningApplication *appRef = [NSRunningApplication runningApplicationWithProcessIdentifier:(pid_t)pid];
    if (!appRef) return false;
    return [appRef terminate];
}

#pragma mark - Accessibility tree (deterministic element interaction)

// Retained AXUIElementRefs from the last GetUIElements call, indexed by the ids we returned.
static CFMutableArrayRef g_axElements = NULL;

static NSString *AXGetString(AXUIElementRef el, CFStringRef attr) {
    CFTypeRef v = NULL;
    if (AXUIElementCopyAttributeValue(el, attr, &v) == kAXErrorSuccess && v) {
        NSString *result = nil;
        if (CFGetTypeID(v) == CFStringGetTypeID()) result = [(__bridge NSString *)v copy];
        else if (CFGetTypeID(v) == CFNumberGetTypeID()) result = [(__bridge NSNumber *)v stringValue];
        CFRelease(v);
        return result;
    }
    return nil;
}

static NSSet *AXInterestingRoles(void) {
    static NSSet *s = nil; static dispatch_once_t once;
    dispatch_once(&once, ^{
        s = [NSSet setWithArray:@[ @"AXButton", @"AXMenuButton", @"AXPopUpButton", @"AXMenuItem",
            @"AXMenuBarItem", @"AXTextField", @"AXTextArea", @"AXSearchField", @"AXCheckBox",
            @"AXRadioButton", @"AXLink", @"AXTabButton", @"AXComboBox", @"AXSlider", @"AXStaticText",
            @"AXCell", @"AXDisclosureTriangle", @"AXImage" ]];
    });
    return s;
}

static void Claudio_WalkAX(AXUIElementRef el, int depth, NSMutableArray *out) {
    if (!el || depth > 16 || out.count >= 200) return;

    NSString *role = AXGetString(el, kAXRoleAttribute);
    NSString *title = AXGetString(el, kAXTitleAttribute);
    NSString *desc = AXGetString(el, kAXDescriptionAttribute);
    NSString *value = AXGetString(el, kAXValueAttribute);

    CGPoint pos = CGPointZero; CGSize size = CGSizeZero;
    AXValueRef pv = NULL, sv = NULL;
    if (AXUIElementCopyAttributeValue(el, kAXPositionAttribute, (CFTypeRef *)&pv) == kAXErrorSuccess && pv) {
        AXValueGetValue(pv, kAXValueCGPointType, &pos); CFRelease(pv);
    }
    if (AXUIElementCopyAttributeValue(el, kAXSizeAttribute, (CFTypeRef *)&sv) == kAXErrorSuccess && sv) {
        AXValueGetValue(sv, kAXValueCGSizeType, &size); CFRelease(sv);
    }

    if (role && [AXInterestingRoles() containsObject:role] && size.width > 1 && size.height > 1) {
        int eid = (int)CFArrayGetCount(g_axElements);
        CFArrayAppendValue(g_axElements, el); // CFType callbacks retain it
        NSString *name = title.length ? title : (desc.length ? desc : @"");
        NSString *val = value ?: @"";
        if (val.length > 160) val = [[val substringToIndex:160] stringByAppendingString:@"…"];
        [out addObject:@{ @"id": @(eid), @"role": role, @"name": name ?: @"", @"value": val,
                          @"x": @(pos.x), @"y": @(pos.y), @"w": @(size.width), @"h": @(size.height) }];
    }

    CFArrayRef kids = NULL;
    if (AXUIElementCopyAttributeValue(el, kAXChildrenAttribute, (CFTypeRef *)&kids) == kAXErrorSuccess && kids) {
        CFIndex n = CFArrayGetCount(kids);
        for (CFIndex i = 0; i < n && out.count < 200; i++)
            Claudio_WalkAX((AXUIElementRef)CFArrayGetValueAtIndex(kids, i), depth + 1, out);
        CFRelease(kids);
    }
}

// Returns JSON array of interactive/labeled elements of the app's focused window.
// Free with Claudio_FreeString. Element ids are valid until the next GetUIElements call.
char *Claudio_GetUIElements(long pid) {
    if (g_axElements) { CFRelease(g_axElements); g_axElements = NULL; }
    g_axElements = CFArrayCreateMutable(NULL, 0, &kCFTypeArrayCallBacks);

    AXUIElementRef app = AXUIElementCreateApplication((pid_t)pid);
    if (!app) return Claudio_CopyCString(@"[]");

    AXUIElementRef win = NULL;
    if (AXUIElementCopyAttributeValue(app, kAXFocusedWindowAttribute, (CFTypeRef *)&win) != kAXErrorSuccess || !win)
        AXUIElementCopyAttributeValue(app, kAXMainWindowAttribute, (CFTypeRef *)&win);

    NSMutableArray *out = [NSMutableArray array];
    if (win) { Claudio_WalkAX(win, 0, out); CFRelease(win); }
    CFRelease(app);

    NSData *json = [NSJSONSerialization dataWithJSONObject:out options:0 error:nil];
    NSString *str = [[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding];
    return Claudio_CopyCString(str ?: @"[]");
}

bool Claudio_PressElement(int elementId) {
    if (!g_axElements || elementId < 0 || elementId >= CFArrayGetCount(g_axElements)) return false;
    AXUIElementRef el = (AXUIElementRef)CFArrayGetValueAtIndex(g_axElements, elementId);
    return AXUIElementPerformAction(el, kAXPressAction) == kAXErrorSuccess;
}

bool Claudio_SetElementValue(int elementId, const char *text) {
    if (!g_axElements || elementId < 0 || elementId >= CFArrayGetCount(g_axElements)) return false;
    AXUIElementRef el = (AXUIElementRef)CFArrayGetValueAtIndex(g_axElements, elementId);
    CFStringRef s = CFStringCreateWithCString(NULL, text ? text : "", kCFStringEncodingUTF8);
    AXError e = AXUIElementSetAttributeValue(el, kAXValueAttribute, s);
    if (s) CFRelease(s);
    return e == kAXErrorSuccess;
}

#pragma mark - Menu bar item + global hotkey (poll model)

static volatile int g_toggleRequested = 0;

@interface ClaudioStatusHelper : NSObject
@end
@implementation ClaudioStatusHelper
- (void)onToggle:(id)sender { g_toggleRequested = 1; }
- (void)onQuit:(id)sender { [NSApp terminate:nil]; }
@end

static NSStatusItem *g_statusItem = nil;
static ClaudioStatusHelper *g_helper = nil;
static id g_globalMonitor = nil;
static id g_localMonitor = nil;

void Claudio_InstallStatusItem(void) {
    dispatch_async(dispatch_get_main_queue(), ^{
        if (g_statusItem) return;
        g_helper = [[ClaudioStatusHelper alloc] init];
        g_statusItem = [[NSStatusBar systemStatusBar] statusItemWithLength:NSVariableStatusItemLength];
        g_statusItem.button.title = @"\U0001F426"; // bird
        NSMenu *menu = [[NSMenu alloc] init];
        NSMenuItem *toggle = [[NSMenuItem alloc] initWithTitle:@"Show / Hide Pet"
                                                        action:@selector(onToggle:) keyEquivalent:@""];
        toggle.target = g_helper;
        [menu addItem:toggle];
        [menu addItem:[NSMenuItem separatorItem]];
        NSMenuItem *quit = [[NSMenuItem alloc] initWithTitle:@"Quit Claudio"
                                                      action:@selector(onQuit:) keyEquivalent:@"q"];
        quit.target = g_helper;
        [menu addItem:quit];
        g_statusItem.menu = menu;
    });
}

void Claudio_RemoveStatusItem(void) {
    dispatch_async(dispatch_get_main_queue(), ^{
        if (g_statusItem) { [[NSStatusBar systemStatusBar] removeStatusItem:g_statusItem]; g_statusItem = nil; }
    });
}

// Global hotkey: Cmd+Shift+P toggles. Uses NSEvent monitors (needs Accessibility for the global one).
void Claudio_InstallHotkey(void) {
    dispatch_async(dispatch_get_main_queue(), ^{
        if (g_globalMonitor || g_localMonitor) return;
        NSEventModifierFlags want = NSEventModifierFlagCommand | NSEventModifierFlagShift;
        void (^handler)(NSEvent *) = ^(NSEvent *e) {
            if ((e.modifierFlags & (NSEventModifierFlagCommand|NSEventModifierFlagShift|NSEventModifierFlagOption|NSEventModifierFlagControl)) == want
                && [[e.charactersIgnoringModifiers lowercaseString] isEqualToString:@"p"]) {
                g_toggleRequested = 1;
            }
        };
        g_globalMonitor = [NSEvent addGlobalMonitorForEventsMatchingMask:NSEventMaskKeyDown handler:handler];
        g_localMonitor = [NSEvent addLocalMonitorForEventsMatchingMask:NSEventMaskKeyDown
                                                               handler:^NSEvent *(NSEvent *e) { handler(e); return e; }];
    });
}

// Returns true exactly once per toggle request (menu item or hotkey).
bool Claudio_ConsumeToggleRequest(void) {
    if (g_toggleRequested) { g_toggleRequested = 0; return true; }
    return false;
}

#pragma mark - File drag & drop (Finder -> pet)

// Files dropped onto the pet window are collected here; C# polls Claudio_ConsumeDroppedFiles.
static NSMutableArray<NSString *> *g_droppedFiles = nil;
static NSObject *g_dropLock = nil;
static BOOL g_dropInstalled = NO;

// Dragging-destination methods added to the Unity content view's class so Finder drops land.
static NSDragOperation Claudio_DraggingEnteredIMP(id self, SEL _cmd, id<NSDraggingInfo> sender) {
    NSLog(@"[Claudio] draggingEntered on %@", [self class]);
    return NSDragOperationCopy;
}
static NSDragOperation Claudio_DraggingUpdatedIMP(id self, SEL _cmd, id<NSDraggingInfo> sender) { return NSDragOperationCopy; }
static BOOL Claudio_PrepareForDragIMP(id self, SEL _cmd, id<NSDraggingInfo> sender) { return YES; }
static BOOL Claudio_PerformDragIMP(id self, SEL _cmd, id<NSDraggingInfo> sender) {
    NSPasteboard *pb = [sender draggingPasteboard];
    NSArray *urls = [pb readObjectsForClasses:@[[NSURL class]]
                                      options:@{ NSPasteboardURLReadingFileURLsOnlyKey: @YES }];
    NSLog(@"[Claudio] performDragOperation: %lu url(s)", (unsigned long)urls.count);
    if (urls.count == 0) return NO;
    @synchronized (g_dropLock) {
        for (NSURL *u in urls) if (u.path) [g_droppedFiles addObject:u.path];
    }
    return YES;
}

static void Claudio_InstallDragMethods(Class cls); // forward decl

// Register a view (and recursively its subviews) as a file-drop destination.
static void Claudio_RegisterDropOnView(NSView *v) {
    if (!v) return;
    Claudio_InstallDragMethods([v class]);
    [v registerForDraggedTypes:@[ NSPasteboardTypeFileURL ]];
    for (NSView *sub in v.subviews) Claudio_RegisterDropOnView(sub);
}

// Add the dragging-destination methods to a view's class once (idempotent across calls).
static void Claudio_InstallDragMethods(Class cls) {
    if (!cls) return;
    // "Q@:@" = NSUInteger return (NSDragOperation), self, SEL, id sender. "c@:@" = BOOL return.
    if (!class_getInstanceMethod(cls, @selector(draggingEntered:)))
        class_addMethod(cls, @selector(draggingEntered:), (IMP)Claudio_DraggingEnteredIMP, "Q@:@");
    if (!class_getInstanceMethod(cls, @selector(draggingUpdated:)))
        class_addMethod(cls, @selector(draggingUpdated:), (IMP)Claudio_DraggingUpdatedIMP, "Q@:@");
    if (!class_getInstanceMethod(cls, @selector(prepareForDragOperation:)))
        class_addMethod(cls, @selector(prepareForDragOperation:), (IMP)Claudio_PrepareForDragIMP, "c@:@");
    if (!class_getInstanceMethod(cls, @selector(performDragOperation:)))
        class_addMethod(cls, @selector(performDragOperation:), (IMP)Claudio_PerformDragIMP, "c@:@");
}

// Register EVERY Unity window's content view (and the window itself) as a file-drop destination.
// Returns how many views were registered.
static int Claudio_RegisterDropOnAllWindows(void) {
    int count = 0;
    for (NSWindow *win in NSApp.windows) {
        NSView *cv = win.contentView;
        if (!cv) continue;
        Claudio_RegisterDropOnView(cv); // contentView + all descendants (Unity's Metal view, etc.)
        count++;
    }
    return count;
}

// Register the pet window as a file-drop destination. Retries for a few seconds because the
// NSWindow / content view may not exist yet when Unity first calls this.
void Claudio_EnableFileDrop(void) {
    dispatch_async(dispatch_get_main_queue(), ^{
        if (g_dropInstalled) return;
        if (!g_droppedFiles) { g_droppedFiles = [NSMutableArray array]; g_dropLock = [NSObject new]; }
        int n = Claudio_RegisterDropOnAllWindows();
        NSLog(@"[Claudio] EnableFileDrop: registered %d window view(s)", n);
        if (n > 0) { g_dropInstalled = YES; return; }
        // Retry a few times (window not ready yet).
        for (int attempt = 1; attempt <= 10; attempt++) {
            dispatch_after(dispatch_time(DISPATCH_TIME_NOW, (int64_t)(attempt * 0.5 * NSEC_PER_SEC)),
                           dispatch_get_main_queue(), ^{
                if (g_dropInstalled) return;
                int m = Claudio_RegisterDropOnAllWindows();
                if (m > 0) { g_dropInstalled = YES; NSLog(@"[Claudio] EnableFileDrop: registered %d window view(s) (retry)", m); }
            });
        }
    });
}

// Returns a malloc'd JSON array of newly-dropped file paths (free with Claudio_FreeString),
// or NULL if nothing new. Clears the buffer.
char *Claudio_ConsumeDroppedFiles(void) {
    if (!g_droppedFiles) return NULL;
    char *result = NULL;
    @synchronized (g_dropLock) {
        if (g_droppedFiles.count == 0) return NULL;
        NSData *json = [NSJSONSerialization dataWithJSONObject:g_droppedFiles options:0 error:nil];
        NSString *s = [[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding];
        [g_droppedFiles removeAllObjects];
        result = Claudio_CopyCString(s ?: @"[]");
    }
    return result;
}
