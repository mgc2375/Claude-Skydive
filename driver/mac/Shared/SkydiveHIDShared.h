/*
 * claude-skydive for macOS: the contract between the DriverKit driver and the daemon (libskydive).
 * The same reports and numbers as the Windows driver (driver/Public.h): change them together.
 */
#pragma once
#include <stdint.h>

#define SKYDIVE_HID_VERSION       1
#define SKYDIVE_HID_MAX_CURSORS   16
#define SKYDIVE_HID_ABS_MAX       32767
#define SKYDIVE_HID_VENDOR        0xF00D
#define SKYDIVE_HID_PRODUCT_BASE  0x0C00
/* The root service's name in the I/O Registry (its IOUserClass). */
#define SKYDIVE_HID_SERVICE       "ClaudeSkydiveHIDRoot"

/* External methods of the user client. */
enum {
    kSkydiveHIDInfo   = 0, /* out: version, cursor count, vendor, product base (4 scalars) */
    kSkydiveHIDCreate = 1, /* in: how many virtual mice to have (1 scalar) */
    kSkydiveHIDReport = 2, /* in: one or more skydive_hid_report (structure) */
};

/* Exactly the Windows driver's CLAUDESKYDIVE_REPORT. */
typedef struct __attribute__((packed)) skydive_hid_report {
    uint32_t cursor;   /* 0-based */
    uint16_t x;        /* 0..SKYDIVE_HID_ABS_MAX across the desktop */
    uint16_t y;
    uint8_t buttons;   /* bit 0 left, 1 right, 2 middle, 3 X1, 4 X2 */
    int8_t wheel;      /* notches, positive = up */
    int8_t hwheel;     /* notches, positive = right */
    uint8_t reserved;
} skydive_hid_report;

/* What one virtual mouse sends: the same layout as the Windows driver's report descriptor. */
typedef struct __attribute__((packed)) skydive_hid_input {
    uint8_t buttons;
    uint16_t x;
    uint16_t y;
    int8_t wheel;
    int8_t hwheel;
} skydive_hid_input;
