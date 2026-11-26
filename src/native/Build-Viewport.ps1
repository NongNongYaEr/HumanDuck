param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$Cl,
    [Parameter(Mandatory)][string[]]$Includes,
    [Parameter(Mandatory)][string[]]$Libraries,
    [string]$Fxc
)

$ErrorActionPreference = 'Stop'
$output = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputDirectory)).FullName
$build = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath('../../.build', $PSScriptRoot)).FullName
$stage = [IO.Directory]::CreateDirectory((Join-Path $build ('viewport-build-' + [guid]::NewGuid().ToString('N')))).FullName
$source = Join-Path $PSScriptRoot 'Viewport.cpp'
$shader = Join-Path $stage 'Viewport.hlsl'
try {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Viewport.hlsl') -Destination $shader
    $arguments = @('/nologo', '/std:c++17', '/O2', '/EHsc', '/W4', '/MT', '/LD', '/utf-8', '/DUNICODE', '/D_UNICODE')
    $extraLibraries = @()
    if ($Fxc -and (Test-Path -LiteralPath $Fxc -PathType Leaf)) {
        $profiles = [ordered]@{
            'vs_5_0' = @('VertexMain', 'VertexImportMatcap', 'VertexImportGuide', 'VertexGuideMain', 'VertexBoneMain', 'VertexSurfaceMain')
            'ps_5_0' = @('PixelMain', 'PixelImportMatcap', 'PixelImportGuide', 'PixelWireMain', 'PixelGuideMain', 'PixelBoneMain',
                'PixelSurfaceMain', 'PixelLashCardMain')
        }
        $headers = @()
        $rows = @()
        foreach ($target in $profiles.Keys) {
            foreach ($entry in $profiles[$target]) {
                $header = "$entry.bytecode.h"
                $symbol = "Compiled$entry"
                & $Fxc /nologo /Ges /O3 /T $target /E $entry /Fh (Join-Path $stage $header) /Vn $symbol $shader
                if ($LASTEXITCODE) { throw "Viewport shader compilation failed for $entry ($target)." }
                $headers += '#include "{0}"' -f $header
                $rows += '    {{ "{0}", "{1}", {2}, sizeof({2}) }},' -f $entry, $target, $symbol
            }
        }
        $bytes = (Get-Item -LiteralPath $shader).Length
        $hash = [Convert]::FromHexString((Get-FileHash -LiteralPath $shader -Algorithm SHA256).Hash)
        $values = ($hash | ForEach-Object { '0x{0:x2}' -f $_ }) -join ', '
        $metadata = $headers + @(
            "constexpr size_t CompiledViewportSourceBytes = $bytes;",
            "constexpr std::array<BYTE, 32> CompiledViewportSourceHash{ $values };",
            'constexpr CompiledViewportShader CompiledViewportShaders[]{'
        ) + $rows + @('};')
        $metadata | Set-Content -LiteralPath (Join-Path $stage 'ViewportShaders.generated.h') -Encoding ascii
        $arguments += "/I$stage", '/DHUMANDUCK_EMBED_VIEWPORT_SHADERS'
        $extraLibraries += 'bcrypt.lib'
    } else {
        Write-Warning 'Windows SDK fxc.exe was unavailable. The viewport will compile its shaders when opened.'
    }

    $dll = Join-Path $output 'HumanDuck.Viewport.dll'
    $arguments += $Includes + @("/Fo$(Join-Path $stage 'Viewport.obj')", $source, '/link') +
        $Libraries + @("/OUT:$dll", "/IMPLIB:$(Join-Path $stage 'HumanDuck.Viewport.lib')", 'd3d12.lib', 'dxgi.lib', 'd3dcompiler.lib') + $extraLibraries
    & $Cl @arguments
    if ($LASTEXITCODE) { throw 'DX12 viewport build failed.' }
    Copy-Item -LiteralPath $shader -Destination $output -Force
} finally {
    if ([IO.Path]::GetDirectoryName($stage) -ieq $build -and
        [IO.Path]::GetFileName($stage) -match '^viewport-build-[a-f0-9]{32}$') {
        [IO.Directory]::Delete($stage, $true)
    }
}
