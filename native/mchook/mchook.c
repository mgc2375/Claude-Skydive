/*
 * mchook.dll - per-hand input contexts inside an application.
 *
 * Windows merges every mouse into one cursor (win32k: gpsi->ptCursor, gafAsyncKeyState) and keeps
 * one capture, one key state and one double-click memory per UI thread queue. The claude-skydive
 * daemon bypasses all of that by posting each hand's mouse and keyboard messages straight to the
 * target window. This DLL, loaded into the target process through a WH_GETMESSAGE hook, makes those
 * posted messages behave like real input for the hand that sent them:
 *
 *   - Each input message is preceded by a context message (WM_MC_CTX) naming the hand, its screen
 *     position, its buttons and its modifier keys. The hook swallows the context message and makes
 *     that hand "active" for the input message that follows, until the next input message.
 *   - While a hand is active, the application's own questions are answered from that hand:
 *     GetCursorPos, GetPhysicalCursorPos, GetMessagePos, GetAsyncKeyState / GetKeyState (mouse
 *     buttons and Shift/Ctrl/Alt), GetCapture / SetCapture / ReleaseCapture (one virtual capture
 *     per hand, and the hand's mouse messages are redirected to it).
 *   - Real input (the person's mouse and keyboard) is never touched: with no hand active every
 *     call goes to the real function.
 *   - Concurrent mode: an input message flagged MC_CONCURRENT is not handled on the application's
 *     UI thread at all; a worker thread calls the window procedure directly, with the hand's
 *     context, at the same time as anything else. Only safe for code that tolerates it.
 *
 * The functions are replaced by patching each loaded module's import table (and GetProcAddress
 * results), and restored when the DLL unloads.
 */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <psapi.h>

#define MC_VERSION 1
#define MAX_HANDS 64
#define MAX_PATCHES 8192
#define WORKERS 4
#define WORK_QUEUE 1024

/* wParam of WM_MC_CTX */
#define MC_HAND(w)       ((int)((w) & 0x3F))
#define MC_BUTTONS(w)    ((BYTE)(((w) >> 8) & 0xFF))   /* MK_LBUTTON etc. bit layout: 1 L, 2 R, 4 M, 8 X1, 16 X2 */
#define MC_MODS(w)       ((BYTE)(((w) >> 16) & 0xFF))  /* 1 Shift, 2 Ctrl, 4 Alt */
#define MC_CONCURRENT    (1u << 24)
#define MC_FORGET        (1u << 25)

typedef struct {
    BOOL used;
    POINT pt;
    BYTE buttons;
    BYTE mods;
    HWND capture;
} HAND;

typedef struct {
    int hand;
    MSG msg;
} WORK;

static HMODULE g_self;
static UINT g_ctxMsg;
static DWORD g_tlsActive = TLS_OUT_OF_INDEXES;   /* hand active on this thread (0 = real input) */
static DWORD g_tlsArmed = TLS_OUT_OF_INDEXES;    /* hand | flags waiting for this thread's next input message */
static CRITICAL_SECTION g_lock;
static volatile LONG g_init;
static HAND g_hands[MAX_HANDS];

/* ------------------------------------------------------------------ real functions */

typedef BOOL (WINAPI *GetCursorPos_t)(LPPOINT);
typedef DWORD (WINAPI *GetMessagePos_t)(void);
typedef SHORT (WINAPI *GetKeyState_t)(int);
typedef HWND (WINAPI *GetCapture_t)(void);
typedef HWND (WINAPI *SetCapture_t)(HWND);
typedef BOOL (WINAPI *ReleaseCapture_t)(void);
typedef FARPROC (WINAPI *GetProcAddress_t)(HMODULE, LPCSTR);

static GetCursorPos_t Real_GetCursorPos, Real_GetPhysicalCursorPos;
static GetMessagePos_t Real_GetMessagePos;
static GetKeyState_t Real_GetAsyncKeyState, Real_GetKeyState;
static GetCapture_t Real_GetCapture;
static SetCapture_t Real_SetCapture;
static ReleaseCapture_t Real_ReleaseCapture;
static GetProcAddress_t Real_GetProcAddress;

