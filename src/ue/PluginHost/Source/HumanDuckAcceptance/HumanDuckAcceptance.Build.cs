using UnrealBuildTool;
public class HumanDuckAcceptance : ModuleRules
{
    public HumanDuckAcceptance(ReadOnlyTargetRules target) : base(target)
    {
        PCHUsage = PCHUsageMode.UseExplicitOrSharedPCHs;
        PrivateDependencyModuleNames.AddRange(new[] {
            "Core", "CoreUObject", "Engine", "UnrealEd", "RigLogicModule", "Json", "AnimationDataController"
        });
    }
}
