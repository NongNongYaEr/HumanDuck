using System.IO;
using UnrealBuildTool;

public class HumanDuckEmbeddedPreview : ModuleRules
{
    public HumanDuckEmbeddedPreview(ReadOnlyTargetRules Target) : base(Target)
    {
        PCHUsage = PCHUsageMode.UseExplicitOrSharedPCHs;
        PrivateDependencyModuleNames.AddRange(new[] { "Core", "CoreUObject", "Engine", "RHI", "RenderCore", "ImageCore", "ApplicationCore", "SlateCore", "Json" });
        PrivateDependencyModuleNames.AddRange(new[] { "HairStrandsCore", "Renderer", "MetaHumanCharacter", "ProceduralMeshComponent" });
        string SharedPose = Path.GetFullPath(Path.Combine(ModuleDirectory, "..", "..", "Shared"));
        if (!File.Exists(Path.Combine(SharedPose, "HumanDuckLumenPose.inl")))
            SharedPose = Path.GetFullPath(Path.Combine(ModuleDirectory, "..", "..", "..", "HumanDuckOffline", "Source", "HumanDuckOffline", "Private"));
        PrivateIncludePaths.Add(SharedPose);
        ExternalDependencies.Add(Path.Combine(SharedPose, "HumanDuckLumenPose.inl"));
        ExternalDependencies.Add(Path.Combine(SharedPose, "HumanDuckSurfaceAppearance.h"));
        ExternalDependencies.Add(Path.Combine(SharedPose, "HumanDuckSurfaceAppearance.cpp"));
        if (Target.Name == "HumanDuckEmbeddedPreviewLibrary")
        {
            string LibrarySource = Path.Combine(EngineDirectory, "Source", "Runtime", "UELibrary");
            PrivateIncludePaths.AddRange(new[] { Path.Combine(LibrarySource, "Public"), Path.Combine(LibrarySource, "Private") });
            PrivateDependencyModuleNames.Add("InputCore");
            PrivateDefinitions.AddRange(new[] { "UE_LIBRARY_ENABLED=1", "HUMANDUCK_BUILD_EMBEDDED_LIBRARY=1" });
        }
    }
}
