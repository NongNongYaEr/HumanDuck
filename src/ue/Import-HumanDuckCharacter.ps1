param(
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][string]$Project,
    [Parameter(Mandatory)][string]$UnrealEditorCmd,
    [switch]$Assemble,
    [switch]$NoEOS,
    [ValidateSet('0','2','4')][int]$MinimumLod = 0
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
if ($PSBoundParameters.ContainsKey('MinimumLod') -and !$Assemble) {
    throw '-MinimumLod requires -Assemble.'
}
$packageFile = Get-Item -LiteralPath $Package
$projectFile = Get-Item -LiteralPath $Project
$editor = Get-Item -LiteralPath $UnrealEditorCmd
if ($packageFile.Extension -ne '.hdue' -or $projectFile.Extension -ne '.uproject' -or
    $editor.Name -ne 'UnrealEditor-Cmd.exe' -or $packageFile.PSIsContainer -or $projectFile.PSIsContainer -or $editor.PSIsContainer) {
    throw 'Expected a .hdue package, a .uproject file, and UnrealEditor-Cmd.exe.'
}
if ($Assemble -and !(Test-Path -LiteralPath (Join-Path $projectFile.DirectoryName 'Plugins/HumanDuckOffline/HumanDuckOffline.uplugin') -PathType Leaf)) {
    throw 'Install the HumanDuck Offline Assembly plugin in this project using Install-HumanDuckUE.ps1.'
}

