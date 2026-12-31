Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$script:MaxFat32SingleFileBytes = 4294967295L # 4 GiB - 1 B

function Get-SysBackFileSha256Hex {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$LiteralPath
    )

    $sha = [System.Security.Cryptography.SHA256]::Create()
    $stream = [System.IO.File]::OpenRead($LiteralPath)
    try {
        $hashBytes = $sha.ComputeHash($stream)
        return ([System.BitConverter]::ToString($hashBytes).Replace("-", "").ToLowerInvariant())
    }
    finally {
        $stream.Dispose()
        $sha.Dispose()
    }
}

function Get-SysBackWimXmlMetadata {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$WimPath
    )

    if (-not (Test-Path -LiteralPath $WimPath)) {
        throw "WinPE base WIM file not found: $WimPath"
    }

    $fs = [System.IO.File]::OpenRead($WimPath)
    try {
        if ($fs.Length -lt 208) {
            throw "WIM file is too small to contain a valid WIM header: $WimPath"
        }

        $hdr = New-Object byte[] 208
        $read = $fs.Read($hdr, 0, 208)
        if ($read -lt 208) {
            throw "Failed to read 208-byte WIM header from: $WimPath"
        }

        $magic = [System.Text.Encoding]::ASCII.GetString($hdr, 0, 5)
        if ($magic -ne "MSWIM") {
            throw "Invalid WIM magic signature in: $WimPath"
        }

        $xmlSizeAndFlags = [System.BitConverter]::ToUInt64($hdr, 72)
        $xmlByteLength = [int64]($xmlSizeAndFlags -band 0x00FFFFFFFFFFFFFFL)
        $xmlOffset = [System.BitConverter]::ToInt64($hdr, 80)

        if ($xmlByteLength -le 0 -or $xmlByteLength -gt 4194304 -or $xmlOffset -lt 208 -or ($xmlOffset + $xmlByteLength) -gt $fs.Length) {
            throw "WIM XML resource header offset/length out of bounds in: $WimPath"
        }

        $fs.Position = $xmlOffset
        $xmlBytes = New-Object byte[] ([int]$xmlByteLength)
        $totalRead = 0
        while ($totalRead -lt $xmlBytes.Length) {
            $n = $fs.Read($xmlBytes, $totalRead, $xmlBytes.Length - $totalRead)
            if ($n -le 0) { break }
            $totalRead += $n
        }

        $xmlText = [System.Text.Encoding]::Unicode.GetString($xmlBytes, 0, $totalRead).TrimStart([char]0xFEFF).Trim([char]0)
        $settings = New-Object System.Xml.XmlReaderSettings
        $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
        $settings.XmlResolver = $null

        $sr = New-Object System.IO.StringReader($xmlText)
        $xr = [System.Xml.XmlReader]::Create($sr, $settings)
        try {
            $doc = New-Object System.Xml.XmlDocument
            $doc.XmlResolver = $null
            $doc.Load($xr)
        }
        finally {
            $xr.Dispose()
            $sr.Dispose()
        }

        $verNode = $doc.SelectSingleNode("/WIM/IMAGE[@INDEX='1']/WINDOWS/VERSION")
        if (-not $verNode) {
            throw "WIM XML metadata in '$WimPath' is missing /WIM/IMAGE[1]/WINDOWS/VERSION."
        }

        $archNode = $doc.SelectSingleNode("/WIM/IMAGE[@INDEX='1']/WINDOWS/ARCH")
        $archCode = if ($archNode) { $archNode.InnerText.Trim() } else { "" }
        if ($archCode -ne "9") {
            throw "WinPE base WIM architecture must be amd64 (ARCH=9), actual ARCH='$archCode'."
        }

        $major = $verNode.SelectSingleNode("MAJOR").InnerText.Trim()
        $minor = $verNode.SelectSingleNode("MINOR").InnerText.Trim()
        $build = $verNode.SelectSingleNode("BUILD").InnerText.Trim()
        $spBuild = $verNode.SelectSingleNode("SPBUILD").InnerText.Trim()

        return [PSCustomObject]@{
            Version = "$major.$minor.$build.$spBuild"
            Build   = $build
            Arch    = "amd64"
        }
    }
    finally {
        $fs.Dispose()
    }
}

