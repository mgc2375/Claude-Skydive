/*
 * claude-skydive virtual pointer driver.
 *
 * A root-enumerated KMDF driver that uses the Virtual HID Framework (VHF) to create N separate
 * absolute-pointing HID mice. User mode (the claude-skydive daemon) sends reports for a given cursor
 * through IOCTL_CLAUDESKYDIVE_REPORT, and each lands on that cursor's own HID device. Windows and
 * applications reading Raw Input therefore see N distinct mice, and the daemon can tell its own
 * devices apart from a person's real mouse.
 *
 * Nothing here interprets the input: scheduling, verification and safety live in the daemon.
 */
#include <ntddk.h>
#include <wdf.h>
#include <vhf.h>
#include <ntstrsafe.h>
#include <initguid.h>
#include "Public.h"

#define MC_TAG 'ruCM'
#define MC_VENDOR_ID 0xF00D
#define MC_PRODUCT_ID_BASE 0x0C00
#define MC_DEFAULT_CURSORS 4

/* Absolute mouse: 5 buttons, X/Y 0..32767, vertical wheel, horizontal pan. 7-byte report, no report ID. */
static const UCHAR MouseReportDescriptor[] = {
    0x05, 0x01,             /* Usage Page (Generic Desktop) */
    0x09, 0x02,             /* Usage (Mouse) */
    0xA1, 0x01,             /* Collection (Application) */
    0x09, 0x01,             /*   Usage (Pointer) */
    0xA1, 0x00,             /*   Collection (Physical) */
    0x05, 0x09,             /*     Usage Page (Button) */
    0x19, 0x01,             /*     Usage Minimum (1) */
    0x29, 0x05,             /*     Usage Maximum (5) */
    0x15, 0x00,             /*     Logical Minimum (0) */
    0x25, 0x01,             /*     Logical Maximum (1) */
    0x95, 0x05,             /*     Report Count (5) */
    0x75, 0x01,             /*     Report Size (1) */
    0x81, 0x02,             /*     Input (Data, Var, Abs) */
    0x95, 0x01,             /*     Report Count (1) */
    0x75, 0x03,             /*     Report Size (3) */
    0x81, 0x03,             /*     Input (Const) - padding */
    0x05, 0x01,             /*     Usage Page (Generic Desktop) */
    0x09, 0x30,             /*     Usage (X) */
    0x09, 0x31,             /*     Usage (Y) */
    0x16, 0x00, 0x00,       /*     Logical Minimum (0) */
    0x26, 0xFF, 0x7F,       /*     Logical Maximum (32767) */
    0x75, 0x10,             /*     Report Size (16) */
    0x95, 0x02,             /*     Report Count (2) */
    0x81, 0x02,             /*     Input (Data, Var, Abs) */
    0x09, 0x38,             /*     Usage (Wheel) */
    0x15, 0x81,             /*     Logical Minimum (-127) */
    0x25, 0x7F,             /*     Logical Maximum (127) */
    0x75, 0x08,             /*     Report Size (8) */
    0x95, 0x01,             /*     Report Count (1) */
    0x81, 0x06,             /*     Input (Data, Var, Rel) */
    0x05, 0x0C,             /*     Usage Page (Consumer) */
    0x0A, 0x38, 0x02,       /*     Usage (AC Pan) */
    0x15, 0x81,             /*     Logical Minimum (-127) */
    0x25, 0x7F,             /*     Logical Maximum (127) */
    0x75, 0x08,             /*     Report Size (8) */
    0x95, 0x01,             /*     Report Count (1) */
    0x81, 0x06,             /*     Input (Data, Var, Rel) */
    0xC0,                   /*   End Collection */
    0xC0                    /* End Collection */
};

#include <pshpack1.h>
typedef struct _MOUSE_INPUT_REPORT {
    UCHAR Buttons;
    USHORT X;
    USHORT Y;
    CHAR Wheel;
    CHAR Pan;
} MOUSE_INPUT_REPORT;
#include <poppack.h>

