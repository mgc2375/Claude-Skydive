#include <os/log.h>
#include <DriverKit/IOLib.h>
#include <DriverKit/IOUserClient.h>
#include <DriverKit/OSCollections.h>
#include "ClaudeSkydiveUserClient.h"
#include "ClaudeSkydiveHIDRoot.h"
#include "../Shared/SkydiveHIDShared.h"

struct ClaudeSkydiveUserClient_IVars
{
    ClaudeSkydiveHIDRoot * root;
};

bool ClaudeSkydiveUserClient::init()
{
    if (!super::init()) return false;
    ivars = IONewZero(ClaudeSkydiveUserClient_IVars, 1);
    return ivars != nullptr;
}

void ClaudeSkydiveUserClient::free()
{
    IOSafeDeleteNULL(ivars, ClaudeSkydiveUserClient_IVars, 1);
    super::free();
}

kern_return_t IMPL(ClaudeSkydiveUserClient, Start)
{
    kern_return_t r = Start(provider, SUPERDISPATCH);
    if (r != kIOReturnSuccess) return r;
    ivars->root = OSDynamicCast(ClaudeSkydiveHIDRoot, provider);
    return ivars->root ? kIOReturnSuccess : kIOReturnError;
}

kern_return_t IMPL(ClaudeSkydiveUserClient, Stop)
{
    ivars->root = nullptr;
    return Stop(provider, SUPERDISPATCH);
}

kern_return_t ClaudeSkydiveUserClient::ExternalMethod(uint64_t selector, IOUserClientMethodArguments * a,
                                                      const IOUserClientMethodDispatch * dispatch, OSObject * target, void * reference)
{
    if (!ivars->root) return kIOReturnNotReady;
    switch (selector)
    {
        case kSkydiveHIDInfo:
            if (!a->scalarOutput || a->scalarOutputCount < 4) return kIOReturnBadArgument;
            a->scalarOutput[0] = SKYDIVE_HID_VERSION;
            a->scalarOutput[1] = ivars->root->PointerCount();
            a->scalarOutput[2] = SKYDIVE_HID_VENDOR;
            a->scalarOutput[3] = SKYDIVE_HID_PRODUCT_BASE;
            a->scalarOutputCount = 4;
            return kIOReturnSuccess;
        case kSkydiveHIDCreate:
            if (!a->scalarInput || a->scalarInputCount < 1) return kIOReturnBadArgument;
            return ivars->root->CreatePointers((uint32_t)a->scalarInput[0]);
        case kSkydiveHIDReport:
            if (!a->structureInput) return kIOReturnBadArgument;
            return ivars->root->PostReports(a->structureInput->getBytesNoCopy(), (uint32_t)a->structureInput->getLength());
        default:
            return kIOReturnUnsupported;
    }
}
