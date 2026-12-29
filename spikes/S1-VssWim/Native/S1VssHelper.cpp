#include "S1VssHelper.h"

#include <vss.h>
#include <vswriter.h>
#include <vsbackup.h>
#include <wrl/client.h>

#include <condition_variable>
#include <cstring>
#include <cwchar>
#include <functional>
#include <mutex>
#include <string>
#include <thread>

using Microsoft::WRL::ComPtr;

namespace
{

void CopyWideTruncated(wchar_t* dest, size_t destChars, const wchar_t* src) noexcept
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

HRESULT WaitVssAsync(IVssAsync* asyncOp) noexcept
{
    if (asyncOp == nullptr)
    {
        return E_POINTER;
    }

    HRESULT hr = asyncOp->Wait(INFINITE);
    if (FAILED(hr))
    {
        return hr;
    }

    HRESULT statusHr = S_OK;
    hr = asyncOp->QueryStatus(&statusHr, nullptr);
    if (FAILED(hr))
    {
        return hr;
    }

    if (statusHr == VSS_S_ASYNC_FINISHED)
    {
        return S_OK;
    }

    return FAILED(statusHr) ? statusHr : E_UNEXPECTED;
}

HRESULT CheckWritersHealthy(
    IVssBackupComponents* backup,
    bool requireStableAtCompletion,
    UINT* outTotal,
    UINT* outFailed,
    wchar_t* outFailedName,
    size_t failedNameChars,
    HRESULT* outFailureHr) noexcept
{
    *outTotal = 0;
    *outFailed = 0;
    CopyWideTruncated(outFailedName, failedNameChars, L"");
    *outFailureHr = S_OK;

    ComPtr<IVssAsync> gatherAsync;
    HRESULT hr = backup->GatherWriterStatus(&gatherAsync);
    if (FAILED(hr))
    {
        return hr;
    }

    hr = WaitVssAsync(gatherAsync.Get());
    if (FAILED(hr))
    {
        return hr;
    }

    UINT count = 0;
    hr = backup->GetWriterStatusCount(&count);
    if (FAILED(hr))
    {
        backup->FreeWriterStatus();
        return hr;
    }

    *outTotal = count;
    for (UINT i = 0; i < count; ++i)
    {
        VSS_ID instanceId{};
        VSS_ID writerId{};
        BSTR writerName = nullptr;
        VSS_WRITER_STATE state = VSS_WS_UNKNOWN;
        HRESULT writerFailure = S_OK;

        HRESULT itemHr = backup->GetWriterStatus(
            i,
            &instanceId,
            &writerId,
            &writerName,
            &state,
            &writerFailure);
        if (FAILED(itemHr))
        {
            backup->FreeWriterStatus();
            return itemHr;
        }

        bool writerBad = FAILED(writerFailure) ||
            state == VSS_WS_FAILED_AT_IDENTIFY ||
            state == VSS_WS_FAILED_AT_PREPARE_BACKUP ||
            state == VSS_WS_FAILED_AT_PREPARE_SNAPSHOT ||
            state == VSS_WS_FAILED_AT_FREEZE ||
            state == VSS_WS_FAILED_AT_THAW ||
            state == VSS_WS_FAILED_AT_POST_SNAPSHOT ||
            state == VSS_WS_FAILED_AT_BACKUP_COMPLETE;

        if (!writerBad && requireStableAtCompletion)
        {
            // After BackupComplete, healthy writers transition to VSS_WS_STABLE or VSS_WS_WAITING_FOR_BACKUP_COMPLETE (for non-participating writers).
            writerBad = (state != VSS_WS_STABLE && state != VSS_WS_WAITING_FOR_BACKUP_COMPLETE);
        }

        if (writerBad)
        {
            if (*outFailed == 0)
            {
                CopyWideTruncated(outFailedName, failedNameChars, writerName != nullptr ? writerName : L"<unnamed>");
                *outFailureHr = FAILED(writerFailure) ? writerFailure : E_FAIL;
            }
            ++(*outFailed);
        }

        if (writerName != nullptr)
        {
            SysFreeString(writerName);
        }
    }

    backup->FreeWriterStatus();
    return S_OK;
}

class S1VssSession
{
public:
    S1VssSession()
        : worker_(&S1VssSession::ThreadLoop, this)
    {
        std::unique_lock<std::mutex> lock(mutex_);
        cv_.wait(lock, [this]() { return workerReady_; });
    }

