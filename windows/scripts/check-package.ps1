<#
.SYNOPSIS
    Checks the contents of one EchoDiar .msix: native libraries, MCP helper, pinned models, onnxruntime.dll and
    the package identity.

.DESCRIPTION
    Extracts the .msix (a zip) into a fresh temp folder, deleted at the end, and checks that:
    - every native library ships for the expected architecture (PE machine 0x8664 for x64, 0xAA64 for arm64):
      runtimes/win-<arch>/{whisper,ggml-whisper,ggml-base-whisper,ggml-cpu-whisper}.dll (Whisper.net),
      sherpa-onnx-c-api.dll and onnxruntime.dll (sherpa-onnx) at the root, and llama.dll, ggml.dll, ggml-base.dll
      and ggml-cpu.dll anywhere under runtimes/win-<arch>/native (LLamaSharp: x64 splits into avx/avx2/... folders);
    - the MCP helper ships at the package root: EchoDiar.Mcp.exe (same PE machine), EchoDiar.Mcp.dll,
      EchoDiar.Mcp.runtimeconfig.json and EchoDiar.Mcp.deps.json;
    - Models/silero_vad.onnx (v6.2.1) and Models/human_segmentation_pphumanseg_2023mar.onnx have their pinned
      SHA-256;
    - the package holds exactly one onnxruntime.dll, and its FileVersion equals the restored sherpa-onnx runtime's
      copy (a Windows App SDK ML copy winning would break diarization). The reference is looked up only in
      <NuGetRoot>\org.k2fsa.sherpa.onnx.runtime.win-<arch>\<SherpaVersion>\, never in other cached versions;
    - AppxManifest.xml's Identity has the expected Version, Publisher and ProcessorArchitecture.
    Prints a PE machine table, the onnxruntime.dll FileVersions, the Identity and the model hashes, then lists every
    problem in one error (and as ::error:: annotations on GitHub Actions). On success the last line is
    "check-package.ps1: Package contents OK (<arch>, <version>)."

    Used by the package job of .github/workflows/windows-release.yml and by the local release builds in the
    Windows VM. Runs under Windows PowerShell 5.1 and PowerShell 7.

.PARAMETER Msix
    The .msix to check (not a .msixbundle).

.PARAMETER Arch
    x64 or arm64: the architecture the package must be built for.

.PARAMETER Version
    The expected four-part Identity Version, e.g. 1.8.4.0.

.PARAMETER Publisher
    The expected Identity Publisher, e.g. "CN=Anh-Thi Dinh".

.PARAMETER SherpaVersion
    The org.k2fsa.sherpa.onnx version the app restores (windows/Directory.Packages.props), e.g. 1.13.8.

.PARAMETER NuGetRoot
    The NuGet global packages folder. Defaults to $env:NUGET_PACKAGES, else $env:USERPROFILE\.nuget\packages.
#>
param(
    [Parameter(Mandatory)] [string] $Msix,
    [Parameter(Mandatory)] [ValidateSet('x64', 'arm64')] [string] $Arch,
    [Parameter(Mandatory)] [string] $Version,
    [Parameter(Mandatory)] [string] $Publisher,
    [Parameter(Mandatory)] [string] $SherpaVersion,
    [string] $NuGetRoot
)

$ErrorActionPreference = 'Stop'
if (-not $NuGetRoot) {
    $NuGetRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
}

function Get-PeMachine([string] $path) {
    $fs = [IO.File]::OpenRead($path)
    try {
        $br = New-Object IO.BinaryReader($fs)
        if ($br.ReadUInt16() -ne 0x5A4D) { throw "No MZ header: $path" }
        $fs.Position = 0x3C
        $fs.Position = $br.ReadInt32()
        if ($br.ReadUInt32() -ne 0x4550) { throw "No PE signature: $path" }
        return [int]$br.ReadUInt16()
    } finally { $fs.Dispose() }
}

function Get-RelPath([string] $path) {
    if ($path.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) { return $path.Substring($root.Length + 1) }
    return $path
}

