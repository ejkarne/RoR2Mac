// RoR2Mac's progress window and alerts for the Steam compatibility tool (notproton-plugin/tool/run), so a
// long rebuild or mod preparation started from Steam's Play button shows what it is doing, the way a
// macOS installer does, instead of looking hung. Ships in the build kit as "Risk of Rain 2.app" (bundle
// named after the game, with the game's icon passed in), so the Dock and alerts say Risk of Rain 2.
//
//   progress --title <headline> [--icon <icns or exe>] [--follow <log> --pid <pid>]
//       (--icon also takes the game's Windows exe, read directly, for the first build before there is
//       a Mac app to take the icon from)
//       Reads the work's output from standard input until it ends, or with --follow from the log file
//       the work writes until process <pid> has ended; a window in the style of current macOS progress
//       windows (no title bar, Finder-style stop button, time remaining) shows:
//         "[progress] N% <step>"   the step and the bar (N in 0..100)
//         "[detail] <text>"        the small line under the bar (cleared by the next step)
//       Other lines are ignored (the tool keeps the full log). Cancel exits 2: with --pid it first stops
//       the work's whole process group (the tool starts it as a group leader), from standard input the
//       work stops writing into the closed pipe. Otherwise it exits 0 when the work is done.
//   alert --title <title> --message <text> [--icon <icns>] [--log <file>] [--button <label>]
//         [--url <link> --url-button <label>] [--choose <file name pattern> --choose-button <label>]
//       A native alert; "Show Log" opens the log, the link button opens the link in the browser. The
//       choose button opens the standard file picker (only what the player picks is read); with
//       --choose-copy-to <file> the chosen file is copied there (the picker grants this process, not
//       the tool's script, access to protected folders such as Downloads) and that path is printed, else
//       the chosen path; exit status 3. Otherwise exits 0 when it is dismissed.
#import <AppKit/AppKit.h>
#include <signal.h>
#include <stdio.h>
#include <string.h>
#include <unistd.h>

static NSString *Arg(NSArray<NSString *> *args, NSString *name)
{
    NSUInteger i = [args indexOfObject:name];
    return i != NSNotFound && i + 1 < args.count ? args[i + 1] : nil;
}

