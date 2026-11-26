[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Project,
    [Parameter(Mandatory)][string]$Request,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$UnrealEditorCmd,
    [switch]$Live,
    [ValidateRange(0, 2147483647)][int]$LiveOwnerPid,
    [ValidateRange(30, 1800)][int]$TimeoutSeconds = 600
)

$ErrorActionPreference = 'Stop'
if (![IO.Path]::IsPathRooted($OutputDirectory)) {
    $OutputDirectory = Join-Path (Get-Location).ProviderPath $OutputDirectory
}
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Choose a new output directory for this render.' }
$null = [IO.Directory]::CreateDirectory($output)
$report = Join-Path $output 'render-result.json'
$capture = Join-Path $output 'capture.json'
$log = Join-Path $output 'Unreal-Lumen.log'
$image = Join-Path $output 'render.png'
$result = [ordered]@{
    schema_version = 1
    success = $false
    error = $null
    image_path = $null
    width = 0
    height = 0
    sha256 = $null
    engine_version = $null
    renderer = $null
    log_path = $log
    process_exit_code = $null
    components = @()
    light_count = 0
    warnings = @()
    renderer_settings = $null
    rhi = $null
    adapter = $null
    ray_tracing_tier = $null
    mirror_horizontally = $false
    floor_top_cm = $null
}

