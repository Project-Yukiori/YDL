param([Parameter(Mandatory)][string]$PmmDll,[Parameter(Mandatory)][string]$Output,[string]$Artifacts, [string]$Portraits)
$ErrorActionPreference = 'Stop'
$assembly = (Resolve-Path -LiteralPath $PmmDll).Path
$options = @()
$binary = Join-Path $PSScriptRoot 'bin/Release/net10.0-windows/Ydl.RasterChecks.dll'
if ($Artifacts) {
    $options += @('--artifacts-path',$Artifacts)
    $binary = Join-Path $Artifacts 'bin/Ydl.RasterChecks/release/Ydl.RasterChecks.dll'
}
dotnet build "$PSScriptRoot/Ydl.RasterChecks.csproj" -c Release --disable-build-servers --configfile "$PSScriptRoot/../../NuGet.Config" "-p:PmmDll=$assembly" @options
if ($LASTEXITCODE) {throw 'raster checks build failed'}
if ($Portraits) {
    dotnet $binary --groups $Portraits
    if ($LASTEXITCODE) {throw 'portrait group checks failed'}
}
dotnet $binary $Output
if ($LASTEXITCODE) {throw 'raster checks failed'}
