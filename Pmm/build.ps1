[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$YukioriRoot,
    [string]$Source = 'https://api.nuget.org/v3/index.json',
    [string]$Artifacts
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $YukioriRoot).Path
$expected = '086996059c6784acc15ce3f3b404fac3ac403a06'
$head = git -C $root rev-parse HEAD
if ($LASTEXITCODE -or $head -ne $expected) { throw "Expected Yukiori $expected" }
$changes = git -C $root status --porcelain --ignored --untracked-files=all -- src
if ($LASTEXITCODE -or $changes) { throw 'Use a clean Yukiori source checkout' }
$options = @()
if ($Artifacts) { $options += @('--artifacts-path', $Artifacts) }
dotnet build "$PSScriptRoot/Ydl.Pmm.csproj" -c Release --disable-build-servers --source $Source "-p:YukioriRoot=$root" @options
if ($LASTEXITCODE) { throw 'PMM build failed' }
