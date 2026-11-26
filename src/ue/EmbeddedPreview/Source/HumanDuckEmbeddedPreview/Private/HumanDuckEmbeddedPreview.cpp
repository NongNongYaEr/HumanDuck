#include "Camera/CameraActor.h"
#include "Camera/CameraComponent.h"
#include "CanvasItem.h"
#include "CanvasTypes.h"
#include "Components/LightComponent.h"
#include "Components/DirectionalLightComponent.h"
#include "Engine/DirectionalLight.h"
#include "Components/LODSyncComponent.h"
#include "Components/MeshComponent.h"
#include "Components/SkeletalMeshComponent.h"
#include "CoreGlobals.h"
#include "DynamicRHI.h"
#include "Engine/Engine.h"
#include "Engine/GameViewportClient.h"
#include "Engine/Level.h"
#include "Engine/LevelStreamingDynamic.h"
#include "Engine/SkeletalMesh.h"
#include "Engine/World.h"
#include "GameFramework/Pawn.h"
#include "GameFramework/PlayerController.h"
#include "GenericPlatform/GenericWindow.h"
#include "GroomComponent.h"
#include "GroomInstance.h"
#include "HAL/IConsoleManager.h"
#include "HAL/PlatformMisc.h"
#include "HAL/PlatformProcess.h"
#include "HairStrandsInterface.h"
#include "HumanDuckEmbeddedGeometry.h"
#include "HumanDuckEmbeddedAppearance.h"
#include "HumanDuckEmbeddedPose.h"
#include "HumanDuckSculptWireComponent.h"
#include "ImageCore.h"
#include "ImageUtils.h"
#include "Materials/MaterialInterface.h"
#include "Math/RotationMatrix.h"
#include "Misc/CommandLine.h"
#include "Misc/ConfigCacheIni.h"
#include "Misc/CoreDelegates.h"
#include "Misc/PackageName.h"
#include "Misc/Parse.h"
#include "Modules/ModuleManager.h"
#include "RHIShaderPlatform.h"
#include "RenderingThread.h"
#include "RenderCore.h"
#include "RenderUtils.h"
#include "SceneView.h"
#include "SceneViewExtension.h"
#include "Templates/Atomic.h"
#include "UnrealClient.h"
#include "UObject/StrongObjectPtr.h"
#include "UObject/StructOnScope.h"
#include "UObject/UnrealType.h"
#include "Widgets/SWindow.h"

DEFINE_LOG_CATEGORY_STATIC(LogHumanDuckEmbedded, Log, All);

namespace
{
#include "HumanDuckEmbeddedClothing.inl"
#include "HumanDuckEmbeddedToolOverlay.inl"
#include "HumanDuckEmbeddedEyelashes.inl"

constexpr int32 FirstCreatorPreset = 3;
const TCHAR* CreatorLightingMaps[] = {
    TEXT("Studio"), TEXT("Split"), TEXT("Fireside"), TEXT("Moonlight"), TEXT("Tungsten"),
    TEXT("Portrait"), TEXT("RedLantern"), TEXT("TextureBooth")
};

struct FPreviewStatus
{
    int32 Size, Phase, ProcessId, HardwareLumen, Width, Height, FrameNumber, ErrorCode;
};
static_assert(sizeof(FPreviewStatus) == 32);

struct FPreviewGroomStatus
{
    int32 Size, NativeFacialGrooms, Bound, Visible, GroupCount, StrandCount, BindingLodCount, RenderingEnabled;
};
static_assert(sizeof(FPreviewGroomStatus) == 32);

enum class EPreviewGroomSlot : int32
{
    Unknown, Hair, Eyebrows, Eyelashes, Beard, PeachFuzz, Mustache
};

enum class EPreviewGroomGeometry : int32
{
    None, Strands, Cards, Meshes
};

struct FPreviewGroomComponentStatus
{
    int32 Size, Slot, Bound, Visible, GroupCount, StrandCount, BindingLodCount, RenderingEnabled, Geometry, Lod;
};
static_assert(sizeof(FPreviewGroomComponentStatus) == 40);

struct FPreviewGroomRendering
{
    // The render thread publishes the selected geometry and LOD together.
    TAtomic<int32> Selection{0};
};

struct FPreviewGroom
{
    TWeakObjectPtr<UGroomComponent> Component;
    TSharedRef<FPreviewGroomRendering, ESPMode::ThreadSafe> Rendering = MakeShared<FPreviewGroomRendering, ESPMode::ThreadSafe>();
    EPreviewGroomSlot Slot = EPreviewGroomSlot::Unknown;
    int32 GroupCount = 0, StrandCount = 0, BindingLodCount = 0;
    bool Bound = false, CookedUseCards = false;
};

class FPreviewOrthographicBackground final : public FWorldSceneViewExtension
{
public:
    FPreviewOrthographicBackground(const FAutoRegister& AutoRegister, UWorld* World)
        : FWorldSceneViewExtension(AutoRegister, World) {}

    void SetupViewProjectionMatrix(FSceneViewProjectionData& Data) override
    {
        // Reflect view space so UE also derives the corresponding reverse-culling state.
        if (bMirrorHorizontally)
            Data.ViewRotationMatrix = Data.ViewRotationMatrix * FScaleMatrix(FVector(-1, 1, 1));
    }

    bool bMirrorHorizontally = false;
    bool bEmptyStudio = false;

    void SetupView(FSceneViewFamily&, FSceneView& View) override
    {
        if ((bEmptyStudio || !View.IsPerspectiveProjection()) && !View.bIsSceneCapture && !View.bIsReflectionCapture)
            View.BackgroundColor = Color;
    }

    FLinearColor Color = FLinearColor::Gray;
};

class FPreview
{
public:
    AActor* PreviewCharacter() const { return Phase == 2 ? Character.Get() : nullptr; }

    int32 SetToolOverlay(const FPreviewToolLine* Lines, int32 LineCount,
        const FPreviewToolMarker* Markers, int32 MarkerCount)
    {
        return Phase == 2 ? ToolOverlay.Set(Lines, LineCount, Markers, MarkerCount) : 1;
    }

    int32 SetClothingVisibility(int32 Visible)
    {
        AActor* Actor = Character.Get();
        if (Phase != 2 || !Actor || (Visible != 0 && Visible != 1))
            return 1;
        ClothingVisibility.SetVisible(*Actor, Visible != 0);
        return 0;
    }

    void EndFrame()
    {
        if (IsRunningCommandlet() || Phase < 0 || !GEngine || !GEngine->GameViewport)
            return;
        UGameViewportClient* Client = GEngine->GameViewport;
        UWorld* World = Client->GetWorld();
        APlayerController* Player = World ? World->GetFirstPlayerController() : nullptr;
        if (!World || !World->IsGameWorld() || !Player || !Client->Viewport)
            return;

        if (Phase == 0 && !Open(*World, *Player))
            return;
        ++FrameNumber;
        if (FrameNumber % 8 == 0)
            UpdateGroomRendering();
        if (Phase == 2)
            UpdateCreatorLighting();
        if (Phase != 1 || StudioReady)
            return;
        if (!bSceneOnly && (!Studio.IsValid() || !Environment.IsValid()))
        {
            Fail(4, TEXT("Creator studio levels disappeared during loading."));
            return;
        }
        if (!bSceneOnly && (!Studio->IsLevelVisible() || !Environment->IsLevelVisible()))
            return;
        if (!HasHardwareLumen())
        {
            Fail(5, TEXT("The runtime did not enable hardware Lumen on D3D12 SM6."));
            return;
        }

        if (GUELibraryOverrideSettings.bIsEmbedded)
        {
            const TSharedPtr<SWindow> Window = Client->GetWindow();
            const TSharedPtr<const FGenericWindow> NativeWindow = Window ? Window->GetNativeWindow() : nullptr;
            if (!NativeWindow || NativeWindow->GetOSWindowHandle() != GUELibraryOverrideSettings.WindowHandle)
            {
                Fail(7, TEXT("UE did not attach its game viewport to the supplied host window."));
                return;
            }
            UE_LOG(LogHumanDuckEmbedded, Display, TEXT("Unreal game viewport is bound to host HWND %p."),
                NativeWindow->GetOSWindowHandle());
        }
        if (!bSceneOnly)
        {
            EnableTransmission(*Environment->GetLoadedLevel());
            ConfigureCreatorBackground(*Environment->GetLoadedLevel());
            ConfigureCreatorRig(*Studio->GetLoadedLevel());
        }
        StudioReady = true;
        HardwareLumen = true;
        CaptureAtFrame = FrameNumber + 3;
    }