$editors = Get-CimInstance Win32_Process -Filter "Name = 'UnrealEditor.exe'" -ErrorAction SilentlyContinue
foreach ($openEditor in $editors) {
    if ($openEditor.CommandLine -and
        $openEditor.CommandLine.IndexOf($projectFile.Name, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
        throw "Close $($projectFile.Name) in Unreal Editor before importing."
    }
}

$reportDir = [IO.Directory]::CreateDirectory((Join-Path $projectFile.DirectoryName 'Saved/HumanDuckImport'))
$run = [Guid]::NewGuid().ToString('N')
$report = Join-Path $reportDir.FullName "$run.json"
$ownerRecord = Join-Path $reportDir.FullName "$run.owner.json"
$log = Join-Path $reportDir.FullName "$run.log"
$script = Join-Path $PSScriptRoot 'ImportHumanDuck.py'
$previousPackage = $env:HUMANDUCK_UE_PACKAGE
$previousReport = $env:HUMANDUCK_UE_REPORT
$previousAssembly = $env:HUMANDUCK_UE_ASSEMBLE
$previousMinimumLod = $env:HUMANDUCK_UE_MINIMUM_LOD

function Undo-OwnedOutfitOutput {
    if (!(Test-Path -LiteralPath $ownerRecord -PathType Leaf)) { return $false }
    if (((Get-Item -LiteralPath $ownerRecord -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw 'Invalid Outfit import ownership record.'
    }
    $owned = Get-Content -LiteralPath $ownerRecord -Raw | ConvertFrom-Json
    if ($owned.run -cne $run -or $owned.asset_name -cnotmatch '^HD_[A-Za-z0-9_]{1,96}$') {
        throw 'Invalid Outfit import ownership record.'
    }
    $content = [IO.Path]::GetFullPath((Join-Path $projectFile.DirectoryName 'Content'))
    $humanDuck = Join-Path $content 'HumanDuck'
    $assembly = [IO.Path]::GetFullPath((Join-Path $humanDuck "$($owned.asset_name)_Assembled"))
    $characterFiles = @('.uasset','.uexp','.ubulk','.uptnl' | ForEach-Object {
        [IO.Path]::GetFullPath((Join-Path $humanDuck ($owned.asset_name + $_)))
    })
    foreach ($target in @($assembly) + $characterFiles) {
        if ((Split-Path -Parent $target) -ine $humanDuck) { throw 'Outfit rollback target is outside the project output folder.' }
    }
    foreach ($path in @($content, $humanDuck, $assembly) + $characterFiles) {
        $item = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
        if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'Outfit rollback found a redirected path in the project output.'
        }
    }
    if (Test-Path -LiteralPath $assembly) {
        if (!(Test-Path -LiteralPath $assembly -PathType Container) -or
            (Get-ChildItem -LiteralPath $assembly -Recurse -Force | Where-Object {
                ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0
            } | Select-Object -First 1)) {
            throw 'Outfit rollback found an unexpected assembly layout.'
        }
        Remove-Item -LiteralPath $assembly -Recurse -Force
    }
    foreach ($path in $characterFiles) {
        if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path -Force }
    }
    return $true
}

try {
    $projectLock = [IO.File]::Open((Join-Path $reportDir.FullName 'import.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
} catch [IO.IOException] {
    throw "Could not lock $($projectFile.Name) for import. Check whether another HumanDuck import is running."
}
try {
    $env:HUMANDUCK_UE_PACKAGE = $packageFile.FullName
    $env:HUMANDUCK_UE_REPORT = $report
    $env:HUMANDUCK_UE_ASSEMBLE = if ($Assemble) { '1' } else { '0' }
    $env:HUMANDUCK_UE_MINIMUM_LOD = if ($Assemble) { [string]$MinimumLod } else { $null }
    $ddc = Join-Path ([IO.Path]::GetTempPath()) 'HumanDuckUE58DDC'
    $arguments = @(('"' + $projectFile.FullName + '"'), '-run=pythonscript', ('-script="' + $script + '"'),
        '-nullrhi', '-unattended', '-nop4', '-nosound', '-NoSplash', '-NoTraceServer', '-NoTelemetry',
        '-NoAnalytics', '-NoMessageBus', '-NoCrashDialog',
        '-DDC=(ProjectPak,InstalledProjectPak,EnginePak=InstalledEnginePak,HumanDuckLocal=(Type=FileSystem,CommandLineOverride=HumanDuckDDCPath))',
        ('-HumanDuckDDCPath="' + $ddc + '"'), '-DDC-NoDefaultGraph', '-DDC-ForceMemoryCache', '-NoZenAutoLaunch',
        '-NoLiveCoding', '-ini:Engine:[HTTP]:bEnableHttp=false', ('-abslog="' + $log + '"'))
    if ($NoEOS) { $arguments += '-NoEOS' }
    $process = Start-Process -FilePath $editor.FullName -WorkingDirectory $editor.DirectoryName `
        -ArgumentList $arguments -WindowStyle Hidden -Wait -PassThru
    $result = $null
    if (Test-Path -LiteralPath $report -PathType Leaf) {
        try { $result = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json } catch { }
    }
    if ($process.ExitCode -ne 0 -or !$result.success -or ($Assemble -and
            (!$result.blueprint -or $result.assembly_min_lod -ne $MinimumLod))) {
        $rolledBack = !$result.outfit_rollback -and (Undo-OwnedOutfitOutput)
        if (!$result) {
            $errorText = 'UE exited before writing an import result.'
            if ($rolledBack) { $errorText += ' The new Outfit assembly was removed. Check the UE log and source UV topology.' }
            $result = [pscustomobject]@{success=$false; error=$errorText; outfit_crash_rollback=$rolledBack; exit_code=$process.ExitCode}
            $result | ConvertTo-Json | Set-Content -LiteralPath $report -Encoding utf8
        }
        throw "UE import or assembly failed. See $report and $log`n$($result.error)"
    }
    if ($Assemble) { Write-Output $result.blueprint } else { Write-Output $result.asset }
    Write-Output "Report: $report"
}
finally {
    if (Test-Path -LiteralPath $ownerRecord -PathType Leaf) { Remove-Item -LiteralPath $ownerRecord -Force }
    $projectLock.Dispose()
    $env:HUMANDUCK_UE_PACKAGE = $previousPackage
    $env:HUMANDUCK_UE_REPORT = $previousReport
    $env:HUMANDUCK_UE_ASSEMBLE = $previousAssembly
    $env:HUMANDUCK_UE_MINIMUM_LOD = $previousMinimumLod
}