// The icon inside a Windows program (the game's own exe, before there is a Mac app to take it from):
// its first icon group, with every size in it, rewritten as an .ico file, which NSImage reads.
static NSImage *ExeIcon(NSString *path)
{
    NSData *file = [NSData dataWithContentsOfFile:path options:NSDataReadingMappedIfSafe error:nil];
    const uint8_t *d = file.bytes;
    size_t n = file.length;
#define U16(o) ((o) + 2 <= n ? (uint32_t)(d[o] | d[(o) + 1] << 8) : 0)
#define U32(o) ((o) + 4 <= n ? (uint32_t)(d[o] | d[(o) + 1] << 8 | d[(o) + 2] << 16 | (uint32_t)d[(o) + 3] << 24) : 0)
    if (n < 0x40 || d[0] != 'M' || d[1] != 'Z') return nil;
    size_t pe = U32(0x3C);
    if (U32(pe) != 0x4550) return nil;
    size_t coff = pe + 4, opt = coff + 20;
    uint32_t sections = U16(coff + 2), optSize = U16(coff + 16);
    size_t dirs = opt + (U16(opt) == 0x20B ? 112 : 96);
    uint32_t resRva = U32(dirs + 2 * 8);
    if (!resRva) return nil;
    size_t sec = opt + optSize;
    // relative virtual address -> file offset
    size_t (^offset)(uint32_t) = ^size_t(uint32_t rva) {
        for (uint32_t i = 0; i < sections; i++) {
            size_t s = sec + i * 40;
            uint32_t va = U32(s + 12), size = MAX(U32(s + 8), U32(s + 16));
            if (rva >= va && rva < va + size) return U32(s + 20) + (rva - va);
        }
        return 0;
    };
    size_t root = offset(resRva);
    if (!root) return nil;
    // type -> name -> language -> data; the first language of each name
    NSMutableDictionary<NSNumber *, NSData *> *icons = [NSMutableDictionary dictionary];
    NSData *group = nil;
    for (int level0 = 0, c0 = U16(root + 12) + U16(root + 14); level0 < c0; level0++) {
        size_t e0 = root + 16 + level0 * 8;
        uint32_t type = U32(e0), sub0 = U32(e0 + 4);
        if ((type != 3 && type != 14) || !(sub0 & 0x80000000)) continue;
        size_t names = root + (sub0 & 0x7FFFFFFF);
        for (int level1 = 0, c1 = U16(names + 12) + U16(names + 14); level1 < c1; level1++) {
            size_t e1 = names + 16 + level1 * 8;
            uint32_t ident = U32(e1), sub1 = U32(e1 + 4);
            if (!(sub1 & 0x80000000)) continue;
            size_t langs = root + (sub1 & 0x7FFFFFFF);
            if (U16(langs + 12) + U16(langs + 14) < 1) continue;
            uint32_t leaf = U32(langs + 16 + 4);
            if (leaf & 0x80000000) continue;
            size_t entry = root + leaf, at = offset(U32(entry));
            uint32_t size = U32(entry + 4);
            if (!at || at + size > n) continue;
            NSData *data = [file subdataWithRange:NSMakeRange(at, size)];
            if (type == 3) icons[@(ident)] = data;
            else if (!group) group = data;
        }
    }
    if (group.length < 6) return nil;
    const uint8_t *g = group.bytes;
    uint32_t count = g[4] | g[5] << 8;
    if (group.length < 6 + count * 14) return nil;
    NSMutableData *ico = [NSMutableData dataWithBytes:g length:6];
    NSMutableData *images = [NSMutableData data];
    uint32_t kept = 0;
    for (uint32_t i = 0; i < count; i++) {
        const uint8_t *e = g + 6 + i * 14;
        NSData *img = icons[@(e[12] | e[13] << 8)];
        if (img) kept++;
    }
    ((uint8_t *)ico.mutableBytes)[4] = kept & 0xFF;
    ((uint8_t *)ico.mutableBytes)[5] = kept >> 8;
    uint32_t at = 6 + kept * 16;
    for (uint32_t i = 0; i < count; i++) {
        const uint8_t *e = g + 6 + i * 14;
        NSData *img = icons[@(e[12] | e[13] << 8)];
        if (!img) continue;
        uint32_t len = (uint32_t)img.length;
        [ico appendBytes:e length:8];   // width, height, colours, reserved, planes, bit count
        [ico appendBytes:&len length:4];
        [ico appendBytes:&at length:4];
        [images appendData:img];
        at += len;
    }
    [ico appendData:images];
#undef U16
#undef U32
    return kept ? [[NSImage alloc] initWithData:ico] : nil;
}

static void SetIcon(NSString *path)
{
    NSImage *icon = !path ? nil
        : [path.pathExtension.lowercaseString isEqualToString:@"exe"] ? ExeIcon(path)
        : [[NSImage alloc] initWithContentsOfFile:path];
    if (icon) NSApp.applicationIconImage = icon;
}

@interface Progress : NSObject <NSWindowDelegate>
@property NSWindow *window;
@property NSTextField *step, *status;
@property NSProgressIndicator *bar;
@property NSString *detail;
@property NSDate *start;
@property double value;
@property BOOL cancelled;
@property NSString *follow;
@property pid_t pid;
@property NSImageView *iconView;
@end

// (Esc cancels a borderless-looking window too)
@interface ProgressWindow : NSWindow
@property (weak) id cancelTarget;
@end
@implementation ProgressWindow
- (BOOL)canBecomeKeyWindow { return YES; }
- (void)cancelOperation:(id)sender { [self.cancelTarget performSelector:@selector(cancel:) withObject:sender]; }
@end