    void ViewportRendered(FViewport* Viewport)
    {
        UGameViewportClient* Client = GEngine ? GEngine->GameViewport : nullptr;
        if (!Client || Client->Viewport != Viewport)
            return;
        const FIntPoint Size = Viewport->GetSizeXY();
        // The scene canvas has flushed and the viewport still owns its back buffer.
        if (Phase == 2 && ToolOverlay.HasContent() && Size.X > 0 && Size.Y > 0)
        {
            UWorld* World = Client->GetWorld();
            if (World && World->IsGameWorld())
            {
                FCanvas Canvas(Viewport, nullptr, World, World->GetFeatureLevel());
                Canvas.SetRenderTargetRect(FIntRect(FIntPoint::ZeroValue, Size));
                ToolOverlay.Draw(Canvas, Size);
                Canvas.Flush_GameThread();
            }
        }

        // SceneViewport releases its back buffer at EndRenderFrame. Read only during Draw.
        if (CaptureAtFrame == INDEX_NONE || FrameNumber < CaptureAtFrame)
            return;
        if (Size.X < 16 || Size.Y < 16 || Size.X > 8192 || Size.Y > 8192)
            return;
        if (Phase != 2)
            UpdateGroomRendering();
        TArray<FColor> Pixels;
        if (!GetViewportScreenShot(Viewport, Pixels) || Pixels.Num() != Size.X * Size.Y)
            return;
        const FColor First = Pixels[0];
        bool HasScene = false;
        for (int32 Index = 0; Index < Pixels.Num(); Index += 127)
        {
            const FColor Pixel = Pixels[Index];
            if (FMath::Abs(int32(Pixel.R) - First.R) + FMath::Abs(int32(Pixel.G) - First.G) +
                FMath::Abs(int32(Pixel.B) - First.B) > 35)
            {
                HasScene = true;
                break;
            }
        }
        // The first model-free frame can be uniformly lit. The host uploads the user's
        // mesh after the engine handshake. Later requested captures read the real viewport.
        if (!HasScene && !bSceneOnly)
            return;

        for (FColor& Pixel : Pixels)
            Pixel.A = 255;
        CaptureAtFrame = INDEX_NONE;
        CapturedSize = Size;
        CapturedPixels = MoveTemp(Pixels);
        if (Phase == 2)
            return;
        Phase = 2;
        UE_LOG(LogHumanDuckEmbedded, Display, TEXT("First hardware Lumen frame %dx%d, PID %u."),
            Size.X, Size.Y, FPlatformProcess::GetCurrentProcessId());
        FString CapturePath;
        if (FParse::Value(FCommandLine::Get(), TEXT("HumanDuckCapture="), CapturePath))
        {
            const bool Saved = SaveFrame(*CapturePath);
            FPlatformMisc::RequestExitWithStatus(false, Saved ? 0 : 8);
        }
    }

    int32 Status(FPreviewStatus& Out) const
    {
        const FViewport* Viewport = GEngine && GEngine->GameViewport ? GEngine->GameViewport->Viewport : nullptr;
        const FIntPoint Size = Viewport ? Viewport->GetSizeXY() : FIntPoint::ZeroValue;
        Out = {sizeof(FPreviewStatus), Phase, static_cast<int32>(FPlatformProcess::GetCurrentProcessId()),
            HardwareLumen ? 1 : 0, Size.X, Size.Y, FrameNumber, ErrorCode};
        return 0;
    }

    int32 GroomStatus(FPreviewGroomStatus& Out) const
    {
        const FPreviewGroom* Entry = Grooms.IsValidIndex(LegacyEyebrowIndex) ? &Grooms[LegacyEyebrowIndex] : nullptr;
        const UGroomComponent* Brow = Entry ? Entry->Component.Get() : nullptr;
        Out = {sizeof(FPreviewGroomStatus), NativeFacialGrooms, Brow != nullptr, Brow && Brow->IsVisible(),
            Entry ? Entry->GroupCount : 0, Entry ? Entry->StrandCount : 0, Entry ? Entry->BindingLodCount : 0,
            Brow && Brow->IsRegistered() && !Brow->bUseCards && HairRenderingEnabled()};
        return 0;
    }

    int32 SetGroomVisibility(int32 Visible)
    {
        return Grooms.IsValidIndex(LegacyEyebrowIndex) ? SetGroomComponentVisibility(LegacyEyebrowIndex, Visible) : 1;
    }

    int32 GroomComponentCount() const
    {
        return Grooms.Num();
    }

    int32 GroomComponentStatus(int32 Index, FPreviewGroomComponentStatus& Out) const
    {
        if (!Grooms.IsValidIndex(Index))
            return 1;
        const FPreviewGroom& Entry = Grooms[Index];
        const UGroomComponent* Component = Entry.Component.Get();
        if (!Component)
            return 1;
        const int32 Selection = Entry.Rendering->Selection.Load();
        const auto Geometry = static_cast<EPreviewGroomGeometry>(Selection % 4);
        Out = {sizeof(FPreviewGroomComponentStatus), static_cast<int32>(Entry.Slot), Entry.Bound,
            Component->IsVisible(), Entry.GroupCount, Entry.StrandCount, Entry.BindingLodCount,
            Component->IsRegistered() && GroomGeometryEnabled(Geometry), static_cast<int32>(Geometry), Selection / 4 - 1};
        return 0;
    }

    int32 SetGroomComponentVisibility(int32 Index, int32 Visible)
    {
        if (Phase != 2 || (Visible != 0 && Visible != 1) || (Index != INDEX_NONE && !Grooms.IsValidIndex(Index)))
            return 1;
        if (Index != INDEX_NONE)
        {
            if (UGroomComponent* Component = Grooms[Index].Component.Get())
            {
                ApplyGroomVisibility(Index, *Component, Visible == 1);
                return 0;
            }
            return 1;
        }
        bool Updated = false;
        for (int32 GroomIndex = 0; GroomIndex < Grooms.Num(); ++GroomIndex)
        {
            if (UGroomComponent* Component = Grooms[GroomIndex].Component.Get())
            {
                ApplyGroomVisibility(GroomIndex, *Component, Visible == 1);
                Updated = true;
            }
        }
        return Updated ? 0 : 1;
    }

    int32 GetScalpGroomVariant() const
    {
        return Phase == 2 && Grooms.IsValidIndex(ScalpGroomIndex) && Grooms[ScalpGroomIndex].Component.IsValid()
            ? ScalpGroomVariant : -2;
    }

    int32 GetEyelashGroomVariant() const
    {
        return Phase == 2 && Grooms.IsValidIndex(Eyelashes.ComponentIndex()) &&
            Grooms[Eyelashes.ComponentIndex()].Component.IsValid() ? Eyelashes.Variant() : -2;
    }

    int32 SetEyelashGroomVariant(int32 Style)
    {
        if (GetEyelashGroomVariant() == -2 || Style < -1 || Style > 6)
            return 1;
        FPreviewGroom& Entry = Grooms[Eyelashes.ComponentIndex()];
        UGroomComponent& Component = *Entry.Component.Get();
        if (Eyelashes.RequiresInstall(Style))
        {
            const USkeletalMeshComponent* Face = FaceMesh.Get();
            UGroomBindingAsset* Binding = Eyelashes.FindBinding(Style);
            UGroomAsset* Asset = Binding ? Binding->GetGroom() : nullptr;
            if (!Face || !Asset || !Asset->IsValid())
                return 1;
            FPreviewGroom Replacement;
            Replacement.Component = &Component;
            Replacement.Slot = EPreviewGroomSlot::Eyelashes;
            Replacement.CookedUseCards = Style == -1 && Eyelashes.UsesOriginalCards();
            ReadGroomBinding(Replacement, Component, *Face, Asset, Binding);
            if (!Replacement.Bound)
                return 1;
            const int32 GroomLod = Component.GetForcedLOD();
            const int32 FaceLod = FMath::Max(0, Face->GetForcedLOD() - 1);
            Component.SetUseCards(Replacement.CookedUseCards);
            Eyelashes.Install(Component, Asset, Binding, Style);
            Component.SetForcedLOD(GroomLod);
            if (!Replacement.CookedUseCards && WorkspaceUseCards && HasMatchingGroomCards(Component, GroomLod, FaceLod))
                Component.SetUseCards(true);
            Entry = MoveTemp(Replacement);
        }
        Eyelashes.Select(Component, Style);
        return 0;
    }

    int32 SetEyelashGroomStyle(const TCHAR* Json, int32 CharCount)
    {
        if (!Json || CharCount < 2 || CharCount > 8192 || GetEyelashGroomVariant() == -2)
            return 1;
        return HumanDuckEmbeddedApplyGroomStyle(*Grooms[Eyelashes.ComponentIndex()].Component,
            FString(CharCount, Json), true);
    }

    int32 GetEyelashGroomStyle(float* Melanin, float* Redness, float* Roughness) const
    {
        return GetEyelashGroomVariant() == -2 ? 1 :
            HumanDuckEmbeddedReadEyelashStyle(*Grooms[Eyelashes.ComponentIndex()].Component, Melanin, Redness, Roughness);
    }

    int32 SetScalpGroomStyle(const TCHAR* Json, int32 CharCount)
    {
        if (!Json || CharCount < 2 || CharCount > 8192 || GetScalpGroomVariant() == -2)
            return 1;
        return HumanDuckEmbeddedApplyGroomStyle(*Grooms[ScalpGroomIndex].Component, FString(CharCount, Json));
    }

    int32 SetScalpGroomVariant(int32 Variant)
    {
        if (GetScalpGroomVariant() == -2 || Variant < -1 || Variant > 1)
            return 1;
        if (Variant == ScalpGroomVariant)
            return 0;
        UGroomComponent& Component = *Grooms[ScalpGroomIndex].Component;
        if (Variant >= 0 && Variant != InstalledScalpGroomVariant && !InstallScalpGroom(Component, Variant))
            return 1;
        ScalpGroomVariant = Variant;
        Component.SetVisibility(ScalpGroomVisible && Variant >= 0);
        UE_LOG(LogHumanDuckEmbedded, Display, TEXT("Scalp Groom variant %d on %s."), Variant,
            Variant >= 0 ? *GetPathNameSafe(Component.GroomAsset.Get()) : TEXT("hidden scalp"));
        return 0;
    }

