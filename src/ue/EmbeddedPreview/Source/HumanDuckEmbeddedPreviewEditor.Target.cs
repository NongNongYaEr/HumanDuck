using UnrealBuildTool;

public class HumanDuckEmbeddedPreviewEditorTarget : TargetRules
{
    public HumanDuckEmbeddedPreviewEditorTarget(TargetInfo Target) : base(Target)
    {
        Type = TargetType.Editor;
        DefaultBuildSettings = BuildSettingsVersion.V7;
        IncludeOrderVersion = EngineIncludeOrderVersion.Unreal5_8;
        ExtraModuleNames.Add("HumanDuckEmbeddedPreview");
    }
}
