param(
    [Parameter(Mandatory)][string]$EngineRoot,
    [string]$OutputDirectory = '.build/scene-cook',
    [string]$DdcDirectory = '.build/scene-ddc',
    [string]$ReadOnlyDdcDirectory
)

$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'src/ue/EmbeddedPreview'
$engine = [IO.Path]::GetFullPath($EngineRoot, $PSScriptRoot)
$editor = Join-Path $engine 'Engine/Binaries/Win64/UnrealEditor-Cmd.exe'
if (!(Test-Path -LiteralPath $editor -PathType Leaf)) { throw 'Choose the root of a UE 5.8 installation.' }
$output = [IO.Path]::GetFullPath($OutputDirectory, $PSScriptRoot)
if (Test-Path -LiteralPath $output) { throw 'Choose a new directory for the clean cook.' }
$temp = [IO.Directory]::CreateDirectory((Join-Path $output 'Temp')).FullName
$ddc = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($DdcDirectory, $PSScriptRoot)).FullName
$project = Join-Path $output 'HumanDuckEmbeddedPreview.uproject'
Copy-Item -LiteralPath (Join-Path $source 'Config') -Destination $output -Recurse
Add-Content -LiteralPath (Join-Path $output 'Config/DefaultGame.ini') -Value "`n[HumanDuck.EmbeddedPreview]`nSceneOnly=True"
$descriptor = [ordered]@{
    FileVersion = 3
    EngineAssociation = '5.8'
    DisableEnginePluginsByDefault = $true
    Plugins = @(
        @{ Name = 'ProceduralMeshComponent'; Enabled = $true },
        @{ Name = 'HairStrands'; Enabled = $true },
        @{ Name = 'PythonScriptPlugin'; Enabled = $true },
        @{ Name = 'EditorScriptingUtilities'; Enabled = $true }
    )
}
$descriptor | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $project -Encoding utf8
$nodes = 'ProjectPak,InstalledProjectPak,EnginePak=InstalledEnginePak,HumanDuckLocal=(Type=FileSystem,CommandLineOverride=HumanDuckDDCPath)'
$common = @('-NullRHI','-unattended','-NoSplash','-NoTraceServer','-NoEOS','-NoAnalytics','-NoTelemetry',
    '-NoMessageBus','-NoZenAutoLaunch','-nop4','-nosound','-DDC-NoDefaultGraph',"-HumanDuckDDCPath=$ddc")
if ($ReadOnlyDdcDirectory) {
    $readCache = (Resolve-Path -LiteralPath $ReadOnlyDdcDirectory).Path
    $nodes += ',Prior=(Type=FileSystem,ReadOnly=true,CommandLineOverride=HumanDuckPriorDDCPath)'
    $common += "-HumanDuckPriorDDCPath=$readCache"
}
$common += "-DDC=($nodes)"

function Invoke-CookEditor([string]$Step, [string[]]$Options) {
    $log = Join-Path $output "$Step.log"
    $start = [Diagnostics.ProcessStartInfo]::new($editor)
    $start.WorkingDirectory = [IO.Path]::GetDirectoryName($editor)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.Environment['TEMP'] = $temp
    $start.Environment['TMP'] = $temp
    foreach ($arg in @($project) + $Options + $common + @("-AbsLog=$log")) { $start.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $process.WaitForExit()
        if ($process.ExitCode) { throw "$Step failed ($($process.ExitCode)). See $log" }
    } finally { $process.Dispose() }
}
foreach ($script in 'Prepare-SculptClay.py','Prepare-ImportMaterial.py') {
    Invoke-CookEditor ([IO.Path]::GetFileNameWithoutExtension($script)) @('-run=pythonscript',"-script=$(Join-Path $source $script)")
}
$descriptor.Plugins = @($descriptor.Plugins | Where-Object { $_.Name -notin 'PythonScriptPlugin','EditorScriptingUtilities' })
$descriptor | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $project -Encoding utf8
Invoke-CookEditor 'Cook' @('-run=Cook','-TargetPlatform=Windows','-Map=/Engine/Maps/Entry',
    '-Package=/Game/HumanDuck/M_HumanDuck_Imported+/Game/HumanDuck/M_HumanDuck_SculptClay','-SkipZenStore')
$cooked = Join-Path $output 'Saved/Cooked/Windows'
$game = Join-Path $cooked 'HumanDuckEmbeddedPreview'
foreach ($file in 'AssetRegistry.bin','Content/HumanDuck/M_HumanDuck_Imported.uasset','Content/HumanDuck/M_HumanDuck_SculptClay.uasset') {
    if (!(Test-Path -LiteralPath (Join-Path $game $file) -PathType Leaf)) { throw "Missing clean cook output: $file" }
}
$descriptor['Modules'] = @(@{ Name = 'HumanDuckEmbeddedPreview'; Type = 'Runtime'; LoadingPhase = 'Default' })
$descriptor | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $project -Encoding utf8
@{ cook_success = $true; sceneOnly = $true; sculpt_clay_material = '/Game/HumanDuck/M_HumanDuck_SculptClay.M_HumanDuck_SculptClay' } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'build-info.json') -Encoding utf8
Write-Output $cooked