    int32 SetGroomPreviewLod(int32 Lod, int32 UseCards)
    {
        const USkeletalMeshComponent* Face = FaceMesh.Get();
        if (Phase != 2 || !Face || !Character.IsValid() || Lod < 0 || Lod >= Face->GetNumLODs() ||
            (UseCards != 0 && UseCards != 1))
            return 1;
        ApplyWorkspaceLod(Lod, UseCards != 0);
        return 0;
    }

    int32 SetCreatorLighting(int32 Preset, float YawDegrees, int32 BackgroundRgb)
    {
        if (Phase != 2 || Preset < FirstCreatorPreset || Preset >= FirstCreatorPreset + UE_ARRAY_COUNT(CreatorLightingMaps) ||
            !FMath::IsFinite(YawDegrees) || YawDegrees < -270.f || YawDegrees > 270.f || BackgroundRgb < -1 || BackgroundRgb > 0xffffff)
            return 1;
        if (bSceneOnly)
        {
            CreatorPreset = Preset;
            CreatorSliderYaw = YawDegrees;
            CreatorBackgroundRgb = BackgroundRgb;
            SetSceneLighting();
            return 0;
        }
        ULevelStreamingDynamic* RequestedStream = nullptr;
        if (Preset != CreatorPreset && Preset != PendingCreatorPreset)
        {
            UWorld* World = Character.IsValid() ? Character->GetWorld() : nullptr;
            const FString Package = FString(TEXT("/MetaHumanCharacter/LightingEnvironments/")) + CreatorLightingMaps[Preset - FirstCreatorPreset];
            if (!World || !FPackageName::DoesPackageExist(Package))
                return 1;
            ULevelStreamingDynamic::FLoadLevelInstanceParams Params(World, Package, FTransform::Identity);
            Params.bInitiallyVisible = false;
            bool Started = false;
            RequestedStream = ULevelStreamingDynamic::LoadLevelInstance(Params, Started);
            if (!Started || !RequestedStream)
                return 1;
        }

        const bool ChangeYaw = CreatorSliderYaw != YawDegrees;
        const bool ChangeBackground = CreatorBackgroundRgb != BackgroundRgb;
        const bool YawApplied = !ChangeYaw || (RigActor.IsValid() && SetCreatorRigRotation(*RigActor, YawDegrees));
        if (!YawApplied || (ChangeBackground && !SetCreatorBackground(BackgroundRgb)))
        {
            if (ChangeYaw && YawApplied)
                SetCreatorRigRotation(*RigActor, CreatorSliderYaw);
            if (RequestedStream)
                RequestedStream->SetIsRequestingUnloadAndRemoval(true);
            return 1;
        }
        if (RequestedStream || Preset == CreatorPreset)
            CancelPendingCreatorLighting();
        if (RequestedStream)
        {
            PendingStudio = RequestedStream;
            PendingCreatorPreset = Preset;
        }
        CreatorSliderYaw = YawDegrees;
        CreatorBackgroundRgb = BackgroundRgb;
        return 0;
    }

    int32 Orbit(float Yaw, float Pitch, float Zoom)
    {
        if (Phase != 2 || !Camera.IsValid() || !FMath::IsFinite(Yaw) || !FMath::IsFinite(Pitch) || !FMath::IsFinite(Zoom))
            return 1;
        OrbitYaw = FMath::UnwindDegrees(OrbitYaw + Yaw);
        OrbitPitch = FMath::Clamp(OrbitPitch + Pitch, -75.0f, 75.0f);
        Distance = FMath::Clamp(Distance * FMath::Exp(FMath::Clamp(-Zoom, -2.0f, 2.0f)), 26.0f, 550.0f);
        PlaceCamera();
        if (VerifyOrbitFrames)
            CaptureAtFrame = FrameNumber + CaptureDelay;
        return 0;
    }

    int32 SetCameraMirror(int32 Enabled)
    {
        if (Phase != 2 || !OrthographicBackground || (Enabled != 0 && Enabled != 1))
            return 1;
        if (OrthographicBackground->bMirrorHorizontally != (Enabled != 0))
        {
            OrthographicBackground->bMirrorHorizontally = Enabled != 0;
            if (Camera.IsValid())
                Camera->GetCameraComponent()->NotifyCameraCut();
        }
        return 0;
    }

    int32 SetCamera(const FVector& Eye, const FVector& Target, float VerticalFovDegrees, float NearCm, float RigYawDegrees,
        const FVector* Up = nullptr, float OrthographicHeightCm = 0.0f, float OrthographicFarCm = 0.0f)
    {
        if (Phase != 2 || !Camera.IsValid() || Eye.ContainsNaN() || Target.ContainsNaN() || (Target - Eye).IsNearlyZero() ||
            !FMath::IsFinite(VerticalFovDegrees) || VerticalFovDegrees <= 0.0f || VerticalFovDegrees >= 180.0f ||
            !FMath::IsFinite(NearCm) || NearCm <= 0.0f || !FMath::IsFinite(RigYawDegrees) ||
            (Up && (Up->ContainsNaN() || FVector::CrossProduct(Target - Eye, *Up).IsNearlyZero())) ||
            !FMath::IsFinite(OrthographicHeightCm) || OrthographicHeightCm < 0.0f ||
            (OrthographicHeightCm > 0.0f && (!FMath::IsFinite(OrthographicFarCm) || OrthographicFarCm <= NearCm)))
            return 1;

        const FViewport* Viewport = GEngine && GEngine->GameViewport ? GEngine->GameViewport->Viewport : nullptr;
        const FIntPoint Size = Viewport ? Viewport->GetSizeXY() : FIntPoint::ZeroValue;
        if (Size.X < 1 || Size.Y < 1)
            return 1;

        // Older hosts do not send a viewport LOD and still start at full detail.
        if (WorkspaceLod == INDEX_NONE && FaceMesh.IsValid() && Character.IsValid())
            ApplyWorkspaceLod(0, false);

        const float Aspect = static_cast<float>(Size.X) / Size.Y;
        const float HalfVerticalFov = FMath::DegreesToRadians(VerticalFovDegrees * 0.5f);
        UCameraComponent& Component = *Camera->GetCameraComponent();
        Component.SetAspectRatio(Aspect);
        if (OrthographicHeightCm > 0.0f)
        {
            Component.SetProjectionMode(ECameraProjectionMode::Orthographic);
            // With MaintainYFOV, UE treats OrthoWidth as the vertical span in an unconstrained viewport.
            Component.SetOrthoWidth(OrthographicHeightCm);
            Component.SetAutoCalculateOrthoPlanes(false);
            Component.SetUpdateOrthoPlanes(false);
            Component.SetOrthoNearClipPlane(NearCm);
            Component.SetOrthoFarClipPlane(OrthographicFarCm);
            // CPU picking and UE must use the same positive, explicit clip planes.
            if (IConsoleVariable* Correction = IConsoleManager::Get().FindConsoleVariable(TEXT("r.Ortho.AllowNearPlaneCorrection"));
                Correction && Correction->GetBool())
                Correction->Set(0, ECVF_SetByCode);
        }
        else
        {
            Component.SetProjectionMode(ECameraProjectionMode::Perspective);
            // With MaintainYFOV, UE derives the vertical angle from the stored horizontal angle and camera aspect.
            Component.SetFieldOfView(2.0f * FMath::RadiansToDegrees(FMath::Atan(FMath::Tan(HalfVerticalFov) * Aspect)));
            if (GNearClippingPlane != NearCm)
                SetNearClipPlaneGlobals(NearCm);
        }
        PlaceCamera(Eye, Target, RigYawDegrees, Up);
        return 0;
    }

    int32 RequestCapture(int32 DelayFrames)
    {
        if (Phase != 2 || DelayFrames < 0 || DelayFrames > MAX_int32 - FrameNumber)
            return 1;
        CaptureAtFrame = FrameNumber + DelayFrames;
        return 0;
    }

    int32 ApplyPose(const TCHAR* Json, int32 CharCount)
    {
        if (Phase != 2 || !Character.IsValid() || !Json || CharCount <= 0 || CharCount > 2 * 1024 * 1024)
            return 1;
        const FString Error = HumanDuckEmbeddedApplyPose(Character.Get(), FString(CharCount, Json));
        if (!Error.IsEmpty())
        {
            UE_LOG(LogHumanDuckEmbedded, Error, TEXT("%s"), *Error);
            return 1;
        }
        if (VerifyOrbitFrames)
            CaptureAtFrame = FrameNumber + CaptureDelay;
        return 0;
    }

    bool SaveFrame(const TCHAR* Path) const
    {
        if (Phase != 2 || !Path || !*Path || CaptureAtFrame != INDEX_NONE || CapturedPixels.IsEmpty())
            return false;
        const FImageView Image(CapturedPixels.GetData(), CapturedSize.X, CapturedSize.Y, EGammaSpace::sRGB);
        return FImageUtils::SaveImageByExtension(Path, Image);
    }

private:
    static bool HairRenderingEnabled()
    {
        return GDynamicRHI && IsHairStrandsEnabled(EHairStrandsShaderType::Strands, GMaxRHIShaderPlatform) &&
            IsHairStrandsBindingEnable();
    }

    static bool GroomGeometryEnabled(EPreviewGroomGeometry Geometry)
    {
        if (!GDynamicRHI)
            return false;
        switch (Geometry)
        {
        case EPreviewGroomGeometry::Strands:
            return IsHairStrandsEnabled(EHairStrandsShaderType::Strands, GMaxRHIShaderPlatform);
        case EPreviewGroomGeometry::Cards:
            return IsHairStrandsEnabled(EHairStrandsShaderType::Cards, GMaxRHIShaderPlatform);
        case EPreviewGroomGeometry::Meshes:
            return IsHairStrandsEnabled(EHairStrandsShaderType::Meshes, GMaxRHIShaderPlatform);
        default:
            return false;
        }
    }