/* ------------------------------------------------------------------ active hand */

static int ActiveHand(void)
{
    if (g_tlsActive == TLS_OUT_OF_INDEXES) return 0;
    return (int)(INT_PTR)TlsGetValue(g_tlsActive);
}

static HAND *Hand(int h) { return (h > 0 && h < MAX_HANDS && g_hands[h].used) ? &g_hands[h] : NULL; }

static BOOL IsButtonOrModifierKey(int vk)
{
    switch (vk) {
    case VK_LBUTTON: case VK_RBUTTON: case VK_MBUTTON: case VK_XBUTTON1: case VK_XBUTTON2:
    case VK_SHIFT: case VK_LSHIFT: case VK_RSHIFT:
    case VK_CONTROL: case VK_LCONTROL: case VK_RCONTROL:
    case VK_MENU: case VK_LMENU: case VK_RMENU:
        return TRUE;
    default:
        return FALSE;
    }
}

static BOOL HandKeyDown(const HAND *h, int vk)
{
    switch (vk) {
    case VK_LBUTTON: return (h->buttons & 1) != 0;
    case VK_RBUTTON: return (h->buttons & 2) != 0;
    case VK_MBUTTON: return (h->buttons & 4) != 0;
    case VK_XBUTTON1: return (h->buttons & 8) != 0;
    case VK_XBUTTON2: return (h->buttons & 16) != 0;
    case VK_SHIFT: case VK_LSHIFT: case VK_RSHIFT: return (h->mods & 1) != 0;
    case VK_CONTROL: case VK_LCONTROL: case VK_RCONTROL: return (h->mods & 2) != 0;
    case VK_MENU: case VK_LMENU: case VK_RMENU: return (h->mods & 4) != 0;
    default: return FALSE;
    }
}

/* ------------------------------------------------------------------ replacements */

static BOOL WINAPI Hook_GetCursorPos(LPPOINT p)
{
    HAND *h = Hand(ActiveHand());
    if (h && p) { *p = h->pt; return TRUE; }
    return Real_GetCursorPos(p);
}

static BOOL WINAPI Hook_GetPhysicalCursorPos(LPPOINT p)
{
    HAND *h = Hand(ActiveHand());
    if (h && p) { *p = h->pt; return TRUE; }
    return Real_GetPhysicalCursorPos(p);
}

static DWORD WINAPI Hook_GetMessagePos(void)
{
    HAND *h = Hand(ActiveHand());
    if (h) return (DWORD)MAKELONG((SHORT)h->pt.x, (SHORT)h->pt.y);
    return Real_GetMessagePos();
}

static SHORT WINAPI Hook_GetAsyncKeyState(int vk)
{
    HAND *h = Hand(ActiveHand());
    if (h && IsButtonOrModifierKey(vk)) return HandKeyDown(h, vk) ? (SHORT)0x8000 : 0;
    return Real_GetAsyncKeyState(vk);
}

static SHORT WINAPI Hook_GetKeyState(int vk)
{
    HAND *h = Hand(ActiveHand());
    if (h && IsButtonOrModifierKey(vk)) return HandKeyDown(h, vk) ? (SHORT)0x8000 : 0;
    return Real_GetKeyState(vk);
}

static HWND WINAPI Hook_GetCapture(void)
{
    HAND *h = Hand(ActiveHand());
    if (h) return h->capture;
    return Real_GetCapture();
}

static HWND WINAPI Hook_SetCapture(HWND w)
{
    HAND *h = Hand(ActiveHand());
    if (h) { HWND old = h->capture; h->capture = w; return old; }
    return Real_SetCapture(w);
}

static BOOL WINAPI Hook_ReleaseCapture(void)
{
    HAND *h = Hand(ActiveHand());
    if (h) {
        HWND old = h->capture;
        h->capture = NULL;
        if (old && IsWindow(old)) SendMessageW(old, WM_CAPTURECHANGED, 0, 0);
        return TRUE;
    }
    return Real_ReleaseCapture();
}

