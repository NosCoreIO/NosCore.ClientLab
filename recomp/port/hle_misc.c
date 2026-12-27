/* The long tail of imports: version info, file mappings, user32/gdi32 odds and ends, Winsock over
   the dev server's relay, and the Steam and Gameforge entry points. */
#include "port.h"
#include <ctype.h>
#include <stdlib.h>
#include <sys/stat.h>
#include <unistd.h>

#define RET(v) (c->eax = (uint32_t)(v))

static void r_zero(CPU* c) { RET(0); }

/* ---- strings and formatting ---- */

/* As Windows orders words: letters by themselves first, a small letter before its capital only between equals. */
static void k_CompareStringA(CPU* c) {
    const char *a = GSTR(ARG(2)), *b = GSTR(ARG(4));
    int la = (int32_t)ARG(3) < 0 ? (int)strlen(a) : (int)ARG(3), lb = (int32_t)ARG(5) < 0 ? (int)strlen(b) : (int)ARG(5);
    int icase = ARG(1) & 1, n = la < lb ? la : lb, r = 0;
    for (int k = 0; k < n && !r; k++) r = port_ansi_lower((uint8_t)a[k]) - port_ansi_lower((uint8_t)b[k]);
    if (!r) r = la - lb;
    for (int k = 0; k < n && !r && !icase; k++) r = (uint8_t)b[k] - (uint8_t)a[k];
    RET(r < 0 ? 1 : r > 0 ? 3 : 2);
}
static void k_FormatMessageA(CPU* c) {
    char msg[64];
    snprintf(msg, sizeof msg, "Error %u", ARG(2));
    if (ARG(0) & 0x100) { M32(ARG(4)) = guest_strdup(msg); RET(strlen(msg)); return; }
    if (ARG(5) > strlen(msg)) strcpy(GSTR(ARG(4)), msg);
    RET(strlen(msg));
}
static void k_SetThreadLocale(CPU* c) { RET(1); }

/* ---- version info: read RT_VERSION straight out of the PE file on disk ---- */

static uint32_t rd32(const uint8_t* p) { return p[0] | p[1] << 8 | p[2] << 16 | (uint32_t)p[3] << 24; }
static uint16_t rd16(const uint8_t* p) { return (uint16_t)(p[0] | p[1] << 8); }

/* Returns a malloc'd copy of the file's first RT_VERSION resource, or 0. */
static uint8_t* read_version_resource(const char* guest_path, uint32_t* size) {
    char path[600];
    port_host_path(guest_path, path, sizeof path);
    FILE* f = fopen(path, "rb");
    if (!f) return 0;
    fseek(f, 0, SEEK_END);
    long n = ftell(f);
    fseek(f, 0, SEEK_SET);
    uint8_t* b = malloc((size_t)n);
    fread(b, 1, (size_t)n, f);
    fclose(f);
    uint8_t* out = 0;
    uint32_t pe = rd32(b + 0x3c);
    uint16_t nsec = rd16(b + pe + 6), opt = rd16(b + pe + 20), magic = rd16(b + pe + 24);
    uint32_t dirs = pe + 24 + (magic == 0x20b ? 112 : 96);
    uint32_t rva = rd32(b + dirs + 16), sec = pe + 24 + opt, raw = 0, va = 0;
    for (int k = 0; k < nsec; k++, sec += 40)
        if (rva >= rd32(b + sec + 12) && rva < rd32(b + sec + 12) + rd32(b + sec + 16)) { va = rd32(b + sec + 12); raw = rd32(b + sec + 20); }
    if (rva && raw) {
        uint8_t* root = b + raw + (rva - va);
        uint32_t off = 0;
        for (int level = 0; level < 3; level++) {
            uint8_t* d = root + off;
            uint16_t count = rd16(d + 12) + rd16(d + 14);
            uint8_t* e = d + 16;
            int found = 0;
            for (int k = 0; k < count; k++, e += 8)
                if (level != 0 || rd32(e) == 16) { off = rd32(e + 4) & 0x7fffffffu; found = 1; break; }
            if (!found) { off = 0xFFFFFFFFu; break; }
        }
        if (off != 0xFFFFFFFFu) {
            uint8_t* leaf = root + off;
            uint32_t data = rd32(leaf), len = rd32(leaf + 4);
            out = malloc(len);
            memcpy(out, b + raw + (data - va), len);
            *size = len;
        }
    }
    free(b);
    return out;
}

static char* wide_to_ascii(uint32_t p, char* out, size_t n) {
    size_t k = 0;
    for (; M16(p + 2 * k) && k + 1 < n; k++) out[k] = (char)M16(p + 2 * k);
    out[k] = 0;
    return out;
}

