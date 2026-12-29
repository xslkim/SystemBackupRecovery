#include "SysBackVssNative.h"

#include <vss.h>
#include <vswriter.h>
#include <vsbackup.h>
#include <wrl/client.h>

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstring>
#include <cwchar>
#include <functional>
#include <mutex>
#include <new>
#include <string>
#include <thread>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace
{

void CopyWideSafe(wchar_t* dest, size_t destChars, const wchar_t* src) noexcept
{
    if (dest == nullptr || destChars == 0)
    {
        return;
    }

    if (src == nullptr)
    {
        dest[0] = L'\0';
        return;
    }

    wcsncpy_s(dest, destChars, src, _TRUNCATE);
}

const wchar_t* MapWriterStateName(VSS_WRITER_STATE state) noexcept
{
    switch (state)
    {
    case VSS_WS_STABLE:
        return L"Stable";
    case VSS_WS_WAITING_FOR_FREEZE:
        return L"WaitingForFreeze";
    case VSS_WS_WAITING_FOR_THAW:
        return L"WaitingForThaw";
    case VSS_WS_WAITING_FOR_POST_SNAPSHOT:
        return L"WaitingForPostSnapshot";
    case VSS_WS_WAITING_FOR_BACKUP_COMPLETE:
        return L"WaitingForBackupComplete";
    case VSS_WS_FAILED_AT_IDENTIFY:
        return L"FailedAtIdentify";
    case VSS_WS_FAILED_AT_PREPARE_BACKUP:
        return L"FailedAtPrepareBackup";
    case VSS_WS_FAILED_AT_PREPARE_SNAPSHOT:
        return L"FailedAtPrepareSnapshot";
    case VSS_WS_FAILED_AT_FREEZE:
        return L"FailedAtFreeze";
    case VSS_WS_FAILED_AT_THAW:
        return L"FailedAtThaw";
    case VSS_WS_FAILED_AT_POST_SNAPSHOT:
        return L"FailedAtPostSnapshot";
    case VSS_WS_FAILED_AT_BACKUP_COMPLETE:
        return L"FailedAtBackupComplete";
    case VSS_WS_FAILED_AT_PRE_RESTORE:
        return L"FailedAtPreRestore";
    case VSS_WS_FAILED_AT_POST_RESTORE:
        return L"FailedAtPostRestore";
    case VSS_WS_FAILED_AT_BACKUPSHUTDOWN:
        return L"FailedAtBackupShutdown";
    default:
        return L"Unknown";
    }
}

bool IsWriterStateFailed(VSS_WRITER_STATE state, bool requireCompletionState) noexcept
{
    switch (state)
    {
    case VSS_WS_FAILED_AT_IDENTIFY:
    case VSS_WS_FAILED_AT_PREPARE_BACKUP:
    case VSS_WS_FAILED_AT_PREPARE_SNAPSHOT:
    case VSS_WS_FAILED_AT_FREEZE:
    case VSS_WS_FAILED_AT_THAW:
    case VSS_WS_FAILED_AT_POST_SNAPSHOT:
    case VSS_WS_FAILED_AT_BACKUP_COMPLETE:
    case VSS_WS_FAILED_AT_PRE_RESTORE:
    case VSS_WS_FAILED_AT_POST_RESTORE:
    case VSS_WS_FAILED_AT_BACKUPSHUTDOWN:
        return true;
    default:
        break;
    }

    if (requireCompletionState)
    {
        return state != VSS_WS_STABLE && state != VSS_WS_WAITING_FOR_BACKUP_COMPLETE;
    }

    return false;
}

struct CachedWriterEntry
{
    int StateCode = 0;
    HRESULT FailureHr = S_OK;
    std::wstring Name;
    std::wstring StateName;
};

} // namespace

struct SysBackVssSessionOpaque
{
    SysBackVssSessionOpaque()
        : Worker(&SysBackVssSessionOpaque::ThreadMain, this)
    {
        std::unique_lock<std::mutex> lock(Mutex);
        Cv.wait(lock, [this]() { return WorkerReady; });
    }

