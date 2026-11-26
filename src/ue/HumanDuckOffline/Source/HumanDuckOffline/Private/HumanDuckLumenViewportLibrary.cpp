#include "HumanDuckLumenViewportLibrary.h"

#include "Camera/CameraActor.h"
#include "HAL/FileManager.h"
#include "LevelEditor.h"
#include "LevelEditorViewport.h"
#include "Modules/ModuleManager.h"
#include "SLevelViewport.h"
#include "Serialization/Archive.h"
#include "Slate/SceneViewport.h"

namespace
{
// The live frame format is little-endian. This receiver is built only for Win64.
struct FFrameHeader
{
    uint32 Magic = 0x464C4448; // HDLF
    uint32 Version = 1;
    uint64 Sequence;
    uint32 Width;
    uint32 Height;
    uint32 Stride;
    uint32 Flags;
};
static_assert(sizeof(FFrameHeader) == 32 && sizeof(FColor) == 4);
}

FString UHumanDuckLumenViewportLibrary::WriteViewportFrame(ACameraActor* Camera, int32 Width, int32 Height, int64 Sequence,
    bool bMirror, const FString& OutputPath)
{
    if (!IsValid(Camera) || Width < 16 || Height < 16 || Width > 1280 || Height > 1280 || Sequence < 0)
        return TEXT("Invalid Unreal live preview camera or frame dimensions.");

    auto* LevelEditor = FModuleManager::GetModulePtr<FLevelEditorModule>(TEXT("LevelEditor"));
    const TSharedPtr<SLevelViewport> Level = LevelEditor ? LevelEditor->GetFirstActiveLevelViewport() : nullptr;
    if (!Level || !Level->GetActiveViewport())
        return TEXT("Unreal has no active level viewport for live preview.");

    FLevelEditorViewportClient& View = Level->GetLevelViewportClient();
    FSceneViewport& Viewport = *static_cast<FSceneViewport*>(Level->GetActiveViewport());
    const FIntPoint Size(Width, Height);
    if (Viewport.GetSizeXY() != Size)
    {
        Viewport.SetFixedViewportSize(Width, Height);
        Viewport.SetViewportSize(Width, Height);
    }
    if (View.GetActiveActorLock().Get() != Camera)
        View.SetActorLock(Camera);
    View.UpdateViewForLockedActor();
    View.bDisableInput = true;
    View.bEnableFading = false;
    Viewport.Draw(false);

    TArray<FColor> Pixels;
    if (Viewport.GetSizeXY() != Size || !Viewport.ReadPixels(Pixels) || Pixels.Num() != Width * Height)
        return TEXT("Unreal could not read the requested live viewport size.");
    for (FColor& Pixel : Pixels)
        Pixel.A = 255;

    TUniquePtr<FArchive> Output(IFileManager::Get().CreateFileWriter(*OutputPath));
    if (!Output)
        return TEXT("Could not write the Unreal live viewport frame.");
    FFrameHeader Header{ 0x464C4448, 1, static_cast<uint64>(Sequence), static_cast<uint32>(Width), static_cast<uint32>(Height),
        static_cast<uint32>(Width * sizeof(FColor)), bMirror ? 1u : 0u };
    Output->Serialize(&Header, sizeof(Header));
    Output->Serialize(Pixels.GetData(), Pixels.Num() * sizeof(FColor));
    return Output->Close() && !Output->IsError() ? FString() : TEXT("Could not save the complete Unreal live viewport frame.");
}