function Assert-SysBackToolchainVersionMatch {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$AdkVersion,

        [Parameter(Mandatory = $true)]
        [string]$WinPeVersion,

        [string]$AdkKitDisplayVersion = "",

        [string]$WinPeKitDisplayVersion = ""
    )

    $adkVerObj = $null
    $peVerObj = $null
    if (-not [Version]::TryParse(($AdkVersion -split '\s+')[0], [ref]$adkVerObj)) {
        throw "Unable to parse ADK version '$AdkVersion'."
    }
    if (-not [Version]::TryParse(($WinPeVersion -split '\s+')[0], [ref]$peVerObj)) {
        throw "Unable to parse WinPE Add-on version '$WinPeVersion'."
    }

    if ($adkVerObj.Major -ne $peVerObj.Major -or $adkVerObj.Build -ne $peVerObj.Build) {
        throw "ADK and WinPE Add-on version mismatch (版本不一致): ADK='$AdkVersion' (build $($adkVerObj.Build)) vs WinPE='$WinPeVersion' (build $($peVerObj.Build))."
    }

    if ($AdkKitDisplayVersion -and $WinPeKitDisplayVersion) {
        if ($AdkKitDisplayVersion.Trim() -ne $WinPeKitDisplayVersion.Trim()) {
            throw "Installed ADK kit and WinPE Add-on kit version mismatch (版本不一致): ADK Kit='$AdkKitDisplayVersion' vs WinPE Kit='$WinPeKitDisplayVersion'."
        }
    }
}

