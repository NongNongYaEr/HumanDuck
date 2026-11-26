[CmdletBinding(DefaultParameterSetName='Cached')]
param(
    [string]$EngineRoot = 'C:/Program Files/Epic Games/UE_5.8',
    [Parameter(Mandatory, ParameterSetName='Cached')][string]$CharacterPackage,
    [Parameter(Mandatory, ParameterSetName='Cached')][string]$AssemblyCache,
    [string]$OutputDirectory = '.build/embedded-preview',
    [string]$DdcDirectory = '.build/embedded-preview-ddc',
    [switch]$PrepareOnly,
    [Parameter(ParameterSetName='Cached')][switch]$NativeFacialGrooms,
    [Parameter(Mandatory, ParameterSetName='Authored')][string]$AuthoredAssembly,
    [string]$MaterialReceiverDirectory
)

$ErrorActionPreference = 'Stop'
$workspace = $PSScriptRoot
$output = [IO.Path]::GetFullPath($OutputDirectory, $workspace)
$ddc = [IO.Path]::GetFullPath($DdcDirectory, $workspace)
$engine = [IO.Path]::GetFullPath($EngineRoot, $workspace)
$projectName = 'HumanDuckEmbeddedPreview'
$projectSource = Join-Path $workspace 'src/ue/EmbeddedPreview'
$template = Join-Path $projectSource "$projectName.uproject"
$editor = Join-Path $engine 'Engine/Binaries/Win64/UnrealEditor-Cmd.exe'
function Test-WorkspacePath([string]$Path) {
    $Path.StartsWith($workspace.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar,
        [StringComparison]::OrdinalIgnoreCase)
}

function Assert-PlainPath([string]$Path) {
    for ($item = Get-Item -LiteralPath $Path -Force; $item; $item = if ($item.PSIsContainer) { $item.Parent } else { $item.Directory }) {
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "A redirected input path is unsupported: $($item.FullName)"
        }
    }
}

function New-PlainDirectory([string]$Path) {
    $ancestor = [IO.DirectoryInfo]::new($Path)
    while (!$ancestor.Exists) { $ancestor = $ancestor.Parent }
    Assert-PlainPath $ancestor.FullName
    [IO.Directory]::CreateDirectory($Path)
}

