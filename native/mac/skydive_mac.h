// libskydive: the macOS pieces the C# daemon cannot reach directly. Plain C ABI; strings are UTF-8;
// every char* / uint8_t* returned is malloc'd and freed with sd_free. Coordinates are global screen
// points with the origin at the top-left of the main display (CoreGraphics' convention).
#pragma once
#include <stdint.h>

#define SD_API __attribute__((visibility("default")))

SD_API int sd_version(void);
SD_API void sd_free(void *p);
/// The last error on this thread, or "".
SD_API const char *sd_last_error(void);

// ---- permissions
SD_API int sd_ax_trusted(int prompt);
SD_API int sd_screen_access(int request);

// ---- screen
/// Fills x, y, w, h per display (main first); returns how many.
SD_API int sd_displays(double *out, int max);
/// Region (points) scaled to outW x outH, BGRA into the caller's buffer (outW*outH*4). 0 = ok.
SD_API int sd_capture(double x, double y, double w, double h, int outW, int outH, uint8_t *bgra);
/// Leave this process's own windows (the cursor markers) out of captures.
SD_API void sd_capture_exclude_self(int exclude);
SD_API int sd_encode(const uint8_t *bgra, int w, int h, int png, int quality, uint8_t **out, int *outLen);
/// Text lines in a BGRA image: JSON [{"t":text,"x":..,"y":..,"w":..,"h":..}] in image pixels.
SD_API char *sd_ocr(const uint8_t *bgra, int w, int h);
/// Draw a caption into a BGRA image (rows top to bottom) at x, y (its top-left), in the colour 0xRRGGBB.
SD_API void sd_draw_text(uint8_t *bgra, int w, int h, int x, int y, const char *utf8, int rgb, double size);

// ---- apps and input
/// The app window under a point (not ours): pid (0 = none), its window number, its name.
SD_API int sd_pid_at(double x, double y, int64_t *window, char *name, int nameLen);
SD_API int sd_secure_input(void);
SD_API void sd_cursor(double *x, double *y);
/// kind: 0 move, 1 down, 2 up, 3 drag. button: 0 left 1 right 2 middle 3 x1 4 x2. mods: 1 shift 2 ctrl 4 alt 8 cmd.
/// pid 0 = the real system cursor; otherwise into that app (window = its window number). marker tags our events.
SD_API void sd_mouse(int pid, int64_t window, int kind, double x, double y, int button, int clicks, int mods, int64_t marker);
// Smooth scrolling in pixels, of whatever is at the point (the pointer need not be there).
SD_API void sd_scroll_px(double x, double y, int dy, int dx, int mods, int64_t marker);
SD_API void sd_scroll(int pid, int64_t window, double x, double y, int dy, int dx, int mods, int64_t marker);
SD_API void sd_key(int pid, int keycode, int down, int mods, int64_t marker);
SD_API void sd_text(int pid, const char *utf8, int64_t marker);

// ---- accessibility (JSON elements: id, name, role, automation_id, window, bounds [x,y,w,h], value, actions[], enabled, ...)
SD_API char *sd_ax_at(double x, double y);
/// query: {"name","role","automation_id","window","exact","region":[x,y,w,h]}; returns [elements] in reading order.
SD_API char *sd_ax_find(const char *queryJson, int max);
/// root: an element id, or null for the focused app's focused window (or the window titled `window`).
/// Returns {"nodes":[{"d":depth,"e":element}],"truncated":bool}.
SD_API char *sd_ax_tree(const char *rootId, const char *window, int depth, int max);
SD_API char *sd_ax_focused(void);
/// The control around this one, or NULL at the top.
SD_API char *sd_ax_parent(const char *id);
/// action: invoke toggle select expand collapse set_value set_range focus scroll_into_view. Returns the element after.
SD_API char *sd_ax_do(const char *id, const char *action, const char *value);