    static bool HasMatchingGroomCards(const UGroomComponent& Component, int32 GroomLod, int32 FaceLod)
    {
        const UGroomAsset* Asset = Component.GroomAsset.Get();
        if (!Asset || GroomLod < 0 || FaceLod < 0 || !GroomGeometryEnabled(EPreviewGroomGeometry::Cards))
            return false;

        const UGroomBindingAsset* Binding = Component.BindingAsset.Get();
        const auto* BindingGroups = Binding ? &Binding->GetHairGroupsPlatformData() : nullptr;
        const auto& Groups = Asset->GetHairGroupsPlatformData();
        const auto& GroupLods = Asset->GetHairGroupsLOD();
        const IConsoleVariable* MinHairLod = IConsoleManager::Get().FindConsoleVariable(TEXT("r.HairStrands.MinLOD"));
        const int32 RequestedLod = IsHairVisibilityComputeRasterContinuousLODEnabled() ? 0 :
            FMath::Max(GroomLod, MinHairLod ? MinHairLod->GetInt() : 0);
        bool CanConvertStrands = false;
        for (int32 Index = 0; Index < Groups.Num() && Index < GroupLods.Num(); ++Index)
        {
            if (GroupLods[Index].LODs.IsEmpty())
                continue;
            const int32 GroupLod = FMath::Min(RequestedLod, GroupLods[Index].LODs.Num() - 1);
            if (!Asset->IsVisible(Index, GroupLod) || Asset->GetGeometryType(Index, GroupLod) != EGroomGeometryType::Strands)
                continue;
            if (!Groups[Index].Cards.HasValidData(GroupLod))
                return false;
            if (Asset->GetBindingType(Index, GroupLod) == EGroomBindingType::Skinning)
            {
                if (!BindingGroups || !BindingGroups->IsValidIndex(Index))
                    return false;
                const auto& RootLods = (*BindingGroups)[Index].CardsRootBulkDatas;
                if (!RootLods.IsValidIndex(GroupLod) || !RootLods[GroupLod].IsValidIndex(FaceLod) ||
                    !RootLods[GroupLod][FaceLod].IsValid())
                    return false;
            }
            CanConvertStrands = true;
        }
        return CanConvertStrands;
    }

    void ApplyGroomVisibility(int32 Index, UGroomComponent& Component, bool Visible)
    {
        if (Index == ScalpGroomIndex)
        {
            ScalpGroomVisible = Visible;
            Visible &= ScalpGroomVariant >= 0;
        }
        else if (Eyelashes.Matches(Index))
            Visible = Eyelashes.SetVisibility(Visible);
        Component.SetVisibility(Visible);
    }

    bool InstallScalpGroom(UGroomComponent& Component, int32 Variant)
    {
        const USkeletalMeshComponent* Face = FaceMesh.Get();
        if (!Face)
            return false;
        if (Variant == 1 && !LongStraightBinding.IsValid())
        {
            if (LongStraightBindingPath.IsEmpty())
                return false;
            LongStraightBinding.Reset(LoadObject<UGroomBindingAsset>(nullptr, *LongStraightBindingPath));
        }
        UGroomBindingAsset* Binding = Variant == 0 ? OriginalScalpBinding.Get() : LongStraightBinding.Get();
        UGroomAsset* Asset = Binding ? Binding->GetGroom() : nullptr;
        if (!Asset || !Asset->IsValid())
            return false;

        FPreviewGroom& Entry = Grooms[ScalpGroomIndex];
        FPreviewGroom Replacement;
        Replacement.Component = &Component;
        Replacement.Slot = EPreviewGroomSlot::Hair;
        Replacement.CookedUseCards = Variant == 0 && OriginalScalpUseCards;
        // Check the replacement against the existing Face before touching the live component.
        ReadGroomBinding(Replacement, Component, *Face, Asset, Binding);
        if (!Replacement.Bound)
            return false;

        const int32 GroomLod = Component.GetForcedLOD();
        const int32 FaceLod = FMath::Max(0, Face->GetForcedLOD() - 1);
        Component.SetUseCards(Replacement.CookedUseCards);
        Component.EmptyOverrideMaterials();
        Component.GroomGroupsDesc = Variant == 0 ? OriginalScalpGroups : TArray<FHairGroupDesc>();
        Component.SetGroomAsset(Asset, Binding);
        if (Variant == 0)
            for (int32 Index = 0; Index < OriginalScalpMaterials.Num(); ++Index)
                if (OriginalScalpMaterials[Index].IsValid())
                    Component.SetMaterial(Index, OriginalScalpMaterials[Index].Get());
        Component.SetForcedLOD(GroomLod);
        if (!Replacement.CookedUseCards && WorkspaceUseCards && HasMatchingGroomCards(Component, Component.GetForcedLOD(), FaceLod))
            Component.SetUseCards(true);
        Entry = MoveTemp(Replacement);
        InstalledScalpGroomVariant = Variant;
        return true;
    }

    void ApplyWorkspaceLod(int32 Lod, bool UseCards)
    {
        if (WorkspaceLod == Lod && WorkspaceUseCards == UseCards)
            return;

        TSet<FName, DefaultKeyFuncs<FName>, TInlineSetAllocator<16>> Synced;
        for (ULODSyncComponent* Sync : TInlineComponentArray<ULODSyncComponent*>(Character.Get()))
        {
            Sync->ForcedLOD = Sync->NumLODs > 0 ? FMath::Min(Lod, Sync->NumLODs - 1) : Lod;
            Sync->UpdateLOD();
            for (const FComponentSync& Component : Sync->ComponentsToSync)
                if (Component.SyncOption != ESyncOption::Disabled)
                    Synced.Add(Component.Name);
        }

        const USkeletalMeshComponent* Face = FaceMesh.Get();
        for (USkinnedMeshComponent* Mesh : TInlineComponentArray<USkinnedMeshComponent*>(Character.Get()))
        {
            if (!Mesh->GetSkinnedAsset() || Synced.Contains(Mesh->GetFName()))
                continue;
            const int32 MeshLod = Mesh == Face || Mesh->IsAttachedTo(Face) ? Lod : Lod / 2;
            Mesh->SetForcedLOD(FMath::Clamp(MeshLod + 1, 1, FMath::Max(1, Mesh->GetNumLODs())));
        }
        // SkeletalMesh exposes its forced LOD as a 1-based value.
        const int32 FaceLod = FMath::Max(0, Face->GetForcedLOD() - 1);
        for (int32 Index = 0; Index < Grooms.Num(); ++Index)
        {
            const FPreviewGroom& Entry = Grooms[Index];
            UGroomComponent* Component = Entry.Component.Get();
            if (!Component || Component->GetNumLODs() <= 0)
                continue;
            if (!Synced.Contains(Component->GetFName()))
                Component->SetForcedLOD(Index == LegacyEyebrowIndex ? 0 : Lod);
            const bool ForceCards = Entry.CookedUseCards ||
                (UseCards && HasMatchingGroomCards(*Component, Component->GetForcedLOD(), FaceLod));
            if (Component->bUseCards != ForceCards)
                Component->SetUseCards(ForceCards);
        }
        WorkspaceLod = Lod;
        WorkspaceUseCards = UseCards;
        UE_LOG(LogHumanDuckEmbedded, Display, TEXT("Workspace character LOD requested %d, face %d, compatible cards requested %d."),
            Lod, FaceLod, UseCards);
    }

    static EPreviewGroomSlot GetGroomSlot(FName Name)
    {
        static const TPair<FName, EPreviewGroomSlot> Slots[] = {
            {TEXT("WardrobeNativeGroom"), EPreviewGroomSlot::Hair},
            {TEXT("WardrobeNativeHair"), EPreviewGroomSlot::Hair},
            {TEXT("WardrobeNativeEyebrows"), EPreviewGroomSlot::Eyebrows},
            {TEXT("WardrobeNativeEyelashes"), EPreviewGroomSlot::Eyelashes},
            {TEXT("WardrobeNativeBeard"), EPreviewGroomSlot::Beard},
            {TEXT("WardrobeNativePeachFuzz"), EPreviewGroomSlot::PeachFuzz},
            {TEXT("WardrobeNativeMustache"), EPreviewGroomSlot::Mustache},
        };
        for (const auto& Slot : Slots)
            if (Slot.Key == Name)
                return Slot.Value;
        return EPreviewGroomSlot::Unknown;
    }