if (!(Test-WorkspacePath $output) -or !(Test-WorkspacePath $ddc)) {
    throw 'Choose an output and DDC under this source workspace.'
}
if (Test-Path -LiteralPath $output) {
    throw 'Choose a new embedded preview output directory.'
}
Assert-PlainPath $workspace
foreach ($source in $template, $editor) { Assert-PlainPath $source }
$authoredSlots = @()
$dependencyAssets = @()
$engineGroomSlots = @()
$scalpGroomVariants = $null
if ($AuthoredAssembly) {
    if ($NativeFacialGrooms) { throw 'Use the authored Groom assembly with its own slot list.' }
    $manifestPath = [IO.Path]::GetFullPath($AuthoredAssembly, $workspace)
    Assert-PlainPath $manifestPath
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding utf8 | ConvertFrom-Json
    $engineModules = Get-Content -LiteralPath (Join-Path (Split-Path $editor) 'UnrealEditor.modules') -Raw | ConvertFrom-Json
    if ($manifest.success -isnot [bool] -or !$manifest.success -or !$manifest.buildId -or
        $manifest.buildId -cne $engineModules.BuildId -or
        $manifest.sourcePackage -cnotmatch '^[0-9A-Fa-f]{64}$') {
        throw 'The authored assembly must succeed with this UE BuildId and include the character package SHA256.'
    }
    $authoredSlots = @($manifest.authoredGroomSlots)
    $knownSlots = 'Hair', 'Eyebrows', 'Eyelashes', 'Beard', 'PeachFuzz', 'Mustache'
    if (!$authoredSlots.Count -or @($authoredSlots | Sort-Object -Unique).Count -ne $authoredSlots.Count -or
        @($authoredSlots | Where-Object { $_ -cnotin $knownSlots }).Count) {
        throw 'The authored assembly needs a nonempty list of distinct Groom slots.'
    }
    if ($null -ne $manifest.scalpGroomVariants) {
        $scalpGroomVariants = $manifest.scalpGroomVariants
        if ('Hair' -cnotin $authoredSlots -or $scalpGroomVariants -isnot [pscustomobject] -or
            @($scalpGroomVariants.PSObject.Properties).Count -ne 1 -or $scalpGroomVariants.'long-straight' -isnot [long] -or
            $scalpGroomVariants.'long-straight' -ne 1) {
            throw 'The scalp Groom variant requires the base native Hair slot and long-straight variant 1.'
        }
    }
    $gameDependencies = @($manifest.groomDependencyPackages | Where-Object { $null -ne $_ })
    $inputPaths = @($manifest.project, $manifest.characterPackage)
    if ($gameDependencies.Count -or $manifest.sourceContent) { $inputPaths += $manifest.sourceContent }
    foreach ($source in $inputPaths) {
        if (!$source -or ![IO.Path]::IsPathFullyQualified($source)) {
            throw 'The assembled project, character package and isolated Groom source must be absolute paths.'
        }
        Assert-PlainPath $source
    }
    $assemblyProject = Get-Item -LiteralPath $manifest.project
    $characterFile = Get-Item -LiteralPath $manifest.characterPackage
    $sourceContent = if ($manifest.sourceContent) { Get-Item -LiteralPath $manifest.sourceContent }
    if ($assemblyProject.Extension -ne '.uproject' -or $characterFile.Extension -ne '.hduckchar' -or
        ($manifest.sourceContent -and !$sourceContent.PSIsContainer)) {
        throw 'The authored assembly inputs must be a UE project, a Human鸭 character package and a Content directory.'
    }
    $characterHash = (Get-FileHash -LiteralPath $characterFile.FullName -Algorithm SHA256).Hash
    if ($characterHash -ine $manifest.sourcePackage) { throw 'The authored assembly character package SHA256 has changed.' }

    $blueprint = $manifest.blueprint
    if ($blueprint -cnotmatch '^(?<folder>/Game/HumanDuck/[A-Za-z0-9_]+_Assembled)/(?<asset>BP_[A-Za-z0-9_]+)\.\k<asset>$') {
        throw 'The authored assembly blueprint must be in an assembled /Game/HumanDuck folder.'
    }
    $folder = $Matches.folder
    $blueprintAsset = $Matches.asset
    $assemblyRoot = $assemblyProject.Directory.FullName
    $roleDirectory = 'Content\' + $folder.Substring('/Game/'.Length).Replace('/', '\') + '\'
    $rolePath = Join-Path $assemblyRoot $roleDirectory
    Assert-PlainPath $rolePath
    $roleAssets = @(Get-ChildItem -LiteralPath $rolePath -File -Recurse | ForEach-Object {
        [pscustomobject]@{ Name = [IO.Path]::GetRelativePath($assemblyRoot, $_.FullName); Length = $_.Length }
    })

    if ($null -ne $manifest.authoredGroomSources) {
        $sources = $manifest.authoredGroomSources
        if ($sources -isnot [pscustomobject] -or @($sources.PSObject.Properties).Count -ne $authoredSlots.Count) {
            throw 'The authored assembly must declare one Groom source for each slot.'
        }
        $engineContent = Join-Path $engine 'Engine/Plugins/MetaHuman/MetaHumanCharacter/Content'
        $engineGroomSlots = @(foreach ($slot in $authoredSlots) {
            $source = $sources.$slot
            if ($source -cmatch '^/MetaHumanCharacter/(?<asset>Optional/Grooms/GroomAssets/(?:[A-Za-z0-9_]+/)*)(?<name>[A-Za-z0-9_]+)\.\k<name>$') {
                $sourceAsset = Join-Path $engineContent ($Matches.asset + $Matches.name + '.uasset')
                if (!(Test-Path -LiteralPath $sourceAsset -PathType Leaf)) {
                    throw "Missing MetaHuman Creator Core Data Groom for $slot · $sourceAsset"
                }
                Assert-PlainPath $sourceAsset
                $slot
            }
            elseif ($source -cnotmatch '^/Game/MetaHumans/(?<package>(?:[A-Za-z0-9_]+/)*(?<name>[A-Za-z0-9_]+))\.\k<name>$' -or
                ('/Game/MetaHumans/' + $Matches.package) -cnotin $gameDependencies) {
                throw "Unexpected or unstaged authored Groom source for $slot · $source"
            }
        })
    }

    $seenPackages = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $dependencyAssets = @(foreach ($package in $gameDependencies) {
        if ($package -cnotmatch '^/Game/MetaHumans/(?:[A-Za-z0-9_]+/)*[A-Za-z0-9_]+$' -or
            !$seenPackages.Add($package)) {
            throw "Unexpected authored Groom dependency package: $package"
        }
        $relative = $package.Substring('/Game/'.Length).Replace('/', '\')
        foreach ($extension in '.uasset', '.ubulk', '.uexp', '.uptnl') {
            $file = Join-Path $sourceContent.FullName ($relative + $extension)
            if (!(Test-Path -LiteralPath $file -PathType Leaf)) {
                if ($extension -eq '.uasset') { throw "Missing authored Groom dependency: $file" }
                continue
            }
            Assert-PlainPath $file
            [pscustomobject]@{ Name = 'Content\' + $relative + $extension; Source = $file; Length = (Get-Item -LiteralPath $file).Length }
        }
    })
    if (!$dependencyAssets.Count -and $engineGroomSlots.Count -ne $authoredSlots.Count) {
        throw 'The authored assembly report has no Groom dependencies or complete local Creator Core Data sources.'
    }
}
else {
    $package = Get-Item -LiteralPath ([IO.Path]::GetFullPath($CharacterPackage, $workspace))
    if ($package.PSIsContainer -or $package.Extension -ine '.hduckchar') { throw 'Choose a HumanDuck character package.' }
    $cacheRoot = [IO.Path]::GetFullPath($AssemblyCache, $workspace)
    foreach ($source in $package.FullName, $cacheRoot) { Assert-PlainPath $source }
    $characterHash = (Get-FileHash -LiteralPath $package.FullName -Algorithm SHA256).Hash
    $assemblies = @(foreach ($item in Get-ChildItem -LiteralPath $cacheRoot -Directory -Filter 'HumanDuck-Lumen-*') {
        if ($item.Name -cnotmatch '^HumanDuck-Lumen-(?<key>[0-9A-F]{24})$') { continue }
        $prefix = $Matches.key
        $markerPath = Join-Path $item.FullName 'assembly-ready.json'
        if (!(Test-Path -LiteralPath $markerPath -PathType Leaf)) { continue }
        Assert-PlainPath $markerPath
        $markerFile = Get-Item -LiteralPath $markerPath
        if ($markerFile.Length -le 0 -or $markerFile.Length -gt 128KB) { continue }
        $marker = Get-Content -LiteralPath $markerPath -Raw -Encoding utf8 | ConvertFrom-Json
        $role = $marker.Role
        if (!$role -or $role.PackageSha256 -cne $characterHash -or
            $role.NativeFacialGrooms -ne $NativeFacialGrooms.IsPresent) { continue }
        $name = "HD_Lumen_$prefix"
        $folder = "/Game/HumanDuck/${name}_Assembled"
        $blueprint = "$folder/BP_$name.BP_$name"
        if ($marker.Key -cnotmatch "^$prefix[0-9A-F]{40}$" -or $marker.Blueprint -cne $blueprint) { continue }
        [pscustomobject]@{ Cache = $item; Marker = $marker; Folder = $folder; Name = $name; Blueprint = $blueprint }
    })
    if ($assemblies.Count -ne 1) { throw 'Expected exactly one completed UE assembly matching the selected character package.' }
    $selected = $assemblies[0]
    $folder = $selected.Folder
    $blueprint = $selected.Blueprint
    $blueprintAsset = "BP_$($selected.Name)"
    $assemblyRoot = $selected.Cache.FullName
    $roleDirectory = "Content\HumanDuck\$($selected.Name)_Assembled\"
    $roleAssets = @($selected.Marker.Files | Where-Object { $_.Name.StartsWith($roleDirectory, [StringComparison]::Ordinal) })
}

$requiredAssets = @("$blueprintAsset.uasset", 'SK_Face.uasset', 'SK_Body.uasset', 'SK_Face_DNA.uasset', 'SK_Body_DNA.uasset')
if ($NativeFacialGrooms) {
    $requiredAssets += 'G_HumanDuck_Eyebrows.uasset', 'GB_HumanDuck_Eyebrows.uasset'
}
foreach ($slot in $authoredSlots) { $requiredAssets += "GB_HumanDuck_$slot.uasset" }
foreach ($slot in $engineGroomSlots) { $requiredAssets += "G_HumanDuck_$slot.uasset" }
if ($scalpGroomVariants) {
    $requiredAssets += 'G_HumanDuck_Hair_LongStraight.uasset', 'GB_HumanDuck_Hair_LongStraight.uasset'
}
foreach ($required in $requiredAssets) {
    if (($roleDirectory + $required) -cnotin $roleAssets.Name) { throw "Incomplete assembled character: $required" }
}

# Validate input paths and sizes before creating any output. Raw source .uassets remain in the cache.
$assets = @(foreach ($asset in $roleAssets) {
    $relative = $asset.Name.Substring($roleDirectory.Length)
    if ($relative -cnotmatch '^(?:[A-Za-z0-9_]+\\)*[A-Za-z0-9_]+\.(uasset|ubulk|uexp|uptnl)$') {
        throw "Unexpected assembled content path: $($asset.Name)"
    }
    $file = Join-Path $assemblyRoot $asset.Name
    Assert-PlainPath $file
    if ((Get-Item -LiteralPath $file).Length -ne $asset.Length) { throw "Stale cached UE asset: $file" }
    [pscustomobject]@{ Name = $asset.Name; Source = $file; Length = $asset.Length }
}) + $dependencyAssets

$null = New-PlainDirectory $output
$project = Join-Path $output "$projectName.uproject"
Copy-Item -LiteralPath $template -Destination $project
foreach ($name in 'Config', 'Source') {
    $input = Join-Path $projectSource $name
    Assert-PlainPath $input
    Copy-Item -LiteralPath $input -Destination $output -Recurse
}
$sharedPose = Join-Path $workspace 'src/ue/HumanDuckOffline/Source/HumanDuckOffline/Private/HumanDuckLumenPose.inl'
Assert-PlainPath $sharedPose
$shared = [IO.Directory]::CreateDirectory((Join-Path $output 'Shared')).FullName
foreach ($name in 'HumanDuckLumenPose.inl', 'HumanDuckSurfaceAppearance.h', 'HumanDuckSurfaceAppearance.cpp', 'HumanDuckCavityEncoding.h') {
    Copy-Item -LiteralPath (Join-Path (Split-Path -Parent $sharedPose) $name) -Destination $shared
}
foreach ($asset in $assets) {
    $target = Join-Path $output $asset.Name
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
    if ([IO.Path]::GetPathRoot($target) -ieq [IO.Path]::GetPathRoot($asset.Source)) {
        $null = New-Item -ItemType HardLink -Path $target -Target $asset.Source
    } else {
        Copy-Item -LiteralPath $asset.Source -Destination $target
    }
}

$class = $blueprint + '_C'
$game = Join-Path $output 'Config/DefaultGame.ini'
Add-Content -LiteralPath $game -Value "`n[HumanDuck.EmbeddedPreview]`nCharacter=$class`nNativeFacialGrooms=$($NativeFacialGrooms.IsPresent)" -Encoding utf8
if ($scalpGroomVariants) {
    Add-Content -LiteralPath $game -Value "ScalpGroomVariant1=$folder/GB_HumanDuck_Hair_LongStraight.GB_HumanDuck_Hair_LongStraight" -Encoding utf8
}
$creatorMaps = 'Studio', 'Split', 'Fireside', 'Moonlight', 'Tungsten', 'Portrait', 'RedLantern', 'TextureBooth'
$creatorLevelNames = @('L_BaseEnvironment') + $creatorMaps
$maps = @('/Engine/Maps/Entry') + @($creatorLevelNames | ForEach-Object {
    "/MetaHumanCharacter/LightingEnvironments/$_"
})
$packages = @($roleAssets | Where-Object Name -Like '*.uasset' | ForEach-Object {
    $relative = $_.Name.Substring($roleDirectory.Length)
    "$folder/$($relative.Substring(0, $relative.Length - '.uasset'.Length).Replace('\', '/'))"
})
$materialAssets = @()
$materialPackages = @()
$lashVariants = @()
$cookDirectories = @()
if ($MaterialReceiverDirectory) {
    if (!$AuthoredAssembly -or 'Eyelashes' -cnotin $authoredSlots) {
        throw 'Material editing requires an assembled character with a native eyelash component.'
    }
    $receiver = [IO.Path]::GetFullPath($MaterialReceiverDirectory, $workspace)
    Assert-PlainPath $receiver
    $null = New-PlainDirectory $ddc
    $lashScript = Join-Path $workspace 'src/ue/Prepare-CreatorEyelashVariants.py'
    $materialPackages = @(& (Join-Path $workspace 'src/ue/Prepare-HumanDuckSkinVariants.ps1') -Project $project `
        -Role $folder -EngineRoot $engine -PluginDirectory $receiver -DdcDirectory $ddc -EyelashScript $lashScript)
    $lashReport = Get-Content -LiteralPath (Join-Path $output 'EyelashVariants.json') -Raw | ConvertFrom-Json
    $lashNames = 'S_Sparse', 'S_Fine', 'S_Thin', 'L_SlightCurl', 'L_Curl', 'L_ThickCurl'
    if (!$lashReport.success -or @($lashReport.eyelashGroomVariants.PSObject.Properties).Count -ne $lashNames.Count) {
        throw 'The Creator eyelash report must contain six fitted bindings.'
    }
    $lashVariants = @(for ($index = 1; $index -le $lashNames.Count; ++$index) {
        $name = "Eyelashes_$($lashNames[$index - 1])"
        $binding = "$folder/GB_HumanDuck_$name.GB_HumanDuck_$name"
        $groom = "$folder/G_HumanDuck_$name.G_HumanDuck_$name"
        $variant = $lashReport.eyelashGroomVariants."$index"
        if ($variant.binding -cne $binding -or $variant.groom -cne $groom) {
            throw "Unexpected fitted eyelash variant · $name"
        }
        Add-Content -LiteralPath $game -Value "EyelashGroomVariant$index=$binding" -Encoding utf8
        $materialPackages += $binding.Split('.')[0], $groom.Split('.')[0]
        $index
    })
    $creator = Join-Path $engine 'Engine/Plugins/MetaHuman/MetaHumanCharacter/Content'
    $iris = Join-Path $creator 'Lookdev_UHM/Eye/Textures/Iris'
    $materialAssets = @(foreach ($letter in [char[]]'ABCDEFGHI') {
        foreach ($kind in 'M', 'N') {
            $assetsForKey = @(Get-ChildItem -LiteralPath $iris -File -Filter "T_Iris_${letter}_$kind.uasset")
            if ($assetsForKey.Count -ne 1) { throw "Missing Creator iris data · $letter $kind" }
            $assetsForKey[0]
        }
    })
    $artistMasks = @(Get-ChildItem -LiteralPath (Join-Path $creator 'Textures/ArtistDelights') -File -Recurse -Filter '*.uasset')
    if (@($artistMasks | Where-Object Name -Like 'T_Freckles_*.uasset').Count -ne 3 -or $artistMasks.Count -lt 19) {
        throw 'Missing Creator freckles and makeup Core Data.'
    }
    $materialAssets += $artistMasks
    $bodyDetails = Join-Path $creator 'Optional/BodyTextures/SurfaceDetail'
    $materialAssets += @(foreach ($id in '0005', '0018', '0023', '0012', '0013', '0015', '0035', '0011', '0021') {
        foreach ($suffix in 'Body_N', 'Body_Ca', 'Chest_N', 'Chest_Ca') {
            Get-Item -LiteralPath (Join-Path $bodyDetails "T_Chr${id}_$suffix.uasset")
        }
    })
    # Cook whole directories for role permutations and official masks to keep UE's command line bounded.
    $cookDirectories = @((Join-Path $output $roleDirectory).TrimEnd('\'), $iris, (Join-Path $creator 'Textures/ArtistDelights'))
    $packages = @($materialAssets | Where-Object DirectoryName -EQ $bodyDetails | ForEach-Object {
        $relative = [IO.Path]::GetRelativePath($creator, $_.FullName)
        '/MetaHumanCharacter/' + $relative.Substring(0, $relative.Length - '.uasset'.Length).Replace('\', '/')
    })
}
$info = [ordered]@{
    project = $project
    engine = $engine
    source_assembly = $assemblyRoot
    sample_sha256 = $characterHash
    sample_blueprint = $blueprint
    sample_class = $class
    native_facial_grooms = $NativeFacialGrooms.IsPresent
    linked_files = $assets.Count
    linked_bytes = ($assets | Measure-Object -Property Length -Sum).Sum
    maps = $maps
    creator_lighting_presets = @(3..10)
    cook_success = $false
}
if ($authoredSlots.Count) {
    $info['authored_groom_slots'] = $authoredSlots
    $info['authored_assembly_build_id'] = $manifest.buildId
    if ($engineGroomSlots.Count) { $info['engine_groom_slots'] = $engineGroomSlots }
}
if ($scalpGroomVariants) { $info['scalp_groom_variants'] = $scalpGroomVariants }
if ($lashVariants.Count) { $info['eyelash_groom_variants'] = $lashVariants }
$infoPath = Join-Path $output 'build-info.json'
$info | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $infoPath -Encoding utf8
if ($PrepareOnly) { Get-Content -LiteralPath $infoPath; return }

$null = New-PlainDirectory $ddc
$temp = [IO.Directory]::CreateDirectory((Join-Path $output 'CookTemp')).FullName
$log = Join-Path $output 'Cook-Windows.log'
$clayPackage = '/Game/HumanDuck/M_HumanDuck_SculptClay'
$clayScript = Join-Path $projectSource 'Prepare-SculptClay.py'
$clayLog = Join-Path $output 'SculptClay.log'
$clayAsset = Join-Path $output 'Content/HumanDuck/M_HumanDuck_SculptClay.uasset'
$packages += $clayPackage
$info['cook_log'] = $log
$info['sculpt_clay_material'] = "$clayPackage.M_HumanDuck_SculptClay"
$descriptorText = Get-Content -LiteralPath $project -Raw -Encoding utf8
$cookDescriptor = $descriptorText | ConvertFrom-Json
# The character blueprint derives from Engine.Actor. Cook it with the installed editor
# before the new game DLL exists, while keeping the staged project name and mount paths.
$cookDescriptor.PSObject.Properties.Remove('Modules')
$commonArguments = @('-NullRHI', '-unattended', '-NoSplash', '-NoTraceServer', '-NoEOS', '-NoAnalytics',
    '-NoTelemetry', '-NoMessageBus', '-NoZenAutoLaunch', '-nop4', '-nosound', '-DDC-NoDefaultGraph',
    '-DDC=(ProjectPak,InstalledProjectPak,EnginePak=InstalledEnginePak,HumanDuckLocal=(Type=FileSystem,CommandLineOverride=HumanDuckDDCPath))',
    "-HumanDuckDDCPath=$ddc")

function Invoke-EmbeddedEditor([string[]]$Options, [string]$LogPath, [string]$Step) {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $editor
    $start.WorkingDirectory = [IO.Path]::GetDirectoryName($editor)
    $start.CreateNoWindow = $true
    $start.UseShellExecute = $false
    $start.Environment['TEMP'] = $temp
    $start.Environment['TMP'] = $temp
    foreach ($argument in @($project) + $Options + $commonArguments + @("-AbsLog=$LogPath")) { $start.ArgumentList.Add($argument) }
    Write-Output "$Step. Log: $LogPath"
    $process = [Diagnostics.Process]::Start($start)
    try {
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) { throw "UE $Step exited $($process.ExitCode). See $LogPath" }
    } finally { $process.Dispose() }
}

try {
    $python = $cookDescriptor.Plugins | Where-Object Name -eq 'PythonScriptPlugin'
    $python.Enabled = $true
    $cookDescriptor | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $project -Encoding utf8
    Invoke-EmbeddedEditor @('-run=pythonscript', "-script=$clayScript") $clayLog 'Preparing the skeletal sculpt clay material'
    if (!(Test-Path -LiteralPath $clayAsset -PathType Leaf)) { throw "Sculpt clay material was not saved. See $clayLog" }

    $python.Enabled = $false
    $cookDescriptor | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $project -Encoding utf8
    $cookArguments = @('-run=Cook', '-TargetPlatform=Windows', "-Map=$($maps -join '+')", "-Package=$($packages -join '+')", '-SkipZenStore')
    $cookArguments += $cookDirectories | ForEach-Object { "-CookDir=$_" }
    Invoke-EmbeddedEditor $cookArguments $log 'Cooking assembled character for Windows'
    $cooked = Join-Path $output 'Saved/Cooked/Windows'
    $cookedRole = Join-Path (Join-Path $cooked $projectName) $roleDirectory
    foreach ($file in $requiredAssets) {
        if (!(Test-Path -LiteralPath (Join-Path $cookedRole $file) -PathType Leaf)) {
            throw "Cook did not produce $file. See $log"
        }
    }
    foreach ($package in @($clayPackage) + $materialPackages) {
        $file = Join-Path (Join-Path $cooked "$projectName/Content") ($package.Substring('/Game/'.Length) + '.uasset')
        if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Cook did not produce $package. See $log" }
    }
    foreach ($asset in $materialAssets) {
        $relative = [IO.Path]::GetRelativePath($creator, $asset.FullName)
        $file = Join-Path (Join-Path $cooked 'Engine/Plugins/MetaHuman/MetaHumanCharacter/Content') $relative
        if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Cook did not produce $relative. See $log" }
    }
    $lighting = Join-Path $cooked 'Engine/Plugins/MetaHuman/MetaHumanCharacter/Content/LightingEnvironments'
    $cookedMaps = @((Join-Path $cooked 'Engine/Content/Maps/Entry.umap')) + @($creatorLevelNames | ForEach-Object {
        Join-Path $lighting "$_.umap"
    })
    foreach ($map in $cookedMaps) {
        if (!(Test-Path -LiteralPath $map -PathType Leaf)) { throw "Cook did not produce $map. See $log" }
    }
    $cookedFiles = Get-ChildItem -LiteralPath $cooked -Recurse -File
    $shaders = @($cookedFiles | Where-Object { $_.Name -like 'ShaderArchive-*PCD3D_SM6*.ushaderbytecode' -or
        $_.Name -eq 'GlobalShaderCache-PCD3D_SM6.bin' })
    if (!$shaders.Count) { throw "Cook did not produce the Windows D3D12 SM6 shaders. See $log" }
    $info['cooked_directory'] = $cooked
    $info['cooked_bytes'] = ($cookedFiles | Measure-Object -Property Length -Sum).Sum
    $info['sm6_shader_files'] = @($shaders | ForEach-Object { [IO.Path]::GetRelativePath($cooked, $_.FullName) })
    $info['cook_success'] = $true
} finally {
    [IO.File]::WriteAllText($project, $descriptorText, [Text.UTF8Encoding]::new($false))
    $info | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $infoPath -Encoding utf8
}
Get-Content -LiteralPath $infoPath
