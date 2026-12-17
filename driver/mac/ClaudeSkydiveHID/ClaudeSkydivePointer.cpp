#include <os/log.h>
#include <DriverKit/IOLib.h>
#include <DriverKit/IOBufferMemoryDescriptor.h>
#include <DriverKit/OSCollections.h>
#include <HIDDriverKit/HIDDriverKit.h>
#include "ClaudeSkydivePointer.h"
#include "../Shared/SkydiveHIDShared.h"

/* The Windows driver's descriptor, byte for byte: buttons 1-5, absolute X/Y 0..32767, wheel, AC Pan. */
static const uint8_t ReportDescriptor[] = {
    0x05, 0x01, 0x09, 0x02, 0xA1, 0x01, 0x09, 0x01, 0xA1, 0x00,
    0x05, 0x09, 0x19, 0x01, 0x29, 0x05, 0x15, 0x00, 0x25, 0x01, 0x95, 0x05, 0x75, 0x01, 0x81, 0x02,
    0x95, 0x01, 0x75, 0x03, 0x81, 0x03,
    0x05, 0x01, 0x09, 0x30, 0x09, 0x31, 0x16, 0x00, 0x00, 0x26, 0xFF, 0x7F, 0x75, 0x10, 0x95, 0x02, 0x81, 0x02,
    0x09, 0x38, 0x15, 0x81, 0x25, 0x7F, 0x75, 0x08, 0x95, 0x01, 0x81, 0x06,
    0x05, 0x0C, 0x0A, 0x38, 0x02, 0x15, 0x81, 0x25, 0x7F, 0x75, 0x08, 0x95, 0x01, 0x81, 0x06,
    0xC0, 0xC0,
};

/* The mice are made one after another by the root, so a counter numbers them. */
static uint32_t g_next = 0;

struct ClaudeSkydivePointer_IVars
{
    uint32_t index;
    IOBufferMemoryDescriptor * buffer;
};

bool ClaudeSkydivePointer::init()
{
    if (!super::init()) return false;
    ivars = IONewZero(ClaudeSkydivePointer_IVars, 1);
    if (!ivars) return false;
    ivars->index = __atomic_fetch_add(&g_next, 1, __ATOMIC_RELAXED);
    return true;
}

void ClaudeSkydivePointer::free()
{
    if (ivars) OSSafeReleaseNULL(ivars->buffer);
    IOSafeDeleteNULL(ivars, ClaudeSkydivePointer_IVars, 1);
    super::free();
}

bool ClaudeSkydivePointer::handleStart(IOService * provider)
{
    if (!super::handleStart(provider)) return false;
    return IOBufferMemoryDescriptor::Create(kIOMemoryDirectionInOut, sizeof(skydive_hid_input), 0, &ivars->buffer) == kIOReturnSuccess;
}

/* DriverKit has no snprintf: prefix + a decimal number. */
static void Name(char * out, size_t size, const char * prefix, uint32_t n)
{
    size_t i = 0;
    while (*prefix && i + 1 < size) out[i++] = *prefix++;
    char digits[12];
    int k = 0;
    do { digits[k++] = (char)('0' + n % 10); n /= 10; } while (n && k < 11);
    while (k > 0 && i + 1 < size) out[i++] = digits[--k];
    out[i] = 0;
}

static void Put(OSDictionary * d, const char * key, OSObject * value)
{
    if (value) { d->setObject(key, value); value->release(); }
}

OSDictionary * ClaudeSkydivePointer::newDeviceDescription(void)
{
    OSDictionary * d = OSDictionary::withCapacity(12);
    if (!d) return nullptr;
    char product[48], serial[32];
    Name(product, sizeof product, "Claude Skydive hand ", ivars->index + 1);
    Name(serial, sizeof serial, "claude-skydive-", ivars->index);
    Put(d, kIOHIDVendorIDKey, OSNumber::withNumber((uint32_t)SKYDIVE_HID_VENDOR, 32));
    Put(d, kIOHIDProductIDKey, OSNumber::withNumber((uint32_t)(SKYDIVE_HID_PRODUCT_BASE + ivars->index), 32));
    Put(d, kIOHIDVersionNumberKey, OSNumber::withNumber((uint32_t)SKYDIVE_HID_VERSION, 32));
    Put(d, kIOHIDLocationIDKey, OSNumber::withNumber((uint32_t)(0x5D000000 + ivars->index), 32));
    Put(d, kIOHIDPrimaryUsagePageKey, OSNumber::withNumber((uint32_t)kHIDPage_GenericDesktop, 32));
    Put(d, kIOHIDPrimaryUsageKey, OSNumber::withNumber((uint32_t)kHIDUsage_GD_Mouse, 32));
    Put(d, kIOHIDTransportKey, OSString::withCString("Virtual"));
    Put(d, kIOHIDManufacturerKey, OSString::withCString("claude-skydive"));
    Put(d, kIOHIDProductKey, OSString::withCString(product));
    Put(d, kIOHIDSerialNumberKey, OSString::withCString(serial));
    return d;
}

OSData * ClaudeSkydivePointer::newReportDescriptor(void)
{
    return OSData::withBytes(ReportDescriptor, sizeof ReportDescriptor);
}

kern_return_t ClaudeSkydivePointer::Post(uint8_t buttons, uint16_t x, uint16_t y, int8_t wheel, int8_t hwheel)
{
    if (!ivars->buffer) return kIOReturnNotReady;
    uint64_t address = 0, length = 0;
    kern_return_t r = ivars->buffer->Map(0, 0, 0, 0, &address, &length);
    if (r != kIOReturnSuccess) return r;
    skydive_hid_input in = { buttons, x, y, wheel, hwheel };
    memcpy((void *)address, &in, sizeof in);
    ivars->buffer->SetLength(sizeof in);
    return handleReport(mach_absolute_time(), ivars->buffer, sizeof in, kIOHIDReportTypeInput, 0);
}