    static bool ReadGroomBinding(FPreviewGroom& Entry, const UGroomComponent& Component, const USkeletalMeshComponent& Face,
        const UGroomAsset* Asset, const UGroomBindingAsset* Binding)
    {
        if (!Asset)
            return false;
        const auto& Groups = Asset->GetHairGroupsPlatformData();
        Entry.GroupCount = Groups.Num();
        int64 StrandCount = 0;
        for (const auto& Group : Groups)
            StrandCount += Group.Strands.BulkData.GetNumCurves();
        if (StrandCount > MAX_int32)
            return false;
        Entry.StrandCount = static_cast<int32>(StrandCount);

        const USkeletalMesh* FaceAsset = Face.GetSkeletalMeshAsset();
        if (Groups.IsEmpty() || !IsHairStrandsBindingEnable() || Component.GetAttachParent() != &Face || !Binding ||
            Binding->GetGroom() != Asset || Binding->GetTargetSkeletalMesh() != FaceAsset ||
            !UGroomBindingAsset::IsBindingAssetValid(Binding, false, true) ||
            !UGroomBindingAsset::IsCompatible(FaceAsset, Binding, true) ||
            !UGroomBindingAsset::IsCompatible(Asset, Binding, true))
            return false;

        const auto& BindingGroups = Binding->GetGroupInfos();
        const auto& BindingData = Binding->GetHairGroupsPlatformData();
        if (BindingGroups.Num() != Groups.Num() || BindingData.Num() != Groups.Num())
            return false;

        int32 BindingLodCount = MAX_int32;
        bool AllStrandsBound = true;
        for (int32 Index = 0; Index < Groups.Num(); ++Index)
        {
            const auto& Group = Groups[Index];
            const FGoomBindingGroupInfo& Info = BindingGroups[Index];
            const uint32 Count = Group.Strands.BulkData.GetNumCurves();
            const bool StrandsBound = Count > 0 && static_cast<int64>(Info.RenRootCount) == Count && Info.RenLODCount > 0;
            AllStrandsBound &= StrandsBound;
            int32 GroupLodCount = StrandsBound ? Info.RenLODCount : 0;
            if (!StrandsBound)
            {
                for (const auto& Cards : BindingData[Index].CardsRootBulkDatas)
                    GroupLodCount = FMath::Max(GroupLodCount, Cards.Num());
                if (Group.Meshes.HasValidData())
                    GroupLodCount = FMath::Max(GroupLodCount, Info.SimLODCount);
            }
            if (GroupLodCount <= 0)
                return false;
            BindingLodCount = FMath::Min(BindingLodCount, GroupLodCount);
        }
        Entry.Bound = true;
        Entry.BindingLodCount = BindingLodCount;
        return AllStrandsBound;
    }

    bool OpenGrooms(const USkeletalMeshComponent& Face, bool HasMeshEyebrow)
    {
        if (NativeFacialGrooms && !HairRenderingEnabled())
            return Fail(9, TEXT("The runtime did not enable UE hair strand rendering and skin binding."));
        if (NativeFacialGrooms && HasMeshEyebrow)
            return Fail(9, TEXT("The native eyebrow cook also includes a duplicate skinned eyebrow mesh."));

        for (UGroomComponent* Component : TInlineComponentArray<UGroomComponent*>(Character.Get()))
        {
            FPreviewGroom& Entry = Grooms.AddDefaulted_GetRef();
            Entry.Component = Component;
            Entry.Slot = GetGroomSlot(Component->GetFName());
            const bool AllStrandsBound = ReadGroomBinding(Entry, *Component, Face, Component->GroomAsset.Get(), Component->BindingAsset.Get());
            if (NativeFacialGrooms && Entry.Slot == EPreviewGroomSlot::Eyebrows)
            {
                if (!AllStrandsBound)
                    return Fail(9, TEXT("The cooked native eyebrow Groom is missing complete strand binding to the assembled face."));
                if (Component->bUseCards)
                    Component->SetUseCards(false);
                LegacyEyebrowIndex = Grooms.Num() - 1;
            }
            Entry.CookedUseCards = Component->bUseCards;
            if (Entry.Slot == EPreviewGroomSlot::Eyelashes && Entry.Bound && Eyelashes.ComponentIndex() == INDEX_NONE)
                Eyelashes.Bind(Grooms.Num() - 1, *Component);
            if (Entry.Slot == EPreviewGroomSlot::Hair && Entry.Bound && ScalpGroomIndex == INDEX_NONE)
            {
                ScalpGroomIndex = Grooms.Num() - 1;
                OriginalScalpBinding.Reset(Component->BindingAsset.Get());
                OriginalScalpUseCards = Component->bUseCards;
                OriginalScalpGroups = Component->GroomGroupsDesc;
                for (const TObjectPtr<UMaterialInterface>& Material : Component->OverrideMaterials)
                    OriginalScalpMaterials.Emplace(Material.Get());
                ScalpGroomVisible = Component->GetVisibleFlag();
            }
            UE_LOG(LogHumanDuckEmbedded, Display, TEXT("Groom %s (%s): %d strands in %d group(s), %d bound face LODs, cards forced %d."),
                *Component->GetName(), *GetPathNameSafe(Component->GroomAsset.Get()), Entry.StrandCount, Entry.GroupCount,
                Entry.BindingLodCount, Component->bUseCards);
        }
        return !NativeFacialGrooms || LegacyEyebrowIndex != INDEX_NONE ||
            Fail(9, TEXT("The cooked character is missing its WardrobeNativeEyebrows Groom component."));
    }

    void UpdateGroomRendering() const
    {
        for (const FPreviewGroom& Entry : Grooms)
        {
            UGroomComponent* Component = Entry.Component.Get();
            if (!Component || !Component->IsRegistered() || !Component->IsVisible())
                continue;
            TArray<TRefCountPtr<FHairGroupInstance>, TInlineAllocator<4>> Instances;
            for (uint32 Index = 0; Index < Component->GetGroupCount(); ++Index)
                if (FHairGroupInstance* Instance = Component->GetGroupInstance(Index))
                    Instances.Emplace(Instance);

            ENQUEUE_RENDER_COMMAND(HumanDuckSampleGroomRendering)(
                [Rendering = Entry.Rendering, Instances = MoveTemp(Instances)](FRHICommandListImmediate&)
                {
                    auto Geometry = EPreviewGroomGeometry::None;
                    int32 Lod = INDEX_NONE;
                    for (const auto& Instance : Instances)
                    {
                        const FHairGroupPublicData* Data = Instance->GetHairData();
                        if (!Data || Data->GetLODIndex() < 0)
                            continue;
                        // UE orders the render geometries by detail, with None last.
                        const EHairGeometryType SelectedGeometry = Instance->GetHairGeometry();
                        if (SelectedGeometry == EHairGeometryType::NoneGeometry)
                            continue;
                        const auto Candidate = static_cast<EPreviewGroomGeometry>(static_cast<int32>(SelectedGeometry) + 1);
                        const int32 CandidateLod = FMath::FloorToInt(Data->GetLODIndex());
                        if (Geometry == EPreviewGroomGeometry::None || Candidate < Geometry || (Candidate == Geometry && CandidateLod < Lod))
                        {
                            Geometry = Candidate;
                            Lod = CandidateLod;
                        }
                    }
                    Rendering->Selection.Store((Lod + 1) * 4 + static_cast<int32>(Geometry));
                });
        }
    }

    static bool HasHardwareLumen()
    {
        return GDynamicRHI && FCString::Stricmp(GDynamicRHI->GetName(), TEXT("D3D12")) == 0 &&
            GMaxRHIFeatureLevel == ERHIFeatureLevel::SM6 && GRHISupportsRayTracing && IsRayTracingEnabled() &&
            Enabled(TEXT("r.DynamicGlobalIlluminationMethod")) && Enabled(TEXT("r.ReflectionMethod")) &&
            Enabled(TEXT("r.Lumen.HardwareRayTracing"));
    }

    static bool Enabled(const TCHAR* Name)
    {
        const IConsoleVariable* Variable = IConsoleManager::Get().FindConsoleVariable(Name);
        return Variable && Variable->GetInt() == 1;
    }

    static void EnableTransmission(const ULevel& Level)
    {
        for (AActor* Actor : Level.Actors)
        {
            if (!Actor)
                continue;
            TInlineComponentArray<ULightComponent*> Lights(Actor);
            for (ULightComponent* Light : Lights)
                Light->SetTransmission(true);
        }
    }

    static bool SetCreatorRigRotation(AActor& Rig, float YawDegrees)
    {
        UFunction* Function = Rig.FindFunction(TEXT("SetRotation"));
        const FFloatProperty* Rotation = Function ? FindFProperty<FFloatProperty>(Function, TEXT("InRotation")) : nullptr;
        if (!Rotation || !Rotation->HasAnyPropertyFlags(CPF_Parm))
            return false;
        FStructOnScope Params(Function);
        Rotation->SetPropertyValue_InContainer(Params.GetStructMemory(), YawDegrees);
        Rig.ProcessEvent(Function, Params.GetStructMemory());
        return true;
    }

    void ConfigureCreatorRig(const ULevel& Level)
    {
        RigActor.Reset();
        RigParent.Reset();
        EnableTransmission(Level);
        for (AActor* Actor : Level.Actors)
        {
            if (Actor && Actor->GetClass()->GetFName() == TEXT("LightMouseRotator_C"))
            {
                RigActor = Actor;
                RigParent = Actor->GetAttachParentActor();
                if (RigParent.IsValid())
                    RigRotation = RigParent->GetActorRotation();
                if (CreatorSliderYaw != 0.f && !SetCreatorRigRotation(*Actor, CreatorSliderYaw))
                    UE_LOG(LogHumanDuckEmbedded, Warning, TEXT("The cooked Creator light rig could not apply its rotation."));
                SetCreatorCameraYaw();
                break;
            }
        }
    }

