param([Parameter(Mandatory)][string]$EngineRoot, [string]$BuildDirectory,
    [string]$OutputDirectory = '.build/identity-bridge', [ValidateRange(1, 64)][int]$MaxParallelActions)

$ErrorActionPreference = 'Stop'
$engine = (Resolve-Path -LiteralPath $EngineRoot).Path
$build = Join-Path $engine 'Engine/Build/BatchFiles/Build.bat'
$versionPath = Join-Path $engine 'Engine/Build/Build.version'
if (!(Test-Path -LiteralPath $build -PathType Leaf) -or !(Test-Path -LiteralPath $versionPath -PathType Leaf)) {
    throw 'Point EngineRoot to a local UE 5.8 installation.'
}
$version = Get-Content -LiteralPath $versionPath -Raw | ConvertFrom-Json
if ($version.MajorVersion -ne 5 -or $version.MinorVersion -ne 8) { throw 'The Identity bridge requires UE 5.8.' }
if (!$BuildDirectory) {
    $BuildDirectory = Join-Path $PSScriptRoot '.build/IdentityBridgeHost'
    if ($BuildDirectory -cmatch '[^\x00-\x7f]') {
        # The Unreal build toolchain needs an ASCII path for precompiled header response files.
        $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData(
            [Text.Encoding]::UTF8.GetBytes($PSScriptRoot))).Substring(0, 12)
        $BuildDirectory = Join-Path ([IO.Path]::GetTempPath()) "HumanDuck-IdentityBridge-$hash"
    }
}
$hostPath = [IO.Path]::GetFullPath($BuildDirectory, $PSScriptRoot)
if ($hostPath -cmatch '[^\x00-\x7f]') { throw 'Use -BuildDirectory to select an ASCII build path.' }
$source = Join-Path $PSScriptRoot 'src/ue/IdentityBridge'
[IO.Directory]::CreateDirectory($hostPath) | Out-Null
foreach ($entry in 'IdentityBridge.uproject','Source','Config') {
    Copy-Item -LiteralPath (Join-Path $source $entry) -Destination $hostPath -Recurse -Force
}
$project = Join-Path $hostPath 'IdentityBridge.uproject'
$parallel = @()
if ($MaxParallelActions) { $parallel += "-MaxParallelActions=$MaxParallelActions" }
& $build IdentityBridgeEditor Win64 Development "-Project=$project" -WaitMutex -NoHotReloadFromIDE -NoUBA -NoXGE -NoFASTBuild -NoSNDBS @parallel
if ($LASTEXITCODE) { throw 'UE Identity bridge build failed.' }

$bundle = [IO.Path]::GetFullPath($OutputDirectory, $PSScriptRoot)
foreach ($entry in 'IdentityBridge.uproject','Config/DefaultEngine.ini','Binaries/Win64/UnrealEditor.modules',
                   'Binaries/Win64/UnrealEditor-HumanDuckIdentityBridge.dll') {
    $destination = Join-Path $bundle $entry
    [IO.Directory]::CreateDirectory((Split-Path -Parent $destination)) | Out-Null
    Copy-Item -LiteralPath (Join-Path $hostPath $entry) -Destination $destination -Force
}
Write-Output $bundle
