#pragma once

#include <windows.h>

#ifdef SYSBACKVSSNATIVE_EXPORTS
#define SYSBACK_VSS_API __declspec(dllexport)
#else
#define SYSBACK_VSS_API __declspec(dllimport)
#endif

extern "C"
{
    typedef struct SysBackVssSessionOpaque* SysBackVssSessionHandle;

    enum SysBackVssStage : int
    {
        SysBackVssStage_None = 0,
        SysBackVssStage_CreateComponents = 1,
        SysBackVssStage_InitializeForBackup = 2,
        SysBackVssStage_SetContext = 3,
        SysBackVssStage_SetBackupState = 4,
        SysBackVssStage_GatherWriterMetadata = 5,
        SysBackVssStage_StartSnapshotSet = 6,
        SysBackVssStage_AddToSnapshotSet = 7,
        SysBackVssStage_PrepareForBackup = 8,
        SysBackVssStage_CheckWritersAfterPrepare = 9,
        SysBackVssStage_DoSnapshotSet = 10,
        SysBackVssStage_CheckWritersAfterDoSnapshot = 11,
        SysBackVssStage_GetSnapshotProperties = 12,
        SysBackVssStage_BackupComplete = 13,
        SysBackVssStage_CheckWritersAfterComplete = 14,
        SysBackVssStage_DeleteSnapshots = 15
    };

    struct SysBackVssSnapshotInfo
    {
        int FailedStage;
        GUID SnapshotSetId;
        GUID SnapshotId;
        wchar_t DeviceObject[512];
    };

    struct SysBackVssWriterEntry
    {
        int StateCode;
        HRESULT FailureHResult;
        wchar_t WriterName[128];
        wchar_t StateName[64];
    };

    struct SysBackVssCloseInfo
    {
        HRESULT AbortHResult;
        HRESULT DeleteHResult;
        LONG DeletedCount;
    };

    SYSBACK_VSS_API unsigned long __stdcall SysBackVssNativeAbiVersion(void) noexcept;

    SYSBACK_VSS_API HRESULT __stdcall SysBackVssAllocateSession(
        SysBackVssSessionHandle* outHandle) noexcept;

    SYSBACK_VSS_API HRESULT __stdcall SysBackVssExecuteCreateCopySnapshot(
        SysBackVssSessionHandle handle,
        const wchar_t* volumePath,
        unsigned int stageTimeoutMs,
        SysBackVssSnapshotInfo* outInfo) noexcept;

    SYSBACK_VSS_API HRESULT __stdcall SysBackVssExecuteCompleteBackup(
        SysBackVssSessionHandle handle,
        unsigned int stageTimeoutMs,
        int* outFailedStage) noexcept;

    SYSBACK_VSS_API HRESULT __stdcall SysBackVssGetWriterCount(
        SysBackVssSessionHandle handle,
        unsigned int* outCount) noexcept;

    SYSBACK_VSS_API HRESULT __stdcall SysBackVssGetWriterEntry(
        SysBackVssSessionHandle handle,
        unsigned int index,
        SysBackVssWriterEntry* outEntry) noexcept;

    SYSBACK_VSS_API void __stdcall SysBackVssRequestCancel(
        SysBackVssSessionHandle handle) noexcept;

    SYSBACK_VSS_API HRESULT __stdcall SysBackVssCloseSession(
        SysBackVssSessionHandle handle,
        int completedSuccessfully,
        SysBackVssCloseInfo* outCloseInfo) noexcept;

    SYSBACK_VSS_API HRESULT __stdcall SysBackVssCountVolumeSnapshots(
        const wchar_t* volumePath,
        unsigned int* outCount) noexcept;
}