C_ASSERT(sizeof(MOUSE_INPUT_REPORT) == 7);
C_ASSERT(sizeof(CLAUDESKYDIVE_REPORT) == 12);

typedef struct _DEVICE_CONTEXT {
    ULONG CursorCount;                          /* how many VHF devices exist */
    VHFHANDLE Vhf[CLAUDESKYDIVE_MAX_CURSORS];
    WCHAR InstanceIds[CLAUDESKYDIVE_MAX_CURSORS][16];
    BOOLEAN Started;
} DEVICE_CONTEXT, *PDEVICE_CONTEXT;

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(DEVICE_CONTEXT, DeviceGetContext)

DRIVER_INITIALIZE DriverEntry;
EVT_WDF_DRIVER_DEVICE_ADD McEvtDeviceAdd;
EVT_WDF_DEVICE_PREPARE_HARDWARE McEvtPrepareHardware;
EVT_WDF_OBJECT_CONTEXT_CLEANUP McEvtDeviceCleanup;
EVT_WDF_IO_QUEUE_IO_DEVICE_CONTROL McEvtIoDeviceControl;

#ifdef ALLOC_PRAGMA
#pragma alloc_text(INIT, DriverEntry)
#pragma alloc_text(PAGE, McEvtDeviceAdd)
#pragma alloc_text(PAGE, McEvtPrepareHardware)
#pragma alloc_text(PAGE, McEvtDeviceCleanup)
#endif

NTSTATUS
DriverEntry(_In_ PDRIVER_OBJECT DriverObject, _In_ PUNICODE_STRING RegistryPath)
{
    WDF_DRIVER_CONFIG config;
    WDF_DRIVER_CONFIG_INIT(&config, McEvtDeviceAdd);
    config.DriverPoolTag = MC_TAG;
    return WdfDriverCreate(DriverObject, RegistryPath, WDF_NO_OBJECT_ATTRIBUTES, &config, WDF_NO_HANDLE);
}

/* CursorCount from the device's hardware key (set by the INF, editable by an administrator). */
static ULONG
McReadCursorCount(_In_ WDFDEVICE Device)
{
    WDFKEY key;
    ULONG value = MC_DEFAULT_CURSORS;
    DECLARE_CONST_UNICODE_STRING(name, L"CursorCount");

    PAGED_CODE();
    if (NT_SUCCESS(WdfDeviceOpenRegistryKey(Device, PLUGPLAY_REGKEY_DEVICE, KEY_READ, WDF_NO_OBJECT_ATTRIBUTES, &key))) {
        if (!NT_SUCCESS(WdfRegistryQueryULong(key, &name, &value))) {
            value = MC_DEFAULT_CURSORS;
        }
        WdfRegistryClose(key);
    }
    if (value < 1) value = 1;
    if (value > CLAUDESKYDIVE_MAX_CURSORS) value = CLAUDESKYDIVE_MAX_CURSORS;
    return value;
}