    ~S1VssSession()
    {
        {
            std::lock_guard<std::mutex> lock(mutex_);
            stopRequested_ = true;
        }
        cv_.notify_all();
        if (worker_.joinable())
        {
            worker_.join();
        }
    }

    S1VssSession(const S1VssSession&) = delete;
    S1VssSession& operator=(const S1VssSession&) = delete;

    HRESULT RunOnWorker(std::function<HRESULT()> work)
    {
        HRESULT result = E_FAIL;
        {
            std::unique_lock<std::mutex> lock(mutex_);
            pendingWork_ = [&]() { result = work(); };
            workDone_ = false;
            hasWork_ = true;
        }
        cv_.notify_all();

        std::unique_lock<std::mutex> lock(mutex_);
        cv_.wait(lock, [this]() { return workDone_; });
        return result;
    }

    ComPtr<IVssBackupComponents> Backup;
    GUID SnapshotSetId{};
    GUID SnapshotId{};
    bool SnapshotCreated = false;

private:
    void ThreadLoop()
    {
        HRESULT coHr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        bool shouldUninit = SUCCEEDED(coHr);

        // CoInitializeSecurity may return RPC_E_TOO_LATE when host process (.NET) already initialized COM security.
        HRESULT secHr = CoInitializeSecurity(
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
            std::lock_guard<std::mutex> lock(mutex_);
            workerReady_ = true;
        }
        cv_.notify_all();

        while (true)
        {
            std::function<void()> task;
            {
                std::unique_lock<std::mutex> lock(mutex_);
                cv_.wait(lock, [this]() { return hasWork_ || stopRequested_; });
                if (stopRequested_ && !hasWork_)
                {
                    break;
                }
                task = std::move(pendingWork_);
                hasWork_ = false;
            }

            if (task)
            {
                task();
            }

            {
                std::lock_guard<std::mutex> lock(mutex_);
                workDone_ = true;
            }
            cv_.notify_all();
        }

        Backup.Reset();
        if (shouldUninit)
        {
            CoUninitialize();
        }
    }

    std::mutex mutex_;
    std::condition_variable cv_;
    std::thread worker_;
    bool workerReady_ = false;
    bool hasWork_ = false;
    bool workDone_ = false;
    bool stopRequested_ = false;
    std::function<void()> pendingWork_;
};

} // namespace

