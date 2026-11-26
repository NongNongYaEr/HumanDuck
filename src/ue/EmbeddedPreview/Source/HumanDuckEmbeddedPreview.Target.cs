using UnrealBuildTool;

public class HumanDuckEmbeddedPreviewTarget : TargetRules
{
    public HumanDuckEmbeddedPreviewTarget(TargetInfo Target) : base(Target)
    {
        Type = TargetType.Game;
        DefaultBuildSettings = BuildSettingsVersion.V7;
        IncludeOrderVersion = EngineIncludeOrderVersion.Unreal5_8;
        ExtraModuleNames.Add("HumanDuckEmbeddedPreview");
    }
}