static void v_GetFileVersionInfoSizeA(CPU* c) {
    uint32_t size = 0;
    uint8_t* r = read_version_resource(GSTR(ARG(0)), &size);
    free(r);
    if (!r) set_last_error(1813);
    RET(r ? size : 0);
}
static void v_GetFileVersionInfoSizeW(CPU* c) {
    char path[600];
    uint32_t size = 0;
    uint8_t* r = read_version_resource(wide_to_ascii(ARG(0), path, sizeof path), &size);
    free(r);
    if (!r) set_last_error(1813);
    RET(r ? size : 0);
}
static void version_into(const char* path, uint32_t len, uint32_t buf, CPU* c) {
    uint32_t size = 0;
    uint8_t* r = read_version_resource(path, &size);
    if (!r) { RET(0); return; }
    memcpy(GPTR(buf), r, size < len ? size : len);
    free(r);
    RET(1);
}
static void v_GetFileVersionInfoA(CPU* c) { version_into(GSTR(ARG(0)), ARG(2), ARG(3), c); }
static void v_GetFileVersionInfoW(CPU* c) { char p[600]; version_into(wide_to_ascii(ARG(0), p, sizeof p), ARG(2), ARG(3), c); }
/* Only the root query ("\\") is answered: it returns the VS_FIXEDFILEINFO inside the block. */
static void v_VerQueryValueA(CPU* c) {
    uint32_t block = ARG(0);
    if (strcmp(GSTR(ARG(1)), "\\")) { RET(0); return; }
    for (uint32_t k = 0; k < 256; k += 4)
        if (M32(block + k) == 0xFEEF04BDu) { M32(ARG(2)) = block + k; M32(ARG(3)) = 52; RET(1); return; }
    RET(0);
}

/* ---- file mappings: read the whole file into guest memory ---- */

static void k_CreateFileMappingA(CPU* c) { RET(ARG(0) != 0xFFFFFFFFu ? ARG(0) | 0x80000000u : 0x80000000u); }
static void k_MapViewOfFile(CPU* c) {
    uint32_t file = ARG(0) & 0x7fffffffu, size = ARG(4);
    if (!file) { RET(guest_alloc(size ? size : 0x10000, 0x1000)); return; }
    int fd = port_file_fd(file);
    struct stat st;
    uint32_t off = ARG(3);
    if (fd < 0 || fstat(fd, &st) || off > (uint32_t)st.st_size) { RET(0); return; }
    if (!size) size = (uint32_t)st.st_size - off;
    uint32_t p = guest_alloc(size ? size : 1, 0x1000);
    uint32_t got = 0;
    while (got < size) {
        ssize_t n = pread(fd, GPTR(p + got), size - got, off + got);
        if (n <= 0) break;
        got += (uint32_t)n;
    }
    RET(p);
}
static void k_UnmapViewOfFile(CPU* c) { if (ARG(0)) guest_free(ARG(0)); RET(1); }

/* ---- user32/gdi32 odds and ends ---- */

static void u_InflateRect(CPU* c) {
    uint32_t r = ARG(0);
    M32(r) -= ARG(1); M32(r + 4) -= ARG(2); M32(r + 8) += ARG(1); M32(r + 12) += ARG(2);
    RET(1);
}
static void u_OffsetRect(CPU* c) {
    uint32_t r = ARG(0);
    M32(r) += ARG(1); M32(r + 4) += ARG(2); M32(r + 8) += ARG(1); M32(r + 12) += ARG(2);
    RET(1);
}
static void u_SetRect(CPU* c) { uint32_t r = ARG(0); M32(r) = ARG(1); M32(r + 4) = ARG(2); M32(r + 8) = ARG(3); M32(r + 12) = ARG(4); RET(1); }
static void u_CopyRect(CPU* c) { memcpy(GPTR(ARG(0)), GPTR(ARG(1)), 16); RET(1); }
static void u_PtInRect(CPU* c) {
    int32_t x = (int32_t)ARG(1), y = (int32_t)ARG(2);
    uint32_t r = ARG(0);
    RET(x >= (int32_t)M32(r) && x < (int32_t)M32(r + 8) && y >= (int32_t)M32(r + 4) && y < (int32_t)M32(r + 12));
}
/* ---- display modes ---- */

static const uint16_t modes[][2] = {{640, 480},   {800, 600},   {1024, 768},  {1280, 720},  {1280, 1024},
                                    {1366, 768},  {1440, 900},  {1600, 900},  {1680, 1050}, {1920, 1080}};
#define MODES (int)(sizeof modes / sizeof modes[0])
#define DISPLAY_BPP 32
#define DISPLAY_HZ 60
/* The desktop the client starts on. It goes full screen at the desktop size, so PORT_SCREEN=WxH (a listed mode) sets
   the size it renders at; a software rasteriser draws a small screen several times faster. */
static uint32_t default_w = 1920, default_h = 1080;
uint32_t port_screen_w = 1920, port_screen_h = 1080;

int port_display_mode(int k, uint32_t* w, uint32_t* h) {
    if (k < 0 || k >= MODES) return 0;
    *w = modes[k][0];
    *h = modes[k][1];
    return 1;
}
static int mode_listed(uint32_t w, uint32_t h) {
    for (int k = 0; k < MODES; k++)
        if (modes[k][0] == w && modes[k][1] == h) return 1;
    return 0;
}

enum { DM_BITSPERPEL = 0x40000, DM_PELSWIDTH = 0x80000, DM_PELSHEIGHT = 0x100000, DM_DISPLAYFREQUENCY = 0x400000 };
enum { CDS_TEST = 2, DISP_CHANGE_BADMODE = -2, WM_DISPLAYCHANGE = 0x7E };

/* DEVMODEA: dmSize at 36, dmFields at 40, then dmBitsPerPel, dmPelsWidth, dmPelsHeight and dmDisplayFrequency at
   104, 108, 112 and 120. */
