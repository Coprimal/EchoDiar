<#
.SYNOPSIS
    Builds the EchoDiar Windows app on the x64 build PC (Windows PowerShell 5.1) from a patch of local changes.

.DESCRIPTION
    Run by windows/scripts/pc-build.sh on the Mac, which sends this script over ssh with the base commit and a
    patch of every windows/ change since it. Everything lives under C:\thi: in the clone C:\thi\EchoDiar it checks
    out the base (fetched from origin), applies the patch, builds the Debug x64 app with the .NET SDK in
    C:\thi\dotnet (NuGet packages in C:\thi\nuget) and copies the build output folder, a loose package layout, to
    C:\thi\build\layout. No packaging. It does not register the layout: Windows refuses Add-AppxPackage from an ssh
    (network) logon, so pc-build.sh registers it through VMPal. Ends with exit 0, or exit 1 on any failure.

.PARAMETER Base
    The commit (full SHA, on origin) the patch applies to.

.PARAMETER PatchB64
    The patch (git diff --binary), base64-encoded; empty builds the base as it is.

.PARAMETER Test
    Also run the EchoDiar.Tests (without the Native and NativeLLM categories).
#>
param(
    [string] $Base,
    [string] $PatchB64 = '',
    [switch] $Test
)

$ErrorActionPreference = 'Stop'
$repo = 'C:\thi\EchoDiar'
$layout = 'C:\thi\build\layout'
$patchFile = 'C:\thi\build\pc-build.patch'

$env:DOTNET_ROOT = 'C:\thi\dotnet'
$env:Path = "C:\thi\dotnet;$env:Path"
# The trailing backslash is required: NuGetPackageRoot is taken as is, and EchoDiar.LocalLLM.csproj's
# <Content Remove="$(NuGetPackageRoot)llamasharp.backend.cpu\**" /> needs the separator to match.
$env:NUGET_PACKAGES = 'C:\thi\nuget\'
$env:DOTNET_CLI_HOME = 'C:\thi\dotnet-home'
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

# Native tools don't throw: each call is checked on its own.
function Invoke-Native([string] $what, [scriptblock] $block) {
    $global:LASTEXITCODE = 0
    & $block
    if ($global:LASTEXITCODE -ne 0) { throw "$what failed (exit $global:LASTEXITCODE)" }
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

$rc = 0
try {
    if ($Base -notmatch '^[0-9a-f]{40}$') { throw "-Base must be a full commit SHA, not '$Base'" }
    Set-Location $repo

    Invoke-Step 'sources' {
        Invoke-Native 'git fetch' { git fetch -q origin }
        # Files checked out with CRLF (Git for Windows' autocrlf) would not take an LF patch: delete them, so the
        # checkout below writes them again as LF (once; it rebuilds everything that time).
        $crlf = @(git ls-files --eol -- windows | Where-Object { $_ -match '^i/lf\s+w/crlf\s' } |
            ForEach-Object { ($_ -split "`t", 2)[1] })
        if ($global:LASTEXITCODE -ne 0) { throw "git ls-files failed (exit $global:LASTEXITCODE)" }
        foreach ($f in $crlf) { Remove-Item -LiteralPath (Join-Path $repo $f) -Force }
        if ($crlf.Count -gt 0) { "==> rewriting $($crlf.Count) CRLF files as LF" }
        Invoke-Native 'git checkout' { git checkout -q --detach -f $Base }
        Invoke-Native 'git clean' { git clean -q -fd -- windows }
        if ($PatchB64) {
            New-Item -ItemType Directory -Force -Path (Split-Path $patchFile) | Out-Null
            [IO.File]::WriteAllBytes($patchFile, [Convert]::FromBase64String($PatchB64))
            Invoke-Native 'git apply' { git apply --binary $patchFile }
            Remove-Item -LiteralPath $patchFile -Force
        }
    }

    Set-Location (Join-Path $repo 'windows')
    Invoke-Step 'build x64' {
        dotnet build src\EchoDiar.App\EchoDiar.App.csproj -nologo -v:minimal --nodeReuse:false `
            -p:UseSharedCompilation=false -c Debug -p:Platform=x64 -r win-x64
    }

    # The build output folder is the loose layout (AppxManifest.xml at its root). A fresh copy each time, so a file
    # the app no longer ships does not linger; the app running from it would lock its files.
    $bin = Join-Path $repo 'windows\src\EchoDiar.App\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64'
    Stop-AppUnder $layout
    Invoke-Step 'layout' {
        if (Test-Path -LiteralPath $layout) { Remove-Item -LiteralPath $layout -Recurse -Force }
        robocopy $bin $layout /MIR /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
        # robocopy: 0-7 = success (files copied, extra files removed...), 8 and up = failure.
        if ($LASTEXITCODE -ge 8) { throw "robocopy $bin -> $layout failed (exit $LASTEXITCODE)" }
        $global:LASTEXITCODE = 0
    }

    if ($Test) {
        Invoke-Step 'EchoDiar.Tests' {
            dotnet test tests\EchoDiar.Tests\EchoDiar.Tests.csproj -nologo --nodeReuse:false `
                -p:UseSharedCompilation=false --filter 'Category!=Native&Category!=NativeLLM'
        }
    }
} catch {
    [Console]::Error.WriteLine("error: $_")
    $rc = 1
} finally {
    if (Test-Path -LiteralPath $patchFile) { Remove-Item -LiteralPath $patchFile -Force }
}
exit $rc