    ~SysBackVssSessionOpaque()
    {
        {
            std::lock_guard<std::mutex> lock(Mutex);
            StopWorker = true;
        }
        Cv.notify_all();
        if (Worker.joinable())
        {
            Worker.join();
        }
    }

    SysBackVssSessionOpaque(const SysBackVssSessionOpaque&) = delete;
    SysBackVssSessionOpaque& operator=(const SysBackVssSessionOpaque&) = delete;

    HRESULT InvokeOnMta(const std::function<HRESULT()>& fn)
    {
        HRESULT hr = E_UNEXPECTED;
        {
            std::unique_lock<std::mutex> lock(Mutex);
            Task = [&]()
            {
                try
                {
                    hr = fn();
                }
                catch (const std::bad_alloc&)
                {
                    hr = E_OUTOFMEMORY;
                }
                catch (...)
                {
                    hr = E_UNEXPECTED;
                }
            };
            TaskDone = false;
            HasTask = true;
        }
        Cv.notify_all();

        std::unique_lock<std::mutex> lock(Mutex);
        Cv.wait(lock, [this]() { return TaskDone; });
        return hr;
    }

    HRESULT WaitAsyncCancellable(IVssAsync* asyncOp, unsigned int timeoutMs) noexcept
    {
        if (asyncOp == nullptr)
        {
            return E_POINTER;
        }

        const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(timeoutMs);
        constexpr DWORD sliceMs = 50;

        while (true)
        {
            if (CancelRequested.load(std::memory_order_acquire))
            {
                asyncOp->Cancel();
                return HRESULT_FROM_WIN32(ERROR_CANCELLED);
            }

            const auto now = std::chrono::steady_clock::now();
            if (now >= deadline)
            {
                asyncOp->Cancel();
                return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
            }

            const auto remainingMs = std::chrono::duration_cast<std::chrono::milliseconds>(deadline - now).count();
            const DWORD waitNow = remainingMs < sliceMs
                ? static_cast<DWORD>(remainingMs > 0 ? remainingMs : 1)
                : sliceMs;

            HRESULT waitHr = asyncOp->Wait(waitNow);
            if (FAILED(waitHr))
            {
                return waitHr;
            }

            HRESULT statusHr = S_OK;
            HRESULT queryHr = asyncOp->QueryStatus(&statusHr, nullptr);
            if (FAILED(queryHr))
            {
                return queryHr;
            }

            if (statusHr == VSS_S_ASYNC_PENDING)
            {
                continue;
            }

            if (statusHr == VSS_S_ASYNC_CANCELLED || CancelRequested.load(std::memory_order_acquire))
            {
                return HRESULT_FROM_WIN32(ERROR_CANCELLED);
            }

            if (statusHr == VSS_S_ASYNC_FINISHED)
            {
                return S_OK;
            }

            return FAILED(statusHr) ? statusHr : E_UNEXPECTED;
        }
    }

    HRESULT RefreshAndValidateWriters(unsigned int timeoutMs, bool requireCompletionState)
    {
        if (Backup == nullptr)
        {
            return E_UNEXPECTED;
        }

        ComPtr<IVssAsync> gatherAsync;
        HRESULT hr = Backup->GatherWriterStatus(&gatherAsync);
        if (FAILED(hr))
        {
            return hr;
        }

        hr = WaitAsyncCancellable(gatherAsync.Get(), timeoutMs);
        if (FAILED(hr))
        {
            return hr;
        }

        UINT count = 0;
        hr = Backup->GetWriterStatusCount(&count);
        if (FAILED(hr))
        {
            Backup->FreeWriterStatus();
            return hr;
        }

        std::vector<CachedWriterEntry> snapshotWriters;
        snapshotWriters.reserve(count);
        HRESULT firstFailureHr = S_OK;

        for (UINT i = 0; i < count; ++i)
        {
            VSS_ID instanceId{};
            VSS_ID writerId{};
            BSTR bstrName = nullptr;
            VSS_WRITER_STATE state = VSS_WS_UNKNOWN;
            HRESULT writerFailure = S_OK;

            HRESULT itemHr = Backup->GetWriterStatus(
                i,
                &instanceId,
                &writerId,
                &bstrName,
                &state,
                &writerFailure);
            if (FAILED(itemHr))
            {
                Backup->FreeWriterStatus();
                return itemHr;
            }

            CachedWriterEntry entry;
            entry.StateCode = static_cast<int>(state);
            entry.FailureHr = writerFailure;
            entry.Name = bstrName != nullptr ? bstrName : L"<unnamed>";
            entry.StateName = MapWriterStateName(state);

            if (bstrName != nullptr)
            {
                SysFreeString(bstrName);
            }

            if (FAILED(writerFailure) || IsWriterStateFailed(state, requireCompletionState))
            {
                if (SUCCEEDED(firstFailureHr))
                {
                    firstFailureHr = FAILED(writerFailure) ? writerFailure : VSS_E_WRITERERROR_NONRETRYABLE;
                }
            }

            snapshotWriters.push_back(std::move(entry));
        }

        Backup->FreeWriterStatus();

        {
            std::lock_guard<std::mutex> writerLock(WriterMutex);
            CachedWriters = std::move(snapshotWriters);
        }

        return firstFailureHr;
    }

