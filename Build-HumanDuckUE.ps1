param([Parameter(Mandatory)][string]$EngineRoot, [string]$BuildDirectory,
    [string]$BundleDirectory = '.build/ue-plugin/HumanDuckOffline')

$ErrorActionPreference = 'Stop'
$engine = (Resolve-Path -LiteralPath $EngineRoot).Path
$build = Join-Path $engine 'Engine/Build/BatchFiles/Build.bat'
if (!(Test-Path -LiteralPath $build -PathType Leaf)) { throw 'Point EngineRoot to a local UE installation.' }
$hostSource = Join-Path $PSScriptRoot 'src/ue/PluginHost'
if (!$BuildDirectory) {
    $BuildDirectory = Join-Path $PSScriptRoot '.build/UEPluginHost'
    if ($BuildDirectory -cmatch '[^\x00-\x7f]') {
        # MSVC's UE precompiled header response file needs an ASCII build path.
        $workspaceHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData(
            [Text.Encoding]::UTF8.GetBytes($PSScriptRoot))).Substring(0, 12)
        $BuildDirectory = Join-Path ([IO.Path]::GetTempPath()) "HumanDuck-UEPluginHost-$workspaceHash"
    }
}
$output = [IO.Path]::GetFullPath($BuildDirectory, $PSScriptRoot)
if ($output -cmatch '[^\x00-\x7f]') { throw 'Use -BuildDirectory to select an ASCII build path.' }
$plugins = [IO.Directory]::CreateDirectory((Join-Path $output 'Plugins')).FullName
Copy-Item -LiteralPath (Join-Path $hostSource 'OfflineAssembly.uproject') -Destination $output -Force
Copy-Item -LiteralPath (Join-Path $hostSource 'Source') -Destination $output -Recurse -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'src/ue/HumanDuckOffline') -Destination $plugins -Recurse -Force
$project = Join-Path $output 'OfflineAssembly.uproject'
$ubaRoot = [IO.Directory]::CreateDirectory((Join-Path $output 'UBA')).FullName
& $build OfflineAssemblyEditor Win64 Development "-Project=$project" "-UBARootDir=$ubaRoot" -WaitMutex -NoHotReloadFromIDE -NoUBA -NoXGE -NoFASTBuild -NoSNDBS -MaxParallelActions=2
if ($LASTEXITCODE) { throw 'UE plugin build failed.' }
$built = Join-Path $plugins 'HumanDuckOffline'
$bundle = [IO.Path]::GetFullPath($BundleDirectory, $PSScriptRoot)
foreach ($file in 'HumanDuckOffline.uplugin','Binaries/Win64/UnrealEditor.modules','Binaries/Win64/UnrealEditor-HumanDuckOffline.dll') {
    $destination = Join-Path $bundle $file
    [IO.Directory]::CreateDirectory((Split-Path -Parent $destination)) | Out-Null
    Copy-Item -LiteralPath (Join-Path $built $file) -Destination $destination -Force
}
Write-Output $bundle