NTSTATUS
McEvtDeviceAdd(_In_ WDFDRIVER Driver, _Inout_ PWDFDEVICE_INIT DeviceInit)
{
    NTSTATUS status;
    WDFDEVICE device;
    PDEVICE_CONTEXT ctx;
    WDF_OBJECT_ATTRIBUTES attributes;
    WDF_PNPPOWER_EVENT_CALLBACKS pnp;
    WDF_IO_QUEUE_CONFIG queueConfig;
    ULONG wanted, i;
    DECLARE_CONST_UNICODE_STRING(sddl, L"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;IU)");

    UNREFERENCED_PARAMETER(Driver);
    PAGED_CODE();

    /* Only the system, administrators and the interactive user may open the device. */
    status = WdfDeviceInitAssignSDDLString(DeviceInit, &sddl);
    if (!NT_SUCCESS(status)) return status;

    WDF_PNPPOWER_EVENT_CALLBACKS_INIT(&pnp);
    pnp.EvtDevicePrepareHardware = McEvtPrepareHardware;
    WdfDeviceInitSetPnpPowerEventCallbacks(DeviceInit, &pnp);

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attributes, DEVICE_CONTEXT);
    attributes.EvtCleanupCallback = McEvtDeviceCleanup;
    status = WdfDeviceCreate(&DeviceInit, &attributes, &device);
    if (!NT_SUCCESS(status)) return status;

    ctx = DeviceGetContext(device);
    RtlZeroMemory(ctx, sizeof(*ctx));
    wanted = McReadCursorCount(device);

    for (i = 0; i < wanted; i++) {
        VHF_CONFIG vhfConfig;
        VHF_CONFIG_INIT(&vhfConfig, WdfDeviceWdmGetDeviceObject(device), sizeof(MouseReportDescriptor), (PUCHAR)MouseReportDescriptor);
        vhfConfig.VendorID = MC_VENDOR_ID;
        vhfConfig.ProductID = (USHORT)(MC_PRODUCT_ID_BASE + i);
        vhfConfig.VersionNumber = CLAUDESKYDIVE_VERSION;
        /* A distinct instance id per cursor, so PnP keeps N separate devices. */
        status = RtlStringCchPrintfW(ctx->InstanceIds[i], RTL_NUMBER_OF(ctx->InstanceIds[i]), L"Cursor%02u", i);
        if (!NT_SUCCESS(status)) break;
        vhfConfig.InstanceID = ctx->InstanceIds[i];
        vhfConfig.InstanceIDLength = (USHORT)(wcslen(ctx->InstanceIds[i]) * sizeof(WCHAR));
        /* No EvtVhfReadyForNextReadReport: VHF buffers reports for us. */
        status = VhfCreate(&vhfConfig, &ctx->Vhf[i]);
        if (!NT_SUCCESS(status)) break;
        ctx->CursorCount = i + 1;
    }
    if (ctx->CursorCount == 0) return NT_SUCCESS(status) ? STATUS_UNSUCCESSFUL : status;

    status = WdfDeviceCreateDeviceInterface(device, &GUID_DEVINTERFACE_CLAUDESKYDIVE, NULL);
    if (!NT_SUCCESS(status)) return status;

    /* Sequential: reports from the daemon are applied strictly in the order sent. */
    WDF_IO_QUEUE_CONFIG_INIT_DEFAULT_QUEUE(&queueConfig, WdfIoQueueDispatchSequential);
    queueConfig.EvtIoDeviceControl = McEvtIoDeviceControl;
    return WdfIoQueueCreate(device, &queueConfig, WDF_NO_OBJECT_ATTRIBUTES, WDF_NO_HANDLE);
}

NTSTATUS
McEvtPrepareHardware(_In_ WDFDEVICE Device, _In_ WDFCMRESLIST Raw, _In_ WDFCMRESLIST Translated)
{
    PDEVICE_CONTEXT ctx = DeviceGetContext(Device);
    ULONG i;
    NTSTATUS status;

    UNREFERENCED_PARAMETER(Raw);
    UNREFERENCED_PARAMETER(Translated);
    PAGED_CODE();

    if (ctx->Started) return STATUS_SUCCESS;
    for (i = 0; i < ctx->CursorCount; i++) {
        status = VhfStart(ctx->Vhf[i]);
        if (!NT_SUCCESS(status)) {
            /* Keep the cursors that did start; GET_INFO reports how many. */
            ULONG j;
            for (j = i; j < ctx->CursorCount; j++) {
                VhfDelete(ctx->Vhf[j], TRUE);
                ctx->Vhf[j] = NULL;
            }
            ctx->CursorCount = i;
            break;
        }
    }
    ctx->Started = TRUE;
    return ctx->CursorCount > 0 ? STATUS_SUCCESS : STATUS_UNSUCCESSFUL;
}

