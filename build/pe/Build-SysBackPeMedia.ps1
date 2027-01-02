<#
.SYNOPSIS
    构建 SysBack 定制 WinPE 救援 ISO、payload 文件树、payload.json 及独立清单 SHA-256 摘要（PLAN.md §4.1–§4.3、TASKS.md T30）。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ReAppPublishDir,

    [Parameter(Mandatory = $true)]
    [string]$OutputPayloadDir,

    [Parameter(Mandatory = $true)]
    [string]$OutputIsoPath,

    [string]$OutputManifestDigestPath = "",

    [string]$WorkingDirectory = "",

    [string]$ReExecutableName = "SysBack.RE.exe",

    [string]$ReArguments = "",

    [string]$AppVersion = "",

    [string]$PostRestorePublishDir = "",

    [string]$DriversDir = "",

    [switch]$UseBootEx,

    [bool]$IncludeEnhancedStorage = $true,

    [switch]$NoPromptElTorito,

    [string]$AdkRoot = "",

    [string]$WinPeRoot = "",

    [switch]$Clean
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$modulePath = Join-Path $PSScriptRoot "SysBack.PeBuild.psm1"
Import-Module $modulePath -Force

function Test-IsAdministrator {
    $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object System.Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Clear-ReadOnlyAttributesRecursive([string]$DirectoryPath) {
    if (-not (Test-Path -LiteralPath $DirectoryPath)) { return }
    Get-ChildItem -LiteralPath $DirectoryPath -Recurse -Force | ForEach-Object {
        if (($_.Attributes -band [System.IO.FileAttributes]::ReadOnly) -ne 0) {
            $_.Attributes = $_.Attributes -bxor [System.IO.FileAttributes]::ReadOnly
        }
    }
}

# 1. Pre-DISM validation (toolchain version match, RE publish directory, optional inputs)
$toolchain = Resolve-SysBackPeToolchain `
    -AdkRoot $AdkRoot `
    -WinPeRoot $WinPeRoot `
    -IncludeEnhancedStorage:$IncludeEnhancedStorage

Assert-SysBackRePublishDirectoryValid `
    -ReAppPublishDir $ReAppPublishDir `
    -ReExecutableName $ReExecutableName

if (-not [string]::IsNullOrWhiteSpace($PostRestorePublishDir)) {
    if (-not (Test-Path -LiteralPath $PostRestorePublishDir -PathType Container)) {
        throw "Specified PostRestorePublishDir does not exist: '$PostRestorePublishDir'."
    }
}

if (-not [string]::IsNullOrWhiteSpace($DriversDir)) {
    if (-not (Test-Path -LiteralPath $DriversDir -PathType Container)) {
        throw "Specified DriversDir does not exist: '$DriversDir'."
    }
}

if (-not (Test-IsAdministrator)) {
    throw "Building WinPE media via DISM /Mount-Image requires Windows Administrator privileges. Run this script in an elevated PowerShell session."
}

$reExeFullPath = Join-Path $ReAppPublishDir $ReExecutableName
if ([string]::IsNullOrWhiteSpace($AppVersion)) {
    $verInfo = (Get-Item -LiteralPath $reExeFullPath).VersionInfo.ProductVersion
    $AppVersion = if ([string]::IsNullOrWhiteSpace($verInfo)) { "1.0.0" } else { ($verInfo -split '\+')[0].Trim() }
}

$fullPayloadOut = [System.IO.Path]::GetFullPath($OutputPayloadDir)
$fullIsoOut = [System.IO.Path]::GetFullPath($OutputIsoPath)
if ([string]::IsNullOrWhiteSpace($OutputManifestDigestPath)) {
    $OutputManifestDigestPath = "$($fullPayloadOut.TrimEnd('\', '/')).sha256"
}
$fullDigestOut = [System.IO.Path]::GetFullPath($OutputManifestDigestPath)

if ((Test-Path -LiteralPath $fullPayloadOut) -and -not $Clean) {
    throw "OutputPayloadDir '$fullPayloadOut' already exists. Pass -Clean to replace previous output cleanly."
}
if ((Test-Path -LiteralPath $fullIsoOut) -and -not $Clean) {
    throw "OutputIsoPath '$fullIsoOut' already exists. Pass -Clean to replace previous output cleanly."
}

$ownWorkRoot = if ([string]::IsNullOrWhiteSpace($WorkingDirectory)) {
    $asciiCacheBase = if (-not [string]::IsNullOrWhiteSpace($env:ProgramData) -and (Test-Path -LiteralPath $env:ProgramData)) {
        Join-Path $env:ProgramData "SysBack\TempCache"
    }
    else {
        [System.IO.Path]::GetTempPath()
    }
    New-Item -ItemType Directory -Force -Path $asciiCacheBase | Out-Null
    Join-Path $asciiCacheBase ("PeWork_" + [Guid]::NewGuid().ToString("N").Substring(0, 12))
}
else {
    [System.IO.Path]::GetFullPath($WorkingDirectory)
}

if (Test-Path -LiteralPath $ownWorkRoot) {
    Remove-Item -LiteralPath $ownWorkRoot -Recurse -Force
}

$copypeDir = Join-Path $ownWorkRoot "copype-amd64"
$mediaDir = Join-Path $copypeDir "media"
$mountDir = Join-Path $copypeDir "mount"
$bootbinsDir = Join-Path $copypeDir "bootbins"

$mediaId = [Guid]::NewGuid().ToString("D")
$createdUtc = [DateTimeOffset]::UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", [System.Globalization.CultureInfo]::InvariantCulture)
$bootSignatureChain = if ($UseBootEx) { "2023" } else { "2011" }

$mountedByThisRun = $false
$committedByThisRun = $false

try {
    # 2. Stage clean copype amd64 working directory (explicitly exporting WinPERoot, DISMRoot, OSCDImgRoot so copype.cmd works both with installed ADK and custom -AdkRoot/-WinPeRoot)
    $adkDismDir = Split-Path -Parent $toolchain.DismExe
    if (Test-Path -LiteralPath $toolchain.CopypeCmd) {
        New-Item -ItemType Directory -Force -Path $ownWorkRoot | Out-Null
        $copypeEnv = @{
            WinPERoot   = $toolchain.WinPeRoot
            DISMRoot    = $adkDismDir
            OSCDImgRoot = $toolchain.OscdimgDir
            PATH        = "$adkDismDir;$($toolchain.OscdimgDir);$($toolchain.WinPeRoot);$env:PATH"
        }
        $copypeRes = Invoke-SysBackAdkBatchScript `
            -ScriptPath $toolchain.CopypeCmd `
            -Arguments @("amd64", $copypeDir) `
            -EnvironmentOverrides $copypeEnv
        if ($copypeRes.ExitCode -ne 0 -or -not (Test-Path -LiteralPath (Join-Path $mediaDir "sources\boot.wim"))) {
            $detail = (($copypeRes.StandardError + "`n" + $copypeRes.StandardOutput).Trim())
            throw "ADK copype.cmd amd64 failed (exit=$($copypeRes.ExitCode)): $detail"
        }
    }
    else {
        # Portable ADK/WinPE layout fallback replicating copype.cmd amd64 identically
        New-Item -ItemType Directory -Force -Path $mediaDir, $mountDir, $bootbinsDir, (Join-Path $mediaDir "sources") | Out-Null
        Copy-Item -Path (Join-Path $toolchain.MediaTemplateDir "*") -Destination $mediaDir -Recurse -Force
        Copy-Item -LiteralPath $toolchain.BaseWinPeWimPath -Destination (Join-Path $mediaDir "sources\boot.wim") -Force
        foreach ($bs in @("efisys.bin", "efisys_noprompt.bin", "efisys_EX.bin", "efisys_noprompt_EX.bin", "etfsboot.com")) {
            Copy-Item -LiteralPath (Join-Path $toolchain.OscdimgDir $bs) -Destination $bootbinsDir -Force
        }
    }

    Clear-ReadOnlyAttributesRecursive -DirectoryPath $copypeDir
    $bootWimPath = Join-Path $mediaDir "sources\boot.wim"

    # 3. Mount ONLY this working copy's boot.wim
    & $toolchain.DismExe /English /Mount-Image "/ImageFile:$bootWimPath" /Index:1 "/MountDir:$mountDir" | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "DISM /Mount-Image failed on '$bootWimPath' (exit=$LASTEXITCODE)."
    }
    $mountedByThisRun = $true

    # Ensure both 2011 and 2023 signed bootmgfw EFI binaries are staged in bootbins (matching copype.cmd)
    if (-not (Test-Path -LiteralPath (Join-Path $bootbinsDir "bootmgfw.efi"))) {
        Copy-Item -LiteralPath (Join-Path $mountDir "Windows\Boot\EFI\bootmgfw.efi") -Destination (Join-Path $bootbinsDir "bootmgfw.efi") -Force
    }
    if (-not (Test-Path -LiteralPath (Join-Path $bootbinsDir "bootmgfw_EX.efi"))) {
        $exCandidate = Join-Path $mountDir "Windows\Boot\EFI_EX\bootmgfw_EX.efi"
        if (Test-Path -LiteralPath $exCandidate) {
            Copy-Item -LiteralPath $exCandidate -Destination (Join-Path $bootbinsDir "bootmgfw_EX.efi") -Force
        }
        elseif ($UseBootEx) {
            throw "Requested -UseBootEx (2023 UEFI CA), but bootmgfw_EX.efi is not present in this WinPE image."
        }
    }

    # 4. Optional signed storage driver injection first (fail-fast before 16-CAB installation; no /ForceUnsigned!)
    $injectedDrivers = New-Object System.Collections.Generic.List[object]
    if (-not [string]::IsNullOrWhiteSpace($DriversDir)) {
        $infFiles = Get-ChildItem -LiteralPath $DriversDir -Recurse -Filter "*.inf" -File | Sort-Object FullName
        foreach ($inf in $infFiles) {
            & $toolchain.DismExe /English "/Image:$mountDir" /Add-Driver "/Driver:$($inf.FullName)" | Out-Null
            if ($LASTEXITCODE -ne 0) {
                throw "DISM /Add-Driver failed for signed driver '$($inf.FullName)' (exit=$LASTEXITCODE)."
            }
            $injectedDrivers.Add([ordered]@{
                infFileName = $inf.Name
                sha256      = (Get-SysBackFileSha256Hex -LiteralPath $inf.FullName)
            })
        }
    }

    # 5. Add WinPE optional component CABs in strict dependency order
    foreach ($cabPath in $toolchain.OrderedCabPaths) {
        & $toolchain.DismExe /English "/Image:$mountDir" /Add-Package "/PackagePath:$cabPath" | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "DISM /Add-Package failed for '$cabPath' (exit=$LASTEXITCODE)."
        }
    }

    # 6. Set zh-CN locale, timezone, and 512 MiB scratch space
    & $toolchain.DismExe /English "/Image:$mountDir" /Set-AllIntl:zh-CN | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "DISM /Set-AllIntl:zh-CN failed (exit=$LASTEXITCODE)." }

    & $toolchain.DismExe /English "/Image:$mountDir" "/Set-TimeZone:China Standard Time" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "DISM /Set-TimeZone failed (exit=$LASTEXITCODE)." }

    & $toolchain.DismExe /English "/Image:$mountDir" /Set-ScratchSpace:512 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "DISM /Set-ScratchSpace:512 failed (exit=$LASTEXITCODE)." }

    # 7. Inject SysBack.RE self-contained directory and optional PostRestore checker
    $reTargetInMount = Join-Path $mountDir "Program Files\SysBack\RE"
    New-Item -ItemType Directory -Force -Path $reTargetInMount | Out-Null
    Copy-Item -Path (Join-Path $ReAppPublishDir "*") -Destination $reTargetInMount -Recurse -Force
    Clear-ReadOnlyAttributesRecursive -DirectoryPath $reTargetInMount

    if (-not [string]::IsNullOrWhiteSpace($PostRestorePublishDir)) {
        $postTargetInMount = Join-Path $mountDir "Program Files\SysBack\PostRestore"
        New-Item -ItemType Directory -Force -Path $postTargetInMount | Out-Null
        Get-ChildItem -LiteralPath $PostRestorePublishDir -Force |
            Where-Object { $_.Name -notin @("RE", "pe", "PostRestore") } |
            ForEach-Object {
                Copy-Item -LiteralPath $_.FullName -Destination $postTargetInMount -Recurse -Force
            }
        Clear-ReadOnlyAttributesRecursive -DirectoryPath $postTargetInMount
    }

    # 8. Write startnet.cmd with wpeinit -> WaitForRemovableStorage -> UpdateBootInfo -> SysBack.RE + diagnostic fallback
    $startnetContent = New-SysBackStartnetCmdContent -ReExecutableName $ReExecutableName -ReArguments $ReArguments
    $startnetPath = Join-Path $mountDir "Windows\System32\startnet.cmd"
    [System.IO.File]::WriteAllText($startnetPath, $startnetContent, [System.Text.Encoding]::ASCII)

    # 9. Commit and unmount boot.wim
    & $toolchain.DismExe /English /Unmount-Image "/MountDir:$mountDir" /Commit | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "DISM /Unmount-Image /Commit failed (exit=$LASTEXITCODE)."
    }
    $mountedByThisRun = $false
    $committedByThisRun = $true

    # 10. Write \SysBack\media-marker.json into media tree
    $sysBackMetaDir = Join-Path $mediaDir "SysBack"
    New-Item -ItemType Directory -Force -Path $sysBackMetaDir | Out-Null
    $markerObj = [ordered]@{
        schemaVersion      = 1
        mediaId            = $mediaId
        producer           = "SysBack"
        appVersion         = $AppVersion
        adkVersion         = $toolchain.AdkKitVersion
        winPeVersion       = $toolchain.WinPeVersion
        bootSignatureChain = $bootSignatureChain
        createdUtc         = $createdUtc
    }
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText(
        (Join-Path $sysBackMetaDir "media-marker.json"),
        ($markerObj | ConvertTo-Json -Depth 4),
        $utf8NoBom)

    # 11. Select 2011 vs 2023 (/bootex) UEFI boot manager binaries into media tree
    $selectedBootMgfw = if ($UseBootEx) {
        Join-Path $bootbinsDir "bootmgfw_EX.efi"
    }
    else {
        Join-Path $bootbinsDir "bootmgfw.efi"
    }
    Copy-Item -LiteralPath $selectedBootMgfw -Destination (Join-Path $mediaDir "EFI\Boot\bootx64.efi") -Force
    Copy-Item -LiteralPath $selectedBootMgfw -Destination (Join-Path $mediaDir "EFI\Microsoft\Boot\bootmgfw.efi") -Force

    # 12. Validate BCD portability (zero build-machine drive-letter dependency) and < 4 GiB FAT32 file limits BEFORE publishing
    Assert-SysBackPayloadBcdPortable -PayloadRoot $mediaDir -BcdeditExe $toolchain.BcdeditExe
    Assert-SysBackPayloadFilesValid -PayloadRoot $mediaDir -RequireBootLayout

    # 13. Build rescue ISO (via MakeWinPEMedia /ISO [/bootex] when available and standard prompt, or Oscdimg directly)
    $isoParentDir = [System.IO.Path]::GetDirectoryName($fullIsoOut)
    if ($isoParentDir) { New-Item -ItemType Directory -Force -Path $isoParentDir | Out-Null }
    if (Test-Path -LiteralPath $fullIsoOut) { Remove-Item -LiteralPath $fullIsoOut -Force }

    if (-not $NoPromptElTorito -and (Test-Path -LiteralPath $toolchain.MakeWinPeMediaCmd)) {
        $stageIsoPath = Join-Path $ownWorkRoot "SysBack-Rescue-Stage.iso"
        $makeArgs = New-Object System.Collections.Generic.List[string]
        $makeArgs.Add("/ISO")
        $makeArgs.Add("/f")
        $makeArgs.Add($copypeDir)
        $makeArgs.Add($stageIsoPath)
        if ($UseBootEx) {
            $makeArgs.Add("/bootex")
        }

        $makeEnv = @{
            WinPERoot   = $toolchain.WinPeRoot
            DISMRoot    = $adkDismDir
            OSCDImgRoot = $toolchain.OscdimgDir
            PATH        = "$adkDismDir;$($toolchain.OscdimgDir);$($toolchain.WinPeRoot);$env:PATH"
        }
        $makeRes = Invoke-SysBackAdkBatchScript `
            -ScriptPath $toolchain.MakeWinPeMediaCmd `
            -Arguments ($makeArgs.ToArray()) `
            -EnvironmentOverrides $makeEnv
        if ($makeRes.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $stageIsoPath)) {
            $detail = (($makeRes.StandardError + "`n" + $makeRes.StandardOutput).Trim())
            throw "ADK MakeWinPEMedia.cmd /ISO failed (exit=$($makeRes.ExitCode)): $detail"
        }
        Move-Item -LiteralPath $stageIsoPath -Destination $fullIsoOut -Force
    }
    else {
        $etfs = Join-Path $bootbinsDir "etfsboot.com"
        $efiBinName = if ($UseBootEx) {
            if ($NoPromptElTorito) { "efisys_noprompt_EX.bin" } else { "efisys_EX.bin" }
        }
        else {
            if ($NoPromptElTorito) { "efisys_noprompt.bin" } else { "efisys.bin" }
        }
        $efisys = Join-Path $bootbinsDir $efiBinName
        $bootData = "2#p0,e,b$etfs#pEF,e,b$efisys"
        & $toolchain.OscdimgExe -m -o -u2 -udfver102 "-bootdata:$bootData" $mediaDir $fullIsoOut | Out-Null
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $fullIsoOut)) {
            throw "Oscdimg rescue ISO creation failed (exit=$LASTEXITCODE)."
        }
    }

    # 14. Stage clean payload directory, generate payload.json & standalone SHA-256 digest, and self-verify
    if (Test-Path -LiteralPath $fullPayloadOut) {
        Remove-Item -LiteralPath $fullPayloadOut -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $fullPayloadOut | Out-Null
    Copy-Item -Path (Join-Path $mediaDir "*") -Destination $fullPayloadOut -Recurse -Force
    Clear-ReadOnlyAttributesRecursive -DirectoryPath $fullPayloadOut

    $manifestResult = New-SysBackPayloadManifest `
        -PayloadRoot $fullPayloadOut `
        -MediaId $mediaId `
        -CreatedUtc $createdUtc `
        -Toolchain $toolchain `
        -AppVersion $AppVersion `
        -BootSignatureChain $bootSignatureChain `
        -InjectedDrivers ($injectedDrivers.ToArray())

    $digestParent = [System.IO.Path]::GetDirectoryName($fullDigestOut)
    if ($digestParent) { New-Item -ItemType Directory -Force -Path $digestParent | Out-Null }
    [System.IO.File]::WriteAllText($fullDigestOut, "$($manifestResult.ManifestSha256)`n", $utf8NoBom)

    [void](Test-SysBackPayloadTree -PayloadRoot $fullPayloadOut -ExpectedManifestSha256 $manifestResult.ManifestSha256)

    return [PSCustomObject]@{
        MediaId              = $mediaId
        CreatedUtc           = $createdUtc
        BootSignatureChain   = $bootSignatureChain
        AdkVersion           = $toolchain.AdkKitVersion
        WinPeVersion         = $toolchain.WinPeVersion
        OutputPayloadDir     = $fullPayloadOut
        PayloadManifestPath  = $manifestResult.ManifestPath
        ManifestSha256       = $manifestResult.ManifestSha256
        ManifestDigestFile   = $fullDigestOut
        OutputIsoPath        = $fullIsoOut
        IsoSizeBytes         = (Get-Item -LiteralPath $fullIsoOut).Length
        TotalPayloadFiles    = $manifestResult.TotalFileCount
        TotalPayloadBytes    = $manifestResult.TotalBytes
    }
}
finally {
    # Surgical DISM cleanup: ONLY unmount and discard THIS invocation's mount directory if still mounted!
    # NEVER call dism /Cleanup-Wim or /Cleanup-Mountpoints so unrelated mounts on the build host are untouched.
    if ($mountedByThisRun -and -not $committedByThisRun) {
        try {
            & $toolchain.DismExe /English /Unmount-Image "/MountDir:$mountDir" /Discard | Out-Null
        }
        catch {
            Write-Warning "Failed to discard mount directory '$mountDir': $_"
        }
    }

    if (Test-Path -LiteralPath $ownWorkRoot) {
        try {
            Remove-Item -LiteralPath $ownWorkRoot -Recurse -Force -ErrorAction Stop
        }
        catch {
            Write-Warning "Temporary working directory '$ownWorkRoot' could not be completely removed: $_"
        }
    }
}
