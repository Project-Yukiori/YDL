<#
.SYNOPSIS
    Classify actors and export a PMM 0002 or YDL-PMM/1 (.ydlp) project to a Modern .pma package.

.DESCRIPTION
    Wraps Ydl.Pmm's `pma-classify` and `export-pma` commands on Windows PowerShell 5.1+ and PowerShell 7+.
    Always runs `pma-classify` first and prints a readable actor classification & preflight summary table.
    Unless -ClassifyOnly is specified, proceeds to run `export-pma` (with --verify enabled by default;
    pass -Verify:$false to skip verification) and displays a path-free export summary.

    External PMX bindings:
      -PmxMap <manifest.json>
          Preferred manifest form forwarded as `--pmx-map <manifest.json>`.
      -Pmx <bindings...>
          Optional repeatable bindings, accepting either:
            1) "actor=record=absolute-file.pmx" strings, e.g. -Pmx "0=HEXRECORD=$absolutePmxPath"
            2) Raw 3-token groups (actor, record, absolute-file.pmx), e.g. -Pmx 0, "HEXRECORD", "$absolutePmxPath"

.EXAMPLE
    .\pmm-to-pma.ps1 .\scene.pmm -ClassifyOnly

.EXAMPLE
    .\pmm-to-pma.ps1 .\scene.pmm .\scene.pma -PmxMap .\pmx-map.json -Role "1=Environment:physical" -Style star-rail