    ComPtr<IVssBackupComponents> Backup;
    GUID SnapshotSetId{};
    GUID SnapshotId{};
    bool BackupPrepared = false;
    bool SnapshotCreated = false;
    std::atomic<bool> CancelRequested{ false };

    std::mutex WriterMutex;
    std::vector<CachedWriterEntry> CachedWriters;

private:
    void ThreadMain() noexcept
    {
        const HRESULT coHr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        const bool shouldUninit = SUCCEEDED(coHr);

        const HRESULT secHr = CoInitializeSecurity(
            nullptr,
            -1,
            nullptr,
            nullptr,
            RPC_C_AUTHN_LEVEL_PKT_PRIVACY,
            RPC_C_IMP_LEVEL_IDENTIFY,
            nullptr,
            EOAC_NONE,
            nullptr);
        (void)secHr;

        {
            std::lock_guard<std::mutex> lock(Mutex);
            WorkerReady = true;
        }
        Cv.notify_all();

        while (true)
        {
            std::function<void()> currentTask;
            {
                std::unique_lock<std::mutex> lock(Mutex);
                Cv.wait(lock, [this]() { return HasTask || StopWorker; });
                if (StopWorker && !HasTask)
                {
                    break;
                }
                currentTask = std::move(Task);
                HasTask = false;
            }

            if (currentTask)
            {
                currentTask();
            }

            {
                std::lock_guard<std::mutex> lock(Mutex);
                TaskDone = true;
            }
            Cv.notify_all();
        }

        Backup.Reset();
        if (shouldUninit)
        {
            CoUninitialize();
        }
    }

    std::mutex Mutex;
    std::condition_variable Cv;
    std::thread Worker;
    bool WorkerReady = false;
    bool HasTask = false;
    bool TaskDone = false;
    bool StopWorker = false;
    std::function<void()> Task;
};

extern "C" unsigned long __stdcall SysBackVssNativeAbiVersion(void) noexcept
{
    return 1;
}

extern "C" HRESULT __stdcall SysBackVssAllocateSession(
    SysBackVssSessionHandle* outHandle) noexcept
{
    if (outHandle == nullptr)
    {
        return E_POINTER;
    }

    *outHandle = nullptr;
    try
    {
        *outHandle = new SysBackVssSessionOpaque();
        return S_OK;
    }
    catch (const std::bad_alloc&)
    {
        return E_OUTOFMEMORY;
    }
    catch (...)
    {
        return E_UNEXPECTED;
    }
}

