param([string]$OutputDirectory, [string]$FaceTrackingEngineRoot)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$build = Join-Path $root '.build'
$app = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory, $root) } else { Join-Path $build 'app' }
$offlinePackages = Join-Path $build 'offline-packages'
[IO.Directory]::CreateDirectory($app) | Out-Null
[IO.Directory]::CreateDirectory($offlinePackages) | Out-Null

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$visualStudio = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $visualStudio) { throw 'MSVC x64 build tools are required.' }
$vcVersion = (Get-Content -LiteralPath (Join-Path $visualStudio 'VC/Auxiliary/Build/Microsoft.VCToolsVersion.default.txt') -Raw).Trim()
$vc = Join-Path $visualStudio "VC/Tools/MSVC/$vcVersion"
$sdk = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10'
$sdkVersion = (Get-ChildItem -LiteralPath (Join-Path $sdk 'Include') -Directory |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'um/d3d12.h') } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1).Name
if (-not $sdkVersion) { throw 'A Windows SDK with D3D12 headers is required.' }
$sdkInclude = Join-Path $sdk "Include/$sdkVersion"
$sdkLib = Join-Path $sdk "Lib/$sdkVersion"

$includes = @("$(Join-Path $vc 'include')", "$sdkInclude/ucrt", "$sdkInclude/shared", "$sdkInclude/um", "$sdkInclude/winrt") |
    ForEach-Object { "/I$_" }
$libraries = @("$(Join-Path $vc 'lib/x64')", "$sdkLib/ucrt/x64", "$sdkLib/um/x64") |
    ForEach-Object { "/LIBPATH:$_" }
$fxc = Join-Path $sdk "bin/$sdkVersion/x64/fxc.exe"
if (!(Test-Path -LiteralPath $fxc -PathType Leaf)) {
    $fxc = Get-ChildItem -LiteralPath (Join-Path $sdk 'bin') -Directory |
        Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' -and (Test-Path -LiteralPath (Join-Path $_.FullName 'x64/fxc.exe')) } |
        Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1 | ForEach-Object { Join-Path $_.FullName 'x64/fxc.exe' }
}
& (Join-Path $root 'src/native/Build-Viewport.ps1') -OutputDirectory $app `
    -Cl (Join-Path $vc 'bin/Hostx64/x64/cl.exe') -Includes $includes -Libraries $libraries -Fxc $fxc

$tracker = Join-Path $app 'HumanDuck.FaceTracking.exe'
if ($FaceTrackingEngineRoot) {
    $engine = [IO.Path]::GetFullPath($FaceTrackingEngineRoot, $root)
    $ort = Join-Path $engine 'Engine/Plugins/NNE/NNERuntimeORT/Source/ThirdParty/Onnxruntime/Internal'
    if (!(Test-Path -LiteralPath (Join-Path $ort 'onnxruntime_c_api.h') -PathType Leaf)) {
        throw 'The selected local UE installation is missing the ONNX Runtime build headers.'
    }
    $trackingSource = Join-Path $root 'src/face-tracking/TrackImage.cpp'
    $arguments = @('/nologo', '/std:c++17', '/O2', '/EHsc', '/MT', '/utf-8', "/I$ort") + $includes +
        @("/Fo$(Join-Path $build 'FaceTracking.obj')", "/Fe$tracker", $trackingSource, '/link') +
        $libraries + @('windowscodecs.lib', 'ole32.lib')
    & (Join-Path $vc 'bin/Hostx64/x64/cl.exe') @arguments
    if ($LASTEXITCODE) { throw 'Local face tracking helper build failed.' }
} elseif (Test-Path -LiteralPath $tracker) {
    throw 'The output contains a face tracking helper. Specify its local UE installation or use a clean output.'
}

& (Join-Path $root 'src/dna/build.ps1') -Cl (Join-Path $vc 'bin/Hostx64/x64/cl.exe') `
    -Includes $includes -Libraries $libraries -Output (Join-Path $app 'HumanDuck.Dna.dll') -Build $build

$project = Join-Path $root 'src/HumanDuck/HumanDuck.csproj'
$previousCliHome = $env:DOTNET_CLI_HOME
$previousTelemetry = $env:DOTNET_CLI_TELEMETRY_OPTOUT
$previousCert = $env:DOTNET_GENERATE_ASPNET_CERTIFICATE
try {
    $env:DOTNET_CLI_HOME = Join-Path $build 'dotnet-home'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    & dotnet build $project --nologo -c Release -o $app "-p:RestoreSources=$offlinePackages" -p:DebugType=None -p:DebugSymbols=false
    if ($LASTEXITCODE) { throw 'HumanDuck build failed.' }
} finally {
    $env:DOTNET_CLI_HOME = $previousCliHome
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = $previousTelemetry
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = $previousCert
}
foreach ($name in 'README.md', 'LICENSE', 'LUMEN-EULA.md', 'THIRD_PARTY_NOTICES.md') {
    Copy-Item -LiteralPath (Join-Path $root $name) -Destination $app -Force
}
Write-Output $app