typedef struct { const char *name; void **real; void *hook; } TARGET;
static TARGET g_targets[] = {
    { "GetCursorPos", (void **)&Real_GetCursorPos, (void *)Hook_GetCursorPos },
    { "GetPhysicalCursorPos", (void **)&Real_GetPhysicalCursorPos, (void *)Hook_GetPhysicalCursorPos },
    { "GetMessagePos", (void **)&Real_GetMessagePos, (void *)Hook_GetMessagePos },
    { "GetAsyncKeyState", (void **)&Real_GetAsyncKeyState, (void *)Hook_GetAsyncKeyState },
    { "GetKeyState", (void **)&Real_GetKeyState, (void *)Hook_GetKeyState },
    { "GetCapture", (void **)&Real_GetCapture, (void *)Hook_GetCapture },
    { "SetCapture", (void **)&Real_SetCapture, (void *)Hook_SetCapture },
    { "ReleaseCapture", (void **)&Real_ReleaseCapture, (void *)Hook_ReleaseCapture },
};
#define TARGET_COUNT (sizeof(g_targets) / sizeof(g_targets[0]))

static void *g_gpaReal[2];   /* GetProcAddress in kernel32 and kernelbase */

static FARPROC WINAPI Hook_GetProcAddress(HMODULE m, LPCSTR name)
{
    FARPROC p = Real_GetProcAddress(m, name);
    size_t i;
    if (!p) return p;
    for (i = 0; i < TARGET_COUNT; i++)
        if ((void *)p == *g_targets[i].real) return (FARPROC)g_targets[i].hook;
    return p;
}

/* ------------------------------------------------------------------ import table patching */

typedef struct { void **slot; void *original; } PATCH;
static PATCH g_patches[MAX_PATCHES];
static int g_patchCount;
static HMODULE g_seenModules[1024];
static int g_seenCount;

static BOOL Seen(HMODULE m)
{
    int i;
    for (i = 0; i < g_seenCount; i++) if (g_seenModules[i] == m) return TRUE;
    if (g_seenCount < (int)(sizeof(g_seenModules) / sizeof(g_seenModules[0]))) g_seenModules[g_seenCount++] = m;
    return FALSE;
}

static void PatchSlot(void **slot, void *hook)
{
    DWORD old;
    if (g_patchCount >= MAX_PATCHES) return;
    if (!VirtualProtect(slot, sizeof(void *), PAGE_READWRITE, &old)) return;
    g_patches[g_patchCount].slot = slot;
    g_patches[g_patchCount].original = *slot;
    g_patchCount++;
    *slot = hook;
    VirtualProtect(slot, sizeof(void *), old, &old);
}

static void PatchModule(HMODULE mod)
{
    PIMAGE_DOS_HEADER dos = (PIMAGE_DOS_HEADER)mod;
    PIMAGE_NT_HEADERS nt;
    IMAGE_DATA_DIRECTORY dir;
    PIMAGE_IMPORT_DESCRIPTOR imp;

    if (mod == g_self || dos->e_magic != IMAGE_DOS_SIGNATURE) return;
    nt = (PIMAGE_NT_HEADERS)((BYTE *)mod + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE) return;
    dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (!dir.VirtualAddress) return;

    for (imp = (PIMAGE_IMPORT_DESCRIPTOR)((BYTE *)mod + dir.VirtualAddress); imp->Name; imp++) {
        PIMAGE_THUNK_DATA thunk = (PIMAGE_THUNK_DATA)((BYTE *)mod + imp->FirstThunk);
        for (; thunk->u1.Function; thunk++) {
            void **slot = (void **)&thunk->u1.Function;
            size_t i;
            /* Match by address, not by name: the import may come through an API set
               (ext-ms-win-ntuser-*) that resolves to the same user32 function. */
            for (i = 0; i < TARGET_COUNT; i++)
                if (*slot == *g_targets[i].real) { PatchSlot(slot, g_targets[i].hook); break; }
            if (i == TARGET_COUNT && (*slot == g_gpaReal[0] || *slot == g_gpaReal[1]) && *slot)
                PatchSlot(slot, (void *)Hook_GetProcAddress);
        }
    }
}

