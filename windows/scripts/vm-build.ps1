<#
.SYNOPSIS
    Builds the EchoDiar Windows app inside the Windows VM (Windows PowerShell 5.1), instead of waiting for CI.

.DESCRIPTION
    Run by windows/scripts/vm-build.sh on the Mac, which first mirrors the windows/ sources to the shared
    Z:\Downloads\EchoDiarBuild-src. This script mirrors them onto C:\Build\EchoDiar\src (robocopy /MIR keeps the
    timestamps, so MSBuild stays incremental, and deletes removed files; bin and obj stay), builds the app with
    dotnet build per architecture and copies its output folder, a loose package layout, to
    C:\Build\EchoDiar\layout\<arch>. With -Install it registers that layout (Add-AppxPackage -Register), replacing
    any other install of the dinh.thi.EchoDiar package. NuGet packages live in C:\Build\EchoDiar\nuget. Builds on C:,
    never on Z:. Refuses to run while another EchoDiar build (C:\Build\EchoDiar\.lock) or another project's build
    runs in the VM.

.PARAMETER Arch
    arm64, x64 or both. x64 is cross-built on this ARM64 host (and runs emulated).

.PARAMETER Configuration
    Debug or Release.

.PARAMETER Install
    Register the built layout as the dinh.thi.EchoDiar package (arm64 for -Arch arm64 or both, x64 for -Arch x64).

.PARAMETER Test
    Also run the EchoDiar.Tests (without the Native and NativeLLM categories) and EchoDiar.Platform.Tests tests.

.PARAMETER NoApp
    Skip the app build (with -Test: tests only).
#>
param(
    [ValidateSet('arm64', 'x64', 'both')] [string] $Arch = 'arm64',
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Debug',
    [switch] $Install,
    [switch] $Test,
    [switch] $NoApp
)

$ErrorActionPreference = 'Stop'
$source = 'Z:\Downloads\EchoDiarBuild-src'
$root = 'C:\Build\EchoDiar'
$src = Join-Path $root 'src'
$layoutRoot = Join-Path $root 'layout'
$lock = Join-Path $root '.lock'
$identity = 'dinh.thi.EchoDiar'

$env:Path = "$env:Path;C:\Program Files\dotnet"
# The trailing backslash is required: NuGetPackageRoot is taken as is, and EchoDiar.LocalLLM.csproj's
# <Content Remove="$(NuGetPackageRoot)llamasharp.backend.cpu\**" /> needs the separator to match.
$env:NUGET_PACKAGES = 'C:\Build\EchoDiar\nuget\'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
# CI runs with core.autocrlf false (Git for Windows defaults to true): set it for this process only.
$env:GIT_CONFIG_COUNT = '1'
$env:GIT_CONFIG_KEY_0 = 'core.autocrlf'
$env:GIT_CONFIG_VALUE_0 = 'false'

function Invoke-Step([string] $name, [scriptblock] $block) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $global:LASTEXITCODE = 0
    & $block
    if ($global:LASTEXITCODE -ne 0) { throw "$name failed (exit $global:LASTEXITCODE)" }
    '==> {0}: {1:N1} s' -f $name, $sw.Elapsed.TotalSeconds
}

function Get-PeMachine([string] $path) {
    $fs = [IO.File]::OpenRead($path)
    try {
        $br = New-Object IO.BinaryReader($fs)
        $fs.Position = 0x3C
        $fs.Position = $br.ReadInt32() + 4
        return [int]$br.ReadUInt16()
    } finally { $fs.Dispose() }
}

function Invoke-Robocopy([string] $from, [string] $to, [string[]] $extra) {
    robocopy $from $to /MIR @extra /NFL /NDL /NJH /NJS /NP | Out-Null
    # robocopy: 0-7 = success (files copied, extra files removed...), 8 and up = failure.
    if ($LASTEXITCODE -ge 8) { throw "robocopy $from -> $to failed (exit $LASTEXITCODE)" }
    $global:LASTEXITCODE = 0
}

# Stops the EchoDiar.App processes started from under $folder and waits until they have exited.
function Stop-AppUnder([string] $folder) {
    $prefix = $folder.TrimEnd('\') + '\'
    $procs = @(Get-Process -Name 'EchoDiar.App' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) })
    if ($procs.Count -eq 0) { return }
    $procs | Stop-Process -Force
    $procs | Wait-Process -Timeout 30
    "==> stopped EchoDiar.App ($($procs.Id -join ', '))"
}

# Refusals come before the lock and the try: they must not shut down another build's servers in finally.
# Lock: one EchoDiar build at a time. A lock whose process is gone (or that can't be read) is stale and replaced.
New-Item -ItemType Directory -Force -Path $root | Out-Null
$me = Get-Process -Id $PID
$myLock = "$PID $($me.StartTime.ToString('o'))"
if (Test-Path -LiteralPath $lock) {
    $other = "$(Get-Content -LiteralPath $lock -Raw)".Trim() -split ' ', 2
    $otherPid = 0
    if ([int]::TryParse($other[0], [ref]$otherPid)) {
        $otherProc = Get-Process -Id $otherPid -ErrorAction SilentlyContinue
        if ($otherProc -and $otherProc.StartTime.ToString('o') -eq $other[1]) {
            throw "busy: another EchoDiar build (PID $otherPid) is running"
        }
    }
    "==> replacing stale lock ($($other -join ' '))"
}
$foreign = @(Get-CimInstance Win32_Process | Where-Object {
        $_.Name -match '^(MSBuild|dotnet|VBCSCompiler|cargo|rustc|link)\.exe$' -and
        -not ($_.CommandLine -and $_.CommandLine.IndexOf($root, [StringComparison]::OrdinalIgnoreCase) -ge 0)
    })
