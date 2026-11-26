using UnrealBuildTool;

public class HumanDuckIdentityBridge : ModuleRules
{
    public HumanDuckIdentityBridge(ReadOnlyTargetRules target) : base(target)
    {
        PCHUsage = PCHUsageMode.UseExplicitOrSharedPCHs;
        PrivateDependencyModuleNames.AddRange(new[] { "Core", "CoreUObject", "Engine", "Json", "AnimGraphRuntime",
            "AnimationBlueprintLibrary", "AugmentedReality", "IKRig", "ImageCore", "MetaHumanIdentity",
            "MetaHumanCharacter", "MetaHumanCharacterEditor", "MetaHumanCoreTechLib", "RigLogicModule", "RigLogicLib",
            "Chaos", "ChaosOutfitAssetEngine", "MetaHumanCharacterPalette", "MetaHumanDefaultPipeline" });
        if (target.Platform == UnrealTargetPlatform.Win64)
            PublicSystemLibraries.Add("bcrypt.lib");
    }
}
