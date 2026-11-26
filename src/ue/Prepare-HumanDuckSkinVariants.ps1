[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Project,
    [Parameter(Mandatory)][string]$Role,
    [Parameter(Mandatory)][string]$EngineRoot,
    [Parameter(Mandatory)][string]$PluginDirectory,
    [Parameter(Mandatory)][string]$DdcDirectory,
    [string]$EyelashScript
)

$ErrorActionPreference = 'Stop'
$workspace = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$prepared = Get-Item -LiteralPath $Project
$folder = $prepared.DirectoryName
if (!$folder.StartsWith($workspace + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
    $prepared.Extension -ne '.uproject' -or $Role -cnotmatch '^/Game/HumanDuck/[A-Za-z0-9_]+_Assembled$') {
    throw '请选择工作区中已经准备好的内嵌工程。'
}
if (!(Test-Path -LiteralPath (Join-Path $folder ('Content/' + $Role.Substring('/Game/'.Length) + '/SK_Face.uasset')) -PathType Leaf)) {
    throw "准备工程缺少装配头部 · $Role"
}
$editor = Join-Path $EngineRoot 'Engine/Binaries/Win64/UnrealEditor-Cmd.exe'
$modules = 'Binaries/Win64/UnrealEditor.modules'
$receiver = Get-Content -LiteralPath (Join-Path $PluginDirectory $modules) -Raw | ConvertFrom-Json
$engine = Get-Content -LiteralPath (Join-Path (Split-Path -Parent $editor) 'UnrealEditor.modules') -Raw | ConvertFrom-Json
if ($receiver.BuildId -cne $engine.BuildId -or $receiver.Modules.HumanDuckOffline -cne 'UnrealEditor-HumanDuckOffline.dll') {
    throw '用于准备材质变体的 HumanDuck 接收器需与本机 UE BuildId 匹配。'
}
$plugin = Join-Path $folder 'Plugins/HumanDuckOffline'
foreach ($file in 'HumanDuckOffline.uplugin', $modules, 'Binaries/Win64/UnrealEditor-HumanDuckOffline.dll') {
    $target = Join-Path $plugin $file
    [IO.Directory]::CreateDirectory((Split-Path -Parent $target)) | Out-Null
    Copy-Item -LiteralPath (Join-Path $PluginDirectory $file) -Destination $target
}
$pluginDescriptor = Join-Path $plugin 'HumanDuckOffline.uplugin'
$pluginSettings = Get-Content -LiteralPath $pluginDescriptor -Raw | ConvertFrom-Json
$pluginSettings.EnabledByDefault = $false
$pluginSettings | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $pluginDescriptor -Encoding utf8

$descriptor = [IO.File]::ReadAllText($prepared.FullName)
$settings = $descriptor | ConvertFrom-Json
$settings.PSObject.Properties.Remove('Modules')
$settings.Plugins = @($settings.Plugins | Where-Object Name -notin 'PythonScriptPlugin','HumanDuckOffline')
$settings.Plugins += @([pscustomobject]@{Name='PythonScriptPlugin';Enabled=$true},
    [pscustomobject]@{Name='HumanDuckOffline';Enabled=$true})
$out = Join-Path $folder 'SkinVariants.json'
$lashOut = Join-Path $folder 'EyelashVariants.json'
$log = Join-Path $folder 'SkinVariants.log'
$temp = [IO.Directory]::CreateDirectory((Join-Path $folder 'CookTemp')).FullName
$start = [Diagnostics.ProcessStartInfo]::new($editor)
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.WorkingDirectory = Split-Path -Parent $editor
$start.Environment['TEMP'] = $temp
$start.Environment['TMP'] = $temp
$start.Environment['HUMANDUCK_EMBEDDED_SKIN_ROLE'] = $Role
$start.Environment['HUMANDUCK_EMBEDDED_SKIN_REPORT'] = $out
if ($EyelashScript) {
    $lash = (Get-Item -LiteralPath $EyelashScript).FullName
    if (!$lash.StartsWith($workspace + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetExtension($lash) -ne '.py') {
        throw '请选择工作区中用来准备原生睫毛的 Python 脚本。'
    }
    $start.Environment['HUMANDUCK_EYELASH_SCRIPT'] = $lash
    $start.Environment['HUMANDUCK_MATERIAL_ROLE'] = $Role
    $start.Environment['HUMANDUCK_EYELASH_REPORT'] = $lashOut
}
$script = Join-Path $PSScriptRoot 'Prepare-HumanDuckSkinVariants.py'
foreach ($argument in $prepared.FullName, '-run=pythonscript', "-script=$script", '-NullRHI',
    '-unattended', '-NoSplash', '-NoTraceServer', '-NoEOS', '-NoAnalytics', '-NoTelemetry',
    '-NoMessageBus', '-NoZenAutoLaunch', '-nop4', '-nosound', '-DDC-NoDefaultGraph',
    '-DDC=(ProjectPak,InstalledProjectPak,EnginePak=InstalledEnginePak,HumanDuckLocal=(Type=FileSystem,CommandLineOverride=HumanDuckDDCPath))',
    "-HumanDuckDDCPath=$DdcDirectory", "-AbsLog=$log") { $start.ArgumentList.Add($argument) }
try {
    Remove-Item -LiteralPath $out, $lashOut -Force -ErrorAction SilentlyContinue
    $settings | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $prepared.FullName -Encoding utf8
    $process = [Diagnostics.Process]::Start($start)
    try {
        $process.WaitForExit()
        if ($process.ExitCode -ne 0 -or !(Test-Path -LiteralPath $out -PathType Leaf) -or
            ($EyelashScript -and !(Test-Path -LiteralPath $lashOut -PathType Leaf))) {
            throw "UE 材质变体准备失败 · $log"
        }
    }
    finally { $process.Dispose() }
}
finally { [IO.File]::WriteAllText($prepared.FullName, $descriptor, [Text.UTF8Encoding]::new($false)) }

$report = Get-Content -LiteralPath $out -Raw | ConvertFrom-Json
if (!$report.packages.Count) { throw "没有已保存的皮肤材质变体 · $out" }
foreach ($package in $report.packages) {
    if ($package -cnotmatch ('^' + [regex]::Escape($Role) + '/(?:MI_HumanDuck_EmbeddedSkin_[0-6]_(?:[1-9]|1[0-6])|T_HumanDuck_Linear_T_Chr0035_(?:Body|Chest)_Ca)$') -or
        !(Test-Path -LiteralPath (Join-Path $folder ('Content/' + $package.Substring('/Game/'.Length) + '.uasset')) -PathType Leaf)) {
        throw "生成的材质变体无效 · $package"
    }
    $package
}