static void u_EnumDisplaySettingsA(CPU* c) {
    uint32_t dm = ARG(2), n = ARG(1), w, h;
    if (n == 0xFFFFFFFFu) { w = port_screen_w; h = port_screen_h; }
    else if (n == 0xFFFFFFFEu) { w = default_w; h = default_h; }
    else if (!port_display_mode((int)n, &w, &h)) { RET(0); return; }
    memset(GPTR(dm + 36), 0, 120);
    M16(dm + 36) = 156;
    M32(dm + 40) = DM_BITSPERPEL | DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;
    M32(dm + 104) = DISPLAY_BPP; M32(dm + 108) = w; M32(dm + 112) = h; M32(dm + 120) = DISPLAY_HZ;
    RET(1);
}
/* Only the listed modes at 32 bits and 60 Hz exist; a null mode returns to the default one. Top-level windows hear
   of the change through WM_DISPLAYCHANGE, as on Windows. */
static void u_ChangeDisplaySettingsA(CPU* c) {
    uint32_t dm = ARG(0), w = default_w, h = default_h;
    if (dm) {
        uint32_t fields = M32(dm + 40);
        w = fields & DM_PELSWIDTH ? M32(dm + 108) : port_screen_w;
        h = fields & DM_PELSHEIGHT ? M32(dm + 112) : port_screen_h;
        if ((fields & DM_BITSPERPEL && M32(dm + 104) != DISPLAY_BPP) ||
            (fields & DM_DISPLAYFREQUENCY && M32(dm + 120) > 1 && M32(dm + 120) != DISPLAY_HZ) || !mode_listed(w, h)) {
            RET(DISP_CHANGE_BADMODE);
            return;
        }
    }
    if (ARG(1) & CDS_TEST) { RET(0); return; }
    if (w != port_screen_w || h != port_screen_h) {
        port_screen_w = w;
        port_screen_h = h;
        guest_call(c, hle_trampoline("user32.dll", "SendMessageA"), 4, 0xFFFF, WM_DISPLAYCHANGE, DISPLAY_BPP, w | h << 16);
    }
    RET(0);
}

#define MONITOR 0x00650001u
static void u_EnumDisplayMonitors(CPU* c) {
    uint32_t rect = guest_alloc(16, 16);
    M32(rect) = 0; M32(rect + 4) = 0; M32(rect + 8) = port_screen_w; M32(rect + 12) = port_screen_h;
    guest_call(c, ARG(2), 4, MONITOR, 0, rect, ARG(3));
    guest_free(rect);
    RET(1);
}
static void u_MonitorFrom(CPU* c) { RET(MONITOR); }
static void u_GetMonitorInfoA(CPU* c) {
    uint32_t p = ARG(1), size = M32(p);
    M32(p + 4) = 0; M32(p + 8) = 0; M32(p + 12) = port_screen_w; M32(p + 16) = port_screen_h;
    M32(p + 20) = 0; M32(p + 24) = 0; M32(p + 28) = port_screen_w; M32(p + 32) = port_screen_h - PORT_TASKBAR_H;
    M32(p + 36) = 1;
    if (size >= 72) strcpy(GSTR(p + 40), "\\\\.\\DISPLAY1");
    RET(1);
}
static void g_GetCurrentPositionEx(CPU* c) { if (ARG(1)) { M32(ARG(1)) = 0; M32(ARG(1) + 4) = 0; } RET(1); }
static uint32_t gdi_misc_next = 0x00280000u;
static void g_NewHandle(CPU* c) { RET(gdi_misc_next += 4); }
static void w_timeGetDevCaps(CPU* c) { if (ARG(0)) { M32(ARG(0)) = 1; M32(ARG(0) + 4) = 1000000; } RET(0); }

/* ---- Gameforge ticket API (noscore_gf.dll) ----
   This client build exposes Steam-named compatibility exports, but the browser build does not use Steam auth or the
   Windows launcher's named pipe. It supplies the code obtained from Gameforge as the session ticket; the client then
   sends that ticket in its NoS0577 login packet. */

static uint32_t persona_addr, language_addr, branch_addr;
static void s_one(CPU* c) { RET(1); }
/* The client passes one 1024-byte buffer and reads it back as a C string; nothing else is on the stack for us. */
enum { AUTH_TICKET_CAPACITY = 0x400 };
#ifdef __EMSCRIPTEN__
#include <emscripten.h>
/* Asks the dev server for a fresh code; the worker may block, so a synchronous request is fine. */
EM_JS(int, js_fresh_auth_code, (char* out, int cap), {
    try {
        const xhr = new XMLHttpRequest();
        xhr.open('GET', '/auth-code', false);
        xhr.send();
        if (xhr.status !== 200 || !xhr.responseText) return 0;
        const n = lengthBytesUTF8(xhr.responseText);
        if (n >= cap) return 0;
        stringToUTF8(xhr.responseText, out, cap);
        return n;
    } catch (e) {
        return 0;
    }
});
#else
static int js_fresh_auth_code(char* out, int cap) { (void)out; (void)cap; return 0; }
#endif
/* The client asks for the ticket once at startup and keeps it in a string of its own, which it sends again on every
   later login (Server Selection); codes are single use, so that second login would be refused. The first connection
   after the ticket marks the login server, and each later connection to it swaps a fresh code of the same length
   into every live copy of the client's string (a Delphi string: its length sits just before its text). */
