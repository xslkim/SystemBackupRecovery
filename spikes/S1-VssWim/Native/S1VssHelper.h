#pragma once

#include <windows.h>

#ifdef S1VSSHELPER_EXPORTS
#define S1VSS_API __declspec(dllexport)
#else
#define S1VSS_API __declspec(dllimport)
#endif

extern "C" {

struct S1VssSnapshotResult
{
    HRESULT HResult;
    int FailedStage;
    GUID SnapshotSetId;
    GUID SnapshotId;
    UINT TotalWriters;
    UINT FailedWriters;
    wchar_t DeviceObject[512];
    wchar_t StageName[64];
    wchar_t FirstFailedWriter[128];
    HRESULT FirstWriterFailureHr;
};

struct S1VssCompleteResult
{
    HRESULT BackupCompleteHr;
    HRESULT GatherStatusHr;
    HRESULT DeleteSnapshotHr;
    LONG DeletedCount;
    UINT TotalWriters;
    UINT FailedWriters;
    wchar_t FirstFailedWriter[128];
    HRESULT FirstWriterFailureHr;
};

S1VSS_API HRESULT __stdcall S1VssCreateCopySnapshot(
    const wchar_t* volumeRoot,
    void** outSession,
    S1VssSnapshotResult* outResult);

S1VSS_API HRESULT __stdcall S1VssCompleteAndRelease(
    void* session,
    BOOL callBackupComplete,
    BOOL deleteSnapshotExplicitly,
    S1VssCompleteResult* outResult);

S1VSS_API HRESULT __stdcall S1VssCountVolumeSnapshots(
    const wchar_t* volumeRoot,
    UINT* outCount);

}
