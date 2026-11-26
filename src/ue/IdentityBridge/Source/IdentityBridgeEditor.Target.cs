using UnrealBuildTool;

public class IdentityBridgeEditorTarget : TargetRules
{
    public IdentityBridgeEditorTarget(TargetInfo target) : base(target)
    {
        Type = TargetType.Editor;
        DefaultBuildSettings = BuildSettingsVersion.Latest;
        IncludeOrderVersion = EngineIncludeOrderVersion.Latest;
        ExtraModuleNames.Add("HumanDuckIdentityBridge");
    }
}