if ($foreign.Count -gt 0) {
    throw "busy: foreign build process(es): $(($foreign | ForEach-Object { "$($_.Name) $($_.ProcessId)" }) -join ', ')"
}
if ($Install -and $NoApp) { throw '-Install needs the app build' }
Set-Content -LiteralPath $lock -Value $myLock -NoNewline

try {
    if (-not (Test-Path -LiteralPath $source)) { throw "No sources at ${source}: run windows/scripts/vm-build.sh on the Mac" }
    New-Item -ItemType Directory -Force -Path $src, $layoutRoot | Out-Null
    Invoke-Robocopy $source $src @('/XD', 'bin', 'obj')
    Set-Location (Join-Path $src 'windows')

    if (-not $NoApp) {
        $arches = if ($Arch -eq 'both') { @('arm64', 'x64') } else { @($Arch) }
        foreach ($a in $arches) {
            $platform = if ($a -eq 'arm64') { 'ARM64' } else { 'x64' }
            Invoke-Step "build $a" {
                dotnet build src\EchoDiar.App\EchoDiar.App.csproj -nologo -v:minimal --nodeReuse:false `
                    -p:UseSharedCompilation=false -c $Configuration "-p:Platform=$platform" -r "win-$a"
            }

            # The build output folder is the loose layout (AppxManifest.xml at its root). A fresh copy each time, so
            # a file the app no longer ships does not linger; the app running from it would lock its files.
            $bin = Join-Path $src "windows\src\EchoDiar.App\bin\$platform\$Configuration\net10.0-windows10.0.26100.0\win-$a"
            $layout = Join-Path $layoutRoot $a
            Stop-AppUnder $layoutRoot
            Invoke-Step "layout $a" {
                if (Test-Path -LiteralPath $layout) { Remove-Item -LiteralPath $layout -Recurse -Force }
                Invoke-Robocopy $bin $layout @()
            }

            $expected = if ($a -eq 'arm64') { 0xAA64 } else { 0x8664 }
            $native = Join-Path $layout "runtimes\win-$a\native"
            $llamas = @(if (Test-Path -LiteralPath $native) {
                    Get-ChildItem -LiteralPath $native -Recurse -File -Filter 'llama.dll' | ForEach-Object { $_.FullName }
                })
            $errors = @()
            if ($llamas.Count -eq 0) { $errors += "no llama.dll under runtimes\win-$a\native" }
            $files = @('EchoDiar.App.exe', 'EchoDiar.Mcp.exe', 'sherpa-onnx-c-api.dll', 'onnxruntime.dll',
                "runtimes\win-$a\whisper.dll") | ForEach-Object { Join-Path $layout $_ }
            foreach ($path in @($files) + $llamas) {
                $name = $path.Substring($layout.Length + 1)
                if (-not (Test-Path -LiteralPath $path)) { $errors += "missing $name"; continue }
                $machine = Get-PeMachine $path
                if ($machine -ne $expected) {
                    $errors += ('{0}: machine 0x{1:X4}, expected 0x{2:X4}' -f $name, $machine, $expected)
                }
            }
            if ($errors) { throw "Layout check failed for ${a}: $($errors -join '; ')" }
            "==> $a layout OK: $layout"
        }

        if ($Install) {
            $a = if ($Arch -eq 'x64') { 'x64' } else { 'arm64' }
            $layout = Join-Path $layoutRoot $a
            Invoke-Step "install $a" {
                $old = Get-AppxPackage -Name $identity
                if ($old -and $old.InstallLocation.TrimEnd('\') -ne $layout) {
                    Stop-AppUnder $old.InstallLocation
                    if ($old.IsDevelopmentMode) {
                        Remove-AppxPackage -Package $old.PackageFullName -PreserveApplicationData
                    } else {
                        Remove-AppxPackage -Package $old.PackageFullName
                    }
                }
                Add-AppxPackage -Register (Join-Path $layout 'AppxManifest.xml') -ForceApplicationShutdown
            }
            Get-AppxPackage -Name $identity |
                Format-List Version, Architecture, IsDevelopmentMode, InstallLocation | Out-String
        }
    }

    if ($Test) {
        $msbuild = @('-nologo', '--nodeReuse:false', '-p:UseSharedCompilation=false')
        Invoke-Step 'EchoDiar.Tests' {
            dotnet test tests/EchoDiar.Tests/EchoDiar.Tests.csproj @msbuild --filter 'Category!=Native&Category!=NativeLLM'
        }
        Invoke-Step 'EchoDiar.Platform.Tests' {
            dotnet test tests/EchoDiar.Platform.Tests/EchoDiar.Platform.Tests.csproj @msbuild
        }
    }
} finally {
    # No MSBuild or VBCSCompiler server is left behind for the next build (ours or another project's).
    try { dotnet build-server shutdown | Out-Null } catch { }
    $global:LASTEXITCODE = 0
    if ((Test-Path -LiteralPath $lock) -and (Get-Content -LiteralPath $lock -Raw) -eq $myLock) {
        Remove-Item -LiteralPath $lock -Force
    }
}
