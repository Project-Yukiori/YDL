[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$YukioriRoot,
    [string]$Source = 'https://api.nuget.org/v3/index.json',
    [string]$Artifacts
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $YukioriRoot).Path
$expected = '59a721e02cf63bcb44e0ed27ecc97b58fcf83158'
$head = git -C $root rev-parse HEAD
if ($LASTEXITCODE -or $head -ne $expected) { throw "Expected Yukiori $expected" }
$changes = git -C $root status --porcelain --ignored --untracked-files=all -- src third_party native tools/dxc
if ($LASTEXITCODE -or $changes) { throw 'Use a clean Yukiori source checkout' }
$options = @()
if ($Artifacts) { $options += @('--artifacts-path', $Artifacts) }
# Only the six files authenticated by the pinned upstream manifest enter the output.
$manifest = Get-Content -Raw -Encoding UTF8 -LiteralPath "$root/tools/dxc/manifest.json" | ConvertFrom-Json
$cache = if ($Artifacts) { [IO.Path]::GetFullPath($Artifacts) } else { "$PSScriptRoot/obj" }
$dxc = Join-Path $cache "dxc/$($manifest.assetSha256)"
$archive = "$dxc.zip"
function Test-DxcFile($file, $digest) {
    (Test-Path -LiteralPath $file -PathType Leaf) -and (Get-FileHash -LiteralPath $file).Hash -eq $digest
}
$missing = @($manifest.files | Where-Object { !(Test-DxcFile "$dxc/$($_.path)" $_.sha256) })
if ($missing.Count) {
    [IO.Directory]::CreateDirectory($dxc) | Out-Null
    if (!(Test-DxcFile $archive $manifest.assetSha256)) {
        Invoke-WebRequest -Uri $manifest.assetUrl -OutFile $archive -UseBasicParsing
        if (!(Test-DxcFile $archive $manifest.assetSha256)) { throw 'DXC archive digest mismatch' }
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        foreach ($item in $missing) {
            $target = Join-Path $dxc $item.path
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
            [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry($item.path), $target, $true)
            if (!(Test-DxcFile $target $item.sha256)) { throw 'DXC file digest mismatch' }
        }
    } finally { $zip.Dispose() }
}
$options += @("-p:DxcRoot=$dxc", '-p:RestorePackagesWithLockFile=false')
dotnet build "$PSScriptRoot/Ydl.Pmm.csproj" -c Release --disable-build-servers --source $Source "-p:YukioriRoot=$root" @options
if ($LASTEXITCODE) { throw 'PMM build failed' }