/* Patch every module not patched yet (new DLLs may have loaded since last time). */
static void PatchAllModules(void)
{
    HMODULE mods[1024];
    DWORD needed = 0, i;
    if (!EnumProcessModules(GetCurrentProcess(), mods, sizeof(mods), &needed)) return;
    for (i = 0; i < needed / sizeof(HMODULE) && i < 1024; i++)
        if (!Seen(mods[i])) PatchModule(mods[i]);
}

static void UnpatchAll(void)
{
    int i;
    for (i = g_patchCount - 1; i >= 0; i--) {
        DWORD old;
        if (VirtualProtect(g_patches[i].slot, sizeof(void *), PAGE_READWRITE, &old)) {
            *g_patches[i].slot = g_patches[i].original;
            VirtualProtect(g_patches[i].slot, sizeof(void *), old, &old);
        }
    }
    g_patchCount = 0;
    g_seenCount = 0;
}

/* ------------------------------------------------------------------ concurrent workers */

static WORK g_queue[WORK_QUEUE];
static int g_qHead, g_qTail;
static HANDLE g_qSignal;
static volatile LONG g_stop;
static HANDLE g_workers[WORKERS];

static DWORD WINAPI Worker(LPVOID unused)
{
    (void)unused;
    while (!g_stop) {
        WORK w;
        BOOL have = FALSE;
        WaitForSingleObject(g_qSignal, 200);
        EnterCriticalSection(&g_lock);
        if (g_qHead != g_qTail) { w = g_queue[g_qHead]; g_qHead = (g_qHead + 1) % WORK_QUEUE; have = TRUE; }
        if (g_qHead != g_qTail) ReleaseSemaphore(g_qSignal, 1, NULL);
        LeaveCriticalSection(&g_lock);
        if (!have) continue;
        TlsSetValue(g_tlsActive, (LPVOID)(INT_PTR)w.hand);
        if (IsWindow(w.msg.hwnd)) {
            WNDPROC proc = (WNDPROC)GetWindowLongPtrW(w.msg.hwnd, GWLP_WNDPROC);
            if (proc) CallWindowProcW(proc, w.msg.hwnd, w.msg.message, w.msg.wParam, w.msg.lParam);
        }
        TlsSetValue(g_tlsActive, 0);
    }
    return 0;
}

static BOOL EnqueueConcurrent(int hand, const MSG *m)
{
    BOOL ok = FALSE;
    EnterCriticalSection(&g_lock);
    if ((g_qTail + 1) % WORK_QUEUE != g_qHead) {
        g_queue[g_qTail].hand = hand;
        g_queue[g_qTail].msg = *m;
        g_qTail = (g_qTail + 1) % WORK_QUEUE;
        ok = TRUE;
    }
    LeaveCriticalSection(&g_lock);
    if (ok) ReleaseSemaphore(g_qSignal, 1, NULL);
    return ok;
}

static void StartWorkers(void)
{
    int i;
    if (g_workers[0]) return;
    g_qSignal = CreateSemaphoreW(NULL, 0, WORK_QUEUE, NULL);
    for (i = 0; i < WORKERS; i++) g_workers[i] = CreateThread(NULL, 0, Worker, NULL, 0, NULL);
}

/* ------------------------------------------------------------------ setup */

static void Init(void)
{
    HMODULE user32, k32, kbase;
    size_t i;
    if (InterlockedCompareExchange(&g_init, 1, 0) != 0) return;
    user32 = GetModuleHandleW(L"user32.dll");
    k32 = GetModuleHandleW(L"kernel32.dll");
    kbase = GetModuleHandleW(L"kernelbase.dll");
    for (i = 0; i < TARGET_COUNT; i++) *g_targets[i].real = (void *)GetProcAddress(user32, g_targets[i].name);
    Real_GetProcAddress = (GetProcAddress_t)GetProcAddress(k32, "GetProcAddress");
    g_gpaReal[0] = (void *)Real_GetProcAddress;
    g_gpaReal[1] = kbase ? (void *)GetProcAddress(kbase, "GetProcAddress") : NULL;
    g_ctxMsg = RegisterWindowMessageW(L"ClaudeSkydive.Context.v1");
    EnterCriticalSection(&g_lock);
    PatchAllModules();
    LeaveCriticalSection(&g_lock);
    InterlockedExchange(&g_init, 2);
}

