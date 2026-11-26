#pragma once

#include "Dataflow/DataflowNode.h"
#include "HumanDuckOutfitUvAlignment.generated.h"

class UDataflow;
class UDataflowMesh;

struct FHumanDuckOutfitUvAlignmentResult
{
    FString Error;
    int32 Charts = 0;
    int32 Elements = 0;
};

USTRUCT()
struct FHumanDuckOutfitUvAlignment : public FDataflowNode
{
    GENERATED_BODY()
    DATAFLOW_NODE_DEFINE_INTERNAL(FHumanDuckOutfitUvAlignment, "Outfit UV alignment", "MeshResizing", "")

public:
    FHumanDuckOutfitUvAlignment(const UE::Dataflow::FNodeParameters& Parameters, TSharedRef<FHumanDuckOutfitUvAlignmentResult> Result);

private:
    UPROPERTY(meta = (DataflowInput, DataflowOutput))
    TObjectPtr<UDataflowMesh> ResizingMesh;

    UPROPERTY(meta = (DataflowInput))
    TObjectPtr<UDataflowMesh> BaseMesh;

    UPROPERTY(meta = (DataflowInput))
    int32 UVChannelIndex = 0;

    UPROPERTY(meta = (DataflowInput))
    int32 BaseUVChannelIndex = -1;

    TSharedPtr<FHumanDuckOutfitUvAlignmentResult> Result;
    void Evaluate(UE::Dataflow::FContext& Context, const FDataflowOutput* Output) const override;
};

UDataflow* CreateHumanDuckOutfitUvGraph(UDataflow& Original, TSharedRef<FHumanDuckOutfitUvAlignmentResult> Result);
