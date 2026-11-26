using UnrealBuildTool;
public class OfflineAssemblyEditorTarget : TargetRules
{
    public OfflineAssemblyEditorTarget(TargetInfo target) : base(target)
    {
        Type = TargetType.Editor;
        DefaultBuildSettings = BuildSettingsVersion.Latest;
        IncludeOrderVersion = EngineIncludeOrderVersion.Latest;
        ExtraModuleNames.Add("HumanDuckAcceptance");
    }
}