    void ConfigureCreatorBackground(const ULevel& Level)
    {
        for (AActor* Actor : Level.Actors)
        {
            if (!Actor || Actor->GetClass()->GetFName() != TEXT("BP_HalfSphereBackground_C"))
                continue;
            Background = Actor;
            for (const UMeshComponent* Mesh : TInlineComponentArray<UMeshComponent*>(Actor))
            {
                const UMaterialInterface* Material = Mesh->GetMaterial(0);
                FLinearColor Color;
                if (Material && Material->GetVectorParameterValue(FHashedMaterialParameterInfo(TEXT("BaseColor")), Color))
                {
                    StockBackground = Color;
                    if (OrthographicBackground)
                        OrthographicBackground->Color = Color;
                    return;
                }
            }
        }
    }

    bool SetCreatorBackground(int32 BackgroundRgb) const
    {
        if (!Background.IsValid() || !StockBackground.IsSet())
            return false;
        UFunction* Function = Background->FindFunction(TEXT("SetBackgroundColor"));
        const FStructProperty* BackgroundColor = Function ? FindFProperty<FStructProperty>(Function, TEXT("BackgroundColor")) : nullptr;
        if (!BackgroundColor || !BackgroundColor->HasAnyPropertyFlags(CPF_Parm) ||
            BackgroundColor->Struct != TBaseStructure<FLinearColor>::Get())
            return false;
        const FLinearColor Color = BackgroundRgb < 0 ? StockBackground.GetValue() : FLinearColor::FromSRGBColor(FColor(
            static_cast<uint8>(BackgroundRgb >> 16), static_cast<uint8>(BackgroundRgb >> 8), static_cast<uint8>(BackgroundRgb)));
        FStructOnScope Params(Function);
        BackgroundColor->SetValue_InContainer(Params.GetStructMemory(), &Color);
        Background->ProcessEvent(Function, Params.GetStructMemory());
        if (OrthographicBackground)
            OrthographicBackground->Color = Color;
        return true;
    }

    void CancelPendingCreatorLighting()
    {
        if (ULevelStreamingDynamic* Stream = PendingStudio.Get())
        {
            Stream->SetShouldBeVisible(false);
            Stream->SetIsRequestingUnloadAndRemoval(true);
        }
        PendingStudio.Reset();
        PendingCreatorPreset = INDEX_NONE;
    }

    void UpdateCreatorLighting()
    {
        ULevelStreamingDynamic* Stream = PendingStudio.Get();
        if (!Stream)
            return;
        if (Stream->GetLevelStreamingState() == ELevelStreamingState::FailedToLoad)
        {
            UE_LOG(LogHumanDuckEmbedded, Error, TEXT("The requested cooked Creator environment could not be loaded."));
            CancelPendingCreatorLighting();
            return;
        }
        if (!Stream->GetLoadedLevel())
            return;
        if (!Stream->IsLevelVisible())
        {
            Stream->SetShouldBeVisible(true);
            return;
        }
        if (ULevelStreamingDynamic* Previous = Studio.Get())
        {
            Previous->SetShouldBeVisible(false);
            Previous->SetIsRequestingUnloadAndRemoval(true);
        }
        Studio = Stream;
        CreatorPreset = PendingCreatorPreset;
        PendingStudio.Reset();
        PendingCreatorPreset = INDEX_NONE;
        ConfigureCreatorRig(*Stream->GetLoadedLevel());
        UE_LOG(LogHumanDuckEmbedded, Display, TEXT("Creator environment switched to %s."), CreatorLightingMaps[CreatorPreset - FirstCreatorPreset]);
    }

    void SetCreatorCameraYaw() const
    {
        if (RigParent.IsValid())
        {
            FRotator Rotation = RigRotation;
            Rotation.Yaw += FMath::UnwindDegrees(CreatorCameraYaw);
            RigParent->SetActorRotation(Rotation);
        }
    }

    static void ApplyCameraPostProcess(UCameraComponent& CameraComponent)
    {
        FPostProcessSettings& Settings = CameraComponent.PostProcessSettings;
        Settings.bOverride_AutoExposureMethod = true;
        Settings.AutoExposureMethod = AEM_Manual;
        Settings.bOverride_AutoExposureBias = true;
        Settings.AutoExposureBias = 0.0f;
        Settings.bOverride_AutoExposureApplyPhysicalCameraExposure = true;
        Settings.AutoExposureApplyPhysicalCameraExposure = false;
        Settings.bOverride_BloomIntensity = true;
        Settings.BloomIntensity = 0.0f;
        Settings.bOverride_LensFlareIntensity = true;
        Settings.LensFlareIntensity = 0.0f;
        Settings.bOverride_VignetteIntensity = true;
        Settings.VignetteIntensity = 0.0f;
        Settings.bOverride_BlueCorrection = true;
        Settings.BlueCorrection = 0.0f;
        Settings.bOverride_ExpandGamut = true;
        Settings.ExpandGamut = 0.0f;
        Settings.bOverride_ToneCurveAmount = true;
        Settings.ToneCurveAmount = 1.0f;
        Settings.bOverride_MotionBlurAmount = true;
        Settings.MotionBlurAmount = 0.0f;
        Settings.bOverride_MotionBlurMax = true;
        Settings.MotionBlurMax = 0.0f;
        Settings.bOverride_PathTracingMaxBounces = true;
        Settings.PathTracingMaxBounces = 4;
        CameraComponent.PostProcessBlendWeight = 1.0f;
    }

    void SetSceneLighting() const
    {
        const int32 Style = CreatorPreset - FirstCreatorPreset;
        // Key, fill and rim stay relative to the viewing direction as the user orbits.
        const float KeyPitch[] = {-36, -18, -24, -32, -37, -25, -24, -40};
        const float KeyYaw[] = {35, 82, 52, 70, 42, 22, 55, 18};
        const FColor Tint[] = {FColor(255,246,230), FColor(255,245,230), FColor(255,161,94),
            FColor(168,190,255), FColor(255,194,132), FColor(255,231,219), FColor(255,137,115), FColor::White};
        const float Fill[] = {2.4f, .8f, 1.6f, 1.2f, 1.8f, 3.0f, 1.4f, 3.8f};
        const float BaseYaw = CreatorCameraYaw + CreatorSliderYaw;
        const FRotator Rotations[] = {FRotator(KeyPitch[Style], BaseYaw + KeyYaw[Style], 0),
            FRotator(-12, BaseYaw - 48, 0), FRotator(-34, BaseYaw + 155, 0)};
        const float Intensity[] = {5.5f, Fill[Style], 3.f};
        const FColor Colors[] = {Tint[Style], FColor(213,228,255), FColor::White};
        for (int32 Index = 0; Index < 3; ++Index)
        {
            if (ADirectionalLight* Light = SceneLights[Index].Get())
            {
                Light->SetActorRotation(Rotations[Index]);
                Light->GetLightComponent()->SetIntensity(Intensity[Index]);
                Light->GetLightComponent()->SetLightColor(FLinearColor::FromSRGBColor(Colors[Index]));
            }
        }
        if (OrthographicBackground)
            OrthographicBackground->Color = CreatorBackgroundRgb < 0 ? FLinearColor(.16f,.17f,.19f) :
                FLinearColor::FromSRGBColor(FColor(CreatorBackgroundRgb >> 16, CreatorBackgroundRgb >> 8, CreatorBackgroundRgb));
    }

    bool OpenCharacter(UWorld& World)
    {
        FString CharacterPath;
        if (!GConfig || !GConfig->GetString(TEXT("HumanDuck.EmbeddedPreview"), TEXT("Character"), CharacterPath, GGameIni))
            return Fail(1, TEXT("The cooked character class is missing from the preview configuration."));
        UClass* CharacterClass = LoadClass<AActor>(nullptr, *CharacterPath);
        FActorSpawnParameters Spawn;
        Spawn.ObjectFlags |= RF_Transient;
        Character = CharacterClass ? World.SpawnActor<AActor>(CharacterClass, FTransform::Identity, Spawn) : nullptr;
        if (!Character.IsValid())
            return Fail(2, TEXT("The cooked HumanDuck character could not be spawned."));

        TInlineComponentArray<USkeletalMeshComponent*> Meshes(Character.Get());
        USkeletalMeshComponent* Face = nullptr;
        bool HasBody = false, HasMeshEyebrow = false;
        for (USkeletalMeshComponent* Mesh : Meshes)
        {
            if (!Mesh->GetSkeletalMeshAsset())
                continue;
            if (Mesh->GetFName() == TEXT("Face"))
                Face = Mesh;
            HasBody |= Mesh->GetFName() == TEXT("Body");
            HasMeshEyebrow |= Mesh->GetFName() == TEXT("WardrobeEyebrows");
            Mesh->PrestreamTextures(4.0f, true);
        }
        if (!Face || !HasBody)
            return Fail(3, TEXT("The runtime character is missing a bound face or body mesh."));
        FaceMesh = Face;

        GConfig->GetBool(TEXT("HumanDuck.EmbeddedPreview"), TEXT("NativeFacialGrooms"), NativeFacialGrooms, GGameIni);
        GConfig->GetString(TEXT("HumanDuck.EmbeddedPreview"), TEXT("ScalpGroomVariant1"), LongStraightBindingPath, GGameIni);
        Eyelashes.ReadPaths();
        if (!OpenGrooms(*Face, HasMeshEyebrow))
            return false;

        bool BaseStarted = false, StudioStarted = false;
        Environment = ULevelStreamingDynamic::LoadLevelInstance(&World,
            TEXT("/MetaHumanCharacter/LightingEnvironments/L_BaseEnvironment"), FVector::ZeroVector, FRotator::ZeroRotator, BaseStarted);
        Studio = ULevelStreamingDynamic::LoadLevelInstance(&World,
            TEXT("/MetaHumanCharacter/LightingEnvironments/Studio"), FVector::ZeroVector, FRotator::ZeroRotator, StudioStarted);
        if (!BaseStarted || !StudioStarted)
            return Fail(4, TEXT("The cooked Creator studio levels could not be requested."));
        return true;
    }

