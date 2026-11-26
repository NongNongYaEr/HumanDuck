using UnrealBuildTool;

public class HumanDuckEmbeddedPreviewLibraryTarget : TargetRules
{
    public HumanDuckEmbeddedPreviewLibraryTarget(TargetInfo Target) : base(Target)
    {
        Type = TargetType.Game;
        DefaultBuildSettings = BuildSettingsVersion.V7;
        IncludeOrderVersion = EngineIncludeOrderVersion.Unreal5_8;
        LinkType = TargetLinkType.Monolithic;
        BuildEnvironment = TargetBuildEnvironment.Shared;
        // The engine libraries are already compiled for UnrealGame. Only the project module
        // adds the UELibrary entry points, then links those libraries into a DLL.
        bOverrideBuildEnvironment = true;
        bShouldCompileAsDLL = true;
        if (Target.Platform == UnrealTargetPlatform.Win64 && ProjectFile != null)
        {
            AdditionalCompilerArguments += $" /d1trimfile:\"{ProjectFile.Directory.FullName}\"";
            WindowsPlatform.PdbAlternatePath = Configuration == UnrealTargetConfiguration.Shipping
                ? "HumanDuckEmbeddedPreviewLibrary-Win64-Shipping.pdb" : "HumanDuckEmbeddedPreviewLibrary.pdb";
        }
        ExtraModuleNames.Add("HumanDuckEmbeddedPreview");
    }
}
