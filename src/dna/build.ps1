param(
    [Parameter(Mandatory)][string]$Cl,
    [Parameter(Mandatory)][string[]]$Includes,
    [Parameter(Mandatory)][string[]]$Libraries,
    [Parameter(Mandatory)][string]$Output,
    [Parameter(Mandatory)][string]$Build
)

$ErrorActionPreference = 'Stop'
$vendor = [IO.Path]::GetFullPath('../../third_party', $PSScriptRoot)
$sdk = Join-Path $vendor 'OpenRigLogic'
$objects = Join-Path $Build 'openriglogic-d3d329b'
[IO.Directory]::CreateDirectory($objects) | Out-Null
$sourceList = Get-Content -LiteralPath (Join-Path $sdk 'cmake/RLDependencies.cmake') -Raw
$sources = @([regex]::Matches($sourceList, '(?m)^\s+(src/[^\s)]+\.cpp)') |
    ForEach-Object { Join-Path $sdk $_.Groups[1].Value })
$objectFiles = @($sources | ForEach-Object {
    Join-Path $objects ([IO.Path]::GetFileNameWithoutExtension($_) + '.obj')
})
if ($sources.Count -ne 106 -or @($objectFiles | Sort-Object -Unique).Count -ne $sources.Count) {
    throw 'Unexpected OpenRigLogic build source list.'
}

function Invoke-Tool([string]$Executable, [string[]]$Options, [string]$Step) {
    $responseFile = Join-Path $objects "$Step.rsp"
    $Options | ForEach-Object { '"' + $_ + '"' } | Set-Content -LiteralPath $responseFile -Encoding Unicode
    & $Executable "@$responseFile"
    if ($LASTEXITCODE) { throw "$Step failed." }
}

$common = @('/nologo','/std:c++17','/O2','/EHsc','/MT','/utf-8','/DNDEBUG','/DNOMINMAX','/DWIN32_LEAN_AND_MEAN','/DUNICODE','/D_UNICODE') +
    $Includes + @("/I$sdk/include")
$rotations = @('XYZ','XZY','YXZ','YZX','ZXY','ZYX') |
    ForEach-Object { "/DRL_BUILD_WITH_${_}_ROTATION_ORDER" }
Invoke-Tool $Cl ($common + @('/c','/MP8',"/I$sdk/src","/Fo$objects/") + $rotations + $sources) 'OpenRigLogic'

$bridge = Join-Path $PSScriptRoot 'DnaBridge.cpp'
$bridgeObject = Join-Path $objects 'HumanDuck.Dna.obj'
Invoke-Tool $Cl ($common + @('/c','/W4',"/I$vendor","/Fo$bridgeObject",$bridge)) 'DnaBridge'
$linker = Join-Path (Split-Path -Parent $Cl) 'link.exe'
Invoke-Tool $linker (@('/nologo','/DLL',$bridgeObject) + $objectFiles + $Libraries +
    @("/OUT:$Output", "/IMPLIB:$(Join-Path $objects 'HumanDuck.Dna.lib')")) 'DnaLink'
Copy-Item -LiteralPath (Join-Path $sdk 'LICENSE') -Destination (Join-Path (Split-Path -Parent $Output) 'OpenRigLogic-LICENSE.txt') -Force
Copy-Item -LiteralPath (Join-Path $vendor 'nlohmann/LICENSE.MIT') -Destination (Join-Path (Split-Path -Parent $Output) 'nlohmann-LICENSE.txt') -Force
