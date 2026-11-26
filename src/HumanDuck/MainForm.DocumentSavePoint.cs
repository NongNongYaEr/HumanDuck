using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal sealed partial class MainForm
{
    // Compare committed data at operation boundaries. Pointer and brush updates only
    // check their local draft state, keeping large mesh buffers out of UI refreshes.
    private sealed record DocumentSavePoint(string? HeadFile, string? BodyFile, string Appearance, string Fit, string Assembly);
    private sealed record BufferIdentity(long Id);
    private readonly ConditionalWeakTable<object, BufferIdentity> documentBuffers = new();
    private long nextDocumentBuffer;
    private DocumentSavePoint? savedDocument;
    private sealed record OpenProject(string Path, ProjectFileVersion Version);
    private OpenProject? activeFitProject;
    private sealed record StoredSculpt(string Head, string Body, SculptDraft Draft);
    private StoredSculpt? projectSculpt;
    private bool projectCommittedChanges;
    private SculptDraft? CurrentProjectSculpt => projectSculpt is { } saved &&
        saved.Head == dna?.Source && saved.Body == wholeCharacter?.Body.Source ? saved.Draft : null;
    private bool IncludeProjectBody => ImportedHeadWithBody ||
        activeFitProject is not null && wholeCharacter is { Review: null, Fusion: null };
    private bool NewHeadProject => activeFitProject is null && wholeCharacter is null && fitComparison is not null;
    private bool RescueHeadDna => viewportFailed && activeFitProject is null && fitComparison is null &&
        wholeCharacter is null && dna is not null;
    private bool PendingProjectSculpt => activeFitProject is not null && sculptSession is { } sculpt &&
        sculpt.EditVersion != sculpt.ProjectSavedVersion && (sculpt.HasDraft || CurrentProjectSculpt is not null);

    private bool CanWriteFitProject => markingAnchor is null && fitComparison is not null && dna is not null &&
        wholeCharacter?.Review?.Reference.Split is null && (CanSaveCommittedDocument ||
            CanSaveSculptDraft && IncludeProjectBody || CanNavigateCharacterTools && !HasCharacterDraft());

    private bool CanApplyAndSaveProject => activeFitProject is not null && fitComparison is not null &&
        CanNavigateCharacterTools && characterToolSwitch is null && ActiveCharacterTool is not
        (CharacterTool.Blend or CharacterTool.FreeSculpt) && HasCharacterDraft() && CanApplyCharacterDraft();

    private async Task SaveWorkspaceAsync()
    {
        if (activeFitProject is not { } project)
        {
            if (NewHeadProject) ChooseFitProjectDestination();
            else if (RescueHeadDna) ChooseHeadDnaDestination();
            else await ChooseLibraryNameAsync(asNew: false);
            return;
        }
        if (CanApplyAndSaveProject)
        {
            await FinishCharacterEditorAsync(apply: true);
            if (HasCharacterDraft() || ActiveCharacterTool is not null || activeFitProject != project)
                return;
        }
        if (CanWriteFitProject)
            await SaveFitProjectAsync(project.Path);
    }

    private void ChooseFitProjectDestination()
    {
        if (!CanWriteFitProject) return;
        using var dialog = new SaveFileDialog { Filter = FitProject.Filter, DefaultExt = "hduck", AddExtension = true,
            InitialDirectory = activeFitProject is { } project ? Path.GetDirectoryName(project.Path) : null,
            FileName = activeFitProject is { } opened ? Path.GetFileName(opened.Path) : displayedName ?? "人头拟合" };
        if (dialog.ShowDialog(this) == DialogResult.OK) _ = SaveFitProjectAsync(dialog.FileName);
    }

    private void RefreshProjectTitle(bool compareCommitted = false)
    {
        if (activeFitProject is not { } project) return;
        if (compareCommitted)
            projectCommittedChanges = HasUnsavedDocument;
        bool draftChanged = HasCharacterDraft() || PendingProjectSculpt;
        string title = $"Human鸭 — {Path.GetFileName(project.Path)}{(draftChanged || projectCommittedChanges ? " · 未保存" : "")}";
        if (Text != title) Text = title;
    }

    private SculptDraft? CaptureCurrentSculpt() => sculptSession is { Body: { } body } editor &&
        ReferenceEquals(editor.Head, dna) ? new(SculptDraft.Mesh.Capture(editor.Face.Basis, editor.Face.Tool),
            SculptDraft.Mesh.Capture(body.Basis, body.Tool), editor.Dental, editor.Eyes) : CurrentSavedSculptDraft;
    internal bool AllowDocumentReplacementForVerification { private get; set; }
    private static readonly JsonSerializerOptions SavePointJson = new()
    {
        IncludeFields = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private long BufferId(object? buffer) => buffer is null ? 0 :
        documentBuffers.GetValue(buffer, _ => new(++nextDocumentBuffer)).Id;

    private DocumentSavePoint CaptureDocumentSavePoint()
    {
        var maps = dna?.MaterialMaps is { IsEmpty: false } textures ? textures : null;
        var wardrobe = dna?.WardrobeAppearance;
        var textureSlots = maps is not null ? MaterialOverrides.Slots.Select(slot =>
        {
            var image = maps.Get(slot.Region, slot.Kind);
            return image is null ? null : new { image.FileName, image.Sha256, image.CavityEncoding };
        }).ToArray() : null;
        var clothes = Enum.GetValues<WardrobeSlot>().Select(slot =>
        {
            var choice = wardrobe?[slot];
            return choice is null ? null : new
            {
                Choice = choice with { Local = null }, Name = choice.Local?.Name,
                Vertices = BufferId(choice.Local?.Vertices), Indices = BufferId(choice.Local?.Indices)
            };
        }).ToArray();
        string appearance = JsonSerializer.Serialize(new
        {
            Mouth = dna?.Appearance, Surface = dna?.SurfaceAppearance ?? SurfaceAppearance.Default, Instances = dna?.MaterialInstances,
            Enabled = maps?.Enabled, ExpressionEnabled = maps?.ExpressionEnabled, textureSlots, clothes, Outfit = wardrobe?.UnrealOutfit,
            Removed = wardrobe?.UnrealOutfitRemoved == true, Grooms = wardrobe?.AuthoredGrooms
        }, SavePointJson);
        var fit = fitComparison;
        var tracking = fit?.FaceTracking;
        string fitData = JsonSerializer.Serialize(new
        {
            Baseline = baselineDna?.Source, Source = fit?.SourceFile, Name = fit?.SourceName, Stats = fit?.Stats, Regions = fit?.Regions, Occlusion = fit?.NoseOcclusion,
            Anchors = fitAnchors.OrderBy(pair => pair.Key).Select(pair => new ProjectAnchor(pair.Key, pair.Value)),
            BaselineResidual = BufferId(baselineDna?.GlobalFitResidual?.Samples),
            Residual = BufferId(dna?.GlobalFitResidual?.Samples), Value = dna?.GlobalFitResidual?.Value,
            Recipe = BufferId(dna?.GlobalFitSculptRecipe),
            Picture = BufferId(tracking?.Picture), Frame = tracking?.Frame, Curves = tracking?.Curves,
            Edits = tracking?.Edits ?? tracking?.CreateDraft().Capture(),
            Style = tracking?.Style, Applied = tracking?.AppliedEdits, Solved = tracking?.AutomaticHeadSolved, Creator = tracking?.CreatorCustomHead
        }, SavePointJson);
        string assembly = JsonSerializer.Serialize(new { Fusion = wholeCharacter?.Fusion, Review = wholeCharacter?.Review?.Reference }, SavePointJson);
        return new(dna?.Source, wholeCharacter?.Body.Source, appearance, fitData, assembly);
    }

    private bool HasUnsavedDocument => savedDocument is { } saved ? saved != CaptureDocumentSavePoint() : dna is not null;

    private void RememberDocument() => savedDocument = CaptureDocumentSavePoint();

    private bool CanReplaceDocument()
    {
        if (AllowDocumentReplacementForVerification || !HasUnsavedDocument)
            return true;
        using var notice = new StudioNoticeDialog("当前人物有未保存的修改",
            "继续打开会替换当前人物。选择「继续编辑」可先保存人物或拟合工程。",
            accept: "放弃修改并继续", preferCancel: true);
        if (notice.ShowDialog(this) == DialogResult.OK)
            return true;
        status.Text = "已返回当前人物";
        return false;
    }
}

