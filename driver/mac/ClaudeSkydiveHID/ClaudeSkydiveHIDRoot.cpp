#include <os/log.h>
#include <DriverKit/IOLib.h>
#include <DriverKit/IOUserClient.h>
#include <DriverKit/OSCollections.h>
#include "ClaudeSkydiveHIDRoot.h"
#include "ClaudeSkydivePointer.h"
#include "../Shared/SkydiveHIDShared.h"

#define LOG(fmt, ...) os_log(OS_LOG_DEFAULT, "claude-skydive hid: " fmt, ##__VA_ARGS__)

struct ClaudeSkydiveHIDRoot_IVars
{
    ClaudeSkydivePointer * pointers[SKYDIVE_HID_MAX_CURSORS];
    uint32_t count;
};

bool ClaudeSkydiveHIDRoot::init()
{
    if (!super::init()) return false;
    ivars = IONewZero(ClaudeSkydiveHIDRoot_IVars, 1);
    return ivars != nullptr;
}

void ClaudeSkydiveHIDRoot::free()
{
    IOSafeDeleteNULL(ivars, ClaudeSkydiveHIDRoot_IVars, 1);
    super::free();
}

kern_return_t IMPL(ClaudeSkydiveHIDRoot, Start)
{
    kern_return_t r = Start(provider, SUPERDISPATCH);
    if (r != kIOReturnSuccess) return r;
    LOG("started");
    return RegisterService();
}

kern_return_t IMPL(ClaudeSkydiveHIDRoot, Stop)
{
    for (uint32_t i = 0; i < ivars->count; i++)
    {
        if (ivars->pointers[i]) ivars->pointers[i]->Terminate(0);
        OSSafeReleaseNULL(ivars->pointers[i]);
    }
    ivars->count = 0;
    return Stop(provider, SUPERDISPATCH);
}

kern_return_t IMPL(ClaudeSkydiveHIDRoot, NewUserClient)
{
    IOService * client = nullptr;
    kern_return_t r = Create(this, "UserClientProperties", &client);
    if (r != kIOReturnSuccess) { LOG("user client: %d", r); return r; }
    *userClient = OSDynamicCast(IOUserClient, client);
    if (!*userClient) { client->release(); return kIOReturnError; }
    return kIOReturnSuccess;
}

kern_return_t ClaudeSkydiveHIDRoot::CreatePointers(uint32_t count)
{
    if (count > SKYDIVE_HID_MAX_CURSORS) count = SKYDIVE_HID_MAX_CURSORS;
    while (ivars->count < count)
    {
        IOService * service = nullptr;
        kern_return_t r = Create(this, "PointerProperties", &service);
        if (r != kIOReturnSuccess) { LOG("pointer %u: %d", ivars->count, r); return r; }
        ClaudeSkydivePointer * p = OSDynamicCast(ClaudeSkydivePointer, service);
        if (!p) { service->release(); return kIOReturnError; }
        ivars->pointers[ivars->count++] = p;
    }
    return kIOReturnSuccess;
}

uint32_t ClaudeSkydiveHIDRoot::PointerCount()
{
    return ivars->count;
}

kern_return_t ClaudeSkydiveHIDRoot::PostReports(const void * data, uint32_t length)
{
    if (length == 0 || length % sizeof(skydive_hid_report) != 0) return kIOReturnBadArgument;
    const skydive_hid_report * reports = (const skydive_hid_report *)data;
    for (uint32_t i = 0; i < length / sizeof(skydive_hid_report); i++)
    {
        const skydive_hid_report * r = &reports[i];
        if (r->cursor >= ivars->count || !ivars->pointers[r->cursor]) return kIOReturnNotFound;
        kern_return_t k = ivars->pointers[r->cursor]->Post(r->buttons, r->x, r->y, r->wheel, r->hwheel);
        if (k != kIOReturnSuccess) return k;
    }
    return kIOReturnSuccess;
}