    bool Open(UWorld& World, APlayerController& Player)
    {
        if (GConfig)
            GConfig->GetBool(TEXT("HumanDuck.EmbeddedPreview"), TEXT("SceneOnly"), bSceneOnly, GGameIni);
        if (bSceneOnly)
        {
            Character = World.SpawnActor<AActor>();
            if (!Character.IsValid())
                return Fail(2, TEXT("Could not create an empty mesh host."));
            for (auto& Slot : SceneLights)
            {
                Slot = World.SpawnActor<ADirectionalLight>();
                if (!Slot.IsValid())
                    return Fail(4, TEXT("Could not create studio lights."));
                Slot->GetLightComponent()->SetMobility(EComponentMobility::Movable);
            }
        }
        else if (!OpenCharacter(World))
            return false;
        Camera = World.SpawnActor<ACameraActor>();
        if (!Camera.IsValid())
            return Fail(6, TEXT("The runtime preview camera could not be spawned."));
        // Rays below the Creator studio hemisphere miss its material in a level orthographic view.
        OrthographicBackground = FSceneViewExtensions::NewExtension<FPreviewOrthographicBackground>(&World);
        OrthographicBackground->bEmptyStudio = bSceneOnly;
        if (APawn* Pawn = Player.GetPawn())
            Pawn->SetActorHiddenInGame(true);
        if (GUELibraryOverrideSettings.bIsEmbedded)
        {
            GEngine->GameViewport->SetMouseCaptureMode(EMouseCaptureMode::NoCapture);
            GEngine->GameViewport->SetMouseLockMode(EMouseLockMode::DoNotLock);
            Player.bShowMouseCursor = true;
        }
        FVector Origin, Extent;
        Character->GetActorBounds(false, Origin, Extent);
        BodyTarget = Origin;
        FaceTarget = Origin + FVector(0.0, 0.0, Extent.Z * 0.83);
        UCameraComponent& CameraComponent = *Camera->GetCameraComponent();
        CameraComponent.SetFieldOfView(60.0f);
        CameraComponent.bConstrainAspectRatio = false;
        CameraComponent.bOverrideAspectRatioAxisConstraint = true;
        CameraComponent.SetAspectRatioAxisConstraint(AspectRatio_MaintainYFOV);
        ApplyCameraPostProcess(CameraComponent);
        VerifyOrbitFrames = FParse::Param(FCommandLine::Get(), TEXT("HumanDuckVerifyOrbit"));
        if (VerifyOrbitFrames)
        {
            FParse::Value(FCommandLine::Get(), TEXT("HumanDuckVerifyCaptureDelay="), CaptureDelay);
            CaptureDelay = FMath::Clamp(CaptureDelay, 2, 60);
        }
        PlaceCamera();
        Player.SetViewTarget(Camera.Get());
        Phase = 1;
        UE_LOG(LogHumanDuckEmbedded, Display, TEXT("Opening %s preview."), bSceneOnly ? TEXT("model-free") : TEXT("cooked character"));
        return true;
    }

    void PlaceCamera()
    {
        const float BodyFraming = FMath::GetMappedRangeValueClamped(FVector2f(92.0f, 300.0f), FVector2f(0.0f, 1.0f), Distance);
        const FVector Target = FMath::Lerp(FaceTarget, BodyTarget, BodyFraming);
        const FVector Position = Target + FRotator(OrbitPitch, OrbitYaw, 0).Vector() * Distance;
        PlaceCamera(Position, Target, OrbitYaw - 90.0f);
    }

    void PlaceCamera(const FVector& Eye, const FVector& Target, float RigYawDegrees, const FVector* Up = nullptr)
    {
        const FVector Forward = Target - Eye;
        const FRotator Rotation = Up ? FRotationMatrix::MakeFromXZ(Forward, *Up).Rotator() : Forward.Rotation();
        Camera->SetActorLocationAndRotation(Eye, Rotation);
        CreatorCameraYaw = RigYawDegrees;
        if (bSceneOnly)
            SetSceneLighting();
        else
            SetCreatorCameraYaw();
    }

    bool Fail(int32 Code, const TCHAR* Reason)
    {
        Phase = -1;
        ErrorCode = Code;
        UE_LOG(LogHumanDuckEmbedded, Error, TEXT("%s"), Reason);
        FString CapturePath;
        if (FParse::Value(FCommandLine::Get(), TEXT("HumanDuckCapture="), CapturePath))
            FPlatformMisc::RequestExitWithStatus(false, static_cast<uint8>(Code));
        return false;
    }

    TWeakObjectPtr<ACameraActor> Camera;
    TSharedPtr<FPreviewOrthographicBackground, ESPMode::ThreadSafe> OrthographicBackground;
    TWeakObjectPtr<AActor> Character;
    FPreviewClothingVisibility ClothingVisibility;
    FPreviewToolOverlay ToolOverlay;
    TWeakObjectPtr<AActor> RigActor, Background;
    TWeakObjectPtr<AActor> RigParent;
    TWeakObjectPtr<USkeletalMeshComponent> FaceMesh;
    TArray<FPreviewGroom> Grooms;
    FPreviewEyelashes Eyelashes;
    FString LongStraightBindingPath;
    TStrongObjectPtr<UGroomBindingAsset> OriginalScalpBinding, LongStraightBinding;
    TArray<TStrongObjectPtr<UMaterialInterface>> OriginalScalpMaterials;
    TArray<FHairGroupDesc> OriginalScalpGroups;
    TWeakObjectPtr<ULevelStreamingDynamic> Environment;
    TWeakObjectPtr<ULevelStreamingDynamic> Studio, PendingStudio;
    TOptional<FLinearColor> StockBackground;
    FVector FaceTarget = FVector::ZeroVector, BodyTarget = FVector::ZeroVector;
    FRotator RigRotation = FRotator::ZeroRotator;
    float OrbitYaw = 90.0f, OrbitPitch = 0.0f, Distance = 57.0f;
    float CreatorCameraYaw = 0.f, CreatorSliderYaw = 0.f;
    int32 Phase = 0, FrameNumber = 0, ErrorCode = 0, CaptureAtFrame = INDEX_NONE, CaptureDelay = 2;
    int32 LegacyEyebrowIndex = INDEX_NONE, WorkspaceLod = INDEX_NONE;
    int32 ScalpGroomIndex = INDEX_NONE, ScalpGroomVariant = 0, InstalledScalpGroomVariant = 0;
    int32 CreatorPreset = FirstCreatorPreset, PendingCreatorPreset = INDEX_NONE, CreatorBackgroundRgb = -1;
    bool StudioReady = false, HardwareLumen = false, VerifyOrbitFrames = false;
    bool bSceneOnly = false;
    TWeakObjectPtr<ADirectionalLight> SceneLights[3];
    bool NativeFacialGrooms = false, WorkspaceUseCards = false;
    bool ScalpGroomVisible = true, OriginalScalpUseCards = false;
    FIntPoint CapturedSize = FIntPoint::ZeroValue;
    TArray<FColor> CapturedPixels;
};

FPreview Preview;
}