static char auth_ticket[AUTH_TICKET_CAPACITY];
static uint32_t login_port;
static char login_host[32];
static uint32_t guest_memory_end(void) {
#ifdef __EMSCRIPTEN__
    return (uint32_t)(__builtin_wasm_memory_size(0) * 65536u);
#else
    return 0;
#endif
}
static int auth_ticket_swap(const char* fresh, uint32_t n) {
    int swapped = 0;
    uint32_t end = guest_memory_end();
    for (uint32_t p = GUEST_BASE + 8; end > n && p <= end - n; p++) {
        const char* at = memchr(GPTR(p), auth_ticket[0], end - n - p + 1);
        if (!at) break;
        p = (uint32_t)(uintptr_t)at;
        if (!memcmp(at, auth_ticket, n) && M32(p - 4) == n) { memcpy(GPTR(p), fresh, n); swapped++; }
    }
    return swapped;
}
static void auth_ticket_refresh(void) {
    char fresh[AUTH_TICKET_CAPACITY];
    int n = js_fresh_auth_code(fresh, AUTH_TICKET_CAPACITY);
    uint32_t old = (uint32_t)strlen(auth_ticket);
    if (n <= 0 || (uint32_t)n != old) {
        port_log("no fresh auth code of the same length for this login; the client resends its first one");
        return;
    }
    int swapped = auth_ticket_swap(fresh, old);
    if (swapped) memcpy(auth_ticket, fresh, old);
    port_log("fresh auth ticket for this login (%d copies of the client's string)", swapped);
}
static void auth_ticket_on_connect(const char* host, uint32_t port) {
    /* A code from the page URL may belong to another account than the one the host signs in. */
    if (!auth_ticket[0] || !getenv("_NC_AUTH_CODE_FROM_HOST")) return;
    if (!login_port) { snprintf(login_host, sizeof login_host, "%s", host); login_port = port; return; }
    if (port == login_port && !strcmp(host, login_host)) auth_ticket_refresh();
}
static void s_GetAuthSessionTicket(CPU* c) {
    const char* code = getenv("_NC_AUTH_CODE");
    uint32_t buf = ARG(0);
    if (!code || !*code || !buf) {
        port_log("auth ticket requested but none is available");
        RET(0);
        return;
    }
    uint32_t n = (uint32_t)strlen(code);
    if (n >= AUTH_TICKET_CAPACITY) {
        port_log("auth ticket is too long for the client's buffer");
        RET(0);
        return;
    }
    port_log("auth ticket handed to the client (%u chars)", n);
    memcpy(GPTR(buf), code, n);
    M8(buf + n) = 0;
    memcpy(auth_ticket, code, n + 1);
    RET(1);
}
static void s_GetPersonaName(CPU* c) { if (!persona_addr) persona_addr = guest_strdup(""); RET(persona_addr); }
static void s_GetSteamLanguage(CPU* c) { if (!language_addr) language_addr = guest_strdup("english"); RET(language_addr); }
static void s_GetConnectedBetaBranch(CPU* c) { if (!branch_addr) branch_addr = guest_strdup("live"); RET(branch_addr); }

/* ---- Winsock ---- */

static int wsa_started;
static void ws_WSAStartup(CPU* c) {
    uint32_t d = ARG(1);
    memset(GPTR(d), 0, 400);
    M16(d) = 0x0101;
    M16(d + 2) = 0x0202;
    wsa_started++;
    RET(0);
}
static void ws_inet_addr(CPU* c) {
    unsigned a, b, d, e;
    if (sscanf(GSTR(ARG(0)), "%u.%u.%u.%u", &a, &b, &d, &e) != 4) { RET(0xFFFFFFFFu); return; }
    RET(a | b << 8 | d << 16 | e << 24);
}
static void ws_htons(CPU* c) { RET(((ARG(0) & 0xff) << 8) | ((ARG(0) >> 8) & 0xff)); }
/* In the browser, sockets are relayed by the game host (GameHost.cs, the /net endpoints) through synchronous XHR: the
   worker never yields, so it cannot use a WebSocket. Under Node there is no network and connections are refused. */
#ifdef __EMSCRIPTEN__
#include <emscripten.h>
/* Connecting stays a synchronous request. Afterwards the page long-polls the relay for this connection and writes
   what arrives into a shared ring ([0] bytes written, [1] bytes read, [2] closed, data from byte 16), so receiving
   never blocks the worker; sends and close are messages the page forwards in order. */
EM_JS(int, js_net_connect, (const char* host, int port), {
    var x = new XMLHttpRequest();
    x.open('POST', '/net/connect?host=' + UTF8ToString(host) + '&port=' + port, false);
    try { x.send(); } catch (e) { return -1; }
    if (x.status !== 200) return -1;
    var id = parseInt(x.responseText, 10);
    var ring = new SharedArrayBuffer(16 + (1 << 20));
    (self.netRings || (self.netRings = {}))[id] = ring;
    postMessage({ type: 'net-open', id: id, ring: ring });
    return id;
});
EM_JS(int, js_net_send, (int id, const uint8_t* p, int n), {
    postMessage({ type: 'net-send', id: id, bytes: HEAPU8.slice(p, p + n) });
    return n;
});
EM_JS(int, js_net_recv, (int id, uint8_t* p, int cap), {
    var ring = self.netRings && self.netRings[id];
    if (!ring) return -1;
    var hdr = new Int32Array(ring, 0, 4), data = new Uint8Array(ring, 16), size = data.length;
    var written = Atomics.load(hdr, 0), read = Atomics.load(hdr, 1), avail = written - read;
    if (avail <= 0) return Atomics.load(hdr, 2) ? -2 : 0;
    var n = Math.min(avail, cap), at = read % size, first = Math.min(n, size - at);
    HEAPU8.set(data.subarray(at, at + first), p);
    if (n > first) HEAPU8.set(data.subarray(0, n - first), p + first);
    Atomics.store(hdr, 1, read + n);
    return n;
});
EM_JS(void, js_net_close, (int id), {
    if (self.netRings) delete self.netRings[id];
    postMessage({ type: 'net-close', id: id });
});
#endif

