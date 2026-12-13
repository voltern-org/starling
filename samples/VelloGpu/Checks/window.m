// SPDX-License-Identifier: Apache-2.0
#import <AppKit/AppKit.h>
#import <QuartzCore/CAMetalLayer.h>
#import <QuartzCore/CATransaction.h>

static NSWindow *window;

void *OpenLayer(int width, int height) {
    @autoreleasepool {
        [NSApplication sharedApplication];
        [NSApp finishLaunching];
        window = [[NSWindow alloc] initWithContentRect:NSMakeRect(100, 100, width, height)
            styleMask:NSWindowStyleMaskBorderless backing:NSBackingStoreBuffered defer:NO];
        window.releasedWhenClosed = NO;
        CAMetalLayer *layer = [CAMetalLayer layer];
        window.contentView.layer = layer;
        window.contentView.wantsLayer = YES;
        [window orderFrontRegardless];
        [CATransaction flush];
        // wgpu declines acquisition until AppKit reports the window visible.
        NSDate *deadline = [NSDate dateWithTimeIntervalSinceNow:2];
        while (!(window.occlusionState & NSWindowOcclusionStateVisible) && deadline.timeIntervalSinceNow > 0) {
            NSEvent *event = [NSApp nextEventMatchingMask:NSEventMaskAny untilDate:deadline
                inMode:NSDefaultRunLoopMode dequeue:YES];
            if (event) {
                [NSApp sendEvent:event];
            }
        }
        return (__bridge void *)layer;
    }
}

void CloseLayer(void) {
    @autoreleasepool {
        [window close];
        window = nil;
    }
}