function Resolve-SysBackPeToolchain {
    [CmdletBinding()]
    param(
        [string]$AdkRoot = "",
        [string]$WinPeRoot = "",
        [switch]$IncludeEnhancedStorage
    )

    if ([string]::IsNullOrWhiteSpace($AdkRoot)) {
        $defaultAdk = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\Assessment and Deployment Kit"
        $AdkRoot = $defaultAdk
    }

    if (-not (Test-Path -LiteralPath $AdkRoot)) {
        throw "Windows ADK directory not found at '$AdkRoot'."
    }

    $deployRoot = Join-Path $AdkRoot "Deployment Tools"
    if (-not (Test-Path -LiteralPath $deployRoot) -and (Test-Path -LiteralPath (Join-Path $AdkRoot "amd64\DISM\dism.exe"))) {
        $deployRoot = $AdkRoot
    }

    if ([string]::IsNullOrWhiteSpace($WinPeRoot)) {
        $WinPeRoot = Join-Path $AdkRoot "Windows Preinstallation Environment"
    }

    if (-not (Test-Path -LiteralPath $WinPeRoot)) {
        throw "WinPE Add-on directory not found at '$WinPeRoot'."
    }

    $dismExe = Join-Path $deployRoot "amd64\DISM\dism.exe"
    $oscdimgDir = Join-Path $deployRoot "amd64\Oscdimg"
    $oscdimgExe = Join-Path $oscdimgDir "oscdimg.exe"
    $dandISetEnv = Join-Path $deployRoot "DandISetEnv.bat"
    $copypeCmd = Join-Path $WinPeRoot "copype.cmd"
    $makeWinPeMediaCmd = Join-Path $WinPeRoot "MakeWinPEMedia.cmd"
    $winPeAmd64Root = Join-Path $WinPeRoot "amd64"
    $baseWimPath = Join-Path $winPeAmd64Root "en-us\winpe.wim"
    $mediaTemplateDir = Join-Path $winPeAmd64Root "Media"
    $ocsRoot = Join-Path $winPeAmd64Root "WinPE_OCs"

    foreach ($req in @($dismExe, $oscdimgExe, $baseWimPath, $mediaTemplateDir, $ocsRoot)) {
        if (-not (Test-Path -LiteralPath $req)) {
            throw "Required ADK / WinPE component file or directory is missing: '$req'."
        }
    }

    foreach ($bootSector in @("efisys.bin", "efisys_noprompt.bin", "efisys_EX.bin", "efisys_noprompt_EX.bin", "etfsboot.com")) {
        $p = Join-Path $oscdimgDir $bootSector
        if (-not (Test-Path -LiteralPath $p)) {
            throw "Required Oscdimg firmware boot sector file is missing: '$p'."
        }
    }

    $orderedRelativeCabs = New-Object System.Collections.Generic.List[string]
    @(
        "zh-cn\lp.cab",
        "WinPE-FontSupport-ZH-CN.cab",
        "WinPE-WMI.cab",
        "zh-cn\WinPE-WMI_zh-cn.cab",
        "WinPE-NetFx.cab",
        "zh-cn\WinPE-NetFx_zh-cn.cab",
        "WinPE-Scripting.cab",
        "zh-cn\WinPE-Scripting_zh-cn.cab",
        "WinPE-PowerShell.cab",
        "zh-cn\WinPE-PowerShell_zh-cn.cab",
        "WinPE-StorageWMI.cab",
        "zh-cn\WinPE-StorageWMI_zh-cn.cab",
        "WinPE-SecureStartup.cab",
        "zh-cn\WinPE-SecureStartup_zh-cn.cab"
    ) | ForEach-Object { $orderedRelativeCabs.Add($_) }

    if ($IncludeEnhancedStorage) {
        foreach ($optCab in @("WinPE-EnhancedStorage.cab", "zh-cn\WinPE-EnhancedStorage_zh-cn.cab")) {
            if (Test-Path -LiteralPath (Join-Path $ocsRoot $optCab)) {
                $orderedRelativeCabs.Add($optCab)
            }
        }
    }

    $resolvedCabs = New-Object System.Collections.Generic.List[string]
    foreach ($rel in $orderedRelativeCabs) {
        $fullCab = Join-Path $ocsRoot $rel
        if (-not (Test-Path -LiteralPath $fullCab)) {
            throw "Required WinPE Optional Component CAB is missing: '$fullCab'."
        }
        $resolvedCabs.Add($fullCab)
    }

    $dismProdVer = ((Get-Item -LiteralPath $dismExe).VersionInfo.ProductVersion -split '\s+')[0]
    $wimMeta = Get-SysBackWimXmlMetadata -WimPath $baseWimPath
    $bootMgrVer = ((Get-Item -LiteralPath (Join-Path $mediaTemplateDir "EFI\Boot\bootx64.efi")).VersionInfo.ProductVersion -split '\s+')[0]

    # Check installed registry kit versions when running against system-installed ADK
    $adkKitRegVer = ""
    $peKitRegVer = ""
    $defaultAdkPrefix = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10"
    if ($AdkRoot.StartsWith($defaultAdkPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        $uninst = Get-ItemProperty "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*" -ErrorAction SilentlyContinue
        if ($uninst) {
            $adkEntry = $uninst | Where-Object { $_.PSObject.Properties['DisplayName'] -and $_.DisplayName -eq 'Windows Deployment Tools' } | Select-Object -First 1
            $peEntry = $uninst | Where-Object { $_.PSObject.Properties['DisplayName'] -and $_.DisplayName -eq 'Windows PE wims (DesktopEditions)' } | Select-Object -First 1
            if ($adkEntry) { $adkKitRegVer = [string]$adkEntry.DisplayVersion }
            if ($peEntry) { $peKitRegVer = [string]$peEntry.DisplayVersion }
        }
    }

    Assert-SysBackToolchainVersionMatch `
        -AdkVersion $dismProdVer `
        -WinPeVersion $wimMeta.Version `
        -AdkKitDisplayVersion $adkKitRegVer `
        -WinPeKitDisplayVersion $peKitRegVer

    $adkBuild = ([Version]$dismProdVer).Build.ToString()
    $bcdeditExe = Join-Path $env:SystemRoot "System32\bcdedit.exe"
    if (-not (Test-Path -LiteralPath $bcdeditExe)) {
        throw "System bcdedit.exe not found at '$bcdeditExe'."
    }

    return [PSCustomObject]@{
        AdkRoot              = $AdkRoot
        DeploymentToolsRoot  = $deployRoot
        WinPeRoot            = $WinPeRoot
        DismExe              = $dismExe
        OscdimgDir           = $oscdimgDir
        OscdimgExe           = $oscdimgExe
        BcdeditExe           = $bcdeditExe
        DandISetEnvBat       = $dandISetEnv
        CopypeCmd            = $copypeCmd
        MakeWinPeMediaCmd    = $makeWinPeMediaCmd
        BaseWinPeWimPath     = $baseWimPath
        MediaTemplateDir     = $mediaTemplateDir
        OcsRoot              = $ocsRoot
        OrderedCabPaths      = $resolvedCabs.ToArray()
        OrderedCabNames      = $orderedRelativeCabs.ToArray()
        AdkVersion           = $dismProdVer
        AdkKitVersion        = if ($adkKitRegVer) { $adkKitRegVer } else { $dismProdVer }
        AdkBuild             = $adkBuild
        WinPeVersion         = $wimMeta.Version
        WinPeKitVersion      = if ($peKitRegVer) { $peKitRegVer } else { $wimMeta.Version }
        WinPeBuild           = $wimMeta.Build
        BootManagerServicing = $bootMgrVer
    }
}

function Assert-SysBackRePublishDirectoryValid {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$ReAppPublishDir,

        [string]$ReExecutableName = "SysBack.RE.exe"
    )

    if (-not (Test-Path -LiteralPath $ReAppPublishDir -PathType Container)) {
        throw "RE application publish directory does not exist: '$ReAppPublishDir'."
    }

    $rootItem = Get-Item -LiteralPath $ReAppPublishDir -Force
    if (($rootItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "RE application publish directory must not be a reparse point: '$ReAppPublishDir'."
    }

    $exePath = Join-Path $ReAppPublishDir $ReExecutableName
    if (-not (Test-Path -LiteralPath $exePath -PathType Leaf)) {
        throw "Entry executable '$ReExecutableName' was not found in '$ReAppPublishDir'."
    }

    foreach ($requiredRuntimeFile in @("coreclr.dll", "System.Windows.Forms.dll")) {
        $rtPath = Join-Path $ReAppPublishDir $requiredRuntimeFile
        if (-not (Test-Path -LiteralPath $rtPath -PathType Leaf)) {
            throw "RE publish directory '$ReAppPublishDir' is not a self-contained WinForms win-x64 publish output (missing '$requiredRuntimeFile')."
        }
    }

    $allItems = Get-ChildItem -LiteralPath $ReAppPublishDir -Recurse -Force
    foreach ($item in $allItems) {
        if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Reparse point / symbolic link is forbidden inside RE publish directory: '$($item.FullName)'."
        }
        if ($item.Name -match "vss") {
            throw "Forbidden VSS component '$($item.Name)' detected in RE publish directory (SysBack.RE must never depend on VSS)."
        }
    }
}