#include "HumanDuckEmbeddedDisplay.inl"

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_GetStatus(FPreviewStatus* Status)
{
    return Status && Status->Size == sizeof(FPreviewStatus) && IsInGameThread() ? Preview.Status(*Status) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_GetGroomStatus(FPreviewGroomStatus* Status)
{
    return Status && Status->Size == sizeof(FPreviewGroomStatus) && IsInGameThread() ? Preview.GroomStatus(*Status) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetGroomVisibility(int32 Visible)
{
    return IsInGameThread() ? Preview.SetGroomVisibility(Visible) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_GetGroomComponentCount()
{
    return IsInGameThread() ? Preview.GroomComponentCount() : -1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_GetGroomComponentStatus(int32 Index, FPreviewGroomComponentStatus* Status)
{
    return Status && Status->Size == sizeof(FPreviewGroomComponentStatus) && IsInGameThread() ?
        Preview.GroomComponentStatus(Index, *Status) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetGroomComponentVisibility(int32 Index, int32 Visible)
{
    return IsInGameThread() ? Preview.SetGroomComponentVisibility(Index, Visible) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetGroomPreviewLOD(int32 Lod, int32 UseCards)
{
    return IsInGameThread() ? Preview.SetGroomPreviewLod(Lod, UseCards) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_GetScalpGroomVariant()
{
    return IsInGameThread() ? Preview.GetScalpGroomVariant() : -2;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetScalpGroomVariant(int32 Variant)
{
    return IsInGameThread() ? Preview.SetScalpGroomVariant(Variant) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetScalpGroomStyle(const TCHAR* Json, int32 CharCount)
{
    return IsInGameThread() ? Preview.SetScalpGroomStyle(Json, CharCount) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_GetEyelashGroomVariant()
{
    return IsInGameThread() ? Preview.GetEyelashGroomVariant() : -2;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetEyelashGroomVariant(int32 Style)
{
    return IsInGameThread() ? Preview.SetEyelashGroomVariant(Style) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetEyelashGroomStyle(const TCHAR* Json, int32 CharCount)
{
    return IsInGameThread() ? Preview.SetEyelashGroomStyle(Json, CharCount) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_GetEyelashGroomStyle(float* Melanin, float* Redness, float* Roughness)
{
    return IsInGameThread() ? Preview.GetEyelashGroomStyle(Melanin, Redness, Roughness) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetCreatorLighting(int32 Preset, float YawDegrees, int32 BackgroundRgb)
{
    return IsInGameThread() ? Preview.SetCreatorLighting(Preset, YawDegrees, BackgroundRgb) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_Orbit(float Yaw, float Pitch, float Zoom)
{
    return IsInGameThread() ? Preview.Orbit(Yaw, Pitch, Zoom) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetCameraMirror(int32 Enabled)
{
    return IsInGameThread() ? Preview.SetCameraMirror(Enabled) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetCamera(float EyeX, float EyeY, float EyeZ,
    float TargetX, float TargetY, float TargetZ, float VerticalFovDegrees, float NearCm, float RigYawDegrees)
{
    return IsInGameThread() ?
        Preview.SetCamera(FVector(EyeX, EyeY, EyeZ), FVector(TargetX, TargetY, TargetZ), VerticalFovDegrees, NearCm, RigYawDegrees) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetCameraProjection(float EyeX, float EyeY, float EyeZ,
    float TargetX, float TargetY, float TargetZ, float UpX, float UpY, float UpZ, float VerticalFovDegrees,
    float NearCm, float RigYawDegrees, float OrthographicHeightCm, float OrthographicFarCm)
{
    const FVector Up(UpX, UpY, UpZ);
    return IsInGameThread() ? Preview.SetCamera(FVector(EyeX, EyeY, EyeZ), FVector(TargetX, TargetY, TargetZ),
        VerticalFovDegrees, NearCm, RigYawDegrees, &Up, OrthographicHeightCm, OrthographicFarCm) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_RequestCapture(int32 DelayFrames)
{
    return IsInGameThread() ? Preview.RequestCapture(DelayFrames) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_Capture(const TCHAR* Path)
{
    return IsInGameThread() && Preview.SaveFrame(Path) ? 0 : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_ApplyPose(const TCHAR* Json, int32 CharCount)
{
    return IsInGameThread() ? Preview.ApplyPose(Json, CharCount) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_ApplyShape(const TCHAR* Path, int64 Revision)
{
    AActor* Actor = IsInGameThread() ? Preview.PreviewCharacter() : nullptr;
    if (!Actor)
        return 1;
    const FString Error = HumanDuckEmbeddedApplyShape(*Actor, Path, Revision);
    if (!Error.IsEmpty())
        UE_LOG(LogHumanDuckEmbedded, Warning, TEXT("%s"), *Error);
    return Error.IsEmpty() ? 0 : 2;
}

extern "C" __declspec(dllexport) int64 HumanDuckEmbedded_GetShapeRevision()
{
    return IsInGameThread() ? HumanDuckEmbeddedShapeRevision() : -1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_ApplyShapeBytes(const uint8* Bytes, int32 ByteCount, int64 Revision)
{
    AActor* Actor = IsInGameThread() ? Preview.PreviewCharacter() : nullptr;
    if (!Actor || !Bytes || ByteCount <= 0)
        return 1;
    const FString Error = HumanDuckEmbeddedApplyShapeBytes(*Actor, MakeArrayView(Bytes, ByteCount), Revision);
    if (!Error.IsEmpty())
        UE_LOG(LogHumanDuckEmbedded, Warning, TEXT("%s"), *Error);
    return Error.IsEmpty() ? 0 : 2;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetAppearance(const TCHAR* Json, int32 CharCount)
{
    AActor* Actor = IsInGameThread() ? Preview.PreviewCharacter() : nullptr;
    if (!Actor || !Json || CharCount < 2 || CharCount > 65536)
        return 1;
    const FString Error = HumanDuckEmbeddedApplyAppearance(*Actor, FString(CharCount, Json));
    if (!Error.IsEmpty())
        UE_LOG(LogHumanDuckEmbedded, Warning, TEXT("%s"), *Error);
    return Error.IsEmpty() ? 0 : 2;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetTextureWithEncoding(int32 Slot, int32 Mode, int32 Width,
    int32 Height, const uint8* Rgba, int32 ByteCount, int32 CavityVisibility)
{
    AActor* Actor = IsInGameThread() ? Preview.PreviewCharacter() : nullptr;
    if (!Actor || (CavityVisibility != 0 && CavityVisibility != 1))
        return 1;
    const FString Error = HumanDuckEmbeddedApplyTexture(*Actor, Slot, Mode, Width, Height, Rgba, ByteCount,
        CavityVisibility == 1);
    if (!Error.IsEmpty())
        UE_LOG(LogHumanDuckEmbedded, Warning, TEXT("%s"), *Error);
    return Error.IsEmpty() ? 0 : 2;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetTexture(int32 Slot, int32 Mode, int32 Width, int32 Height,
    const uint8* Rgba, int32 ByteCount)
{
    return HumanDuckEmbedded_SetTextureWithEncoding(Slot, Mode, Width, Height, Rgba, ByteCount, 0);
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_GetMaterialScalar(int32 Slot, float* Value)
{
    AActor* Actor = IsInGameThread() ? Preview.PreviewCharacter() : nullptr;
    return Actor ? HumanDuckEmbeddedReadMaterial(*Actor, Slot, Value) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_GetEye(int32 Right, int32* MaskPattern, int32* NormalPattern,
    float* ScleraRed, float* ScleraGreen, float* ScleraBlue)
{
    AActor* Actor = IsInGameThread() ? Preview.PreviewCharacter() : nullptr;
    return Actor && (Right == 0 || Right == 1)
        ? HumanDuckEmbeddedReadEye(*Actor, Right == 1, MaskPattern, NormalPattern, ScleraRed, ScleraGreen, ScleraBlue) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_GetSkinToneGain(int32 Body, float* Red, float* Green, float* Blue)
{
    AActor* Actor = IsInGameThread() ? Preview.PreviewCharacter() : nullptr;
    return Actor && (Body == 0 || Body == 1) ? HumanDuckEmbeddedReadSkinToneGain(*Actor, Body == 1, Red, Green, Blue) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_ReadSkinScalar(int32 Body, const TCHAR* Name, float* Value)
{
    AActor* Actor = IsInGameThread() ? Preview.PreviewCharacter() : nullptr;
    return Actor && (Body == 0 || Body == 1) ? HumanDuckEmbeddedReadSkinScalar(*Actor, Body == 1, Name, Value) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_ReadBodyDetail(int32* Index)
{
    AActor* Actor = IsInGameThread() ? Preview.PreviewCharacter() : nullptr;
    return Actor ? HumanDuckEmbeddedReadBodyDetail(*Actor, Index) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_GetUnboundTextures()
{
    AActor* Actor = IsInGameThread() ? Preview.PreviewCharacter() : nullptr;
    return Actor ? HumanDuckEmbeddedUnboundTextures(*Actor) : -1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_GetUnboundAppearance()
{
    AActor* Actor = IsInGameThread() ? Preview.PreviewCharacter() : nullptr;
    return Actor ? HumanDuckEmbeddedUnboundAppearance(*Actor) : -1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetLocalMesh(int32 Slot, const FPreviewLocalVertex* Vertices,
    int32 VertexCount, const int32* Indices, int32 IndexCount)
{
    AActor* Actor = IsInGameThread() ? Preview.PreviewCharacter() : nullptr;
    return Actor ? HumanDuckEmbeddedSetLocalMesh(*Actor, Slot, Vertices, VertexCount, Indices, IndexCount) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetLocalMeshVisibility(int32 ReplaceMask, int32 VisibleMask)
{
    AActor* Actor = IsInGameThread() ? Preview.PreviewCharacter() : nullptr;
    return Actor ? HumanDuckEmbeddedSetLocalMeshVisibility(*Actor, ReplaceMask, VisibleMask) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetRawMeshVisible(int32 Visible)
{
    AActor* Actor = IsInGameThread() ? Preview.PreviewCharacter() : nullptr;
    return Actor ? HumanDuckEmbeddedSetRawMeshVisible(*Actor, Visible) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetClothingVisibility(int32 Visible)
{
    return IsInGameThread() ? Preview.SetClothingVisibility(Visible) : 1;
}

extern "C" __declspec(dllexport) int32 HumanDuckEmbedded_SetToolOverlay(const FPreviewToolLine* Lines,
    int32 LineCount, const FPreviewToolMarker* Markers, int32 MarkerCount)
{
    return IsInGameThread() ? Preview.SetToolOverlay(Lines, LineCount, Markers, MarkerCount) : 1;
}

class FHumanDuckEmbeddedPreviewModule final : public FDefaultGameModuleImpl
{
public:
    void StartupModule() override
    {
        if (!IsRunningCommandlet())
        {
            EndFrame = FCoreDelegates::OnEndFrame.AddLambda([] { Preview.EndFrame(); });
            Rendered = UGameViewportClient::OnViewportRendered().AddLambda([](FViewport* Viewport) { Preview.ViewportRendered(Viewport); });
        }
    }

    void ShutdownModule() override
    {
        FCoreDelegates::OnEndFrame.Remove(EndFrame);
        UGameViewportClient::OnViewportRendered().Remove(Rendered);
    }

private:
    FDelegateHandle EndFrame;
    FDelegateHandle Rendered;
};

IMPLEMENT_PRIMARY_GAME_MODULE(FHumanDuckEmbeddedPreviewModule, HumanDuckEmbeddedPreview, "HumanDuckEmbeddedPreview");