extern "C" HRESULT __stdcall SysBackVssExecuteCreateCopySnapshot(
    SysBackVssSessionHandle handle,
    const wchar_t* volumePath,
    unsigned int stageTimeoutMs,
    SysBackVssSnapshotInfo* outInfo) noexcept
{
    if (handle == nullptr || volumePath == nullptr || outInfo == nullptr)
    {
        return E_INVALIDARG;
    }

    std::memset(outInfo, 0, sizeof(SysBackVssSnapshotInfo));
    if (volumePath[0] == L'\0')
    {
        return E_INVALIDARG;
    }

    try
    {
        const std::wstring volumeCopy(volumePath);
        return handle->InvokeOnMta([&]() -> HRESULT
        {
            auto failAt = [&](SysBackVssStage stage, HRESULT hr) -> HRESULT
            {
                outInfo->FailedStage = static_cast<int>(stage);
                return hr;
            };

            if (handle->CancelRequested.load(std::memory_order_acquire))
            {
                return failAt(SysBackVssStage_CreateComponents, HRESULT_FROM_WIN32(ERROR_CANCELLED));
            }

            HRESULT hr = CreateVssBackupComponents(&handle->Backup);
            if (FAILED(hr))
            {
                return failAt(SysBackVssStage_CreateComponents, hr);
            }

            hr = handle->Backup->InitializeForBackup(nullptr);
            if (FAILED(hr))
            {
                return failAt(SysBackVssStage_InitializeForBackup, hr);
            }

            hr = handle->Backup->SetContext(VSS_CTX_BACKUP);
            if (FAILED(hr))
            {
                return failAt(SysBackVssStage_SetContext, hr);
            }

            hr = handle->Backup->SetBackupState(false, false, VSS_BT_COPY, false);
            if (FAILED(hr))
            {
                return failAt(SysBackVssStage_SetBackupState, hr);
            }

            ComPtr<IVssAsync> metadataAsync;
            hr = handle->Backup->GatherWriterMetadata(&metadataAsync);
            if (FAILED(hr))
            {
                return failAt(SysBackVssStage_GatherWriterMetadata, hr);
            }

            hr = handle->WaitAsyncCancellable(metadataAsync.Get(), stageTimeoutMs);
            if (FAILED(hr))
            {
                return failAt(SysBackVssStage_GatherWriterMetadata, hr);
            }

            hr = handle->Backup->StartSnapshotSet(&handle->SnapshotSetId);
            if (FAILED(hr))
            {
                return failAt(SysBackVssStage_StartSnapshotSet, hr);
            }
            outInfo->SnapshotSetId = handle->SnapshotSetId;

            wchar_t mutableVolume[MAX_PATH]{};
            CopyWideSafe(mutableVolume, _countof(mutableVolume), volumeCopy.c_str());

            hr = handle->Backup->AddToSnapshotSet(mutableVolume, GUID_NULL, &handle->SnapshotId);
            if (FAILED(hr))
            {
                return failAt(SysBackVssStage_AddToSnapshotSet, hr);
            }
            outInfo->SnapshotId = handle->SnapshotId;

            ComPtr<IVssAsync> prepareAsync;
            hr = handle->Backup->PrepareForBackup(&prepareAsync);
            if (FAILED(hr))
            {
                return failAt(SysBackVssStage_PrepareForBackup, hr);
            }
            handle->BackupPrepared = true;

            hr = handle->WaitAsyncCancellable(prepareAsync.Get(), stageTimeoutMs);
            if (FAILED(hr))
            {
                return failAt(SysBackVssStage_PrepareForBackup, hr);
            }

            hr = handle->RefreshAndValidateWriters(stageTimeoutMs, false);
            if (FAILED(hr))
            {
                return failAt(SysBackVssStage_CheckWritersAfterPrepare, hr);
            }

            ComPtr<IVssAsync> doSnapAsync;
            hr = handle->Backup->DoSnapshotSet(&doSnapAsync);
            if (FAILED(hr))
            {
                return failAt(SysBackVssStage_DoSnapshotSet, hr);
            }

            hr = handle->WaitAsyncCancellable(doSnapAsync.Get(), stageTimeoutMs);
            if (FAILED(hr))
            {
                return failAt(SysBackVssStage_DoSnapshotSet, hr);
            }
            handle->SnapshotCreated = true;

            hr = handle->RefreshAndValidateWriters(stageTimeoutMs, false);
            if (FAILED(hr))
            {
                return failAt(SysBackVssStage_CheckWritersAfterDoSnapshot, hr);
            }

            VSS_SNAPSHOT_PROP props{};
            hr = handle->Backup->GetSnapshotProperties(handle->SnapshotId, &props);
            if (FAILED(hr))
            {
                return failAt(SysBackVssStage_GetSnapshotProperties, hr);
            }

            CopyWideSafe(
                outInfo->DeviceObject,
                _countof(outInfo->DeviceObject),
                props.m_pwszSnapshotDeviceObject);
            VssFreeSnapshotProperties(&props);

            outInfo->FailedStage = static_cast<int>(SysBackVssStage_None);
            return S_OK;
        });
    }
    catch (const std::bad_alloc&)
    {
        return E_OUTOFMEMORY;
    }
    catch (...)
    {
        return E_UNEXPECTED;
    }
}