#define MAX_SOCK 64
#define SOCK_BASE 0x100u
typedef struct {
    int used, remote, connected, closed, nonblocking;
    uint8_t* rx;
    uint32_t rx_len;
    struct { uint32_t level, name, value; } opts[8];
    int nopts;
} Sock;
static Sock socks[MAX_SOCK];
#define RX_CAP (1u << 20)

static Sock* sock_get(uint32_t s) { return s >= SOCK_BASE && s < SOCK_BASE + MAX_SOCK && socks[s - SOCK_BASE].used ? &socks[s - SOCK_BASE] : 0; }

static void sock_poll(Sock* k) {
#ifdef __EMSCRIPTEN__
    if (!k->connected || k->closed || k->rx_len >= RX_CAP / 2) return;
    double t0 = emscripten_get_now();
    int n = js_net_recv(k->remote, k->rx + k->rx_len, (int)(RX_CAP - k->rx_len));
    port_prof_net += emscripten_get_now() - t0;
    if (n == -2) k->closed = 1;
    else if (n > 0) k->rx_len += (uint32_t)n;
#else
    (void)k;
#endif
}

static void ws_socket(CPU* c) {
    if (!wsa_started) { set_last_error(10093); RET(0xFFFFFFFFu); return; }   /* WSANOTINITIALISED */
    for (int k = 0; k < MAX_SOCK; k++)
        if (!socks[k].used) {
            memset(&socks[k], 0, sizeof socks[k]);
            socks[k].used = 1;
            socks[k].rx = malloc(RX_CAP);
            RET(SOCK_BASE + (uint32_t)k);
            return;
        }
    RET(0xFFFFFFFFu);
}
static void ws_connect(CPU* c) {
    Sock* k = sock_get(ARG(0));
    uint32_t sa = ARG(1), port = (M8(sa + 2) << 8) | M8(sa + 3);
    char host[32];
    snprintf(host, sizeof host, "%u.%u.%u.%u", M8(sa + 4), M8(sa + 5), M8(sa + 6), M8(sa + 7));
    auth_ticket_on_connect(host, port);
#ifdef __EMSCRIPTEN__
    if (k && port_is_web()) {
        k->remote = js_net_connect(host, (int)port);
        port_log("connect %s:%u -> %s", host, port, k->remote > 0 ? "ok (relayed)" : "refused");
        if (k->remote > 0) { k->connected = 1; RET(0); return; }
    } else
#endif
        port_log("connect to %s:%u refused (network is only relayed in the browser)", host, port);
    (void)k;
    set_last_error(10061);
    RET(0xFFFFFFFFu);
}
static void fdset_filter(uint32_t set, int want_read) {
    if (!set) return;
    uint32_t n = M32(set), out = 0;
    for (uint32_t k = 0; k < n && k < 64; k++) {
        uint32_t s = M32(set + 4 + 4 * k);
        Sock* so = sock_get(s);
        int ready = 0;
        if (so && want_read) { if (!so->rx_len) sock_poll(so); ready = so->rx_len > 0 || so->closed; }
        else if (so) ready = so->connected;
        if (ready) M32(set + 4 + 4 * out++) = s;
    }
    M32(set) = out;
}
/* Waits for readiness up to the timeval (forever when it is NULL); the sets come back holding only ready sockets. */
static void ws_select(CPU* c) {
    uint32_t rd = ARG(1), wr = ARG(2), tv = ARG(4), saved[2][65];
    double deadline = tv ? port_now_ms() + M32(tv) * 1000.0 + M32(tv + 4) / 1000.0 : -1;
    if (rd) memcpy(saved[0], GPTR(rd), 4 * (1 + (M32(rd) < 64 ? M32(rd) : 64)));
    if (wr) memcpy(saved[1], GPTR(wr), 4 * (1 + (M32(wr) < 64 ? M32(wr) : 64)));
    for (;;) {
        fdset_filter(rd, 1);
        fdset_filter(wr, 0);
        uint32_t n = (rd ? M32(rd) : 0) + (wr ? M32(wr) : 0);
        double now = port_now_ms();
        if (n || (deadline >= 0 && now >= deadline)) {
            if (ARG(3)) M32(ARG(3)) = 0;
            RET(n);
            return;
        }
        if (rd) memcpy(GPTR(rd), saved[0], 4 * (1 + (saved[0][0] < 64 ? saved[0][0] : 64)));
        if (wr) memcpy(GPTR(wr), saved[1], 4 * (1 + (saved[1][0] < 64 ? saved[1][0] : 64)));
        if (deadline < 0) port_idle_ms(16);
        else port_sleep_ms(deadline - now < 16 ? deadline - now : 16);
    }
}
static void ws_fdisset(CPU* c) {
    uint32_t s = ARG(0), set = ARG(1), n = M32(set);
    for (uint32_t k = 0; k < n && k < 64; k++)
        if (M32(set + 4 + 4 * k) == s) { RET(1); return; }
    RET(0);
}
static void ws_recv(CPU* c) {
    Sock* k = sock_get(ARG(0));
    uint32_t buf = ARG(1), len = ARG(2);
    if (!k) { set_last_error(10038); RET(0xFFFFFFFFu); return; }
    if (!k->rx_len) sock_poll(k);
    while (!k->rx_len && !k->closed && !k->nonblocking && k->connected) {   /* a blocking socket waits for data */
        port_idle_ms(16);
        sock_poll(k);
    }
    if (k->rx_len) {
        uint32_t n = k->rx_len < len ? k->rx_len : len;
        memcpy(GPTR(buf), k->rx, n);
        memmove(k->rx, k->rx + n, k->rx_len - n);
        k->rx_len -= n;
        static int logged;
        if (logged++ < 20 || getenv("PORT_LOG_RECV")) {
            char hex[3 * 64 + 1] = {0};
            for (uint32_t i = 0; i < n && i < 64; i++) snprintf(hex + 3 * i, 4, "%02x ", M8(buf + i));
            port_log("recv %08x: %u bytes %s", ARG(0), n, hex);
        } else if (n >= 1000) {
            /* Large reads mark the map arriving; drive.mjs waits for them. */
            port_log("recv %08x: %u bytes", ARG(0), n);
        }
        RET(n);
        return;
    }
    if (k->closed) { RET(0); return; }
    if (!k->connected) { set_last_error(10057); RET(0xFFFFFFFFu); return; }   /* WSAENOTCONN */
    set_last_error(10035);
    RET(0xFFFFFFFFu);
}
static void ws_send(CPU* c) {
    Sock* k = sock_get(ARG(0));
#ifdef __EMSCRIPTEN__
    if (k && k->connected) {
        double t0 = emscripten_get_now();
        int n = js_net_send(k->remote, (const uint8_t*)GPTR(ARG(1)), (int)ARG(2));
        port_prof_net += emscripten_get_now() - t0;
        static int logged;
        if (logged++ >= 20) port_log("send %08x: %u bytes", ARG(0), ARG(2));
        else {
            char hex[3 * 160 + 1] = {0};
            for (uint32_t i = 0; i < ARG(2) && i < 160; i++) snprintf(hex + 3 * i, 4, "%02x ", M8(ARG(1) + i));
            port_log("send %08x: %u bytes -> %d %s", ARG(0), ARG(2), n, hex);
        }
        if (n >= 0) { RET(n); return; }
    }
#endif
    (void)k;
    set_last_error(10057);
    RET(0xFFFFFFFFu);
}
static void ws_closesocket(CPU* c) {
    Sock* k = sock_get(ARG(0));
    if (k) {
#ifdef __EMSCRIPTEN__
        if (k->connected) js_net_close(k->remote);
#endif
        port_log("closesocket %08x", ARG(0));
        free(k->rx);
        k->used = 0;
        RET(0);
        return;
    }
    set_last_error(10038);
    RET(0xFFFFFFFFu);
}
/* FIONBIO switches blocking, FIONREAD counts what recv would return at once, SIOCATMARK: no urgent data exists. */
static void ws_ioctlsocket(CPU* c) {
    Sock* k = sock_get(ARG(0));
    uint32_t arg = ARG(2);
    if (!k) { set_last_error(10038); RET(0xFFFFFFFFu); return; }
    if (!arg) { set_last_error(10014); RET(0xFFFFFFFFu); return; }
    switch (ARG(1)) {
    case 0x8004667Eu: k->nonblocking = M32(arg) != 0; break;
    case 0x4004667Fu: sock_poll(k); M32(arg) = k->rx_len; break;
    case 0x40047307u: M32(arg) = 1; break;
    default: set_last_error(10022); RET(0xFFFFFFFFu); return;
    }
    RET(0);
}
/* Options are recorded per socket; the relay has no knobs for them to turn. */
static void ws_setsockopt(CPU* c) {
    Sock* k = sock_get(ARG(0));
    if (!k) { set_last_error(10038); RET(0xFFFFFFFFu); return; }
    if (!ARG(3) || (int32_t)ARG(4) < 1) { set_last_error(10014); RET(0xFFFFFFFFu); return; }
    uint32_t value = (int32_t)ARG(4) >= 4 ? M32(ARG(3)) : M8(ARG(3));
    int slot = 0;
    while (slot < k->nopts && (k->opts[slot].level != ARG(1) || k->opts[slot].name != ARG(2))) slot++;
    if (slot == 8) { set_last_error(10055); RET(0xFFFFFFFFu); return; }   /* WSAENOBUFS */
    if (slot == k->nopts) k->nopts++;
    k->opts[slot].level = ARG(1);
    k->opts[slot].name = ARG(2);
    k->opts[slot].value = value;
    RET(0);
}
static void ws_WSACleanup(CPU* c) {
    if (!wsa_started) { set_last_error(10093); RET(0xFFFFFFFFu); return; }
    if (!--wsa_started)
        for (int k = 0; k < MAX_SOCK; k++)
            if (socks[k].used) {
#ifdef __EMSCRIPTEN__
                if (socks[k].connected) js_net_close(socks[k].remote);
#endif
                free(socks[k].rx);
                socks[k].used = 0;
            }
    RET(0);
}
static void ws_WSAGetLastError(CPU* c) { RET(get_last_error()); }