.EXAMPLE
    .\pmm-to-pma.ps1 .\project.ydlp -Physics Bullet -Verify:$false
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string]$InputPath,

    [Parameter(Position = 1)]
    [string]$OutputPath,

    [int]$Page = 932,

    [string]$PmxMap,

    [string[]]$Pmx,

    [ValidateSet('BepuMmd', 'Bepu', 'Bullet')]
    [string]$Physics = 'BepuMmd',

    [string]$Style = 'mmd',

    [string[]]$ModelStyle,

    [string[]]$Role,

    [string[]]$ModelHeader,

    [switch]$AllowMissingDependencies,

    [switch]$ClassifyOnly,

    [switch]$Verify = $true,

    [string]$PmmDll
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Format-NativeArg {
    param(
        [Parameter(Mandatory = $true)]
        [AllowEmptyString()]
        [string]$Value
    )
    if ($Value.Length -eq 0) { return '""' }
    if ($Value -notmatch '[\s"]') { return $Value }
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.Append('"')
    $backslashes = 0
    for ($i = 0; $i -lt $Value.Length; $i++) {
        $ch = $Value[$i]
        if ($ch -eq '\') {
            $backslashes++
        } elseif ($ch -eq '"') {
            if ($backslashes -gt 0) {
                [void]$sb.Append('\', $backslashes * 2)
                $backslashes = 0
            }
            [void]$sb.Append('\"')
        } else {
            if ($backslashes -gt 0) {
                [void]$sb.Append('\', $backslashes)
                $backslashes = 0
            }
            [void]$sb.Append($ch)
        }
    }
    if ($backslashes -gt 0) {
        [void]$sb.Append('\', $backslashes * 2)
    }
    [void]$sb.Append('"')
    return $sb.ToString()
}

function Invoke-YdlPmm {
    param(
        [Parameter(Mandatory = $true)]
        [string]$DllPath,

        [Parameter(Mandatory = $true)]
        [AllowEmptyString()]
        [string[]]$CliArgs,

        [Parameter(Mandatory = $true)]
        [string]$WorkingDirectory
    )
    $allArgs = New-Object 'System.Collections.Generic.List[string]'
    $allArgs.Add($DllPath)
    foreach ($arg in $CliArgs) {
        $allArgs.Add($arg)
    }
    $quoted = New-Object 'System.Collections.Generic.List[string]'
    foreach ($arg in $allArgs) {
        $quoted.Add((Format-NativeArg -Value $arg))
    }

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = 'dotnet'
    $psi.Arguments = ($quoted.ToArray() -join ' ')
    $psi.WorkingDirectory = $WorkingDirectory
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = New-Object System.Text.UTF8Encoding($false)
    $psi.StandardErrorEncoding = New-Object System.Text.UTF8Encoding($false)

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    try {
        [void]$proc.Start()
        $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
        $stderrTask = $proc.StandardError.ReadToEndAsync()
        $proc.WaitForExit()
        return [PSCustomObject]@{
            ExitCode = $proc.ExitCode
            StdOut   = $stdoutTask.GetAwaiter().GetResult()
            StdErr   = $stderrTask.GetAwaiter().GetResult()
        }
    }
    finally {
        $proc.Dispose()
    }
}

function Format-RoleTag {
    param(
        $EnvironmentIndoor,
        $PhysicalStage
    )
    if ($PhysicalStage -eq $true) { return 'physical' }
    if ($EnvironmentIndoor -eq $true) { return 'indoor' }
    if ($EnvironmentIndoor -eq $false) { return 'outdoor' }
    return '-'
}

function Format-TopSignals {
    param($Signals)
    if ($null -eq $Signals) { return '-' }
    $items = @($Signals)
    if ($items.Count -eq 0) { return '-' }
    $ordered = $items | Sort-Object -Property @{ Expression = { [Math]::Abs([double]$_.weight) }; Descending = $true }
    $top = @($ordered | Select-Object -First 3)
    $parts = New-Object 'System.Collections.Generic.List[string]'
    foreach ($s in $top) {
        $w = ([double]$s.weight).ToString('0.##', [System.Globalization.CultureInfo]::InvariantCulture)
        $parts.Add(('{0}:{1}({2})' -f $s.kind, $s.target, $w))
    }
    return ($parts.ToArray() -join ', ')
}

function Write-FailureAndExit {
    param(
        [string]$Message,
        [int]$Code = 1
    )
    if (-not [string]::IsNullOrWhiteSpace($Message)) {
        [Console]::Error.WriteLine($Message.TrimEnd())
    }
    exit $Code
}

$workDir = $ExecutionContext.SessionState.Path.CurrentFileSystemLocation.ProviderPath

# 1. Resolve Ydl.Pmm.dll
if ([string]::IsNullOrWhiteSpace($PmmDll)) {
    $releaseDll = Join-Path $PSScriptRoot 'bin\Release\net10.0-windows\Ydl.Pmm.dll'
    $debugDll   = Join-Path $PSScriptRoot 'bin\Debug\net10.0-windows\Ydl.Pmm.dll'
    if (Test-Path -LiteralPath $releaseDll -PathType Leaf) {
        $PmmDll = $releaseDll
    } elseif (Test-Path -LiteralPath $debugDll -PathType Leaf) {
        $PmmDll = $debugDll
    } else {
        Write-FailureAndExit -Message 'Ydl.Pmm.dll was not found under bin\Release or bin\Debug. Build Ydl.Pmm first or pass -PmmDll.' -Code 1
    }
} else {
    $PmmDll = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($workDir, $PmmDll))
    if (-not (Test-Path -LiteralPath $PmmDll -PathType Leaf)) {
        Write-FailureAndExit -Message 'Specified -PmmDll does not exist.' -Code 1
    }
}

# 2. Validate input extension and default output path
$inputExt = [System.IO.Path]::GetExtension($InputPath)
$isYdlp = $inputExt.Equals('.ydlp', [System.StringComparison]::OrdinalIgnoreCase)
$isPmm  = $inputExt.Equals('.pmm', [System.StringComparison]::OrdinalIgnoreCase)
if (-not $isYdlp -and -not $isPmm) {
    Write-FailureAndExit -Message 'InputPath must end with .pmm or .ydlp.' -Code 1
}

if (-not $ClassifyOnly.IsPresent -and [string]::IsNullOrWhiteSpace($OutputPath)) {
    $fullInput = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($workDir, $InputPath))
    $inputDir  = [System.IO.Path]::GetDirectoryName($fullInput)
    $inputStem = [System.IO.Path]::GetFileNameWithoutExtension($fullInput)
    $OutputPath = Join-Path $inputDir ($inputStem + '.pma')
}

# 3. Build external PMX prefix arguments
$prefixArgs = New-Object 'System.Collections.Generic.List[string]'
if (-not [string]::IsNullOrWhiteSpace($PmxMap)) {
    $prefixArgs.Add('--pmx-map')
    $prefixArgs.Add($PmxMap)
}
if ($null -ne $Pmx -and $Pmx.Count -gt 0) {
    $allCompact = $true
    foreach ($entry in $Pmx) {
        if ($null -eq $entry -or $entry -notmatch '^\d+=[^=]+=.+$') {
            $allCompact = $false
            break
        }
    }
    if ($allCompact) {
        foreach ($entry in $Pmx) {
            $m = [regex]::Match($entry, '^(\d+)=([^=]+)=(.+)$')
            $prefixArgs.Add('--pmx')
            $prefixArgs.Add($m.Groups[1].Value)
            $prefixArgs.Add($m.Groups[2].Value)
            $prefixArgs.Add($m.Groups[3].Value)
        }
    } elseif (($Pmx.Count % 3) -eq 0) {
        for ($i = 0; $i -lt $Pmx.Count; $i += 3) {
            $prefixArgs.Add('--pmx')
            $prefixArgs.Add($Pmx[$i])
            $prefixArgs.Add($Pmx[$i + 1])
            $prefixArgs.Add($Pmx[$i + 2])
        }
    } else {
        Write-FailureAndExit -Message 'Invalid -Pmx specification. Use "actor=record=file.pmx" entries or 3-token (actor, record, file.pmx) tuples.' -Code 1
    }
}

# 4. Run pma-classify
$classifyArgs = New-Object 'System.Collections.Generic.List[string]'
foreach ($p in $prefixArgs) { $classifyArgs.Add($p) }
$classifyArgs.Add('pma-classify')
$classifyArgs.Add($InputPath)
if ($isPmm) {
    $classifyArgs.Add($Page.ToString([System.Globalization.CultureInfo]::InvariantCulture))
}

$classifyRes = Invoke-YdlPmm -DllPath $PmmDll -CliArgs $classifyArgs.ToArray() -WorkingDirectory $workDir
if ($classifyRes.ExitCode -ne 0) {
    $errMsg = if (-not [string]::IsNullOrWhiteSpace($classifyRes.StdErr)) { $classifyRes.StdErr } else { $classifyRes.StdOut }
    Write-FailureAndExit -Message $errMsg -Code $classifyRes.ExitCode
}

$classify = $classifyRes.StdOut | ConvertFrom-Json
$inv = [System.Globalization.CultureInfo]::InvariantCulture

Write-Output ('=== PMA Classification ({0}, CP{1}) ===' -f $classify.inputKind, $classify.codePage)
Write-Output ('Preflight : canExport={0}  ordinaryAccessories={1}  bgTransform={2}  media={3}' -f `
    $classify.canExport, $classify.ordinaryAccessoryCount, $classify.hasBackgroundTransform, $classify.mediaCount)

if ($null -ne $classify.issues) {
    $issueList = @($classify.issues)
    if ($issueList.Count -gt 0) {
        Write-Output 'Issues    :'
        foreach ($issue in $issueList) {
            Write-Output ('  - {0}' -f $issue)
        }
    }
}

$actorRows = New-Object 'System.Collections.Generic.List[object]'
if ($null -ne $classify.actors) {
    foreach ($a in @($classify.actors)) {
        $scoreText = '-'
        if ($null -ne $a.scores) {
            $cScore = ([double]$a.scores.character).ToString('0.##', $inv)
            $eScore = ([double]$a.scores.environment).ToString('0.##', $inv)
            $pScore = ([double]$a.scores.prop).ToString('0.##', $inv)
            $scoreText = '{0}/{1}/{2}' -f $cScore, $eScore, $pScore
        }
        $fitText = if ($a.vmdHeaderFits20Bytes -eq $true) { 'ok' } else { 'OVER' }
        $shadowText = if ($a.selfShadowEnabled -eq $true) { 'on' } else { 'off' }
        $actorRows.Add([PSCustomObject]@{
            Actor      = $a.index
            Status     = $a.status
            Role       = $a.role
            Tag        = (Format-RoleTag -EnvironmentIndoor $a.environmentIndoor -PhysicalStage $a.physicalStage)
            Conf       = $a.confidence
            'C/E/P'    = $scoreText
            '20B'      = $fitText
            SelfShadow = $shadowText
            TopSignals = (Format-TopSignals -Signals $a.signals)
        })
    }
}

if ($actorRows.Count -gt 0) {
    $table = ($actorRows | Format-Table -AutoSize | Out-String -Width 220).TrimEnd()
    Write-Output $table
}

if ($ClassifyOnly.IsPresent) {
    exit 0
}

# 5. Build export-pma arguments
$exportArgs = New-Object 'System.Collections.Generic.List[string]'
foreach ($p in $prefixArgs) { $exportArgs.Add($p) }
$exportArgs.Add('export-pma')
$exportArgs.Add($InputPath)
if ($isPmm) {
    $exportArgs.Add($Page.ToString($inv))
}
$exportArgs.Add($OutputPath)
$exportArgs.Add('--physics')
$exportArgs.Add($Physics)
$exportArgs.Add('--style')
$exportArgs.Add($Style)

if ($null -ne $ModelStyle) {
    foreach ($ms in $ModelStyle) {
        $exportArgs.Add('--model-style')
        $exportArgs.Add($(if ($null -eq $ms) { '' } else { $ms }))
    }
}
if ($null -ne $Role) {
    foreach ($r in $Role) {
        $exportArgs.Add('--role')
        $exportArgs.Add($(if ($null -eq $r) { '' } else { $r }))
    }
}
if ($null -ne $ModelHeader) {
    foreach ($mh in $ModelHeader) {
        $exportArgs.Add('--model-header')
        $exportArgs.Add($(if ($null -eq $mh) { '' } else { $mh }))
    }
}
if ($AllowMissingDependencies.IsPresent) {
    $exportArgs.Add('--allow-missing-dependencies')
}
if ([bool]$Verify) {
    $exportArgs.Add('--verify')
}

# 6. Run export-pma
$exportRes = Invoke-YdlPmm -DllPath $PmmDll -CliArgs $exportArgs.ToArray() -WorkingDirectory $workDir
if ($exportRes.ExitCode -ne 0) {
    $errMsg = if (-not [string]::IsNullOrWhiteSpace($exportRes.StdErr)) { $exportRes.StdErr } else { $exportRes.StdOut }
    Write-FailureAndExit -Message $errMsg -Code $exportRes.ExitCode
}

$exported = $exportRes.StdOut | ConvertFrom-Json

Write-Output ''
Write-Output '=== PMA Export Summary ==='
Write-Output ('SHA-256         : {0}' -f $exported.sha256)
Write-Output ('Size            : {0} bytes' -f $exported.sizeBytes)
Write-Output ('Files           : {0}' -f $exported.fileCount)
Write-Output ('Actors          : {0}' -f $exported.actorCount)
Write-Output ('Physics         : {0}' -f $exported.physics)
Write-Output ('Style           : {0}' -f $exported.style)
Write-Output ('Verified        : {0}' -f $exported.verified)
Write-Output ('Media           : {0}' -f $exported.mediaCount)
Write-Output ('SkippedTextures : {0}' -f $exported.skippedTextureCount)

if ($null -ne $exported.modelStyles) {
    $msProps = @($exported.modelStyles.PSObject.Properties)
    if ($msProps.Count -gt 0) {
        $msPairs = New-Object 'System.Collections.Generic.List[string]'
        foreach ($prop in $msProps) {
            $msPairs.Add(('{0}={1}' -f $prop.Name, $prop.Value))
        }
        Write-Output ('ModelStyles     : {0}' -f ($msPairs.ToArray() -join ', '))
    }
}

if ($exported.skippedTextureCount -gt 0 -and $null -ne $exported.skippedTextures) {
    Write-Output 'Skipped Details :'
    foreach ($sk in @($exported.skippedTextures)) {
        $slotLabel = if ($null -eq $sk.slot) { '-' } else { $sk.slot.ToString() }
        Write-Output ('  - model={0} slot={1} reason={2}' -f $sk.model, $slotLabel, $sk.reason)
    }
}

if ($null -ne $exported.roles) {
    $roleRows = New-Object 'System.Collections.Generic.List[object]'
    foreach ($r in @($exported.roles)) {
        $roleRows.Add([PSCustomObject]@{
            Actor      = $r.index
            Role       = $r.role
            Tag        = (Format-RoleTag -EnvironmentIndoor $r.environmentIndoor -PhysicalStage $r.physicalStage)
            Confidence = $r.confidence
            Overridden = $r.overridden
        })
    }
    if ($roleRows.Count -gt 0) {
        Write-Output 'Final Roles:'
        $roleTable = ($roleRows | Format-Table -AutoSize | Out-String -Width 160).TrimEnd()
        Write-Output $roleTable
    }
}

exit 0