extern "C" HRESULT __stdcall SysBackVssExecuteCompleteBackup(
    SysBackVssSessionHandle handle,
    unsigned int stageTimeoutMs,
    int* outFailedStage) noexcept
{
    if (handle == nullptr || outFailedStage == nullptr)
    {
        return E_INVALIDARG;
    }

    *outFailedStage = static_cast<int>(SysBackVssStage_None);
    try
    {
        return handle->InvokeOnMta([&]() -> HRESULT
        {
            if (handle->Backup == nullptr || !handle->SnapshotCreated)
            {
                *outFailedStage = static_cast<int>(SysBackVssStage_BackupComplete);
                return E_UNEXPECTED;
            }

            ComPtr<IVssAsync> completeAsync;
            HRESULT hr = handle->Backup->BackupComplete(&completeAsync);
            if (FAILED(hr))
            {
                *outFailedStage = static_cast<int>(SysBackVssStage_BackupComplete);
                return hr;
            }

            hr = handle->WaitAsyncCancellable(completeAsync.Get(), stageTimeoutMs);
            if (FAILED(hr))
            {
                *outFailedStage = static_cast<int>(SysBackVssStage_BackupComplete);
                return hr;
            }

            hr = handle->RefreshAndValidateWriters(stageTimeoutMs, true);
            if (FAILED(hr))
            {
                *outFailedStage = static_cast<int>(SysBackVssStage_CheckWritersAfterComplete);
                return hr;
            }

            return S_OK;
        });
    }
    catch (const std::bad_alloc&)
    {
        return E_OUTOFMEMORY;
    }
    catch (...)
    {
        return E_UNEXPECTED;
    }
}

extern "C" HRESULT __stdcall SysBackVssGetWriterCount(
    SysBackVssSessionHandle handle,
    unsigned int* outCount) noexcept
{
    if (handle == nullptr || outCount == nullptr)
    {
        return E_INVALIDARG;
    }

    try
    {
        std::lock_guard<std::mutex> lock(handle->WriterMutex);
        *outCount = static_cast<unsigned int>(handle->CachedWriters.size());
        return S_OK;
    }
    catch (...)
    {
        return E_UNEXPECTED;
    }
}

extern "C" HRESULT __stdcall SysBackVssGetWriterEntry(
    SysBackVssSessionHandle handle,
    unsigned int index,
    SysBackVssWriterEntry* outEntry) noexcept
{
    if (handle == nullptr || outEntry == nullptr)
    {
        return E_INVALIDARG;
    }

    std::memset(outEntry, 0, sizeof(SysBackVssWriterEntry));
    try
    {
        std::lock_guard<std::mutex> lock(handle->WriterMutex);
        if (index >= handle->CachedWriters.size())
        {
            return E_BOUNDS;
        }

        const CachedWriterEntry& src = handle->CachedWriters[index];
        outEntry->StateCode = src.StateCode;
        outEntry->FailureHResult = src.FailureHr;
        CopyWideSafe(outEntry->WriterName, _countof(outEntry->WriterName), src.Name.c_str());
        CopyWideSafe(outEntry->StateName, _countof(outEntry->StateName), src.StateName.c_str());
        return S_OK;
    }
    catch (...)
    {
        return E_UNEXPECTED;
    }
}