static void n_RtlGetVersion(CPU* c) {
    uint32_t p = ARG(0);
    M32(p + 4) = 6; M32(p + 8) = 1; M32(p + 12) = 7601; M32(p + 16) = 2;
    memset(GPTR(p + 20), 0, 256);
    RET(0);
}

/* ---- ewsf.ews: the loading splash ----
   The DLL's only content is a Delphi form (RCDATA TNOSSPLASHFORM_F): a borderless window holding one TImage whose
   picture is a JPEG. Show posts that JPEG to the page, which centres it over the screen until Free. */

#ifdef __EMSCRIPTEN__
EM_JS(void, js_splash, (const uint8_t* data, int size), {
    if (typeof postMessage !== 'function') return;
    const bytes = size ? HEAPU8.slice(data, data + size) : null;
    postMessage({ type: 'splash', bytes }, bytes ? [bytes.buffer] : []);
});
#else
static void js_splash(const uint8_t* data, int size) { (void)data; port_log("splash %s", size ? "shown" : "freed"); }
#endif

static uint32_t le32(const uint8_t* p) { return p[0] | p[1] << 8 | p[2] << 16 | (uint32_t)p[3] << 24; }
static uint32_t le16(const uint8_t* p) { return p[0] | p[1] << 8; }

/* Offset of the data of resource type/name in a PE image, or 0. Names compare case-insensitively, as Windows does. */
static uint32_t pe_resource(const uint8_t* pe, uint32_t n, uint32_t type, const char* name, uint32_t* size) {
    if (n < 0x40 || le16(pe) != 0x5a4d) return 0;
    uint32_t nt = le32(pe + 0x3c);
    if (nt + 0xf8 > n || le32(pe + nt) != 0x4550) return 0;
    uint32_t sections = le16(pe + nt + 6), opt = nt + 24, sect = opt + le16(pe + nt + 20);
    uint32_t rva = le32(pe + opt + 112), raw = 0;
    for (uint32_t k = 0; k < sections && sect + 40 * k + 40 <= n; k++) {
        const uint8_t* s = pe + sect + 40 * k;
        if (rva >= le32(s + 12) && rva < le32(s + 12) + le32(s + 8)) raw = le32(s + 20) + rva - le32(s + 12);
    }
    if (!raw || raw >= n) return 0;
    uint32_t dir = 0, want_id = type;
    const char* want_name = 0;
    for (int level = 0; level < 3; level++) {
        uint32_t d = raw + dir, found = 0xFFFFFFFFu;
        if (d + 16 > n) return 0;
        uint32_t count = le16(pe + d + 12) + le16(pe + d + 14);
        for (uint32_t k = 0; k < count && d + 16 + 8 * k + 8 <= n; k++) {
            const uint8_t* e = pe + d + 16 + 8 * k;
            uint32_t id = le32(e);
            int match = level == 2;
            if (!match && want_name && (id & 0x80000000u)) {
                uint32_t s = raw + (id & 0x7fffffffu), len = s + 2 <= n ? le16(pe + s) : 0;
                match = len == strlen(want_name) && s + 2 + 2 * len <= n;
                for (uint32_t i = 0; match && i < len; i++)
                    match = toupper(pe[s + 2 + 2 * i]) == toupper((unsigned char)want_name[i]) && !pe[s + 3 + 2 * i];
            } else if (!match && !want_name)
                match = !(id & 0x80000000u) && id == want_id;
            if (match) { found = le32(e + 4); break; }
        }
        if (found == 0xFFFFFFFFu) return 0;
        if (level < 2) {
            if (!(found & 0x80000000u)) return 0;
            dir = found & 0x7fffffffu;
            want_name = name;
            continue;
        }
        if (raw + found + 8 > n) return 0;
        uint32_t data_rva = le32(pe + raw + found);
        *size = le32(pe + raw + found + 4);
        uint32_t off = raw + data_rva - rva;
        return off + *size <= n ? off : 0;
    }
    return 0;
}