extern "C" S1VSS_API HRESULT __stdcall S1VssCreateCopySnapshot(
    const wchar_t* volumeRoot,
    void** outSession,
    S1VssSnapshotResult* outResult)
{
    if (volumeRoot == nullptr || outSession == nullptr || outResult == nullptr)
    {
        return E_INVALIDARG;
    }

    *outSession = nullptr;
    std::memset(outResult, 0, sizeof(S1VssSnapshotResult));

    S1VssSession* session = nullptr;
    try
    {
        session = new S1VssSession();
    }
    catch (...)
    {
        return E_OUTOFMEMORY;
    }

    std::wstring volumeCopy(volumeRoot);
    HRESULT hr = session->RunOnWorker([&]() -> HRESULT
    {
        auto failStage = [&](int stage, const wchar_t* name, HRESULT stageHr) -> HRESULT
        {
            outResult->FailedStage = stage;
            outResult->HResult = stageHr;
            CopyWideTruncated(outResult->StageName, _countof(outResult->StageName), name);
            if (session->Backup != nullptr && stage >= 5)
            {
                session->Backup->AbortBackup();
            }
            return stageHr;
        };

        HRESULT stepHr = CreateVssBackupComponents(&session->Backup);
        if (FAILED(stepHr))
        {
            return failStage(1, L"CreateVssBackupComponents", stepHr);
        }

        stepHr = session->Backup->InitializeForBackup(nullptr);
        if (FAILED(stepHr))
        {
            return failStage(2, L"InitializeForBackup", stepHr);
        }

        stepHr = session->Backup->SetContext(VSS_CTX_BACKUP);
        if (FAILED(stepHr))
        {
            return failStage(3, L"SetContext(VSS_CTX_BACKUP)", stepHr);
        }

        stepHr = session->Backup->SetBackupState(false, false, VSS_BT_COPY, false);
        if (FAILED(stepHr))
        {
            return failStage(4, L"SetBackupState(VSS_BT_COPY)", stepHr);
        }

        ComPtr<IVssAsync> metadataAsync;
        stepHr = session->Backup->GatherWriterMetadata(&metadataAsync);
        if (FAILED(stepHr))
        {
            return failStage(5, L"GatherWriterMetadata", stepHr);
        }

        stepHr = WaitVssAsync(metadataAsync.Get());
        if (FAILED(stepHr))
        {
            return failStage(5, L"GatherWriterMetadata.Wait", stepHr);
        }

        stepHr = session->Backup->StartSnapshotSet(&session->SnapshotSetId);
        if (FAILED(stepHr))
        {
            return failStage(6, L"StartSnapshotSet", stepHr);
        }
        outResult->SnapshotSetId = session->SnapshotSetId;

        wchar_t mutableVol[MAX_PATH]{};
        CopyWideTruncated(mutableVol, _countof(mutableVol), volumeCopy.c_str());

        stepHr = session->Backup->AddToSnapshotSet(mutableVol, GUID_NULL, &session->SnapshotId);
        if (FAILED(stepHr))
        {
            return failStage(7, L"AddToSnapshotSet", stepHr);
        }
        outResult->SnapshotId = session->SnapshotId;

        ComPtr<IVssAsync> prepareAsync;
        stepHr = session->Backup->PrepareForBackup(&prepareAsync);
        if (FAILED(stepHr))
        {
            return failStage(8, L"PrepareForBackup", stepHr);
        }

        stepHr = WaitVssAsync(prepareAsync.Get());
        if (FAILED(stepHr))
        {
            return failStage(8, L"PrepareForBackup.Wait", stepHr);
        }

        stepHr = CheckWritersHealthy(
            session->Backup.Get(),
            false,
            &outResult->TotalWriters,
            &outResult->FailedWriters,
            outResult->FirstFailedWriter,
            _countof(outResult->FirstFailedWriter),
            &outResult->FirstWriterFailureHr);
        if (FAILED(stepHr))
        {
            return failStage(9, L"CheckWritersAfterPrepare", stepHr);
        }
        if (outResult->FailedWriters > 0)
        {
            return failStage(9, L"WriterFailedAfterPrepare", outResult->FirstWriterFailureHr);
        }

        ComPtr<IVssAsync> doSnapAsync;
        stepHr = session->Backup->DoSnapshotSet(&doSnapAsync);
        if (FAILED(stepHr))
        {
            return failStage(10, L"DoSnapshotSet", stepHr);
        }

        stepHr = WaitVssAsync(doSnapAsync.Get());
        if (FAILED(stepHr))
        {
            return failStage(10, L"DoSnapshotSet.Wait", stepHr);
        }
        session->SnapshotCreated = true;

        stepHr = CheckWritersHealthy(
            session->Backup.Get(),
            false,
            &outResult->TotalWriters,
            &outResult->FailedWriters,
            outResult->FirstFailedWriter,
            _countof(outResult->FirstFailedWriter),
            &outResult->FirstWriterFailureHr);
        if (FAILED(stepHr))
        {
            return failStage(11, L"CheckWritersAfterDoSnapshot", stepHr);
        }
        if (outResult->FailedWriters > 0)
        {
            return failStage(11, L"WriterFailedAfterDoSnapshot", outResult->FirstWriterFailureHr);
        }

        VSS_SNAPSHOT_PROP props{};
        stepHr = session->Backup->GetSnapshotProperties(session->SnapshotId, &props);
        if (FAILED(stepHr))
        {
            return failStage(12, L"GetSnapshotProperties", stepHr);
        }

        CopyWideTruncated(
            outResult->DeviceObject,
            _countof(outResult->DeviceObject),
            props.m_pwszSnapshotDeviceObject);
        VssFreeSnapshotProperties(&props);

        outResult->HResult = S_OK;
        outResult->FailedStage = 0;
        CopyWideTruncated(outResult->StageName, _countof(outResult->StageName), L"Ready");
        return S_OK;
    });

    if (FAILED(hr))
    {
        delete session;
        return hr;
    }

    *outSession = session;
    return S_OK;
}