extern "C" void __stdcall SysBackVssRequestCancel(
    SysBackVssSessionHandle handle) noexcept
{
    if (handle != nullptr)
    {
        handle->CancelRequested.store(true, std::memory_order_release);
    }
}

extern "C" HRESULT __stdcall SysBackVssCloseSession(
    SysBackVssSessionHandle handle,
    int completedSuccessfully,
    SysBackVssCloseInfo* outCloseInfo) noexcept
{
    if (handle == nullptr)
    {
        return E_INVALIDARG;
    }

    SysBackVssCloseInfo localInfo{};
    try
    {
        handle->InvokeOnMta([&]() -> HRESULT
        {
            if (handle->Backup != nullptr)
            {
                if (!completedSuccessfully && handle->BackupPrepared)
                {
                    localInfo.AbortHResult = handle->Backup->AbortBackup();
                }

                if (handle->SnapshotCreated)
                {
                    LONG deleted = 0;
                    VSS_ID nonDeleted = GUID_NULL;
                    localInfo.DeleteHResult = handle->Backup->DeleteSnapshots(
                        handle->SnapshotId,
                        VSS_OBJECT_SNAPSHOT,
                        TRUE,
                        &deleted,
                        &nonDeleted);
                    localInfo.DeletedCount = deleted;
                }

                handle->Backup.Reset();
            }
            return S_OK;
        });
    }
    catch (...)
    {
        // Best-effort cleanup before deleting session.
    }

    if (outCloseInfo != nullptr)
    {
        *outCloseInfo = localInfo;
    }

    delete handle;
    return S_OK;
}

extern "C" HRESULT __stdcall SysBackVssCountVolumeSnapshots(
    const wchar_t* volumePath,
    unsigned int* outCount) noexcept
{
    if (volumePath == nullptr || outCount == nullptr)
    {
        return E_INVALIDARG;
    }

    *outCount = 0;
    wchar_t volumeGuidPath[MAX_PATH]{};
    if (!GetVolumeNameForVolumeMountPointW(volumePath, volumeGuidPath, _countof(volumeGuidPath)))
    {
        return HRESULT_FROM_WIN32(GetLastError());
    }

    try
    {
        SysBackVssSessionOpaque querySession;
        return querySession.InvokeOnMta([&]() -> HRESULT
        {
            ComPtr<IVssBackupComponents> backup;
            HRESULT hr = CreateVssBackupComponents(&backup);
            if (FAILED(hr))
            {
                return hr;
            }

            hr = backup->InitializeForBackup(nullptr);
            if (FAILED(hr))
            {
                return hr;
            }

            hr = backup->SetContext(VSS_CTX_ALL);
            if (FAILED(hr))
            {
                return hr;
            }

            ComPtr<IVssEnumObject> enumObj;
            hr = backup->Query(GUID_NULL, VSS_OBJECT_NONE, VSS_OBJECT_SNAPSHOT, &enumObj);
            if (hr == S_FALSE || enumObj == nullptr)
            {
                *outCount = 0;
                return S_OK;
            }
            if (FAILED(hr))
            {
                return hr;
            }

            unsigned int matched = 0;
            while (true)
            {
                VSS_OBJECT_PROP prop{};
                ULONG fetched = 0;
                HRESULT nextHr = enumObj->Next(1, &prop, &fetched);
                if (nextHr == S_FALSE || fetched == 0)
                {
                    break;
                }
                if (FAILED(nextHr))
                {
                    return nextHr;
                }

                if (prop.Type == VSS_OBJECT_SNAPSHOT &&
                    prop.Obj.Snap.m_pwszOriginalVolumeName != nullptr &&
                    _wcsicmp(prop.Obj.Snap.m_pwszOriginalVolumeName, volumeGuidPath) == 0)
                {
                    ++matched;
                }

                VssFreeSnapshotProperties(&prop.Obj.Snap);
            }

            *outCount = matched;
            return S_OK;
        });
    }
    catch (const std::bad_alloc&)
    {
        return E_OUTOFMEMORY;
    }
    catch (...)
    {
        return E_UNEXPECTED;
    }
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID reserved)
{
    (void)module;
    (void)reason;
    (void)reserved;
    return TRUE;
}
