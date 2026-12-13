<#
.SYNOPSIS
    Builds and signs an EchoDiar Windows release inside the Windows VM (Windows PowerShell 5.1): the local
    counterpart of .github/workflows/windows-release.yml, driven by windows/scripts/vm-release.sh on the Mac.

.DESCRIPTION
    Four steps, one per run:

    -Step build (no secret; run with -File from the tools mirror Z:\Downloads\EchoDiarRelease-tools\windows\scripts):
        Extracts Z:\Downloads\EchoDiarRelease-src\<Tag>-<sha7>.tar (a git archive of the release commit's windows/)
        into fresh C:\Build\EchoDiar\release\sideload\src (and ...\store\src for the Store variant), patches
        Package.appxmanifest as the workflow's package job does, builds the unsigned Release .msix for x64 and ARM64
        per variant with dotnet build, checks each with check-package.ps1 and stages
        C:\Build\EchoDiar\release\out\<Tag>\:
            unsigned\EchoDiar.App_<X.Y.Z.0>_x64.msix      sideload, unsigned
            unsigned\EchoDiar.App_<X.Y.Z.0>_arm64.msix    sideload, unsigned
            unsigned\store\EchoDiar_<X.Y.Z.0>_x64_arm64.msixupload   (Store variant only; unsigned, Partner Center signs)
            unsigned\built-from.txt                       the release commit (written last)
            appinstaller.template                         the tag's windows/packaging/EchoDiar.appinstaller.template
        The Store variant is built only when -StoreName, -StorePublisher and -StorePublisherDisplayName are given.

    -Step sign (the only step that sees the release key; run through the Mac's [scriptblock]::Create bootstrap, so
    every path is absolute): reads the PFX (base64) and its password from $env:ECHODIAR_PFX_B64 and
    $env:ECHODIAR_PFX_PASSWORD into locals and clears both from the process environment before any child process
    starts; refuses to run while the previous key-store baseline is not checked clean; records a key-store baseline
    (names only) in C:\Build\EchoDiar\release\keystore-baseline.json, with the sign's end time added in finally (the
    sign window); checks the certificate (subject = -Publisher, DER SHA-256 = -PinSha256) in memory with an
    ephemeral key; writes the PFX
    into an ACL'd C:\Build\EchoDiar\release\key-<guid>\ only for signtool; signs copies of both .msix, bundles and
    signs the bundle, exports EchoDiar.cer, renders EchoDiar.appinstaller and SHA256SUMS-windows.txt, and copies
    them to a fresh Z:\Downloads\.EchoDiarRelease-out\<Tag>.partial\ (+ store\ with the .msixupload when built).
    The key folder is deleted in finally.

    -Step check-clean (always run by the Mac after sign): stops a live sign step (after up to 60 s), deletes every
    release\key-* folder and every *.pfx / *.p12 under C:\Build\EchoDiar and $env:TEMP, deletes the release
    certificate from CurrentUser\My and the key-store files that are new since the baseline and created in its sign
    window (from 1 min before the baseline to 1 min after the sign's end, or 35 min after the baseline when the end
    was not recorded: the sign exec's default timeout is 30 min), per-user and machine-wide alike, and fails (exit 1)
    when any of them remains. New key-store files created before the window belong to other jobs in the VM: listed as
    "not ours", never deleted or counted (another job's key file created inside the window is deleted as ours). New
    ones created after the window, or any new one when the wall clock and the uptime disagree since the baseline (a
    guest clock step or a reboot), are never deleted either, but fail the check: they may hold the key. A sign step
    that is still alive after being stopped fails the check too.
    Manual recovery: if check-clean keeps failing, inspect the files it lists, then remove
    C:\Build\EchoDiar\release\keystore-baseline.json by hand. A window marked invalid can also come from a VM that
    was suspended and resumed, or rebooted, between the sign and the check, not only from a clock step.

    -Step clean: removes C:\Build\EchoDiar\release\out\<Tag> and the variant trees release\sideload and
    release\store (sources, bin, obj, packages); keeps C:\Build\EchoDiar\nuget. Holds the lock; refuses while any
    build process runs.

    Lock: C:\Build\EchoDiar\.lock in vm-build.ps1's format ("<PID> <process start time>"), shared with the dev
    builds; the step holding it is recorded beside it in C:\Build\EchoDiar\.lock-step ("<PID> <start time> <step>").
    Any failure throws and the script exits 1.

.PARAMETER Step
    build, sign, check-clean or clean.

.PARAMETER Tag
    The release tag vX.Y.Z (build, sign, clean).

.PARAMETER Sha
    The release commit, 40 lowercase hex characters (build, sign).

.PARAMETER Version
    X.Y.Z, the tag without its v (build, sign).

.PARAMETER Publisher
    The release certificate subject = the sideload Identity Publisher, e.g. "CN=Anh-Thi Dinh" (build, sign).

.PARAMETER StoreName
    The Store Identity Name (build; the Store variant needs all three Store values).

.PARAMETER StorePublisher
    The Store Identity Publisher, CN=<GUID> (build).

.PARAMETER StorePublisherDisplayName
    The Store PublisherDisplayName (build).

.PARAMETER PinSha256
    The SHA-256 of the release certificate's DER, 64 hex characters (sign).

.PARAMETER BundleUri
    The feed's MainBundle Uri: https://github.com/<repo>/releases/download/<Tag>/EchoDiar_<X.Y.Z.0>.msixbundle (sign).

.PARAMETER AppInstallerUri
    The feed's own Uri, https://echodiar.coprimal.dev/windows/EchoDiar.appinstaller (sign).
#>
param(
    [string] $Step,
    [string] $Tag,
    [string] $Sha,
    [string] $Version,
    [string] $Publisher,
    [string] $StoreName,
    [string] $StorePublisher,
    [string] $StorePublisherDisplayName,
    [string] $PinSha256,
    [string] $BundleUri,
    [string] $AppInstallerUri
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# Absolute paths only: under [scriptblock]::Create (the sign step) $PSScriptRoot is empty.
$root = 'C:\Build\EchoDiar'
$releaseRoot = 'C:\Build\EchoDiar\release'
$outRoot = 'C:\Build\EchoDiar\release\out'
$lock = 'C:\Build\EchoDiar\.lock'
$lockStep = 'C:\Build\EchoDiar\.lock-step'
$baselinePath = 'C:\Build\EchoDiar\release\keystore-baseline.json'
$tarRoot = 'Z:\Downloads\EchoDiarRelease-src'
$toolsScripts = 'Z:\Downloads\EchoDiarRelease-tools\windows\scripts'
$macOut = 'Z:\Downloads\.EchoDiarRelease-out'
$identity = 'dinh.thi.EchoDiar'
$timestampUrl = 'http://timestamp.digicert.com'
$utf8 = New-Object Text.UTF8Encoding($false)

# --- helpers ---------------------------------------------------------------------------------------------------

function Invoke-Step([string] $name, [scriptblock] $block) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $global:LASTEXITCODE = 0
    & $block
    if ($global:LASTEXITCODE -ne 0) { throw "$name failed (exit $global:LASTEXITCODE)" }
    '==> {0}: {1:N1} s' -f $name, $sw.Elapsed.TotalSeconds
}

function Read-Utf8([string] $path) { return [IO.File]::ReadAllText($path, $utf8) }

function Write-Utf8([string] $path, [string] $text) { [IO.File]::WriteAllText($path, $text, $utf8) }

function Remove-Tree([string] $path) {
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
}

function New-Dir([string] $path) { New-Item -ItemType Directory -Force -Path $path | Out-Null }

function Get-Sha256Hex([byte[]] $bytes) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return (($sha.ComputeHash($bytes) | ForEach-Object { $_.ToString('x2') }) -join '') } finally { $sha.Dispose() }
}