@implementation Progress
- (void)showWithTitle:(NSString *)title
{
    self.start = [NSDate date];
    self.detail = @"";
    // Like current macOS progress windows (Finder's copy window): no title bar, one rounded panel of the
    // window material, movable by its background
    ProgressWindow *w = [[ProgressWindow alloc] initWithContentRect:NSMakeRect(0, 0, 440, 108)
        styleMask:NSWindowStyleMaskTitled | NSWindowStyleMaskFullSizeContentView backing:NSBackingStoreBuffered defer:NO];
    w.cancelTarget = self;
    w.titlebarAppearsTransparent = YES;
    w.titleVisibility = NSWindowTitleHidden;
    w.title = title;
    w.movableByWindowBackground = YES;
    for (NSWindowButton b = NSWindowCloseButton; b <= NSWindowZoomButton; b++) [w standardWindowButton:b].hidden = YES;
    // (started by Steam in the background, it is rarely the active app: stay visible regardless, above
    // normal windows, as an installer's progress does)
    w.hidesOnDeactivate = NO;
    w.level = NSFloatingWindowLevel;
    w.collectionBehavior = NSWindowCollectionBehaviorCanJoinAllSpaces | NSWindowCollectionBehaviorFullScreenAuxiliary;
    w.delegate = self;
    self.window = w;

    NSVisualEffectView *v = [[NSVisualEffectView alloc] initWithFrame:w.contentView.bounds];
    v.material = NSVisualEffectMaterialWindowBackground;
    v.blendingMode = NSVisualEffectBlendingModeBehindWindow;
    v.state = NSVisualEffectStateActive;
    v.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
    w.contentView = v;

    NSImageView *icon = [NSImageView imageViewWithImage:NSApp.applicationIconImage];
    icon.frame = NSMakeRect(18, 30, 52, 52);
    [v addSubview:icon];
    self.iconView = icon;

    NSTextField *head = [NSTextField labelWithString:title];
    head.font = [NSFont systemFontOfSize:13 weight:NSFontWeightSemibold];
    head.frame = NSMakeRect(84, 70, 336, 18);
    head.lineBreakMode = NSLineBreakByTruncatingTail;
    [v addSubview:head];

    self.step = [NSTextField labelWithString:@"Starting…"];
    self.step.font = [NSFont systemFontOfSize:12];
    self.step.textColor = NSColor.secondaryLabelColor;
    self.step.frame = NSMakeRect(84, 52, 336, 16);
    self.step.lineBreakMode = NSLineBreakByTruncatingTail;
    [v addSubview:self.step];

    self.bar = [[NSProgressIndicator alloc] initWithFrame:NSMakeRect(84, 32, 312, 14)];
    self.bar.style = NSProgressIndicatorStyleBar;
    self.bar.controlSize = NSControlSizeSmall;
    self.bar.indeterminate = YES;
    self.bar.minValue = 0;
    self.bar.maxValue = 100;
    [self.bar startAnimation:nil];
    [v addSubview:self.bar];

    // Finder-style stop button beside the bar
    NSImage *x = [NSImage imageWithSystemSymbolName:@"xmark.circle.fill" accessibilityDescription:@"Cancel"];
    NSButton *cancel = x ? [NSButton buttonWithImage:x target:self action:@selector(cancel:)]
                         : [NSButton buttonWithTitle:@"Cancel" target:self action:@selector(cancel:)];
    cancel.bordered = NO;
    cancel.contentTintColor = NSColor.tertiaryLabelColor;
    cancel.toolTip = @"Cancel";
    cancel.frame = NSMakeRect(402, 29, 20, 20);
    [v addSubview:cancel];

    self.status = [NSTextField labelWithString:@"Estimating time remaining…"];
    self.status.font = [NSFont systemFontOfSize:11];
    self.status.textColor = NSColor.secondaryLabelColor;
    self.status.frame = NSMakeRect(84, 12, 336, 14);
    self.status.lineBreakMode = NSLineBreakByTruncatingMiddle;
    [v addSubview:self.status];

    [w center];
    [w makeKeyAndOrderFront:nil];
    [NSApp activateIgnoringOtherApps:YES];

    [NSTimer scheduledTimerWithTimeInterval:1 repeats:YES block:^(NSTimer *t) {
        [self updateStatus];
    }];
    [NSThread detachNewThreadSelector:(self.follow ? @selector(followLog) : @selector(readInput)) toTarget:self withObject:nil];
}