static BOOL IsMouseMessage(UINT m) { return m >= WM_MOUSEFIRST && m <= WM_MOUSELAST; }
static BOOL IsInputMessage(UINT m) { return IsMouseMessage(m) || (m >= WM_KEYFIRST && m <= WM_KEYLAST); }

/* The hook procedure the daemon installs with SetWindowsHookEx(WH_GETMESSAGE, ...). */
__declspec(dllexport) LRESULT CALLBACK McGetMsgProc(int code, WPARAM wParam, LPARAM lParam)
{
    if (code == HC_ACTION && wParam == PM_REMOVE && lParam) {
        MSG *m = (MSG *)lParam;
        if (g_init != 2) Init();
        if (g_init == 2 && m->message == g_ctxMsg && g_ctxMsg) {
            UINT_PTR w = (UINT_PTR)m->wParam;
            int h = MC_HAND(w);
            if (h > 0 && h < MAX_HANDS) {
                EnterCriticalSection(&g_lock);
                PatchAllModules();
                if (w & MC_FORGET) {
                    ZeroMemory(&g_hands[h], sizeof(HAND));
                } else {
                    g_hands[h].used = TRUE;
                    g_hands[h].pt.x = (LONG)(INT32)((UINT64)m->lParam & 0xFFFFFFFF);
                    g_hands[h].pt.y = (LONG)(INT32)((UINT64)m->lParam >> 32);
                    g_hands[h].buttons = MC_BUTTONS(w);
                    g_hands[h].mods = MC_MODS(w);
                }
                LeaveCriticalSection(&g_lock);
                TlsSetValue(g_tlsArmed, (LPVOID)(UINT_PTR)((w & MC_FORGET) ? 0 : ((UINT_PTR)h | (w & MC_CONCURRENT))));
            }
            m->message = WM_NULL; /* the application never sees the context message */
        } else if (g_init == 2 && IsInputMessage(m->message)) {
            UINT_PTR armed = (UINT_PTR)TlsGetValue(g_tlsArmed);
            if (armed) {
                int h = (int)(armed & 0x3F);
                HAND *hand = Hand(h);
                TlsSetValue(g_tlsArmed, 0);
                TlsSetValue(g_tlsActive, (LPVOID)(INT_PTR)h);
                /* A hand with capture gets its mouse messages at the captured window, like real capture. */
                if (hand && hand->capture && hand->capture != m->hwnd && IsMouseMessage(m->message) &&
                    m->message != WM_MOUSEWHEEL && m->message != WM_MOUSEHWHEEL && IsWindow(hand->capture)) {
                    POINT pt = hand->pt;
                    ScreenToClient(hand->capture, &pt);
                    m->hwnd = hand->capture;
                    m->lParam = MAKELPARAM((SHORT)pt.x, (SHORT)pt.y);
                }
                if ((armed & MC_CONCURRENT) && m->hwnd) {
                    StartWorkers();
                    if (EnqueueConcurrent(h, m)) m->message = WM_NULL;
                }
            } else {
                /* Real input from the person: no hand is active. */
                TlsSetValue(g_tlsActive, 0);
            }
        }
    }
    return CallNextHookEx(NULL, code, wParam, lParam);
}

__declspec(dllexport) int McVersion(void) { return MC_VERSION; }

BOOL WINAPI DllMain(HINSTANCE inst, DWORD reason, LPVOID reserved)
{
    (void)reserved;
    switch (reason) {
    case DLL_PROCESS_ATTACH:
        g_self = inst;
        InitializeCriticalSection(&g_lock);
        g_tlsActive = TlsAlloc();
        g_tlsArmed = TlsAlloc();
        break;
    case DLL_PROCESS_DETACH:
        g_stop = 1;
        if (g_init == 2) UnpatchAll();
        if (g_tlsActive != TLS_OUT_OF_INDEXES) TlsFree(g_tlsActive);
        if (g_tlsArmed != TLS_OUT_OF_INDEXES) TlsFree(g_tlsArmed);
        /* Workers are not waited for under the loader lock; they exit on g_stop. */
        break;
    }
    return TRUE;
}