// ---- events
/// kind: 1 window_opened 2 window_closed 3 focus 4 menu_opened 5 menu_closed 6 value; json: UiInfo fields.
typedef void (*sd_ui_cb)(int kind, const char *json);
SD_API int sd_watch_ui(sd_ui_cb cb);
/// what: 1 a person used the mouse or keyboard, 2 pause hotkey (ctrl+opt+shift+P), 3 stop hotkey (ctrl+opt+shift+X).
typedef void (*sd_tap_cb)(int what);
/// ignoreMouse: mouse events are not reported as a person (sd_hid_watch does that, telling our virtual mice apart).
SD_API int sd_tap(sd_tap_cb cb, int64_t marker, int ignoreMouse);

// ---- the virtual mouse driver (driver/mac): one HID mouse per cursor
/// Connect and make sure `count` mice exist; fills version, count, vendor, product base. 0 = ok.
SD_API int sd_drv_open(int count, uint32_t *info);
/// One report (driver/mac/Shared/SkydiveHIDShared.h). 0 = ok.
SD_API int sd_drv_report(uint32_t cursor, uint16_t x, uint16_t y, uint8_t buttons, int8_t wheel, int8_t hwheel);
SD_API void sd_drv_close(void);
/// Put the real cursor exactly here (no event): the last pixel after an absolute report's rounding.
SD_API void sd_warp(double x, double y);
/// A person moved or clicked a real mouse (any pointing device that is not ours): cb(1).
SD_API int sd_hid_watch(sd_tap_cb cb, int ourVendor);

// ---- the app itself
/// Cursor markers: JSON [{"id","name","color","x","y","acting"}].
SD_API void sd_overlay(const char *cursorsJson);
/// Run the app's main loop on the main thread (blocks until sd_stop).
SD_API void sd_run(void);
SD_API void sd_stop(void);

// ---- the laser pointer (webcam gestures): {"dot":[x,y]|null,"trail":[[x,y,alpha],...],"ink":[{"a":alpha,"p":[[x,y],...]}]}
SD_API void sd_laser(const char *frameJson);

// ---- the camera (webcam gestures)
/// 1 = allowed, 0 = not (asks the person once when request is set).
SD_API int sd_camera_access(int request);
/// Frames as BGRA, as they come (late frames are dropped). 0 = started.
typedef void (*sd_frame_cb)(const uint8_t *bgra, int width, int height, int stride);
SD_API int sd_camera_start(int width, int height, sd_frame_cb cb);
SD_API void sd_camera_stop(void);
/// Head tracking on the same camera frames (Apple Vision face rectangles, revision 3). For the
/// biggest face: centre and size as fractions of the image (top-left origin), yaw/pitch/roll in
/// radians (NAN when unknown) and confidence; cx < 0 when no face is seen. NULL stops it. The frame
/// callback of sd_camera_start may be NULL when only the head is wanted.
typedef void (*sd_face_cb)(float cx, float cy, float w, float h, float yaw, float pitch, float roll, float confidence);
SD_API void sd_face_track(sd_face_cb cb);

// ---- voice dictation
/// 1 = allowed, 0 = not (asks the person once when request is set).
SD_API int sd_mic_access(int request);
/// Speech audio as it is recorded: 16 kHz mono 16-bit, about 100 ms a block. 0 = started.
typedef void (*sd_audio_cb)(const int16_t *samples, int count);
SD_API int sd_mic_start(sd_audio_cb cb);
SD_API void sd_mic_stop(void);
/// Watch the talk key (a virtual keycode: 63 fn, 61 right option, 54 right command, 62 right control, 60 right shift,
/// or any ordinary key such as F13 = 105): cb(1) down, cb(0) up, cb(2) another key pressed while it is held. 1 = ok.
SD_API int sd_talk_key(int keycode, sd_tap_cb cb);
// A message to a chat app (its box labelled "Prompt", its Send button), in the background. 1 = sent.
SD_API int sd_chat_send(const char *bundleId, const char *utf8);
SD_API int sd_chat_send_pid(int pid, const char *utf8);
/// The caption while talking (state 0 listening, 1 finishing, 2 a problem, 3 a message from Claude); NULL hides it.
SD_API void sd_caption(const char *utf8, int state);

// ---- self test
SD_API void sd_test_window(void);
SD_API char *sd_test_state(void);