if (-not (Test-Path -LiteralPath $Msix -PathType Leaf)) { throw "No such file: $Msix" }
$expected = if ($Arch -eq 'arm64') { 0xAA64 } else { 0x8664 }
$root = Join-Path ([IO.Path]::GetTempPath()) ('check-package-' + [guid]::NewGuid().ToString('N'))
$errors = @()
try {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory((Resolve-Path -LiteralPath $Msix).ProviderPath, $root)

    # Native libraries: exact paths (Whisper.net, sherpa-onnx) and names searched recursively (LLamaSharp).
    $rt = "runtimes/win-$Arch"
    $exact = @("$rt/whisper.dll", "$rt/ggml-whisper.dll", "$rt/ggml-base-whisper.dll", "$rt/ggml-cpu-whisper.dll",
        'sherpa-onnx-c-api.dll', 'onnxruntime.dll', 'EchoDiar.Mcp.exe')
    $llama = @('llama.dll', 'ggml.dll', 'ggml-base.dll', 'ggml-cpu.dll')
    $files = @()
    foreach ($rel in $exact) {
        $path = Join-Path $root $rel
        if (Test-Path -LiteralPath $path) { $files += Get-Item -LiteralPath $path } else { $errors += "Missing $rel" }
    }
    $llamaDir = Join-Path $root "$rt/native"
    foreach ($name in $llama) {
        $found = @(if (Test-Path -LiteralPath $llamaDir) { Get-ChildItem -LiteralPath $llamaDir -Recurse -File -Filter $name })
        if ($found.Count -eq 0) { $errors += "Missing $rt/native/**/$name" } else { $files += $found }
    }
    foreach ($file in $files) {
        $machine = Get-PeMachine $file.FullName
        $rel = Get-RelPath $file.FullName
        Write-Host ('{0,-50} 0x{1:X4}' -f $rel, $machine)
        if ($machine -ne $expected) { $errors += ('{0}: machine 0x{1:X4}, expected 0x{2:X4}' -f $rel, $machine, $expected) }
    }

    # The MCP helper (EchoDiar.Mcp, behind the echodiar-mcp.exe alias) beside its exe at the package root.
    foreach ($rel in @('EchoDiar.Mcp.dll', 'EchoDiar.Mcp.runtimeconfig.json', 'EchoDiar.Mcp.deps.json')) {
        if (-not (Test-Path -LiteralPath (Join-Path $root $rel))) { $errors += "Missing $rel" }
    }

    # Pinned models (Content files, not PE files).
    $models = [ordered]@{
        'Models/silero_vad.onnx'                           = '1A153A22F4509E292A94E67D6F9B85E8DEB25B4988682B7E174C65279D8788E3'
        'Models/human_segmentation_pphumanseg_2023mar.onnx' = '552D8A984054E59B5D773D24B9B12022B22046CEB2BBC4C9AAEACEB36A9DDF24'
    }
    foreach ($rel in $models.Keys) {
        $path = Join-Path $root $rel
        if (-not (Test-Path -LiteralPath $path)) { $errors += "Missing $rel"; continue }
        $hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
        Write-Host "$rel SHA-256 $hash"
        if ($hash -ne $models[$rel]) { $errors += "$rel SHA-256 $hash is not the pinned file ($($models[$rel]))" }
    }

    # Exactly one onnxruntime.dll, sherpa-onnx's (from the restored runtime package of this exact version).
    $ort = @(Get-ChildItem -LiteralPath $root -Recurse -File -Filter 'onnxruntime.dll')
    if ($ort.Count -ne 1) {
        $errors += "Expected exactly one onnxruntime.dll in the package, found $($ort.Count): " +
            (($ort | ForEach-Object { Get-RelPath $_.FullName }) -join ', ')
    } else {
        $refDir = Join-Path (Join-Path $NuGetRoot "org.k2fsa.sherpa.onnx.runtime.win-$Arch") $SherpaVersion
        $ref = @(if (Test-Path -LiteralPath $refDir) { Get-ChildItem -LiteralPath $refDir -Recurse -File -Filter 'onnxruntime.dll' })
        Write-Host "sherpa-onnx runtime onnxruntime.dll: $(($ref | ForEach-Object FullName) -join ', ')"
        if ($ref.Count -ne 1) {
            $errors += "Expected one onnxruntime.dll in $refDir, found $($ref.Count)"
        } else {
            $pkgVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($ort[0].FullName).FileVersion
            $refVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($ref[0].FullName).FileVersion
            Write-Host "onnxruntime.dll FileVersion: package '$pkgVersion', sherpa-onnx '$refVersion'"
            if (-not $refVersion -or $pkgVersion -ne $refVersion) {
                $errors += "onnxruntime.dll FileVersion '$pkgVersion' in the package does not match sherpa-onnx's '$refVersion' (another package's copy won)"
            }
        }
    }

    # GetAttribute: on an XmlElement, .Name would be the element name, not the attribute.
    [xml] $manifest = Get-Content -Raw -LiteralPath (Join-Path $root 'AppxManifest.xml')
    $id = $manifest.Package.Identity
    $idVersion = $id.GetAttribute('Version'); $idPublisher = $id.GetAttribute('Publisher'); $idArch = $id.GetAttribute('ProcessorArchitecture')
    Write-Host "Identity: $($id.GetAttribute('Name')) $idVersion $idArch '$idPublisher'"
    if ($idVersion -ne $Version) { $errors += "Identity Version $idVersion, expected $Version" }
    if ($idPublisher -ne $Publisher) { $errors += "Identity Publisher '$idPublisher', expected '$Publisher'" }
    if ($idArch -ne $Arch) { $errors += "ProcessorArchitecture $idArch, expected $Arch" }
} finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}

if ($errors) {
    if ($env:GITHUB_ACTIONS -eq 'true') { $errors | ForEach-Object { Write-Host "::error::$_" } }
    throw "Package contents check failed ($($errors.Count) problems): $($errors -join '; ')"
}
Write-Host "check-package.ps1: Package contents OK ($Arch, $Version)."
