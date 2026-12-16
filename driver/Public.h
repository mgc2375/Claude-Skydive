/*
 * multi-cursor: the contract between the driver and user mode.
 * Mirrored in src/MultiCursor.Daemon/Driver/DriverContract.cs - change both together.
 */
#pragma once

/* {9007F01B-7FF4-4709-94CB-1E23667A039E} - the device interface the daemon opens. */
DEFINE_GUID(GUID_DEVINTERFACE_MULTICURSOR,
    0x9007f01b, 0x7ff4, 0x4709, 0x94, 0xcb, 0x1e, 0x23, 0x66, 0x7a, 0x03, 0x9e);

#define MULTICURSOR_VERSION      1
#define MULTICURSOR_MAX_CURSORS  16
#define MULTICURSOR_ABS_MAX      32767

/* Returns MULTICURSOR_INFO. */
#define IOCTL_MULTICURSOR_GET_INFO \
    CTL_CODE(FILE_DEVICE_UNKNOWN, 0x800, METHOD_BUFFERED, FILE_READ_ACCESS)

/* Takes one or more MULTICURSOR_REPORT. Each goes to its cursor's virtual mouse, in order. */
#define IOCTL_MULTICURSOR_REPORT \
    CTL_CODE(FILE_DEVICE_UNKNOWN, 0x801, METHOD_BUFFERED, FILE_WRITE_ACCESS)

#include <pshpack1.h>

typedef struct _MULTICURSOR_INFO {
    ULONG Version;
    ULONG CursorCount;      /* virtual mice that were created and started */
    USHORT VendorId;
    USHORT ProductIdBase;   /* cursor N (0-based) has ProductId = ProductIdBase + N */
} MULTICURSOR_INFO, *PMULTICURSOR_INFO;

typedef struct _MULTICURSOR_REPORT {
    ULONG Cursor;           /* 0-based */
    USHORT X;               /* 0..MULTICURSOR_ABS_MAX across the area Windows maps absolute pointers to */
    USHORT Y;
    UCHAR Buttons;          /* bit 0 left, 1 right, 2 middle, 3 X1, 4 X2 */
    CHAR Wheel;             /* notches, positive = up */
    CHAR HWheel;            /* notches, positive = right */
    UCHAR Reserved;
} MULTICURSOR_REPORT, *PMULTICURSOR_REPORT;

#include <poppack.h>