// "<detail> — About 3 minutes remaining", the way macOS words it; an estimate only once there is enough to go on
- (void)updateStatus
{
    double elapsed = -[self.start timeIntervalSinceNow];
    NSString *eta;
    if (self.value < 3 || elapsed < 15) eta = @"Estimating time remaining…";
    else {
        double left = elapsed * (100 - self.value) / self.value;
        if (left < 60) eta = @"Less than a minute remaining";
        else if (left < 90) eta = @"About a minute remaining";
        else if (left < 3600) eta = [NSString stringWithFormat:@"About %d minutes remaining", (int)lround(left / 60)];
        else eta = @"More than an hour remaining";
    }
    self.status.stringValue = self.detail.length ? [NSString stringWithFormat:@"%@ — %@", self.detail, eta] : eta;
}

// The log the work writes, read as it grows, until the work's process has ended and all of it is read
- (void)followLog
{
    FILE *f = NULL;
    char line[4096];
    for (;;) {
        if (!f) f = fopen(self.follow.fileSystemRepresentation, "r");
        BOOL alive = kill(self.pid, 0) == 0;
        BOOL any = NO;
        if (f) {
            while (fgets(line, sizeof line, f)) {
                any = YES;
                size_t n = strlen(line);
                while (n && (line[n - 1] == '\n' || line[n - 1] == '\r')) line[--n] = 0;
                NSString *s = [NSString stringWithUTF8String:line] ?: @"";
                dispatch_async(dispatch_get_main_queue(), ^{ [self handle:s]; });
            }
            clearerr(f);
        }
        if (!alive && !any) break;
        usleep(250000);
    }
    dispatch_async(dispatch_get_main_queue(), ^{ exit(0); });
}

- (void)readInput
{
    char line[4096];
    while (fgets(line, sizeof line, stdin)) {
        size_t n = strlen(line);
        while (n && (line[n - 1] == '\n' || line[n - 1] == '\r')) line[--n] = 0;
        NSString *s = [NSString stringWithUTF8String:line] ?: @"";
        dispatch_async(dispatch_get_main_queue(), ^{ [self handle:s]; });
    }
    dispatch_async(dispatch_get_main_queue(), ^{ exit(self.cancelled ? 2 : 0); });
}

- (void)handle:(NSString *)s
{
    if ([s hasPrefix:@"[progress] "]) {
        NSString *rest = [s substringFromIndex:11];
        NSRange pct = [rest rangeOfString:@"% "];
        if (pct.location != NSNotFound) {
            double value = MAX(0, MIN(100, [[rest substringToIndex:pct.location] doubleValue]));
            NSString *text = [rest substringFromIndex:pct.location + 2];
            if (self.bar.indeterminate) { [self.bar stopAnimation:nil]; self.bar.indeterminate = NO; }
            self.bar.doubleValue = value;
            self.value = value;
            if (![self.step.stringValue isEqualToString:text]) { self.step.stringValue = text; self.detail = @""; }
            [self updateStatus];
        }
    } else if ([s hasPrefix:@"[detail] "]) {
        self.detail = [s substringFromIndex:9];
        [self updateStatus];
    }
}

- (void)cancel:(id)sender
{
    self.cancelled = YES;
    if (self.pid > 0) { kill(-self.pid, SIGTERM); kill(self.pid, SIGTERM); }
    exit(2);   // (from standard input: the pipe closes, and the work stops on its next write)
}
@end