function Assert-SysBackPayloadFilesValid {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$PayloadRoot,

        [switch]$RequireBootLayout
    )

    if (-not (Test-Path -LiteralPath $PayloadRoot -PathType Container)) {
        throw "Payload root directory does not exist: '$PayloadRoot'."
    }

    $rootFull = [System.IO.Path]::GetFullPath($PayloadRoot).TrimEnd('\', '/')
    $rootItem = Get-Item -LiteralPath $rootFull -Force
    if (($rootItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Payload root directory must not be a reparse point: '$rootFull'."
    }

    $allEntries = Get-ChildItem -LiteralPath $rootFull -Recurse -Force
    foreach ($entry in $allEntries) {
        if (($entry.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Reparse point is forbidden inside rescue media payload: '$($entry.FullName)'."
        }

        if (-not $entry.PSIsContainer) {
            if ($entry.Length -gt $script:MaxFat32SingleFileBytes) {
                throw "Payload file '$($entry.FullName)' is $($entry.Length) bytes, exceeding FAT32 single-file limit of 4 GiB - 1 B (4294967295 bytes)."
            }

            $rel = $entry.FullName.Substring($rootFull.Length).TrimStart('\', '/')
            if ([string]::IsNullOrWhiteSpace($rel) -or $rel.Contains("..") -or [System.IO.Path]::IsPathRooted($rel)) {
                throw "Invalid payload relative path '$rel'."
            }
        }
    }

    if ($RequireBootLayout) {
        $mandatoryRelPaths = @(
            "sources\boot.wim",
            "Boot\boot.sdi",
            "EFI\Boot\bootx64.efi",
            "EFI\Microsoft\Boot\BCD",
            "SysBack\media-marker.json"
        )
        foreach ($relReq in $mandatoryRelPaths) {
            $target = Join-Path $rootFull $relReq
            if (-not (Test-Path -LiteralPath $target -PathType Leaf)) {
                throw "Mandatory rescue media boot file is missing from payload: '$relReq'."
            }
        }
    }
}

function Assert-SysBackBcdTextPortable {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$BcdEnumOutput,

        [Parameter(Mandatory = $true)]
        [string]$StoreName
    )

    if ([string]::IsNullOrWhiteSpace($BcdEnumOutput)) {
        throw "bcdedit output for '$StoreName' was empty."
    }

    # Must NEVER depend on any build-machine drive letter such as [C:], [D:], partition=C:, volume=E:
    if ($BcdEnumOutput -match '(?i)(\[[A-Z]:\]|partition=[A-Z]:|volume=[A-Z]:|device\s+[A-Z]:)') {
        $offending = $Matches[0]
        throw "BCD store '$StoreName' has a forbidden build-machine drive letter dependency (盘符依赖): '$offending'."
    }

    # Must reference [boot]\sources\boot.wim (or ADK template [locate]\sources\boot.wim) and \boot\boot.sdi
    if ($BcdEnumOutput -notmatch '(?i)ramdisk=\[(?:boot|locate)\]\\sources\\boot\.wim') {
        throw "BCD store '$StoreName' does not use portable 'ramdisk=[boot]\sources\boot.wim' or 'ramdisk=[locate]\sources\boot.wim'."
    }

    if ($BcdEnumOutput -notmatch '(?i)\\boot\\boot\.sdi') {
        throw "BCD store '$StoreName' is missing portable '\boot\boot.sdi' ramdisk SDI path."
    }
}

function Assert-SysBackPayloadBcdPortable {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$PayloadRoot,

        [Parameter(Mandatory = $true)]
        [string]$BcdeditExe
    )

    $stores = @("EFI\Microsoft\Boot\BCD")
    if (Test-Path -LiteralPath (Join-Path $PayloadRoot "Boot\BCD")) {
        $stores += "Boot\BCD"
    }

    foreach ($relStore in $stores) {
        $fullStore = Join-Path $PayloadRoot $relStore
        if (-not (Test-Path -LiteralPath $fullStore -PathType Leaf)) {
            throw "BCD store not found: '$fullStore'."
        }

        $output = (& $BcdeditExe /store $fullStore /enum all /v 2>&1 | Out-String)
        if ($LASTEXITCODE -ne 0) {
            throw "bcdedit failed inspecting '$fullStore' (exit=$LASTEXITCODE): $output"
        }

        Assert-SysBackBcdTextPortable -BcdEnumOutput $output -StoreName $relStore
    }
}

function New-SysBackStartnetCmdContent {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$ReExecutableName,

        [string]$ReArguments = ""
    )

    $argSuffix = if ([string]::IsNullOrWhiteSpace($ReArguments)) { "" } else { " $ReArguments" }
    $lines = @(
        "@echo off",
        "setlocal",
        "echo [SysBack] Initializing Windows PE hardware and network environment...",
        "wpeinit",
        "powercfg /s 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c >nul 2>&1",
        "wpeutil WaitForRemovableStorage",
        "wpeutil UpdateBootInfo",
        "if not exist `"X:\Program Files\SysBack\RE\$ReExecutableName`" (",
        "  echo [SysBack] ERROR: X:\Program Files\SysBack\RE\$ReExecutableName not found. > `"X:\Windows\Temp\sysback-re-launch.log`"",
        "  echo [SysBack] Rescue UI binary is missing. Entering diagnostic command prompt...",
        "  cmd.exe /k",
        "  exit /b 1",
        ")",
        "`"X:\Program Files\SysBack\RE\$ReExecutableName`"$argSuffix",
        "set SYSBACK_EXIT=%ERRORLEVEL%",
        "if not `"%SYSBACK_EXIT%`"==`"0`" (",
        "  echo [SysBack] SysBack.RE exited with non-zero code %SYSBACK_EXIT%. >> `"X:\Windows\Temp\sysback-re-launch.log`"",
        "  echo [SysBack] Rescue UI exited unexpectedly ^(code %SYSBACK_EXIT%^). Diagnostic log: X:\Windows\Temp\sysback-re-launch.log",
        "  cmd.exe /k",
        ")",
        "endlocal"
    )
    return ($lines -join "`r`n") + "`r`n"
}

function New-SysBackPayloadManifest {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$PayloadRoot,

        [Parameter(Mandatory = $true)]
        [string]$MediaId,

        [Parameter(Mandatory = $true)]
        [string]$CreatedUtc,

        [Parameter(Mandatory = $true)]
        [PSCustomObject]$Toolchain,

        [Parameter(Mandatory = $true)]
        [string]$AppVersion,

        [Parameter(Mandatory = $true)]
        [ValidateSet("2011", "2023")]
        [string]$BootSignatureChain,

        [AllowEmptyCollection()]
        [object[]]$InjectedDrivers = @()
    )

    Assert-SysBackPayloadFilesValid -PayloadRoot $PayloadRoot -RequireBootLayout

    $rootFull = [System.IO.Path]::GetFullPath($PayloadRoot).TrimEnd('\', '/')
    $manifestPath = Join-Path $rootFull "payload.json"
    if (Test-Path -LiteralPath $manifestPath) {
        Remove-Item -LiteralPath $manifestPath -Force
    }

    $filesList = New-Object System.Collections.Generic.List[object]
    $fileItems = Get-ChildItem -LiteralPath $rootFull -Recurse -File -Force |
        Sort-Object { $_.FullName.Substring($rootFull.Length).TrimStart('\', '/').Replace('\', '/') }

    $totalBytes = 0L
    foreach ($f in $fileItems) {
        $relForward = $f.FullName.Substring($rootFull.Length).TrimStart('\', '/').Replace('\', '/')
        if ($relForward -ieq "payload.json") { continue }

        $sha256 = Get-SysBackFileSha256Hex -LiteralPath $f.FullName
        $totalBytes += $f.Length
        $filesList.Add([ordered]@{
            relativePath = $relForward
            sizeBytes    = [int64]$f.Length
            sha256       = $sha256
        })
    }

    $osCompatibilityMatrix = @(
        [ordered]@{ osName = "Windows 10 22H2"; architecture = "x64"; firmware = "UEFI"; status = "supported" },
        [ordered]@{ osName = "Windows 10 Enterprise LTSC 2021"; architecture = "x64"; firmware = "UEFI"; status = "supported" },
        [ordered]@{ osName = "Windows 11 24H2"; architecture = "x64"; firmware = "UEFI"; status = "verified" },
        [ordered]@{ osName = "Windows 11 25H2"; architecture = "x64"; firmware = "UEFI"; status = "supported" },
        [ordered]@{ osName = "Windows 11 26H2"; architecture = "x64"; firmware = "UEFI"; status = "supported" }
    )

    $manifestObj = [ordered]@{
        schemaVersion        = 1
        mediaId              = $MediaId
        createdUtc           = $CreatedUtc
        architecture         = "amd64"
        adkVersion           = $Toolchain.AdkKitVersion
        adkDismVersion       = $Toolchain.AdkVersion
        winPeVersion         = $Toolchain.WinPeVersion
        winPeKitVersion      = $Toolchain.WinPeKitVersion
        bootManagerServicing = $Toolchain.BootManagerServicing
        bootSignatureChain   = $BootSignatureChain
        scratchSpaceMiB      = 512
        appVersion           = $AppVersion
        packages             = @($Toolchain.OrderedCabNames)
        drivers              = @($InjectedDrivers)
        targetOsMatrix       = $osCompatibilityMatrix
        totalFileCount       = $filesList.Count
        totalPayloadBytes    = $totalBytes
        files                = $filesList.ToArray()
    }

    $jsonText = ($manifestObj | ConvertTo-Json -Depth 8)
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($manifestPath, $jsonText, $utf8NoBom)

    $manifestSha256 = Get-SysBackFileSha256Hex -LiteralPath $manifestPath
    return [PSCustomObject]@{
        ManifestPath   = $manifestPath
        ManifestSha256 = $manifestSha256
        TotalFileCount = $filesList.Count
        TotalBytes     = $totalBytes
    }
}

function Test-SysBackPayloadTree {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$PayloadRoot,

        [Parameter(Mandatory = $true)]
        [string]$ExpectedManifestSha256
    )

    if ($ExpectedManifestSha256 -notmatch '^[0-9a-fA-F]{64}$') {
        throw "ExpectedManifestSha256 must be a 64-character hex SHA-256 digest."
    }

    Assert-SysBackPayloadFilesValid -PayloadRoot $PayloadRoot -RequireBootLayout

    $rootFull = [System.IO.Path]::GetFullPath($PayloadRoot).TrimEnd('\', '/')
    $manifestPath = Join-Path $rootFull "payload.json"
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw "payload.json is missing from '$rootFull'."
    }

    $actualManifestSha = Get-SysBackFileSha256Hex -LiteralPath $manifestPath
    if ($actualManifestSha -ne $ExpectedManifestSha256.ToLowerInvariant()) {
        throw "payload.json SHA-256 digest mismatch: expected '$($ExpectedManifestSha256.ToLowerInvariant())', actual '$actualManifestSha'."
    }

    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $expectedMap = @{}
    foreach ($entry in $manifest.files) {
        $rel = [string]$entry.relativePath
        if ([string]::IsNullOrWhiteSpace($rel) -or $rel.Contains("..") -or [System.IO.Path]::IsPathRooted($rel)) {
            throw "Unsafe relativePath '$rel' in payload.json."
        }
        $expectedMap[$rel.ToLowerInvariant()] = $entry
    }

    $actualFiles = Get-ChildItem -LiteralPath $rootFull -Recurse -File -Force |
        Where-Object { $_.FullName -ne $manifestPath }

    if ($actualFiles.Count -ne $expectedMap.Count) {
        throw "Payload file count mismatch: payload.json lists $($expectedMap.Count) files, directory contains $($actualFiles.Count) files."
    }

    foreach ($af in $actualFiles) {
        $relForward = $af.FullName.Substring($rootFull.Length).TrimStart('\', '/').Replace('\', '/')
        $key = $relForward.ToLowerInvariant()
        if (-not $expectedMap.ContainsKey($key)) {
            throw "Unexpected unlisted file '$relForward' found in payload directory."
        }
        $spec = $expectedMap[$key]
        if ([int64]$spec.sizeBytes -ne $af.Length) {
            throw "File size mismatch for '$relForward': expected $($spec.sizeBytes), actual $($af.Length)."
        }
        $fileSha = Get-SysBackFileSha256Hex -LiteralPath $af.FullName
        if ($fileSha -ne ([string]$spec.sha256).ToLowerInvariant()) {
            throw "File SHA-256 mismatch for '$relForward': expected $($spec.sha256), actual $fileSha."
        }
    }

    return $true
}

function Invoke-SysBackAdkBatchScript {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$ScriptPath,

        [AllowEmptyCollection()]
        [string[]]$Arguments = @(),

        [hashtable]$EnvironmentOverrides = @{}
    )

    if (-not (Test-Path -LiteralPath $ScriptPath -PathType Leaf)) {
        throw "ADK batch script does not exist: '$ScriptPath'."
    }

    $quotedArgs = New-Object System.Collections.Generic.List[string]
    foreach ($arg in $Arguments) {
        if ([string]::IsNullOrEmpty($arg)) { continue }
        if ($arg -match '[\s\(\)&^|<>"]') {
            $escaped = $arg.Replace('"', '\"')
            $quotedArgs.Add("`"$escaped`"")
        }
        else {
            $quotedArgs.Add($arg)
        }
    }

    $argTail = if ($quotedArgs.Count -gt 0) { " " + ($quotedArgs -join " ") } else { "" }

    # Use System.Diagnostics.ProcessStartInfo directly instead of PowerShell 5.1 '& cmd.exe',
    # bypassing PowerShell 5.1 NativeCommandParameterBinder double-quote mangling on 'C:\Program Files (x86)\...' paths.
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = if ($env:ComSpec) { $env:ComSpec } else { Join-Path $env:SystemRoot "System32\cmd.exe" }
    $psi.Arguments = "/d /s /c `"`"$ScriptPath`"$argTail`""
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true

    foreach ($key in $EnvironmentOverrides.Keys) {
        $psi.EnvironmentVariables[[string]$key] = [string]$EnvironmentOverrides[$key]
    }

    $proc = [System.Diagnostics.Process]::Start($psi)
    if ($null -eq $proc) {
        throw "Failed to start cmd.exe for batch script '$ScriptPath'."
    }

    try {
        $stdOutTask = $proc.StandardOutput.ReadToEndAsync()
        $stdErrTask = $proc.StandardError.ReadToEndAsync()
        $proc.WaitForExit()
        $stdOut = $stdOutTask.GetAwaiter().GetResult()
        $stdErr = $stdErrTask.GetAwaiter().GetResult()

        return [PSCustomObject]@{
            ExitCode       = $proc.ExitCode
            StandardOutput = $stdOut
            StandardError  = $stdErr
        }
    }
    finally {
        $proc.Dispose()
    }
}

Export-ModuleMember -Function @(
    "Get-SysBackFileSha256Hex",
    "Get-SysBackWimXmlMetadata",
    "Assert-SysBackToolchainVersionMatch",
    "Resolve-SysBackPeToolchain",
    "Assert-SysBackRePublishDirectoryValid",
    "Assert-SysBackPayloadFilesValid",
    "Assert-SysBackBcdTextPortable",
    "Assert-SysBackPayloadBcdPortable",
    "New-SysBackStartnetCmdContent",
    "New-SysBackPayloadManifest",
    "Test-SysBackPayloadTree",
    "Invoke-SysBackAdkBatchScript"
)
