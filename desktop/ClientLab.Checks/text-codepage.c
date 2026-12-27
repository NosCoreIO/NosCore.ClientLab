/* Text the client hands to Windows and gets back: letter case, comparison, the clipboard and message boxes.
   emcc text-codepage.c ../../recomp/port/hle_kernel32.c ../../recomp/port/hle_misc.c ../../recomp/port/hle_menu.c
        ../../recomp/port/hle_user32.c -I../../recomp/port -I../../recomp/runtime -O1
        -sERROR_ON_UNDEFINED_SYMBOLS=0 -o text-codepage.js && node text-codepage.js */
#include "port.h"
#include <stdlib.h>
#include <emscripten.h>

void hle_kernel32_register(void);
void hle_misc_register(void);
void hle_menu_register(void);
void hle_user32_register(void);
size_t hle_json_str(char* out, size_t cap, const char* s);

static const Hle* tables[8];
static int sizes[8], table_count, failures, freed;
void hle_register(const Hle* table, int count) { tables[table_count] = table; sizes[table_count++] = count; }
uint32_t guest_alloc(uint32_t size, uint32_t align) { (void)align; return (uint32_t)(uintptr_t)calloc(1, size ? size : 1); }
void guest_free(uint32_t p) { freed++; free(GPTR(p)); }
void port_log(const char* fmt, ...) { (void)fmt; }
void set_last_error(uint32_t e) { (void)e; }
double port_now_ms(void) { return 0; }

char port_guest_path[260];
uint32_t port_guest_cmdline_addr, port_frames;
int port_trace_budget;
double port_prof_net;

static CPU cpu;
static uint32_t stack[16];
static uint32_t call(const char* name, int n, ...) {
    va_list ap;
    va_start(ap, n);
    for (int k = 0; k < n; k++) stack[1 + k] = va_arg(ap, uint32_t);
    va_end(ap);
    cpu.esp = (uint32_t)(uintptr_t)stack;
    cpu.eax = 0;
    for (int t = 0; t < table_count; t++)
        for (int k = 0; k < sizes[t]; k++)
            if (!strcmp(tables[t][k].name, name)) { tables[t][k].fn(&cpu); return cpu.eax; }
    return 0;
}
#define P(p) ((uint32_t)(uintptr_t)(p))
static void expect(int ok, const char* what) { printf("%s: %s\n", ok ? "PASS" : "FAIL", what); failures += !ok; }

int main(void) {
    EM_ASM({ globalThis.self = globalThis; });
    hle_kernel32_register();
    hle_misc_register();
    hle_menu_register();
    hle_user32_register();

    uint16_t name[] = {'S', 'w', 0xc9, 0x160, 0}, low[8] = {0};
    uint32_t n = call("LCMapStringW", 6, 0x409, 0x1000100, P(name), 4, 0, 0);
    expect(n == 4, "LCMapStringW counts the characters it needs");
    call("LCMapStringW", 6, 0x409, 0x1000100, P(name), 4, P(low), 8);
    expect(low[0] == 's' && low[1] == 'w' && low[2] == 0xe9 && low[3] == 0x161, "LCMapStringW lowers a name");
    call("CharLowerBuffW", 2, P(name), 4);
    expect(!memcmp(name, low, 8), "CharLowerBuffW lowers a name");

    char word[] = "\xc9T\xc9 \x8a\x9f?";
    call("CharLowerBuffA", 2, P(word), 7);
    expect(!strcmp(word, "\xe9t\xe9 \x9a\xff?"), "CharLowerBuffA lowers accented letters");
    call("CharUpperBuffA", 2, P(word), 7);
    expect(!strcmp(word, "\xc9T\xc9 \x8a\x9f?"), "CharUpperBuffA raises them again");
    char odd[] = "\xb5\xdf";
    call("CharUpperA", 1, P(odd));
    expect(!strcmp(odd, "\xb5\xdf"), "CharUpperA keeps a letter without a capital in the code page");

    expect(call("CompareStringA", 6, 0x409, 1, P("\xc9t\xe9"), -1, P("\xe9T\xc9"), -1) == 2, "CompareStringA ignores the case of accented letters");
    expect(call("CompareStringA", 6, 0x409, 0, P("apple"), -1, P("Banana"), -1) == 1, "CompareStringA sorts by letter before case");
    expect(call("CompareStringA", 6, 0x409, 0, P("a"), -1, P("A"), -1) == 1, "CompareStringA puts a small letter before its capital");

    uint32_t text = call("GlobalAlloc", 2, 2, 8);
    strcpy(GSTR(text), "\x80 \x93x\x94");
    call("OpenClipboard", 1, 0);
    call("EmptyClipboard", 0);
    call("SetClipboardData", 2, 1, text);
    uint32_t wide = call("GetClipboardData", 1, 13);
    expect(wide && M16(wide) == 0x20ac && M16(wide + 4) == 0x201c, "copied text keeps the euro sign and the quotes");
    call("EmptyClipboard", 0);
    uint32_t back = call("GlobalAlloc", 2, 2, 8);
    M16(back) = 0x20ac; M16(back + 2) = 0x161; M16(back + 4) = 0;
    call("SetClipboardData", 2, 13, back);
    uint32_t ansi = call("GetClipboardData", 1, 1);
    expect(ansi && !strcmp(GSTR(ansi), "\x80\x9a"), "pasted text keeps them too");

    char json[64];
    hle_json_str(json, sizeof json, "\x80\xe9");
    expect(!strcmp(json, "\"\\u20ac\\u00e9\""), "a message box shows the euro sign");

    uint32_t view = call("MapViewOfFile", 5, 0x80000000u, 4, 0, 0, 4096);
    freed = 0;
    call("UnmapViewOfFile", 1, view);
    expect(freed == 1, "UnmapViewOfFile gives the memory back");
    return failures != 0;
}