function Get-FileSha256([string] $path) {
    $sha = [Security.Cryptography.SHA256]::Create()
    $fs = [IO.File]::OpenRead($path)
    try { return (($sha.ComputeHash($fs) | ForEach-Object { $_.ToString('x2') }) -join '') } finally { $fs.Dispose(); $sha.Dispose() }
}

# A single-line, non-empty value.
function Assert-Text([string] $name, [string] $value) {
    if (-not $value) { throw "-$name is required for -Step $Step" }
    if ($value -match '[\r\n]') { throw "-$name holds a line break" }
}

# Tag, Sha and Version; returns the 4-part package version X.Y.Z.0.
function Assert-Release {
    Assert-Text 'Tag' $Tag
    if ($Tag -cnotmatch '^v(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})$') {
        throw "-Tag must be vX.Y.Z (X, Y, Z = 0-65535, no leading zeros), not '$Tag'"
    }
    foreach ($part in $Matches[1], $Matches[2], $Matches[3]) {
        if ([int]$part -gt 65535) { throw "version part $part of '$Tag' is above 65535" }
    }
    Assert-Text 'Sha' $Sha
    if ($Sha -cnotmatch '^[0-9a-f]{40}$') { throw "-Sha must be 40 lowercase hex characters, not '$Sha'" }
    Assert-Text 'Version' $Version
    if ($Version -cne $Tag.Substring(1)) { throw "-Version '$Version' is not the tag $Tag without its v" }
    return "$Version.0"
}