static int Alert(NSArray<NSString *> *args)
{
    NSAlert *a = [[NSAlert alloc] init];
    a.messageText = Arg(args, @"--title") ?: @"Risk of Rain 2";
    a.informativeText = Arg(args, @"--message") ?: @"";
    a.icon = NSApp.applicationIconImage;
    [a addButtonWithTitle:Arg(args, @"--button") ?: @"OK"];
    NSString *log = Arg(args, @"--log"), *url = Arg(args, @"--url"), *choose = Arg(args, @"--choose");
    NSMutableArray *actions = [NSMutableArray arrayWithObject:@"ok"];
    if (choose) { [a addButtonWithTitle:Arg(args, @"--choose-button") ?: @"Choose File…"]; [actions addObject:@"choose"]; }
    if (url) { [a addButtonWithTitle:Arg(args, @"--url-button") ?: @"Open"]; [actions addObject:@"url"]; }
    if (log) { [a addButtonWithTitle:@"Show Log"]; [actions addObject:@"log"]; }
    for (;;) {
        [NSApp activateIgnoringOtherApps:YES];
        NSInteger i = [a runModal] - NSAlertFirstButtonReturn;
        NSString *action = i >= 0 && i < (NSInteger)actions.count ? actions[i] : @"ok";
        if ([action isEqualToString:@"url"]) { [[NSWorkspace sharedWorkspace] openURL:[NSURL URLWithString:url]]; continue; }   // (back to the alert)
        if ([action isEqualToString:@"log"]) [[NSWorkspace sharedWorkspace] openURL:[NSURL fileURLWithPath:log]];
        if ([action isEqualToString:@"choose"]) {
            NSOpenPanel *open = [NSOpenPanel openPanel];
            open.message = [NSString stringWithFormat:@"Choose %@", choose];
            open.canChooseDirectories = NO;
            open.allowsMultipleSelection = NO;
            open.directoryURL = [NSURL fileURLWithPath:[NSHomeDirectory() stringByAppendingPathComponent:@"Downloads"]];
            if ([open runModal] != NSModalResponseOK) continue;   // (back to the alert)
            NSString *copyTo = Arg(args, @"--choose-copy-to");
            if (copyTo) {
                NSError *error = nil;
                [[NSFileManager defaultManager] removeItemAtPath:copyTo error:nil];
                [[NSFileManager defaultManager] createDirectoryAtPath:copyTo.stringByDeletingLastPathComponent withIntermediateDirectories:YES attributes:nil error:nil];
                if (![[NSFileManager defaultManager] copyItemAtURL:open.URL toURL:[NSURL fileURLWithPath:copyTo] error:&error]) {
                    NSAlert *e = [NSAlert alertWithError:error];
                    [e runModal];
                    continue;
                }
                printf("%s\n", copyTo.fileSystemRepresentation);
            } else printf("%s\n", open.URL.fileSystemRepresentation);
            return 3;
        }
        return 0;
    }
}

int main(int argc, const char **argv)
{
    @autoreleasepool {
        NSMutableArray<NSString *> *args = [NSMutableArray array];
        for (int i = 1; i < argc; i++) [args addObject:@(argv[i])];
        [NSApplication sharedApplication];
        NSApp.activationPolicy = NSApplicationActivationPolicyRegular;
        SetIcon(Arg(args, @"--icon"));
        if (args.count && [args[0] isEqualToString:@"alert"]) return Alert(args);
        if (!args.count || ![args[0] isEqualToString:@"progress"]) {
            fprintf(stderr, "usage: progress --title <headline> [--icon <icns>] | alert --title <t> --message <m> [--icon <icns>] [--log <file>]\n");
            return 64;
        }
        static Progress *p;
        p = [[Progress alloc] init];
        p.follow = Arg(args, @"--follow");
        p.pid = (pid_t)[Arg(args, @"--pid") intValue];
        if (p.follow && p.pid <= 0) { fprintf(stderr, "progress: --follow needs --pid\n"); return 64; }
        [p showWithTitle:Arg(args, @"--title") ?: @"Preparing Risk of Rain 2"];
        [NSApp run];
    }
    return 0;
}
