#include "SysBackVssNative.h"

#include <windows.h>

extern "C" unsigned long __stdcall SysBackVssNativeAbiVersion(void) noexcept
{
    return 1;
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID reserved)
{
    (void)module;
    (void)reason;
    (void)reserved;
    return TRUE;
}