/* In a binary DFM, Picture.Data is a vaBinary (0x0A) block: length, the TGraphic class as a short string, then
   for TJPEGImage the JPEG's own length and bytes. */
static const uint8_t* dfm_jpeg(const uint8_t* dfm, uint32_t n, uint32_t* size) {
    static const char key[] = "\x0cPicture.Data\x0a";
    for (uint32_t i = 0; i + sizeof key - 1 + 4 + 12 + 4 <= n; i++) {
        if (memcmp(dfm + i, key, sizeof key - 1)) continue;
        const uint8_t* p = dfm + i + sizeof key - 1 + 4;
        if (p[0] != 10 || memcmp(p + 1, "TJPEGImage", 10)) return 0;
        *size = le32(p + 11);
        return p + 15 + *size <= dfm + n ? p + 15 : 0;
    }
    return 0;
}

static void ewsf_ShowNostaleSplash(CPU* c) {
    char path[600];
    port_host_path("EWSF.EWS", path, sizeof path);
    FILE* f = fopen(path, "rb");
    if (!f) { port_log("ShowNostaleSplash: cannot open %s", path); RET(0); return; }
    fseek(f, 0, SEEK_END);
    long n = ftell(f);
    fseek(f, 0, SEEK_SET);
    uint8_t* pe = malloc((size_t)n);
    size_t got = fread(pe, 1, (size_t)n, f);
    fclose(f);
    uint32_t res_size = 0, jpeg_size = 0;
    uint32_t off = pe_resource(pe, (uint32_t)got, 10, "TNOSSPLASHFORM_F", &res_size);
    const uint8_t* jpeg = off ? dfm_jpeg(pe + off, res_size, &jpeg_size) : 0;
    if (jpeg) js_splash(jpeg, (int)jpeg_size);
    else port_log("ShowNostaleSplash: no splash picture in %s", path);
    free(pe);
    RET(0);
}
static void ewsf_FreeNostaleSplash(CPU* c) { js_splash(0, 0); RET(0); }

