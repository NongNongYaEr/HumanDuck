using UnrealBuildTool;

public class HumanDuckOffline : ModuleRules
{
    public HumanDuckOffline(ReadOnlyTargetRules target) : base(target)
    {
        PCHUsage = PCHUsageMode.UseExplicitOrSharedPCHs;
        PrivateDependencyModuleNames.AddRange(new[] {
            "Core", "CoreUObject", "Engine", "UnrealEd", "LevelEditor", "Slate", "AssetRegistry", "Kismet", "Json", "ImageCore", "ImageWrapper",
            "AnimationCore", "BlueprintGraph", "MeshDescription", "StaticMeshDescription", "SkeletalMeshDescription",
            "InterchangeDNA", "MetaHumanCharacter", "MetaHumanCharacterEditor", "MetaHumanCoreTech", "MetaHumanCoreTechLib",
            "MetaHumanCharacterPalette", "MetaHumanDefaultPipeline",
            "RigLogicModule", "RigLogicLib", "HairStrandsCore", "Chaos", "ChaosOutfitAssetEngine", "ChaosClothAsset", "ChaosClothAssetEngine",
            "DataflowCore", "DataflowEngine", "DataflowEnginePlugin", "GeometryCore", "ChaosClothAssetTools"
        });
        PublicSystemLibraries.Add("bcrypt.lib");
    }
}