extern "C" S1VSS_API HRESULT __stdcall S1VssCompleteAndRelease(
    void* rawSession,
    BOOL callBackupComplete,
    BOOL deleteSnapshotExplicitly,
    S1VssCompleteResult* outResult)
{
    if (rawSession == nullptr || outResult == nullptr)
    {
        return E_INVALIDARG;
    }

    std::memset(outResult, 0, sizeof(S1VssCompleteResult));
    auto* session = static_cast<S1VssSession*>(rawSession);

    HRESULT hr = session->RunOnWorker([&]() -> HRESULT
    {
        if (session->Backup == nullptr)
        {
            return E_UNEXPECTED;
        }

        if (callBackupComplete)
        {
            ComPtr<IVssAsync> completeAsync;
            HRESULT bcHr = session->Backup->BackupComplete(&completeAsync);
            if (SUCCEEDED(bcHr))
            {
                bcHr = WaitVssAsync(completeAsync.Get());
            }
            outResult->BackupCompleteHr = bcHr;

            outResult->GatherStatusHr = CheckWritersHealthy(
                session->Backup.Get(),
                true,
                &outResult->TotalWriters,
                &outResult->FailedWriters,
                outResult->FirstFailedWriter,
                _countof(outResult->FirstFailedWriter),
                &outResult->FirstWriterFailureHr);
        }
        else
        {
            outResult->BackupCompleteHr = session->Backup->AbortBackup();
            outResult->GatherStatusHr = S_OK;
        }

        if (deleteSnapshotExplicitly && session->SnapshotCreated)
        {
            LONG deleted = 0;
            VSS_ID nonDeleted = GUID_NULL;
            outResult->DeleteSnapshotHr = session->Backup->DeleteSnapshots(
                session->SnapshotId,
                VSS_OBJECT_SNAPSHOT,
                TRUE,
                &deleted,
                &nonDeleted);
            outResult->DeletedCount = deleted;
        }

        session->Backup.Reset();
        return S_OK;
    });

    delete session;
    return hr;
}

extern "C" S1VSS_API HRESULT __stdcall S1VssCountVolumeSnapshots(
    const wchar_t* volumeRoot,
    UINT* outCount)
{
    if (volumeRoot == nullptr || outCount == nullptr)
    {
        return E_INVALIDARG;
    }

    *outCount = 0;
    wchar_t volumeGuidPath[MAX_PATH]{};
    if (!GetVolumeNameForVolumeMountPointW(volumeRoot, volumeGuidPath, _countof(volumeGuidPath)))
    {
        return HRESULT_FROM_WIN32(GetLastError());
    }

    S1VssSession tempSession;
    return tempSession.RunOnWorker([&]() -> HRESULT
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

        UINT matched = 0;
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
