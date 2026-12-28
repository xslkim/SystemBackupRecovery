#pragma once

#ifdef SYSBACKVSSNATIVE_EXPORTS
#define SYSBACK_VSS_API __declspec(dllexport)
#else
#define SYSBACK_VSS_API __declspec(dllimport)
#endif

// T00: minimal compilable C ABI skeleton only. VSS logic is implemented by T20.
extern "C"
{
    SYSBACK_VSS_API unsigned long __stdcall SysBackVssNativeAbiVersion(void) noexcept;
}