$previousRequest = $env:HUMANDUCK_LUMEN_REQUEST
$previousOutput = $env:HUMANDUCK_LUMEN_OUTPUT
$previousLive = $env:HUMANDUCK_LUMEN_LIVE
$editorProcess = $null
$ownerProcess = $null
try {
    $projectFile = Get-Item -LiteralPath $Project
    if ($projectFile.PSIsContainer -or $projectFile.Extension -ine '.uproject') {
        throw 'An isolated, assembled Unreal project is required.'
    }
    $descriptor = Get-Content -LiteralPath $projectFile.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
    $receiver = @($descriptor.Plugins | Where-Object Name -EQ 'HumanDuckOffline')
    if ($receiver.Count -ne 1 -or $receiver[0].Enabled -isnot [bool] -or $receiver[0].Enabled -ne $Live.IsPresent) {
        throw 'The isolated project has the wrong receiver setting for this Lumen render mode.'
    }

    $requestFile = Get-Item -LiteralPath $Request
    if ($requestFile.PSIsContainer -or $requestFile.Length -le 0 -or $requestFile.Length -gt 131072) {
        throw 'The render request must be a JSON file no larger than 128 KB.'
    }
    $inputs = Get-Content -LiteralPath $requestFile.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($inputs.schema_version -ne 1) { throw 'Unsupported Lumen render request version.' }
    $commandlet = Get-Item -LiteralPath $UnrealEditorCmd
    if ($commandlet.PSIsContainer -or $commandlet.Name -ine 'UnrealEditor-Cmd.exe') {
        throw 'Select UnrealEditor-Cmd.exe from the local Unreal Engine 5.8 installation.'
    }
    $editor = Join-Path $commandlet.DirectoryName 'UnrealEditor.exe'
    if (!(Test-Path -LiteralPath $editor -PathType Leaf)) { throw 'UnrealEditor.exe was not found beside the commandlet.' }
    $engine = (Get-Item -LiteralPath $commandlet.DirectoryName).Parent.Parent.FullName
    $engineVersion = Get-Content -LiteralPath (Join-Path $engine 'Build/Build.version') -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($engineVersion.MajorVersion -ne 5 -or $engineVersion.MinorVersion -ne 8) {
        throw 'This render requires the installed Unreal Engine 5.8.'
    }
    $script = Join-Path $PSScriptRoot 'RenderHumanDuckLumen.py'
    if (!(Test-Path -LiteralPath $script -PathType Leaf)) { throw 'The Lumen render Python script is missing.' }
    if ($Live -and $LiveOwnerPid) { $ownerProcess = Get-Process -Id $LiveOwnerPid }

    $env:HUMANDUCK_LUMEN_REQUEST = $requestFile.FullName
    $env:HUMANDUCK_LUMEN_OUTPUT = $output
    $env:HUMANDUCK_LUMEN_LIVE = if ($Live) { '1' } else { $null }
    $ddc = Join-Path ([IO.Path]::GetTempPath()) 'HumanDuckUE58DDC'
    $rendererSection = '-ini:Engine:[/Script/Engine.RendererSettings]:'
    $arguments = @(('"' + $projectFile.FullName + '"'), ('-ExecutePythonScript="' + $script + '"'),
        '-RenderOffscreen', '-d3d12', '-sm6', '-unattended', '-nop4', '-nosound', '-NoSplash', '-NoTraceServer',
        '-NoTelemetry', '-NoAnalytics', '-NoEOS', '-NoMessageBus', '-NoCrashDialog', '-NoLiveCoding', '-NoZenAutoLaunch',
        '-DDC-NoDefaultGraph',
        '-DDC=(ProjectPak,InstalledProjectPak,EnginePak=InstalledEnginePak,HumanDuckLocal=(Type=FileSystem,CommandLineOverride=HumanDuckDDCPath))',
        ('-HumanDuckDDCPath="' + $ddc + '"'), '-ini:Engine:[HTTP]:bEnableHttp=false',
        '-ini:Engine:[ConsoleVariables]:HomeScreen.EnableHomeScreen=0', ('-abslog="' + $log + '"'))
    foreach ($setting in @('r.ForwardShading=0', 'r.DynamicGlobalIlluminationMethod=1', 'r.ReflectionMethod=1',
            'r.RayTracing=1', 'r.SkinCache.CompileShaders=1', 'r.GenerateMeshDistanceFields=0', 'r.Lumen.HardwareRayTracing=1')) {
        $arguments += $rendererSection + $setting
    }
    $editorProcess = Start-Process -FilePath $editor -WorkingDirectory $commandlet.DirectoryName `
        -ArgumentList $arguments -WindowStyle Hidden -PassThru
    $timedOut = $false
    if ($Live) {
        $statusPath = Join-Path $output 'live-status.json'
        $startup = [Diagnostics.Stopwatch]::StartNew()
        $ready = $false
        while (!$editorProcess.WaitForExit(250)) {
            if ($null -ne $ownerProcess -and $ownerProcess.HasExited) {
                [IO.File]::WriteAllBytes((Join-Path $output 'live-stop'), [byte[]]@())
                $timedOut = !$editorProcess.WaitForExit(25000)
                break
            }
            if ($ready) { continue }
            $state = $null
            if (Test-Path -LiteralPath $statusPath -PathType Leaf) {
                try { $state = Get-Content -LiteralPath $statusPath -Raw -Encoding UTF8 | ConvertFrom-Json }
                catch { }
            }
            if ($state.state -eq 'ready' -and $state.pid -eq $editorProcess.Id -and
                (Select-String -LiteralPath $log -SimpleMatch 'RHI D3D12 with Feature Level SM6 is supported and will be used' -Quiet) -and
                (Select-String -LiteralPath $log -SimpleMatch 'Ray tracing shaders are enabled' -Quiet)) {
                $ready = $true
                continue
            }
            if ($startup.Elapsed.TotalSeconds -ge $TimeoutSeconds) {
                $timedOut = $true
                break
            }
        }
    } else {
        $timedOut = !$editorProcess.WaitForExit($TimeoutSeconds * 1000)
    }
    if ($timedOut) {
        throw 'The Unreal render timed out. See Unreal-Lumen.log for loading and shader progress.'
    }
    $result.process_exit_code = $editorProcess.ExitCode
    if ($Live) {
        $state = if (Test-Path -LiteralPath $statusPath -PathType Leaf) {
            Get-Content -LiteralPath $statusPath -Raw -Encoding UTF8 | ConvertFrom-Json
        }
        if ($state.error) { throw [string]$state.error }
        if ($result.process_exit_code -ne 0 -or $state.state -ne 'stopped') {
            throw "The live renderer exited with code $($result.process_exit_code) before reporting a clean stop. See Unreal-Lumen.log."
        }
        $result.success = $true
        $result.renderer = $state.renderer
        $result.rhi = $state.rhi
        return
    }
    if (!(Test-Path -LiteralPath $capture -PathType Leaf)) {
        throw "Unreal exited $($result.process_exit_code) before reporting a render. Check Unreal-Lumen.log."
    }
    $captured = Get-Content -LiteralPath $capture -Raw -Encoding UTF8 | ConvertFrom-Json
    $result.engine_version = $captured.engine_version
    $result.components = @($captured.components)
    $result.character_lods = $captured.character_lods
    $result.skin_materials = $captured.skin_materials
    $result.face_materials = $captured.face_materials
    $result.creator_environment = $captured.creator_environment
    $result.light_count = $captured.light_count
    $result.warnings = @($captured.warnings)
    $result.renderer_settings = $captured.renderer_settings
    $result.mirror_horizontally = $captured.mirror_horizontally -eq $true
    $result.floor_top_cm = $captured.floor_top_cm
    if ($captured.success -ne $true) {
        if ($captured.error) { throw [string]$captured.error }
        throw 'Unreal did not finish the Lumen render.'
    }
    if ($result.process_exit_code -ne 0) { throw "Unreal exited with code $($result.process_exit_code) after rendering." }
    if (!(Test-Path -LiteralPath $image -PathType Leaf) -or (Get-FileHash -LiteralPath $image).Hash -ine $captured.sha256) {
        throw 'The rendered PNG is missing or differs from the captured image.'
    }
    if (!(Select-String -LiteralPath $log -SimpleMatch 'RHI D3D12 with Feature Level SM6 is supported and will be used' -Quiet)) {
        throw 'Unreal did not confirm a Direct3D 12 SM6 rendering device.'
    }
    if (!(Select-String -LiteralPath $log -SimpleMatch 'Ray tracing is enabled' -Quiet) -or
        !(Select-String -LiteralPath $log -SimpleMatch 'Ray tracing shaders are enabled' -Quiet)) {
        throw 'Unreal did not enable the hardware ray tracing renderer and its shaders.'
    }
    $adapterMatch = Select-String -LiteralPath $log -Pattern 'LogRHI:\s+Name:\s+(?<adapter>.+)$' | Select-Object -First 1
    if ($adapterMatch) { $result.adapter = $adapterMatch.Matches[0].Groups['adapter'].Value.Trim() }
    $tierMatch = Select-String -LiteralPath $log -Pattern 'D3D12 ray tracing tier (?<tier>\d+(?:\.\d+)?)' | Select-Object -First 1
    if ($tierMatch) { $result.ray_tracing_tier = $tierMatch.Matches[0].Groups['tier'].Value }
    $result.rhi = 'D3D12 SM6'
    $result.renderer = 'lumen-hardware-raytracing'
    $result.image_path = $image
    $result.width = $captured.width
    $result.height = $captured.height
    $result.sha256 = $captured.sha256
    $result.success = $true
} catch {
    $result.error = $_.Exception.Message
} finally {
    if ($null -ne $editorProcess) {
        try {
            if (!$editorProcess.HasExited) {
                try {
                    $terminator = Join-Path ([Environment]::SystemDirectory) 'taskkill.exe'
                    $termination = Start-Process -FilePath $terminator -ArgumentList @('/PID', $editorProcess.Id, '/T', '/F') `
                        -WindowStyle Hidden -PassThru
                    try { if (!$termination.WaitForExit(5000)) { $termination.Kill() } }
                    finally { $termination.Dispose() }
                } finally {
                    if (!$editorProcess.HasExited) { $editorProcess.Kill() }
                }
            }
            $editorProcess.WaitForExit()
            $result.process_exit_code = $editorProcess.ExitCode
        } catch {
            $result.warnings += "Could not finish stopping the isolated renderer. $($_.Exception.Message)"
        } finally { $editorProcess.Dispose() }
    }
    if ($null -ne $ownerProcess) { $ownerProcess.Dispose() }
    $env:HUMANDUCK_LUMEN_REQUEST = $previousRequest
    $env:HUMANDUCK_LUMEN_OUTPUT = $previousOutput
    $env:HUMANDUCK_LUMEN_LIVE = $previousLive
    $temporary = $report + '.tmp'
    [IO.File]::WriteAllText($temporary, ($result | ConvertTo-Json -Depth 12), [Text.UTF8Encoding]::new($false))
    [IO.File]::Move($temporary, $report)
}

Write-Output $report
if (!$result.success) {
    [Console]::Error.WriteLine($result.error)
    exit 1
}