VOID
McEvtDeviceCleanup(_In_ WDFOBJECT Object)
{
    PDEVICE_CONTEXT ctx = DeviceGetContext((WDFDEVICE)Object);
    ULONG i;

    PAGED_CODE();
    for (i = 0; i < CLAUDESKYDIVE_MAX_CURSORS; i++) {
        if (ctx->Vhf[i] != NULL) {
            VhfDelete(ctx->Vhf[i], TRUE);
            ctx->Vhf[i] = NULL;
        }
    }
    ctx->CursorCount = 0;
}

static NTSTATUS
McSubmit(_In_ PDEVICE_CONTEXT Ctx, _In_ const CLAUDESKYDIVE_REPORT* In)
{
    MOUSE_INPUT_REPORT report;
    HID_XFER_PACKET packet;

    if (In->Cursor >= Ctx->CursorCount || Ctx->Vhf[In->Cursor] == NULL) return STATUS_INVALID_PARAMETER;
    if (In->X > CLAUDESKYDIVE_ABS_MAX || In->Y > CLAUDESKYDIVE_ABS_MAX) return STATUS_INVALID_PARAMETER;
    if (In->Wheel == -128 || In->HWheel == -128) return STATUS_INVALID_PARAMETER;

    report.Buttons = (UCHAR)(In->Buttons & 0x1F);
    report.X = In->X;
    report.Y = In->Y;
    report.Wheel = In->Wheel;
    report.Pan = In->HWheel;

    packet.reportBuffer = (PUCHAR)&report;
    packet.reportBufferLen = sizeof(report);
    packet.reportId = 0;
    return VhfReadReportSubmit(Ctx->Vhf[In->Cursor], &packet);
}

VOID
McEvtIoDeviceControl(_In_ WDFQUEUE Queue, _In_ WDFREQUEST Request, _In_ size_t OutputBufferLength,
                     _In_ size_t InputBufferLength, _In_ ULONG IoControlCode)
{
    PDEVICE_CONTEXT ctx = DeviceGetContext(WdfIoQueueGetDevice(Queue));
    NTSTATUS status = STATUS_INVALID_DEVICE_REQUEST;
    ULONG_PTR info = 0;

    UNREFERENCED_PARAMETER(OutputBufferLength);

    switch (IoControlCode) {
    case IOCTL_CLAUDESKYDIVE_GET_INFO: {
        PCLAUDESKYDIVE_INFO out;
        status = WdfRequestRetrieveOutputBuffer(Request, sizeof(CLAUDESKYDIVE_INFO), (PVOID*)&out, NULL);
        if (NT_SUCCESS(status)) {
            out->Version = CLAUDESKYDIVE_VERSION;
            out->CursorCount = ctx->CursorCount;
            out->VendorId = MC_VENDOR_ID;
            out->ProductIdBase = MC_PRODUCT_ID_BASE;
            info = sizeof(CLAUDESKYDIVE_INFO);
        }
        break;
    }
    case IOCTL_CLAUDESKYDIVE_REPORT: {
        PCLAUDESKYDIVE_REPORT in;
        size_t length, count, i;
        if (InputBufferLength == 0 || InputBufferLength % sizeof(CLAUDESKYDIVE_REPORT) != 0) {
            status = STATUS_INVALID_BUFFER_SIZE;
            break;
        }
        status = WdfRequestRetrieveInputBuffer(Request, sizeof(CLAUDESKYDIVE_REPORT), (PVOID*)&in, &length);
        if (!NT_SUCCESS(status)) break;
        count = length / sizeof(CLAUDESKYDIVE_REPORT);
        for (i = 0; i < count; i++) {
            status = McSubmit(ctx, &in[i]);
            if (!NT_SUCCESS(status)) break;
        }
        info = 0;
        break;
    }
    default:
        break;
    }
    WdfRequestCompleteWithInformation(Request, status, info);
}