#define K(n, a, f) {"kernel32.dll", #n, a, f}
/* These compatibility exports are cdecl: they end in a plain ret. */
#define S(n) {"steam_wrapper.dll", #n, CDECL_ARGS, r_zero}

static const Hle misc[] = {
    {"ntdll.dll", "RtlGetVersion", 1, n_RtlGetVersion},
    K(CompareStringA, 6, k_CompareStringA),
    K(FormatMessageA, 7, k_FormatMessageA),
    K(SetThreadLocale, 1, k_SetThreadLocale),
    {"version.dll", "GetFileVersionInfoSizeW", 2, v_GetFileVersionInfoSizeW},
    {"version.dll", "GetFileVersionInfoSizeA", 2, v_GetFileVersionInfoSizeA},
    {"version.dll", "GetFileVersionInfoW", 4, v_GetFileVersionInfoW},
    {"version.dll", "GetFileVersionInfoA", 4, v_GetFileVersionInfoA},
    {"version.dll", "VerQueryValueA", 4, v_VerQueryValueA},
    K(CreateFileMappingA, 6, k_CreateFileMappingA),
    K(MapViewOfFile, 5, k_MapViewOfFile),
    K(UnmapViewOfFile, 1, k_UnmapViewOfFile),
    {"user32.dll", "InflateRect", 3, u_InflateRect},
    {"user32.dll", "OffsetRect", 3, u_OffsetRect},
    {"user32.dll", "SetRect", 5, u_SetRect},
    {"user32.dll", "CopyRect", 2, u_CopyRect},
    {"user32.dll", "PtInRect", 3, u_PtInRect},
    {"user32.dll", "EnumDisplaySettingsA", 3, u_EnumDisplaySettingsA},
    {"user32.dll", "ChangeDisplaySettingsA", 2, u_ChangeDisplaySettingsA},
    {"user32.dll", "EnumDisplayMonitors", 4, u_EnumDisplayMonitors},
    {"user32.dll", "MonitorFromWindow", 2, u_MonitorFrom},
    {"user32.dll", "MonitorFromPoint", 3, u_MonitorFrom},
    {"user32.dll", "MonitorFromRect", 2, u_MonitorFrom},
    {"user32.dll", "GetMonitorInfoA", 2, u_GetMonitorInfoA},
    {"gdi32.dll", "GetCurrentPositionEx", 2, g_GetCurrentPositionEx},
    {"gdi32.dll", "CreatePenIndirect", 1, g_NewHandle},
    {"gdi32.dll", "CreateHalftonePalette", 1, g_NewHandle},
    {"winmm.dll", "timeGetDevCaps", 2, w_timeGetDevCaps},
    {"winmm.dll", "timeBeginPeriod", 1, r_zero},
    {"winmm.dll", "timeEndPeriod", 1, r_zero},
    {"ewsf.ews", "ShowNostaleSplash", 0, ewsf_ShowNostaleSplash},
    {"ewsf.ews", "FreeNostaleSplash", 0, ewsf_FreeNostaleSplash},
    {"noscore_gf.dll", "Steam_Init", CDECL_ARGS, s_one},
    {"noscore_gf.dll", "Steam_IsLoggedIn", CDECL_ARGS, s_one},
    {"noscore_gf.dll", "Steam_IsOverlayEnabled", CDECL_ARGS, r_zero},
    {"noscore_gf.dll", "Steam_GetAuthSessionTicket", CDECL_ARGS, s_GetAuthSessionTicket},
    {"noscore_gf.dll", "Steam_GetPersonaName", CDECL_ARGS, s_GetPersonaName},
    {"noscore_gf.dll", "Steam_GetSteamLanguage", CDECL_ARGS, s_GetSteamLanguage},
    {"noscore_gf.dll", "Steam_GetConnectedBetaBranch", CDECL_ARGS, s_GetConnectedBetaBranch},
    S(Steam_Shutdown),
    {"noscore_gf.dll", "Steam_SetOverlayActivateCallback", CDECL_ARGS, r_zero},
    {"wsock32.dll", "WSAStartup", 2, ws_WSAStartup},
    {"wsock32.dll", "WSACleanup", 0, ws_WSACleanup},
    {"wsock32.dll", "WSAGetLastError", 0, ws_WSAGetLastError},
    {"wsock32.dll", "inet_addr", 1, ws_inet_addr},
    {"wsock32.dll", "htons", 1, ws_htons},
    {"wsock32.dll", "ntohs", 1, ws_htons},
    {"wsock32.dll", "socket", 3, ws_socket},
    {"wsock32.dll", "setsockopt", 5, ws_setsockopt},
    {"wsock32.dll", "ioctlsocket", 3, ws_ioctlsocket},
    {"wsock32.dll", "connect", 3, ws_connect},
    {"wsock32.dll", "select", 5, ws_select},
    {"wsock32.dll", "__WSAFDIsSet", 2, ws_fdisset},
    {"wsock32.dll", "send", 4, ws_send},
    {"wsock32.dll", "recv", 4, ws_recv},
    {"wsock32.dll", "closesocket", 1, ws_closesocket},
};

void hle_misc_register(void) {
    const char* screen = getenv("PORT_SCREEN");
    uint32_t w, h;
    if (screen && sscanf(screen, "%ux%u", &w, &h) == 2 && mode_listed(w, h)) {
        default_w = port_screen_w = w;
        default_h = port_screen_h = h;
    }
    hle_register(misc, sizeof misc / sizeof misc[0]);
}
