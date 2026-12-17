// "ClaudeSkydive Driver.app": macOS only loads a driver that an app in /Applications asks for.
//   ClaudeSkydive\ Driver.app/Contents/MacOS/ClaudeSkydive\ Driver activate | deactivate
// Prints what happened in plain words and exits (0 = done, 2 = waiting for approval in System Settings).
#import <Foundation/Foundation.h>
#import <SystemExtensions/SystemExtensions.h>

static NSString *const DriverId = @"com.claudeskydive.driver.hid";

@interface Delegate : NSObject <OSSystemExtensionRequestDelegate>
@property int code;
@end

@implementation Delegate
- (OSSystemExtensionReplacementAction)request:(OSSystemExtensionRequest *)request
                  actionForReplacingExtension:(OSSystemExtensionProperties *)existing
                                withExtension:(OSSystemExtensionProperties *)ext {
    printf("Replacing driver %s with %s.\n", existing.bundleShortVersion.UTF8String, ext.bundleShortVersion.UTF8String);
    return OSSystemExtensionReplacementActionReplace;
}
- (void)requestNeedsUserApproval:(OSSystemExtensionRequest *)request {
    printf("Approve it in System Settings > General > Login Items & Extensions > Driver Extensions (or Privacy & Security), then run this again.\n");
    self.code = 2;
    CFRunLoopStop(CFRunLoopGetMain());
}
- (void)request:(OSSystemExtensionRequest *)request didFinishWithResult:(OSSystemExtensionRequestResult)result {
    printf(result == OSSystemExtensionRequestCompleted ? "Done.\n" : "Done; it takes effect after a restart.\n");
    self.code = 0;
    CFRunLoopStop(CFRunLoopGetMain());
}
- (void)request:(OSSystemExtensionRequest *)request didFailWithError:(NSError *)error {
    printf("Failed: %s\n", error.localizedDescription.UTF8String);
    if (error.code == OSSystemExtensionErrorCodeSignatureInvalid || error.code == OSSystemExtensionErrorValidationFailed)
        printf("The driver is not signed with Apple's DriverKit permissions. Either sign it with your Apple developer team\n"
               "(see docs/mac-driver.md), or, for development only, turn System Integrity Protection off and run\n"
               "'systemextensionsctl developer on'.\n");
    self.code = 1;
    CFRunLoopStop(CFRunLoopGetMain());
}
@end

int main(int argc, const char *argv[]) {
    @autoreleasepool {
        NSString *what = argc > 1 ? [NSString stringWithUTF8String:argv[1]] : @"activate";
        if (![NSBundle.mainBundle.bundlePath hasPrefix:@"/Applications/"])
            printf("Note: macOS only installs drivers for apps in /Applications; this one is at %s.\n", NSBundle.mainBundle.bundlePath.UTF8String);
        Delegate *d = [Delegate new];
        d.code = 1;
        OSSystemExtensionRequest *r = [what isEqualToString:@"deactivate"]
            ? [OSSystemExtensionRequest deactivationRequestForExtension:DriverId queue:dispatch_get_main_queue()]
            : [OSSystemExtensionRequest activationRequestForExtension:DriverId queue:dispatch_get_main_queue()];
        r.delegate = d;
        [OSSystemExtensionManager.sharedManager submitRequest:r];
        CFRunLoopRunInMode(kCFRunLoopDefaultMode, 120, false);
        return d.code;
    }
}
