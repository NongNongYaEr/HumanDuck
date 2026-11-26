[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$CookDirectory,
    [string]$EngineRoot = 'C:/Program Files/Epic Games/UE_5.8',
    [string]$BuildDirectory,
    [string]$OutputDirectory,
    [string]$GeometryMap
)

$ErrorActionPreference = 'Stop'
$projectName = 'HumanDuckEmbeddedPreview'
$target = 'HumanDuckEmbeddedPreviewLibrary'
$source = Join-Path $PSScriptRoot 'src/ue/EmbeddedPreview'
$engine = Join-Path ([IO.Path]::GetFullPath($EngineRoot, $PSScriptRoot)) 'Engine'
$dotnet = Join-Path $engine 'Binaries/ThirdParty/DotNet/10.0/win-x64/dotnet.exe'
$ubt = Join-Path $engine 'Binaries/DotNET/UnrealBuildTool/UnrealBuildTool.dll'
$uat = Join-Path $engine 'Binaries/DotNET/AutomationTool/AutomationTool.dll'
foreach ($tool in $dotnet, $ubt, $uat) {
    if (!(Test-Path -LiteralPath $tool -PathType Leaf)) { throw "本机 UE 5.8 构建工具缺失 · $tool" }
}

$cookPath = [IO.Path]::GetFullPath($CookDirectory, $PSScriptRoot)
if (!(Test-Path -LiteralPath $cookPath -PathType Container)) { throw "找不到已完成的 Win64 烹制目录 · $cookPath" }
$cook = Get-Item -LiteralPath $cookPath
if ($cook.Name -ne 'Windows' -or $cook.Parent.Name -ne 'Cooked' -or $cook.Parent.Parent.Name -ne 'Saved') {
    throw '请将 -CookDirectory 指向嵌入预览工程的 Saved/Cooked/Windows 目录。'
}
$cookProject = $cook.Parent.Parent.Parent.FullName
$gameConfig = Join-Path $cookProject 'Config/DefaultGame.ini'
foreach ($required in $gameConfig, "$cookPath/$projectName/AssetRegistry.bin",
    "$cookPath/$projectName/Metadata/CookMetadata.ucookmeta", "$cookPath/Engine/GlobalShaderCache-PCD3D_SM6.bin") {
    if (!(Test-Path -LiteralPath $required -PathType Leaf)) { throw "烹制结果不完整 · $required" }
}