function Assert-Publisher {
    Assert-Text 'Publisher' $Publisher
    if ($Publisher -eq 'CN=EchoDiar Dev') { throw '-Publisher must be the release certificate subject, not CN=EchoDiar Dev' }
    # vm-release.sh's whitelist: the value travels in a single-quoted literal of the sign bootstrap.
    if ($Publisher -cnotmatch '^CN=[A-Za-z0-9 .,_-]+$') { throw ('-Publisher must match ^CN=[A-Za-z0-9 .,_-]+$, not ''' + $Publisher + '''') }
}

# --- lock (vm-build.ps1's format, shared with the dev builds) ---------------------------------------------------

function Get-LockInfo {
    $info = @{ Exists = $false; Live = $false; Pid = 0; Raw = ''; Step = ''; Process = $null }
    if (-not (Test-Path -LiteralPath $lock)) { return $info }
    $info.Exists = $true
    $info.Raw = "$(Get-Content -LiteralPath $lock -Raw)".Trim()
    $parts = $info.Raw -split ' ', 2
    $lockPid = 0
    if ($parts.Count -eq 2 -and [int]::TryParse($parts[0], [ref]$lockPid)) {
        $info.Pid = $lockPid
        $proc = Get-Process -Id $lockPid -ErrorAction SilentlyContinue
        if ($proc -and $proc.StartTime.ToString('o') -eq $parts[1]) { $info.Live = $true; $info.Process = $proc }
    }
    # The step is trusted only when the sidecar names the same PID and start time as the lock.
    if (Test-Path -LiteralPath $lockStep) {
        $side = "$(Get-Content -LiteralPath $lockStep -Raw)".Trim()
        if ($info.Raw -and $side.StartsWith($info.Raw + ' ')) { $info.Step = $side.Substring($info.Raw.Length + 1) }
    }
    return $info
}

function Assert-LockFree {
    $info = Get-LockInfo
    if ($info.Live) {
        $what = if ($info.Step) { "release $($info.Step) step" } else { 'EchoDiar build' }
        throw "busy: another $what (PID $($info.Pid)) is running"
    }
    if ($info.Exists) { "==> replacing stale lock ($($info.Raw))" }
}

# Takes the lock (call Assert-LockFree first); returns the lock text for Exit-Lock.
function Enter-Lock([string] $stepName) {
    New-Dir $root
    $me = Get-Process -Id $PID
    $mine = "$PID $($me.StartTime.ToString('o'))"
    Set-Content -LiteralPath $lockStep -Value "$mine $stepName" -NoNewline
    Set-Content -LiteralPath $lock -Value $mine -NoNewline
    return $mine
}

function Exit-Lock([string] $mine) {
    if (-not $mine) { return }
    if ((Test-Path -LiteralPath $lock) -and "$(Get-Content -LiteralPath $lock -Raw)".Trim() -eq $mine) {
        Remove-Item -LiteralPath $lock -Force
    }
    if ((Test-Path -LiteralPath $lockStep) -and "$(Get-Content -LiteralPath $lockStep -Raw)".StartsWith($mine + ' ')) {
        Remove-Item -LiteralPath $lockStep -Force
    }
}

# Build processes: with -OthersOnly, those whose command line names C:\Build\EchoDiar are ours and allowed.
function Assert-NoBuildProcess([switch] $OthersOnly) {
    $procs = @(Get-CimInstance Win32_Process | Where-Object {
            $_.Name -match '^(MSBuild|dotnet|VBCSCompiler|cargo|rustc|link)\.exe$' -and -not (
                $OthersOnly -and $_.CommandLine -and $_.CommandLine.IndexOf($root, [StringComparison]::OrdinalIgnoreCase) -ge 0)
        })
    if ($procs.Count -gt 0) {
        throw "busy: build process(es) running: $(($procs | ForEach-Object { "$($_.Name) $($_.ProcessId)" }) -join ', ')"
    }
}

# --- Windows SDK tools (the workflow's "Find SDK tools", native arm64 first on an ARM64 host) --------------------

function Get-SdkTool([string[]] $names) {
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $arches = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { @('arm64', 'x64') } else { @('x64') }
    $versions = @(if (Test-Path -LiteralPath $kits) {
            Get-ChildItem -LiteralPath $kits -Directory -Filter '10.*' | Sort-Object { [version]$_.Name } -Descending
        })
    foreach ($v in $versions) {
        foreach ($a in $arches) {
            $bin = Join-Path $v.FullName $a
            if (@($names | Where-Object { -not (Test-Path -LiteralPath (Join-Path $bin $_)) }).Count -eq 0) {
                $tools = @{}
                foreach ($n in $names) { $tools[$n] = Join-Path $bin $n }
                Write-Host "SDK tools: $bin"
                return $tools
            }
        }
    }
    throw "$($names -join ' and ') not found under $kits"
}

# --- package checks ----------------------------------------------------------------------------------------------

# The workflow's "Check bundle": Identity Name, Version and Publisher, x64 and arm64 application packages at the
# version, signed (AppxSignature.p7x) or not.
function Test-Bundle([string] $path, [string] $name, [string] $version4, [string] $publisher, [bool] $signed) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $names = @($zip.Entries | ForEach-Object FullName)
        $hasSig = $names -contains 'AppxSignature.p7x'
        if ($signed -and -not $hasSig) { throw "$path is not signed (no AppxSignature.p7x)" }
        if (-not $signed -and $hasSig) { throw "$path is signed: the Store bundle must be unsigned" }
        $reader = New-Object IO.StreamReader($zip.GetEntry('AppxMetadata/AppxBundleManifest.xml').Open())
        try { [xml]$manifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
    } finally { $zip.Dispose() }
    $id = $manifest.Bundle.Identity
    $n = $id.GetAttribute('Name'); $v = $id.GetAttribute('Version'); $p = $id.GetAttribute('Publisher')
    "Bundle: $n $v '$p'"
    if ($n -ne $name) { throw "Bundle Name $n, expected $name" }
    if ($v -ne $version4) { throw "Bundle Version $v, expected $version4" }
    if ($p -ne $publisher) { throw "Bundle Publisher '$p', expected '$publisher'" }
    $arches = @($manifest.Bundle.Packages.Package | Where-Object { $_.GetAttribute('Type') -eq 'application' } |
        ForEach-Object { "$($_.GetAttribute('Architecture'))/$($_.GetAttribute('Version'))" } | Sort-Object)
    "Packages: $($arches -join ', ')"
    if (($arches -join ',') -ne "arm64/$version4,x64/$version4") { throw "Bundle packages: $($arches -join ', ')" }
}

# The files directly in $dir (recursive names relative to it) must be exactly $expected, and no private key.
function Assert-FileSet([string] $dir, [string[]] $expected, [string] $what) {
    $all = @(Get-ChildItem -LiteralPath $dir -Recurse -Force -File)
    if (@($all | Where-Object { $_.Extension -in '.pfx', '.p12' }).Count -gt 0) { throw "Private key in $what" }
    $actual = @($all | ForEach-Object { $_.FullName.Substring($dir.Length + 1) } | Sort-Object)
    $want = @($expected | Sort-Object)
    if (($actual -join '|') -ne ($want -join '|')) { throw "$what files: $($actual -join ', '); expected: $($want -join ', ')" }
}

# --- build -------------------------------------------------------------------------------------------------------

# The workflow's "Patch manifest identity", for one extracted tree. UTF-8 in and out (no BOM), as pwsh does there.
function Update-Manifest([string] $path, [string] $version4, [string] $publisher, [bool] $store) {
    $xml = Read-Utf8 $path
    $attrs = [ordered]@{ Version = $version4; Publisher = $publisher }
    if ($store) { $attrs.Name = $StoreName }
    foreach ($attr in $attrs.GetEnumerator()) {
        $pattern = '(<Identity\b[^>]*?\b' + $attr.Key + '=")[^"]*(")'
        if ($xml -notmatch $pattern) { throw "Identity $($attr.Key) not found in $path" }
        $value = [Security.SecurityElement]::Escape($attr.Value)
        $xml = [regex]::Replace($xml, $pattern, { param($m) $m.Groups[1].Value + $value + $m.Groups[2].Value }.GetNewClosure())
    }
    if ($store) {
        $pattern = '(<PublisherDisplayName>)[^<]*(</PublisherDisplayName>)'
        if ($xml -notmatch $pattern) { throw "PublisherDisplayName not found in $path" }
        $value = [Security.SecurityElement]::Escape($StorePublisherDisplayName)
        $xml = [regex]::Replace($xml, $pattern, { param($m) $m.Groups[1].Value + $value + $m.Groups[2].Value }.GetNewClosure())
        # Tolerant: a manifest without the capability stays as it is.
        $xml = [regex]::Replace($xml, '[ \t]*<rescap:Capability\s+Name="packageManagement"\s*/>[ \t]*\r?\n?', '')
    }
    Write-Utf8 $path $xml
    $doc = [xml]$xml
    $id = $doc.Package.Identity
    "Identity: $($id.GetAttribute('Name')) $($id.GetAttribute('Version')) '$($id.GetAttribute('Publisher'))'"
    if ($store) {
        "PublisherDisplayName: '$($doc.Package.Properties.PublisherDisplayName)'"
        if ($xml -match 'Name="packageManagement"') { throw "packageManagement capability left in $path" }
    }
}

function Invoke-Build {
    $version4 = Assert-Release
    Assert-Publisher
    $storeValues = @($StoreName, $StorePublisher, $StorePublisherDisplayName | Where-Object { $_ })
    if ($storeValues.Count -ne 0 -and $storeValues.Count -ne 3) {
        throw 'The Store variant needs all of -StoreName, -StorePublisher and -StorePublisherDisplayName (or none)'
    }
    $withStore = $storeValues.Count -eq 3
    if ($withStore) {
        Assert-Text 'StoreName' $StoreName
        Assert-Text 'StorePublisher' $StorePublisher
        Assert-Text 'StorePublisherDisplayName' $StorePublisherDisplayName
    }
    $tar = Join-Path $tarRoot "$Tag-$($Sha.Substring(0, 7)).tar"
    if (-not (Test-Path -LiteralPath $tar -PathType Leaf)) { throw "No sources at ${tar}: run windows/scripts/vm-release.sh build on the Mac" }
    $scripts = if ($PSScriptRoot) { $PSScriptRoot } else { $toolsScripts }
    $checkPackage = Join-Path $scripts 'check-package.ps1'
    if (-not (Test-Path -LiteralPath $checkPackage -PathType Leaf)) { throw "No $checkPackage" }

    $env:Path = "$env:Path;C:\Program Files\dotnet"
    # The trailing backslash is required (vm-build.ps1): without it LLamaSharp's other-platform natives leak into
    # the package map and MakeAppx fails.
    $env:NUGET_PACKAGES = 'C:\Build\EchoDiar\nuget\'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'
    $env:GIT_CONFIG_COUNT = '1'
    $env:GIT_CONFIG_KEY_0 = 'core.autocrlf'
    $env:GIT_CONFIG_VALUE_0 = 'false'

    # Refusals come before the lock and the try: they must not shut down another build's servers in finally.
    Assert-LockFree
    Assert-NoBuildProcess -OthersOnly
    $mine = Enter-Lock 'build'
    try {
        $total = [Diagnostics.Stopwatch]::StartNew()
        $outTag = Join-Path $outRoot $Tag
        $unsigned = Join-Path $outTag 'unsigned'
        Set-Location $root
        Remove-Tree $outTag
        New-Dir $unsigned
        $makeAppx = $null
        $variants = @('sideload') + @(if ($withStore) { 'store' })
        foreach ($variant in $variants) {
            $vroot = Join-Path $releaseRoot $variant
            $src = Join-Path $vroot 'src'
            Set-Location $root
            Invoke-Step "fresh $variant tree" {
                Remove-Tree $vroot
                New-Dir $src
                & "$env:SystemRoot\System32\tar.exe" -xf $tar -C $src
            }
            $win = Join-Path $src 'windows'
            $manifest = Join-Path $win 'src\EchoDiar.App\Package.appxmanifest'
            if (-not (Test-Path -LiteralPath $manifest)) { throw "$tar has no windows/src/EchoDiar.App/Package.appxmanifest" }
            if ($variant -eq 'sideload') {
                Copy-Item -LiteralPath (Join-Path $win 'packaging\EchoDiar.appinstaller.template') -Destination (Join-Path $outTag 'appinstaller.template')
            }
            $publisher = if ($variant -eq 'store') { $StorePublisher } else { $Publisher }
            Update-Manifest $manifest $version4 $publisher ($variant -eq 'store')
            [xml]$props = Read-Utf8 (Join-Path $win 'Directory.Packages.props')
            $node = $props.SelectSingleNode("//PackageVersion[@Include='org.k2fsa.sherpa.onnx']")
            $sherpa = if ($node) { $node.GetAttribute('Version') }
            if (-not $sherpa) { throw 'org.k2fsa.sherpa.onnx version not found in windows/Directory.Packages.props' }

            # global.json lives in windows/: dotnet picks the SDK from the current folder.
            Set-Location $win
            foreach ($arch in @('x64', 'arm64')) {
                $platform = if ($arch -eq 'arm64') { 'ARM64' } else { 'x64' }
                $pkgDir = Join-Path $vroot "pkg\$arch"
                Remove-Tree $pkgDir
                # Forward slashes: a trailing backslash before a quote would escape it on the command line.
                $pkgDirArg = ($pkgDir -replace '\\', '/') + '/'
                Invoke-Step "build $variant $arch" {
                    dotnet build src\EchoDiar.App\EchoDiar.App.csproj -nologo -v:minimal --nodeReuse:false `
                        -p:UseSharedCompilation=false -c Release "-p:Platform=$platform" -r "win-$arch" `
                        -p:GenerateAppxPackageOnBuild=true -p:UapAppxPackageBuildMode=SideloadOnly -p:AppxBundle=Never `
                        -p:AppxPackageSigningEnabled=false "-p:AppxPackageDir=$pkgDirArg"
                }
                $msix = @(Get-ChildItem -LiteralPath $pkgDir -Recurse -File -Filter '*.msix' |
                    Where-Object { $_.FullName -notmatch '\\Dependencies\\' })
                if ($msix.Count -ne 1) { throw "Expected one .msix under $pkgDir, found $($msix.Count)" }
                Invoke-Step "check $variant $arch" {
                    & $checkPackage -Msix $msix[0].FullName -Arch $arch -Version $version4 -Publisher $publisher `
                        -SherpaVersion $sherpa -NuGetRoot 'C:\Build\EchoDiar\nuget'
                }
                $dest = if ($variant -eq 'store') { Join-Path $outTag 'store-msix' } else { $unsigned }
                New-Dir $dest
                Copy-Item -LiteralPath $msix[0].FullName -Destination $dest
                "==> $variant ${arch}: $($msix[0].Name)"
            }
        }

        if ($withStore) {
            # The workflow's store job: the two Store packages bundled unsigned, the bundle zipped alone into the
            # .msixupload.
            if (-not $makeAppx) { $makeAppx = (Get-SdkTool @('makeappx.exe'))['makeappx.exe'] }
            $storeMsix = Join-Path $outTag 'store-msix'
            $bundleDir = Join-Path $outTag 'store-bundle'
            $storeOut = Join-Path $unsigned 'store'
            $bundleName = "EchoDiar_${version4}_x64_arm64.msixbundle"
            $uploadName = "EchoDiar_${version4}_x64_arm64.msixupload"
            $msix = @(Get-ChildItem -LiteralPath $storeMsix -File -Filter '*.msix')
            if ($msix.Count -ne 2) { throw "Expected two Store .msix in $storeMsix, found $($msix.Count)" }
            New-Dir $bundleDir
            New-Dir $storeOut
            $bundle = Join-Path $bundleDir $bundleName
            Invoke-Step 'store bundle' { & $makeAppx bundle /d $storeMsix /p $bundle /bv $version4 /o }
            Test-Bundle $bundle $StoreName $version4 $StorePublisher $false
            $upload = Join-Path $storeOut $uploadName
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            [IO.Compression.ZipFile]::CreateFromDirectory($bundleDir, $upload)
            $zip = [IO.Compression.ZipFile]::OpenRead($upload)
            try { $entries = @($zip.Entries | ForEach-Object FullName) } finally { $zip.Dispose() }
            if (($entries -join '|') -ne $bundleName) { throw "$uploadName holds $($entries -join ', '), expected only $bundleName" }
            Remove-Tree $bundleDir
            Remove-Tree $storeMsix
        }

        $expected = @("EchoDiar.App_${version4}_x64.msix", "EchoDiar.App_${version4}_arm64.msix")
        if ($withStore) { $expected += "store\EchoDiar_${version4}_x64_arm64.msixupload" }
        Assert-FileSet $unsigned $expected 'Unsigned build'
        # Last: marks a complete build of this commit for the sign step.
        Write-Utf8 (Join-Path $unsigned 'built-from.txt') $Sha
        Get-ChildItem -LiteralPath $unsigned -Recurse -File | ForEach-Object { '{0}  {1:N0} bytes' -f $_.FullName.Substring($unsigned.Length + 1), $_.Length }
        '==> build {0} ({1}): {2:N1} min' -f $Tag, $Sha, $total.Elapsed.TotalMinutes
    } finally {
        Set-Location $root
        # No MSBuild or VBCSCompiler server is left behind (the sign step refuses to run beside one).
        try { dotnet build-server shutdown | Out-Null } catch { }
        $global:LASTEXITCODE = 0
        Exit-Lock $mine
    }
}

# --- key stores (names only, never key material) -----------------------------------------------------------------

function Get-KeyStoreState {
    $folders = @(
        (Join-Path $env:APPDATA 'Microsoft\Crypto\RSA'),
        (Join-Path $env:APPDATA 'Microsoft\Crypto\Keys'),
        (Join-Path $env:ProgramData 'Microsoft\Crypto\RSA\MachineKeys'),
        (Join-Path $env:ProgramData 'Microsoft\Crypto\Keys')
    )
    $files = @()
    foreach ($folder in $folders) {
        if (Test-Path -LiteralPath $folder) {
            $files += @(Get-ChildItem -LiteralPath $folder -Recurse -Force -File -ErrorAction Stop | ForEach-Object FullName)
        }
    }
    $store = New-Object Security.Cryptography.X509Certificates.X509Store('My', 'CurrentUser')
    $store.Open('ReadOnly')
    try { $thumbs = @($store.Certificates | ForEach-Object Thumbprint) } finally { $store.Close() }
    return @{ files = @($files | Sort-Object); certs = @($thumbs | Sort-Object) }
}

# checked: a check-clean pass compared the key stores with it; a later check-clean does not compare again, so a
# baseline left by an earlier sign never makes it delete key files created since (a sign writes a fresh one).
# ended: when the sign step finished (null while it runs, or when it was stopped before its finally).
function Save-Baseline($state, [string] $thumbprint, [bool] $checked = $false) {
    $json = [ordered]@{
        created           = if ($state.created) { $state.created } else { (Get-Date).ToString('o') }
        ended             = if ($state.ended) { $state.ended } else { $null }
        createdUptime     = if ($null -ne $state.createdUptime) { $state.createdUptime } else { $null }
        endedUptime       = if ($null -ne $state.endedUptime) { $state.endedUptime } else { $null }
        checked           = $checked
        releaseThumbprint = $thumbprint
        files             = @($state.files)
        certs             = @($state.certs)
    } | ConvertTo-Json -Depth 3
    New-Dir $releaseRoot
    Write-Utf8 $baselinePath $json
}

# --- sign --------------------------------------------------------------------------------------------------------

function Invoke-Sign {
    # The secrets first: into locals, out of the process environment before any child process (signtool, makeappx)
    # could inherit them. Never printed, never written anywhere but the PFX in the key folder.
    $pfxB64 = $env:ECHODIAR_PFX_B64
    $pfxPassword = $env:ECHODIAR_PFX_PASSWORD
    foreach ($name in 'ECHODIAR_PFX_B64', 'ECHODIAR_PFX_PASSWORD') {
        [Environment]::SetEnvironmentVariable($name, $null, 'Process')
        Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue
    }
    $pfxBytes = $null
    $keyDir = $null
    $mine = $null
    # Set once this step wrote its own baseline: only then does finally record the sign's end in it.
    $baseline = $null
    $thumbprint = $null
    try {
        # Every check that needs no key comes before the lock and before anything is written.
        $version4 = Assert-Release
        Assert-Publisher
        Assert-Text 'PinSha256' $PinSha256
        if ($PinSha256 -notmatch '^[0-9a-fA-F]{64}$') { throw '-PinSha256 must be 64 hex characters' }
        $pin = $PinSha256.ToLowerInvariant()
        $bundleName = "EchoDiar_$version4.msixbundle"
        Assert-Text 'BundleUri' $BundleUri
        if (-not $BundleUri.StartsWith('https://') -or -not $BundleUri.EndsWith("/$Tag/$bundleName")) {
            throw "-BundleUri must be https://.../$Tag/$bundleName, not '$BundleUri'"
        }
        Assert-Text 'AppInstallerUri' $AppInstallerUri
        if (-not $AppInstallerUri.StartsWith('https://') -or -not $AppInstallerUri.EndsWith('/EchoDiar.appinstaller')) {
            throw "-AppInstallerUri must be https://.../EchoDiar.appinstaller, not '$AppInstallerUri'"
        }
        # A baseline not checked clean (check-clean failed or never ran) must not be replaced: the next check-clean
        # would take that run's leftover key files as known.
        if (Test-Path -LiteralPath $baselinePath) {
            $previous = Read-Utf8 $baselinePath | ConvertFrom-Json
            if ($previous.checked -ne $true) { throw "The last sign was not checked clean ($baselinePath): run check-clean first" }
        }
        if (-not $pfxB64) { throw 'ECHODIAR_PFX_B64 is not set' }
        if (-not $pfxPassword) { throw 'ECHODIAR_PFX_PASSWORD is not set' }
        try { $pfxBytes = [Convert]::FromBase64String($pfxB64) } catch { throw 'ECHODIAR_PFX_B64 is not valid base64' }
        $pfxB64 = $null
        $outTag = Join-Path $outRoot $Tag
        $unsigned = Join-Path $outTag 'unsigned'
        $builtFrom = Join-Path $unsigned 'built-from.txt'
        if (-not (Test-Path -LiteralPath $builtFrom)) { throw "No complete build of $Tag ($builtFrom): run the build step first" }
        if ((Read-Utf8 $builtFrom).Trim() -cne $Sha) { throw "$unsigned was built from $((Read-Utf8 $builtFrom).Trim()), not $Sha" }
        $msix = @(Get-ChildItem -LiteralPath $unsigned -File -Filter '*.msix')
        if ($msix.Count -ne 2) { throw "Expected two .msix (x64 and arm64) in $unsigned, found $($msix.Count)" }
        $template = Join-Path $outTag 'appinstaller.template'
        if (-not (Test-Path -LiteralPath $template)) { throw "No ${template}: run the build step first" }

        Assert-LockFree
        # Any build process, ours included: the build step shut its servers down.
        Assert-NoBuildProcess
        $mine = Enter-Lock 'sign'
        $total = [Diagnostics.Stopwatch]::StartNew()
        Get-ChildItem -LiteralPath $releaseRoot -Directory -Force -Filter 'key-*' | ForEach-Object {
            "==> removing old $($_.Name)"
            Remove-Item -LiteralPath $_.FullName -Recurse -Force
        }
        $tools = Get-SdkTool @('makeappx.exe', 'signtool.exe')
        $makeAppx = $tools['makeappx.exe']
        $signTool = $tools['signtool.exe']

        # Signing works on copies: signtool signs in place, and a failed sign must leave the unsigned build reusable.
        $work = Join-Path $outTag 'sign'
        $msixDir = Join-Path $work 'msix'
        $stage = Join-Path $work 'stage'
        Remove-Tree $work
        New-Dir $msixDir
        New-Dir $stage
        $msix | ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $msixDir }

        $baseline = Get-KeyStoreState
        # One start time for every save of this baseline: check-clean's sign window starts there.
        $baseline.created = (Get-Date).ToString('o')
        $baseline.createdUptime = Get-Uptime
        Save-Baseline $baseline $null
        "==> key-store baseline: $($baseline.files.Count) key files, $($baseline.certs.Count) certificates in CurrentUser\My"

        # The certificate, checked in memory with an ephemeral key (nothing persisted), then disposed.
        $flags = [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet
        $cert = [Security.Cryptography.X509Certificates.X509Certificate2]::new($pfxBytes, $pfxPassword, $flags)
        try {
            if ($cert.Subject -ne $Publisher) { throw "Certificate subject '$($cert.Subject)' is not the Publisher '$Publisher'" }
            $der = $cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert)
            $derHash = Get-Sha256Hex $der
            if ($derHash -ne $pin) { throw "Certificate SHA-256 $derHash is not the pin $pin" }
            if (-not $cert.HasPrivateKey) { throw 'The PFX holds no private key for its certificate' }
            $thumbprint = $cert.Thumbprint
            "Certificate: '$($cert.Subject)', thumbprint $thumbprint, expires $($cert.NotAfter.ToString('yyyy-MM-dd'))"
        } finally { $cert.Dispose() }
        Save-Baseline $baseline $thumbprint
        # Public certificate only.
        [IO.File]::WriteAllBytes((Join-Path $stage 'EchoDiar.cer'), $der)

        # The PFX, only for signtool: a folder only this user can open, created with its ACL in one call.
        $keyDir = Join-Path $releaseRoot ('key-' + [guid]::NewGuid().ToString('N'))
        $user = [Security.Principal.WindowsIdentity]::GetCurrent().User
        $acl = New-Object Security.AccessControl.DirectorySecurity
        $acl.SetAccessRuleProtection($true, $false)
        $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($user, 'FullControl', 'ContainerInherit, ObjectInherit', 'None', 'Allow')))
        [void][IO.Directory]::CreateDirectory($keyDir, $acl)
        $pfxPath = Join-Path $keyDir 'signing.pfx'
        [IO.File]::WriteAllBytes($pfxPath, $pfxBytes)
        [Array]::Clear($pfxBytes, 0, $pfxBytes.Length)
        $pfxBytes = $null
        "==> key written to $keyDir"

        foreach ($file in @(Get-ChildItem -LiteralPath $msixDir -File -Filter '*.msix')) {
            $path = $file.FullName
            Invoke-Step "sign $($file.Name)" { & $signTool sign /fd SHA256 /tr $timestampUrl /td SHA256 /f $pfxPath /p $pfxPassword $path }
        }
        $bundle = Join-Path $stage $bundleName
        # /bv: the bundle version is the package version (makeappx stamps a date-based one otherwise).
        Invoke-Step 'bundle' { & $makeAppx bundle /d $msixDir /p $bundle /bv $version4 /o }
        Invoke-Step "sign $bundleName" { & $signTool sign /fd SHA256 /tr $timestampUrl /td SHA256 /f $pfxPath /p $pfxPassword $bundle }
        # The key is no longer needed.
        $pfxPassword = $null
        Remove-Item -LiteralPath $keyDir -Recurse -Force
        $keyDir = $null
        '==> key removed'
        Test-Bundle $bundle $identity $version4 $Publisher $true

        # The workflow's "Render EchoDiar.appinstaller". CRLF like the feed CI ships (its checkout converts the
        # template's LF), UTF-8 without BOM.
        $text = (Read-Utf8 $template).Replace("`r`n", "`n").Replace("`n", "`r`n")
        $values = [ordered]@{
            '@VERSION@'          = $version4
            '@PUBLISHER@'        = $Publisher
            '@APPINSTALLER_URI@' = $AppInstallerUri
            '@BUNDLE_URI@'       = $BundleUri
        }
        foreach ($key in $values.Keys) { $text = $text.Replace($key, [Security.SecurityElement]::Escape($values[$key])) }
        if ($text -match '@[A-Z_]+@') { throw "Placeholder left in the .appinstaller: $($Matches[0])" }
        $feed = Join-Path $stage 'EchoDiar.appinstaller'
        Write-Utf8 $feed $text
        [xml]$doc = Read-Utf8 $feed
        $app = $doc.AppInstaller
        $main = $app.MainBundle
        $checks = [ordered]@{
            'AppInstaller Version'              = @($app.GetAttribute('Version'), $version4)
            'AppInstaller Uri'                  = @($app.GetAttribute('Uri'), $AppInstallerUri)
            'MainBundle Name'                   = @($main.GetAttribute('Name'), $identity)
            'MainBundle Publisher'              = @($main.GetAttribute('Publisher'), $Publisher)
            'MainBundle Version'                = @($main.GetAttribute('Version'), $version4)
            'MainBundle Uri'                    = @($main.GetAttribute('Uri'), $BundleUri)
            'OnLaunch HoursBetweenUpdateChecks' = @($app.UpdateSettings.OnLaunch.GetAttribute('HoursBetweenUpdateChecks'), '0')
        }
        foreach ($check in $checks.GetEnumerator()) {
            if ($check.Value[0] -ne $check.Value[1]) { throw "$($check.Key) is '$($check.Value[0])', expected '$($check.Value[1])'" }
        }
        if ($doc.GetElementsByTagName('AutomaticBackgroundTask').Count -ne 1) { throw 'No AutomaticBackgroundTask' }

        # GNU sha256sum format: lowercase hash, two spaces, name, LF.
        $lines = foreach ($name in @($bundleName, 'EchoDiar.appinstaller', 'EchoDiar.cer')) {
            "$(Get-FileSha256 (Join-Path $stage $name))  $name"
        }
        $sums = ($lines -join "`n") + "`n"
        Write-Utf8 (Join-Path $stage 'SHA256SUMS-windows.txt') $sums
        $sums
        $files = @($bundleName, 'EchoDiar.appinstaller', 'EchoDiar.cer', 'SHA256SUMS-windows.txt')
        Assert-FileSet $stage $files 'Release'

        # To the Mac: a fresh <Tag>.partial (a stale one must not survive), the four files and store\.
        $partial = Join-Path $macOut "$Tag.partial"
        $copies = @($files | ForEach-Object { @{ From = (Join-Path $stage $_); To = $_ } })
        $storeDir = Join-Path $unsigned 'store'
        if (Test-Path -LiteralPath $storeDir) {
            $upload = "EchoDiar_${version4}_x64_arm64.msixupload"
            Assert-FileSet $storeDir @($upload) 'Store'
            $copies += @{ From = (Join-Path $storeDir $upload); To = "store\$upload" }
        }
        Invoke-Step "copy to $partial" {
            Remove-Tree $partial
            New-Dir $partial
            foreach ($c in $copies) {
                $to = Join-Path $partial $c.To
                New-Dir (Split-Path -Parent $to)
                Copy-Item -LiteralPath $c.From -Destination $to
                if ((Get-Item -LiteralPath $to).Length -ne (Get-Item -LiteralPath $c.From).Length) { throw "Copy of $($c.To) is incomplete" }
            }
        }
        Assert-FileSet $partial @($copies | ForEach-Object { $_.To }) 'Out folder'
        Get-ChildItem -LiteralPath $partial -Recurse -File | ForEach-Object { '{0}  {1:N0} bytes' -f $_.FullName.Substring($partial.Length + 1), $_.Length }
        '==> sign {0}: {1:N1} s' -f $Tag, $total.Elapsed.TotalSeconds
    } finally {
        $pfxB64 = $null
        $pfxPassword = $null
        if ($pfxBytes) { [Array]::Clear($pfxBytes, 0, $pfxBytes.Length); $pfxBytes = $null }
        if ($keyDir -and (Test-Path -LiteralPath $keyDir)) { Remove-Item -LiteralPath $keyDir -Recurse -Force }
        # The sign window's end, still under the lock. Without it check-clean takes the baseline + 35 min.
        if ($baseline) {
            try {
                $baseline.ended = (Get-Date).ToString('o')
                $baseline.endedUptime = Get-Uptime
                Save-Baseline $baseline $thumbprint
            } catch { Write-Host "warning: cannot record the sign's end in ${baselinePath}: $($_.Exception.Message)" }
        }
        Exit-Lock $mine
    }
}

# --- check-clean -------------------------------------------------------------------------------------------------

function Find-KeyFile {
    $found = @()
    foreach ($dir in @($root, $env:TEMP)) {
        if (-not $dir -or -not (Test-Path -LiteralPath $dir)) { continue }
        $scanErrors = $null
        $found += @(Get-ChildItem -LiteralPath $dir -Recurse -Force -File -ErrorAction SilentlyContinue -ErrorVariable scanErrors |
            Where-Object { $_.Extension -in '.pfx', '.p12' } | ForEach-Object FullName)
        if ($scanErrors) { Write-Host "warning: $($scanErrors.Count) unreadable entries under $dir (first: $($scanErrors[0].Exception.Message))" }
    }
    return $found
}

function Find-KeyDir {
    if (-not (Test-Path -LiteralPath $releaseRoot)) { return @() }
    return @(Get-ChildItem -LiteralPath $releaseRoot -Directory -Force -Filter 'key-*' | ForEach-Object FullName)
}

function Remove-Leftover([string] $path) {
    for ($i = 1; $i -le 5; $i++) {
        try {
            if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
            "==> removed $path"
            return
        } catch {
            if ($i -eq 5) { Write-Host "warning: cannot remove ${path}: $($_.Exception.Message)"; return }
            Start-Sleep -Seconds 1
        }
    }
}

# An 'o' timestamp of the baseline (a string in Windows PowerShell 5.1's ConvertFrom-Json), in UTC.
function ConvertTo-UtcTime($value) {
    if ($value -is [DateTime]) { return $value.ToUniversalTime() }
    return [DateTimeOffset]::Parse([string]$value, [Globalization.CultureInfo]::InvariantCulture).UtcDateTime
}

# Seconds since the guest booted, from the performance counter: does not follow wall-clock steps.
function Get-Uptime { return [Diagnostics.Stopwatch]::GetTimestamp() / [double][Diagnostics.Stopwatch]::Frequency }

# The baseline's sign window, UTC: from 1 min before the baseline to 1 min after the sign's end (35 min after the
# baseline when the end was not recorded: the sign exec's timeout is at most 30 min). Valid only when the wall clock
# and the uptime agree (within 60 s) from the baseline to the sign's end and to now: a clock step or a reboot since
# makes the creation times meaningless.
function Get-SignWindow($baseline) {
    $created = ConvertTo-UtcTime $baseline.created
    $end = if ($baseline.ended) { ConvertTo-UtcTime $baseline.ended } else { $created.AddMinutes(35) }
    $valid = $null -ne $baseline.createdUptime
    if ($valid) {
        $up0 = [double]$baseline.createdUptime
        $upNow = Get-Uptime
        $valid = $upNow -ge $up0 -and
            [Math]::Abs(([DateTime]::UtcNow - $created).TotalSeconds - ($upNow - $up0)) -le 60
        if ($valid -and $baseline.ended) {
            $valid = $null -ne $baseline.endedUptime -and
                [Math]::Abs(($end - $created).TotalSeconds - ([double]$baseline.endedUptime - $up0)) -le 60
        }
    }
    return @{ Start = $created.AddMinutes(-1); End = $end.AddMinutes(1); Valid = $valid -and $end -ge $created }
}

# The key-store files of $files that are new since the baseline and were created in its sign window ("ours"). A file
# that vanished is skipped; one whose creation time cannot be read is ours. With -Report, the other new files are
# listed (Write-Host: only paths are returned). With -Suspect, it returns instead the new files created after the
# window, or every new file when the window is not valid (a guest clock step or a reboot): kept, but never "clean".
function Select-OurKeyFile($baseline, $window, [string[]] $files, [switch] $Report, [switch] $Suspect) {
    $known = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($f in @($baseline.files)) { if ($f) { [void]$known.Add($f) } }
    foreach ($f in @($files | Where-Object { $_ -and -not $known.Contains($_) })) {
        $item = Get-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue
        if (-not $item) {
            if (Test-Path -LiteralPath $f) { $f }
            continue
        }
        $created = $item.CreationTimeUtc
        $isSuspect = -not $window.Valid -or $created -gt $window.End
        if ($Suspect) {
            if ($isSuspect) { $f }
        } elseif ($isSuspect) {
            if ($Report) { Write-Host "==> created after the sign window (not deleted; inspect it): $f" }
        } elseif ($created -ge $window.Start) {
            $f
        } elseif ($Report) {
            Write-Host "==> not ours (created $($created.ToString('o'))): $f"
        }
    }
}

function Invoke-CheckClean {
    # A sign step still alive (the Mac's exec timed out or was interrupted): give it 60 s, then stop it. One that
    # survives the stop fails the check (it could still write the key).
    $survivor = $null
    $info = Get-LockInfo
    if ($info.Live -and $info.Pid -ne $PID) {
        if ($info.Step -eq 'sign' -and $info.Process.ProcessName -eq 'powershell') {
            "==> waiting up to 60 s for the sign step (PID $($info.Pid))"
            $info.Process | Wait-Process -Timeout 60 -ErrorAction SilentlyContinue
            if (-not $info.Process.HasExited) {
                "==> stopping the sign step (PID $($info.Pid))"
                Stop-Process -Id $info.Pid -Force -ErrorAction SilentlyContinue
                $info.Process | Wait-Process -Timeout 15 -ErrorAction SilentlyContinue
                if (-not $info.Process.HasExited) { $survivor = "sign step PID $($info.Pid) still running" }
            }
        } else {
            "==> the lock is held by a live $(if ($info.Step) { "$($info.Step) step" } else { 'build' }) (PID $($info.Pid)): not touched"
        }
    }
    # A signtool left behind by a stopped sign step would hold the PFX open. Its command line is never printed.
    @(Get-CimInstance Win32_Process -Filter "Name='signtool.exe'" | Where-Object {
            $_.CommandLine -and $_.CommandLine.IndexOf("$releaseRoot\key-", [StringComparison]::OrdinalIgnoreCase) -ge 0
        }) | ForEach-Object {
        "==> stopping signtool (PID $($_.ProcessId))"
        Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue
    }

    foreach ($dir in Find-KeyDir) { Remove-Leftover $dir }
    foreach ($file in Find-KeyFile) { Remove-Leftover $file }

    $baseline = $null
    $saved = if (Test-Path -LiteralPath $baselinePath) { Read-Utf8 $baselinePath | ConvertFrom-Json }
    if ($saved -and $saved.checked) {
        "==> the key-store baseline of $($saved.created) was already checked: key stores not compared"
    } elseif ($saved) {
        $baseline = $saved
        $window = Get-SignWindow $baseline
        "==> sign window of the baseline (UTC): $($window.Start.ToString('o')) to $($window.End.ToString('o'))"
        if (-not $window.Valid) {
            '==> the guest clock and uptime disagree since the baseline (clock step or reboot): new key-store files fail'
        }
        $files = (Get-KeyStoreState).files
        foreach ($f in @(Select-OurKeyFile $baseline $window $files -Report)) { Remove-Leftover $f }
        if ($baseline.releaseThumbprint) {
            $store = New-Object Security.Cryptography.X509Certificates.X509Store('My', 'CurrentUser')
            $store.Open('ReadWrite')
            try {
                foreach ($c in @($store.Certificates | Where-Object { $_.Thumbprint -eq $baseline.releaseThumbprint })) {
                    "==> removing the release certificate $($c.Thumbprint) from CurrentUser\My"
                    $store.Remove($c)
                }
            } finally { $store.Close() }
        }
    } else {
        '==> no key-store baseline (no sign step got that far): key stores not compared'
    }
    # The release certificate never stays in CurrentUser\My, whatever the baseline.
    if ($saved -and $saved.releaseThumbprint -and -not $baseline) {
        $store = New-Object Security.Cryptography.X509Certificates.X509Store('My', 'CurrentUser')
        $store.Open('ReadWrite')
        try {
            foreach ($c in @($store.Certificates | Where-Object { $_.Thumbprint -eq $saved.releaseThumbprint })) {
                "==> removing the release certificate $($c.Thumbprint) from CurrentUser\My"
                $store.Remove($c)
            }
        } finally { $store.Close() }
    }

    # Scan again: anything left fails.
    $left = @()
    if ($survivor) { $left += $survivor }
    $left += @(Find-KeyDir | ForEach-Object { "folder $_" })
    $left += @(Find-KeyFile | ForEach-Object { "file $_" })
    if ($baseline) {
        $now = Get-KeyStoreState
        $left += @(Select-OurKeyFile $baseline $window $now.files | ForEach-Object { "new key-store file $_" })
        $left += @(Select-OurKeyFile $baseline $window $now.files -Suspect |
            ForEach-Object { "new key-store file created after the sign window $_" })
        $certs = @($baseline.certs)
        $left += @($now.certs | Where-Object { $certs -notcontains $_ -or $_ -eq $baseline.releaseThumbprint } |
            ForEach-Object { "certificate $_ in CurrentUser\My" })
    }

    # The lock of a step that is gone is released.
    $info = Get-LockInfo
    if ($info.Exists -and -not $info.Live) {
        Remove-Item -LiteralPath $lock -Force
        if (Test-Path -LiteralPath $lockStep) { Remove-Item -LiteralPath $lockStep -Force }
        "==> released the stale lock ($($info.Raw))"
    } elseif (-not $info.Exists -and (Test-Path -LiteralPath $lockStep)) {
        Remove-Item -LiteralPath $lockStep -Force
    }

    if ($left.Count -gt 0) { throw "check-clean: release key material remains: $($left -join '; ')" }
    if ($baseline) { Save-Baseline $baseline $baseline.releaseThumbprint $true }
    'check-clean: OK (no release key left)'
}

# --- clean -------------------------------------------------------------------------------------------------------

function Invoke-Clean {
    [void](Assert-ReleaseTag)
    # Refusals come before the lock and the try, as in build.
    Assert-LockFree
    # Any build process, ours included: it may hold files of the trees removed here.
    Assert-NoBuildProcess
    $mine = Enter-Lock 'clean'
    try {
        Set-Location $root -ErrorAction SilentlyContinue
        foreach ($path in @((Join-Path $outRoot $Tag), (Join-Path $releaseRoot 'sideload'), (Join-Path $releaseRoot 'store'))) {
            if (Test-Path -LiteralPath $path) {
                Invoke-Step "remove $path" { Remove-Item -LiteralPath $path -Recurse -Force }
            }
        }
        "clean: $Tag removed (nuget cache kept)"
    } finally {
        Exit-Lock $mine
    }
}

function Assert-ReleaseTag {
    Assert-Text 'Tag' $Tag
    if ($Tag -cnotmatch '^v(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})$') {
        throw "-Tag must be vX.Y.Z (X, Y, Z = 0-65535, no leading zeros), not '$Tag'"
    }
}

# --- main --------------------------------------------------------------------------------------------------------

try {
    switch ($Step) {
        'build' { Invoke-Build }
        'sign' { Invoke-Sign }
        'check-clean' { Invoke-CheckClean }
        'clean' { Invoke-Clean }
        default { throw "-Step must be build, sign, check-clean or clean, not '$Step'" }
    }
} catch {
    Write-Host "error: vm-release.ps1 -Step ${Step}: $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))"
    exit 1
}