$config = Get-Content -LiteralPath $gameConfig -Raw
$section = [regex]::Match($config, '(?ms)^\[HumanDuck\.EmbeddedPreview\][^\r\n]*\r?\n(?<body>.*?)(?=^\[|\z)')
$cookInfo = Get-Content -LiteralPath (Join-Path $cookProject 'build-info.json') -Raw | ConvertFrom-Json
$sceneOnly = $cookInfo.sceneOnly -eq $true
$configuration = if ($sceneOnly) { 'Shipping' } else { 'Development' }
$targetFile = if ($sceneOnly) { "$target-Win64-Shipping" } else { $target }
if ($sceneOnly) {
    if (!$cookInfo.cook_success -or $GeometryMap -or $section.Groups['body'].Value -notmatch '(?m)^SceneOnly=True\s*$' -or
        $section.Groups['body'].Value -match '(?m)^\s*Character\s*=') { throw 'Invalid model-free cook configuration.' }
    $gameAssets = @(Get-ChildItem -File -Recurse -LiteralPath "$cookPath/$projectName/Content" -Filter '*.uasset' |
        ForEach-Object { [IO.Path]::GetRelativePath("$cookPath/$projectName/Content", $_.FullName).Replace('\','/') })
    $materials = @('HumanDuck/M_HumanDuck_Imported.uasset','HumanDuck/M_HumanDuck_SculptClay.uasset')
    if (Compare-Object ($materials | Sort-Object) ($gameAssets | Sort-Object)) { throw 'Unexpected content in model-free project cook.' }
    $sculptClay = $true
    $creatorPresets = @(3..10)
    $nativeFacialGrooms = $false
    $authoredSlots = @()
    $eyelashVariants = @()
    $scalpGroomVariants = $null
} else {
    $character = [regex]::Match($section.Groups['body'].Value,
        '(?m)^\s*Character\s*=\s*(?<class>/Game/(?<package>[A-Za-z0-9_/]+)\.[A-Za-z0-9_]+_C)\s*$')
    if (!$character.Success) { throw "烹制工程缺少预览人物的蓝图类 · $gameConfig" }
    $characterClass = $character.Groups['class'].Value
    $characterPackage = $character.Groups['package'].Value
    if (!(Test-Path -LiteralPath "$cookPath/$projectName/Content/$characterPackage.uasset" -PathType Leaf)) {
        throw "烹制结果缺少已选人物 · $characterClass"
    }
    if (!$cookInfo.cook_success -or $cookInfo.sample_class -cne $characterClass -or $cookInfo.sample_sha256 -cnotmatch '^[0-9A-F]{64}$') {
        throw '烹制结果缺少与人物蓝图相符的人物包校验值。'
    }
    $sculptClay = Test-Path -LiteralPath "$cookPath/$projectName/Content/HumanDuck/M_HumanDuck_SculptClay.uasset" -PathType Leaf
    if ($cookInfo.PSObject.Properties['sculpt_clay_material'] -and
        (!$sculptClay -or $cookInfo.sculpt_clay_material -cne '/Game/HumanDuck/M_HumanDuck_SculptClay.M_HumanDuck_SculptClay')) {
        throw '烹制结果的快速白模材质与清单不匹配。'
    }
    if ($GeometryMap) {
        $GeometryMap = [IO.Path]::GetFullPath($GeometryMap, $PSScriptRoot)
        $mapFile = Get-Item -LiteralPath $GeometryMap
        if ($mapFile.PSIsContainer -or ($mapFile.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $mapFile.Length -lt 56 -or $mapFile.Length -gt 32MB) {
            throw "无法读取烹制角色几何映射 · $GeometryMap"
        }
        $mapInfo = Get-Content -LiteralPath "$GeometryMap.json" -Raw | ConvertFrom-Json
        if ($mapInfo.characterClass -cne $characterClass -or $mapInfo.characterPackageSha256 -cne $cookInfo.sample_sha256 -or
            $mapInfo.mapSha256 -cne (Get-FileHash -LiteralPath $GeometryMap -Algorithm SHA256).Hash) {
            throw "几何映射与当前烹制人物不符 · $GeometryMap"
        }
    }
    $nativeFacialGrooms = $cookInfo.native_facial_grooms -eq $true
    $characterAssets = Split-Path -Parent "$cookPath/$projectName/Content/$characterPackage.uasset"
    if ($nativeFacialGrooms) {
        if ($section.Groups['body'].Value -notmatch '(?m)^NativeFacialGrooms=True\s*$') {
            throw '烹制工程缺少原生眉毛模式。'
        }
        foreach ($file in 'G_HumanDuck_Eyebrows.uasset', 'GB_HumanDuck_Eyebrows.uasset') {
            if (!(Test-Path -LiteralPath (Join-Path $characterAssets $file) -PathType Leaf)) {
                throw "烹制结果缺少原生眉毛或绑定 · $file"
            }
        }
    }
    $authoredSlots = @()
    if ($cookInfo.PSObject.Properties['authored_groom_slots']) {
        $authoredSlots = @($cookInfo.authored_groom_slots)
        $knownSlots = 'Hair', 'Eyebrows', 'Eyelashes', 'Beard', 'PeachFuzz', 'Mustache'
        if ($nativeFacialGrooms -or !$authoredSlots.Count -or
            @($authoredSlots | Sort-Object -Unique).Count -ne $authoredSlots.Count -or
            @($authoredSlots | Where-Object { $_ -cnotin $knownSlots }).Count) {
            throw '烹制结果的原生毛发槽无效。'
        }
        $engineModules = Get-Content -LiteralPath "$engine/Binaries/Win64/UnrealEditor.modules" -Raw | ConvertFrom-Json
        if ($cookInfo.authored_assembly_build_id -cne $engineModules.BuildId) {
            throw '烹制结果的原生毛发 BuildId 与当前 UE 不一致。'
        }
        foreach ($slot in $authoredSlots) {
            $file = "GB_HumanDuck_$slot.uasset"
            if (!(Test-Path -LiteralPath (Join-Path $characterAssets $file) -PathType Leaf)) {
                throw "烹制结果缺少原生毛发绑定 · $file"
            }
        }
    }
    if ($cookInfo.PSObject.Properties['engine_groom_slots']) {
        $engineGroomSlots = @($cookInfo.engine_groom_slots)
        if (!$engineGroomSlots.Count -or @($engineGroomSlots | Sort-Object -Unique).Count -ne $engineGroomSlots.Count -or
            @($engineGroomSlots | Where-Object { $_ -cnotin $authoredSlots }).Count) {
            throw '烹制结果的 Creator 原生毛发槽无效。'
        }
        foreach ($slot in $engineGroomSlots) {
            $file = "G_HumanDuck_$slot.uasset"
            if (!(Test-Path -LiteralPath (Join-Path $characterAssets $file) -PathType Leaf)) {
                throw "烹制结果缺少已拟合的 Creator 原生毛发 · $file"
            }
        }
    }
    $scalpGroomVariants = $cookInfo.scalp_groom_variants
    if ($null -ne $scalpGroomVariants) {
        $folder = '/Game/' + $characterPackage.Substring(0, $characterPackage.LastIndexOf('/'))
        $bindingPath = [regex]::Escape("$folder/GB_HumanDuck_Hair_LongStraight.GB_HumanDuck_Hair_LongStraight")
        if ('Hair' -cnotin $authoredSlots -or $scalpGroomVariants -isnot [pscustomobject] -or
            @($scalpGroomVariants.PSObject.Properties).Count -ne 1 -or $scalpGroomVariants.'long-straight' -isnot [long] -or
            $scalpGroomVariants.'long-straight' -ne 1 -or
            $section.Groups['body'].Value -cnotmatch "(?m)^ScalpGroomVariant1=$bindingPath\s*$") {
            throw '烹制结果的长直发 Groom 清单与运行时配置不匹配。'
        }
        foreach ($file in 'G_HumanDuck_Hair_LongStraight.uasset', 'GB_HumanDuck_Hair_LongStraight.uasset') {
            if (!(Test-Path -LiteralPath (Join-Path $characterAssets $file) -PathType Leaf)) {
                throw "烹制结果缺少长直发或绑定 · $file"
            }
        }
    }
    $eyelashVariants = @($cookInfo.eyelash_groom_variants | Where-Object { $null -ne $_ })
    if ($eyelashVariants.Count) {
        $folder = '/Game/' + $characterPackage.Substring(0, $characterPackage.LastIndexOf('/'))
        $styles = 'S_Sparse', 'S_Fine', 'S_Thin', 'L_SlightCurl', 'L_Curl', 'L_ThickCurl'
        if (($eyelashVariants -join ',') -ne '1,2,3,4,5,6' -or 'Eyelashes' -cnotin $authoredSlots) {
            throw '烹制结果的睫毛清单不完整。'
        }
        foreach ($index in $eyelashVariants) {
            $name = "Eyelashes_$($styles[$index - 1])"
            $binding = [regex]::Escape("$folder/GB_HumanDuck_$name.GB_HumanDuck_$name")
            if ($section.Groups['body'].Value -cnotmatch "(?m)^EyelashGroomVariant$index=$binding\s*$") {
                throw "烹制结果的睫毛配置与清单不匹配 · $name"
            }
            foreach ($file in "G_HumanDuck_$name.uasset", "GB_HumanDuck_$name.uasset") {
                if (!(Test-Path -LiteralPath (Join-Path $characterAssets $file) -PathType Leaf)) {
                    throw "烹制结果缺少睫毛或绑定 · $file"
                }
            }
        }
    }
    $creatorPresets = @()
    if ($cookInfo.PSObject.Properties['creator_lighting_presets']) {
        $creatorPresets = @($cookInfo.creator_lighting_presets)
        if (($creatorPresets -join ',') -ne '3,4,5,6,7,8,9,10') {
            throw '烹制结果的 Creator 灯光预设清单不完整。'
        }
        $lighting = Join-Path $cookPath 'Engine/Plugins/MetaHuman/MetaHumanCharacter/Content/LightingEnvironments'
        foreach ($map in 'L_BaseEnvironment', 'Studio', 'Split', 'Fireside', 'Moonlight', 'Tungsten', 'Portrait', 'RedLantern', 'TextureBooth') {
            if (!(Test-Path -LiteralPath (Join-Path $lighting "$map.umap") -PathType Leaf)) {
                throw "烹制结果缺少 Creator 灯光预设 · $map"
            }
        }
    }
}

if (!$BuildDirectory) {
    $workspaceBytes = [Text.Encoding]::UTF8.GetBytes($PSScriptRoot)
    $workspaceKey = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($workspaceBytes)).Substring(0, 12)
    $flavor = if ($sceneOnly) { 'SceneShipping' } else { 'EmbeddedRuntime' }
    $BuildDirectory = Join-Path ([IO.Path]::GetTempPath()) "HumanDuck-$flavor-$workspaceKey"
}
$build = [IO.Path]::GetFullPath($BuildDirectory, $PSScriptRoot)
if ($build -cmatch '[^\x00-\x7f]') { throw '请用 -BuildDirectory 选择纯 ASCII 编译目录。MSVC 的嵌套响应文件需要此路径。' }
if (!$OutputDirectory) {
    $stamp = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmssfff')
    $OutputDirectory = ".build/embedded-preview-runtime-$stamp"
}
$output = [IO.Path]::GetFullPath($OutputDirectory, $PSScriptRoot)
if (Test-Path -LiteralPath $output) { throw "请选择新的 -OutputDirectory · $output" }
if ([IO.Path]::GetPathRoot($cookPath) -ne [IO.Path]::GetPathRoot($output)) {
    throw '请把运行时输出放在烹制结果所在的卷，烹制资产可通过硬链接复用。'
}
if ($build.Equals($output, [StringComparison]::OrdinalIgnoreCase)) { throw '编译目录和运行时输出目录必须分开。' }

function Copy-BuildInput([string]$From, [string]$To) {
    if ((Test-Path -LiteralPath $To -PathType Leaf) -and
        (Get-FileHash -LiteralPath $From).Hash -eq (Get-FileHash -LiteralPath $To).Hash) { return }
    [IO.Directory]::CreateDirectory((Split-Path -Parent $To)) | Out-Null
    Copy-Item -LiteralPath $From -Destination $To -Force
}

[IO.Directory]::CreateDirectory($build) | Out-Null
$lock = [IO.File]::Open((Join-Path $build 'HumanDuckEmbeddedRuntime.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
$environment = @{}
try {
    $ownership = Join-Path $build 'HumanDuckEmbeddedRuntime.workspace.txt'
    if ((Test-Path -LiteralPath $ownership) -and
        (Get-Content -LiteralPath $ownership -Raw).Trim() -ine $PSScriptRoot) {
        throw "编译目录已用于另一工作区 · $build"
    }
    Set-Content -LiteralPath $ownership -Value $PSScriptRoot -Encoding utf8
    [IO.Directory]::CreateDirectory($output) | Out-Null
    $project = Join-Path $build "$projectName.uproject"
    if ($sceneOnly) {
        $descriptor = Get-Content -LiteralPath (Join-Path $cookProject "$projectName.uproject") -Raw | ConvertFrom-Json
        # The model-free viewport uses imported geometry. These plugin assemblies pull in recording tools.
        $omit = @('HairStrands', 'LiveLink', 'Takes', 'NamingTokens')
        $descriptor.Plugins = @($descriptor.Plugins | Where-Object { $_.Name -notin $omit }) +
            @($omit | ForEach-Object { @{ Name = $_; Enabled = $false } })
        $descriptor | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $project -Encoding utf8
    } else {
        Copy-BuildInput (Join-Path $source "$projectName.uproject") $project
    }
    $inputs = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($inputFile in Get-ChildItem -LiteralPath "$source/Source","$source/Config" -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($source, $inputFile.FullName)
        $null = $inputs.Add($relative)
        if ($relative -ne 'Config\DefaultGame.ini') { Copy-BuildInput $inputFile.FullName (Join-Path $build $relative) }
    }
    $sharedPose = Join-Path $PSScriptRoot 'src/ue/HumanDuckOffline/Source/HumanDuckOffline/Private/HumanDuckLumenPose.inl'
    foreach ($name in 'HumanDuckLumenPose.inl', 'HumanDuckSurfaceAppearance.h', 'HumanDuckSurfaceAppearance.cpp', 'HumanDuckCavityEncoding.h') {
        $null = $inputs.Add("Shared\$name")
        Copy-BuildInput (Join-Path (Split-Path -Parent $sharedPose) $name) (Join-Path $build "Shared/$name")
    }
    # The selected cooked character belongs to this cook rather than the checked-in template.
    $null = $inputs.Add('Config\DefaultGame.ini')
    Copy-BuildInput $gameConfig (Join-Path $build 'Config/DefaultGame.ini')
    $inventory = Join-Path $build 'HumanDuckEmbeddedRuntime.inputs.txt'
    if (Test-Path -LiteralPath $inventory -PathType Leaf) {
        $sourcePrefix = (Join-Path $build 'Source') + [IO.Path]::DirectorySeparatorChar
        $configPrefix = (Join-Path $build 'Config') + [IO.Path]::DirectorySeparatorChar
        $sharedPrefix = (Join-Path $build 'Shared') + [IO.Path]::DirectorySeparatorChar
        foreach ($previous in Get-Content -LiteralPath $inventory) {
            if ($inputs.Contains($previous)) { continue }
            $stale = [IO.Path]::GetFullPath($previous, $build)
            if (($stale.StartsWith($sourcePrefix, [StringComparison]::OrdinalIgnoreCase) -or
                 $stale.StartsWith($configPrefix, [StringComparison]::OrdinalIgnoreCase) -or
                 $stale.StartsWith($sharedPrefix, [StringComparison]::OrdinalIgnoreCase)) -and
                (Test-Path -LiteralPath $stale -PathType Leaf)) {
                Remove-Item -LiteralPath $stale -Force
            }
        }
    }
    $inputs | Sort-Object | Set-Content -LiteralPath $inventory -Encoding utf8

    foreach ($name in 'TEMP', 'TMP', 'DOTNET_CLI_HOME', 'uebp_LogFolder', 'uebp_FinalLogFolder') {
        $environment[$name] = [Environment]::GetEnvironmentVariable($name)
    }
    $env:TEMP = [IO.Directory]::CreateDirectory((Join-Path $build 'Temp')).FullName
    $env:TMP = $env:TEMP
    $env:DOTNET_CLI_HOME = [IO.Directory]::CreateDirectory((Join-Path $build 'Dotnet')).FullName
    $uba = [IO.Directory]::CreateDirectory((Join-Path $build 'Uba')).FullName
    $env:uebp_LogFolder = [IO.Directory]::CreateDirectory((Join-Path $output 'UAT')).FullName
    $env:uebp_FinalLogFolder = $env:uebp_LogFolder

    $buildConsole = Join-Path $output 'Build-Console.log'
    & $dotnet $ubt $target Win64 $configuration "-Project=$project" "-Log=$output/Build-UBT.log" `
        -NoUBTMakefiles -NoUBA -UBANoDetour -UBADisableRemote "-UBARootDir=$uba" -NoXGE -NoFASTBuild -NoSNDBS -MaxParallelActions=3 *> $buildConsole
    if ($LASTEXITCODE -or !(Test-Path -LiteralPath "$build/Binaries/Win64/$targetFile.target" -PathType Leaf)) {
        Get-Content -LiteralPath $buildConsole -Tail 20
        throw "嵌入运行时 DLL 构建失败 · $buildConsole"
    }
    if ($sceneOnly) {
        $receipt = Get-Content -LiteralPath "$build/Binaries/Win64/$targetFile.target" -Raw | ConvertFrom-Json
        $expectedBinary = '$(ProjectDir)/Binaries/Win64/' + $targetFile + '.dll'
        if ($expectedBinary -notin @($receipt.BuildProducts | Where-Object Type -eq DynamicLibrary | ForEach-Object Path)) {
            throw 'UE 生成了不完整的构建清单，请使用新的 -BuildDirectory 重新构建。'
        }
        $response = Join-Path $build "Intermediate/Build/Win64/x64/$target/$configuration/$targetFile.dll.rsp"
        if (Select-String -LiteralPath $response -Pattern '[/\\]Plugins[/\\](?:[^"\r\n]+[/\\])?(?:Editor|Developer)[/\\].+\.obj' -Quiet) {
            throw '通用预览的链接清单中出现了开发者或编辑器插件的目标文件。'
        }
    }

    $stage = Join-Path $output 'Windows'
    $extensions = @('.uasset', '.umap', '.uexp', '.ubulk', '.uptnl', '.ushaderbytecode', '.upipelinecache')
    [long]$linkedBytes = 0
    $linkedCount = 0
    foreach ($file in Get-ChildItem -LiteralPath $cookPath -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($cookPath, $file.FullName)
        if ($relative -match '(^|[\\/])Metadata[\\/]' -or
            ($file.Extension -notin $extensions -and $file.Name -ne 'AssetRegistry.bin' -and $file.Name -notlike 'GlobalShaderCache-*.bin')) {
            continue
        }
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "无法共享重解析的烹制文件 · $($file.FullName)" }
        $destination = Join-Path $stage $relative
        [IO.Directory]::CreateDirectory((Split-Path -Parent $destination)) | Out-Null
        New-Item -ItemType HardLink -Path $destination -Target $file.FullName | Out-Null
        $linkedBytes += $file.Length
        $linkedCount++
    }

    $stageConsole = Join-Path $output 'Stage-UAT.log'
    & $dotnet $uat "-ScriptsForProject=$project" BuildCookRun "-project=$project" "-target=$target" `
        -platform=Win64 "-clientconfig=$configuration" -skipbuild -skipcook -stage -NoCleanStage -NoBootstrapExe `
        -NoDebugInfo -NoCrashReporter -NoP4 -NoCompile -NoCompileEditor -Unattended -Utf8Output `
        "-CookOutputDir=$cookPath" "-stagingdirectory=$output" *> $stageConsole
    $gameBinaries = Join-Path $stage "$projectName/Binaries/Win64"
    $binary = Join-Path $gameBinaries "$targetFile.dll"
    $stagedProject = Join-Path $stage "$projectName/$projectName.uproject"
    $stagedConfig = Join-Path $stage "$projectName/Config/DefaultGame.ini"
    $expectedConfig = if ($sceneOnly) { 'SceneOnly=True' } else { $characterClass }
    if ($LASTEXITCODE -or !(Test-Path -LiteralPath $binary -PathType Leaf) -or
        !(Test-Path -LiteralPath $stagedProject -PathType Leaf) -or
        !(Test-Path -LiteralPath $stagedConfig -PathType Leaf) -or
        !(Select-String -LiteralPath $stagedConfig -Pattern $expectedConfig -SimpleMatch -Quiet)) {
        Get-Content -LiteralPath $stageConsole -Tail 20
        throw "嵌入运行时打包或人物配置校验失败 · $stageConsole"
    }

    if ($GeometryMap) {
        Copy-Item -LiteralPath $GeometryMap -Destination (Join-Path $gameBinaries 'GeometryMap.bin')
    }
    $result = [ordered]@{
        success = $true
        stageRoot = $stage
        binary = $binary
        project = $stagedProject
        baseDirectory = $gameBinaries
        nativeFacialGrooms = $nativeFacialGrooms
        sharedCookedFiles = $linkedCount
        sharedCookedBytes = $linkedBytes
    }
    if ($sceneOnly) {
        $result['sceneOnly'] = $true
        $result['configuration'] = $configuration
        # Resolve run-time files relative to the delivered folder on each machine.
        foreach ($localKey in 'stageRoot','binary','project','baseDirectory') { $result.Remove($localKey) }
    } else {
        $result['characterClass'] = $characterClass
        $result['characterPackageSha256'] = $cookInfo.sample_sha256
    }
    if ($authoredSlots.Count) { $result['authoredGroomSlots'] = $authoredSlots }
    if ($scalpGroomVariants) { $result['scalpGroomVariants'] = $scalpGroomVariants }
    if ($eyelashVariants.Count) { $result['eyelashGroomVariants'] = $eyelashVariants }
    if ($creatorPresets.Count) { $result['creatorLightingPresets'] = $creatorPresets }
    if ($GeometryMap) { $result['liveGeometry'] = $true }
    if ($sculptClay) { $result['sculptClay'] = $true }
    $result | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'Stage.json') -Encoding utf8
    [pscustomobject]$result
}
finally {
    foreach ($name in $environment.Keys) { [Environment]::SetEnvironmentVariable($name, $environment[$name], 'Process') }
    $lock.Dispose()
}
