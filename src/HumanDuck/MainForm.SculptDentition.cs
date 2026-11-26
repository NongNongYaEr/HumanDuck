namespace HumanDuck;

internal sealed partial class MainForm
{
    private void WireSculptDentition()
    {
        sculptPanel.DentalDragStarted += () =>
        {
            if (EditableSculptDentition() is { } editor)
                editor.DentalDrag = new(editor.Dental, editor.DraftSaved);
        };
        sculptPanel.DentalValueChanged += (upper, mm) =>
        {
            if (EditableSculptDentition() is not { } editor)
                return;
            var before = editor.Dental;
            float metres = (float)(mm / 1000);
            var next = upper ? before with { Upper = metres } : before with { Lower = metres };
            if (!next.IsValid || next == before)
                return;
            editor.Dental = next;
            if (editor.DentalDrag is null)
                RecordSculptAction(editor, new SculptAction(null, editor.Placements with { Dental = before }, editor.Placements));
            else
                editor.DraftSaved = false;
            editor.StrokeHadNoEffect = editor.StrokeWasLimited = false;
            RefreshDentalPlacement(editor);
        };
        sculptPanel.DentalDragFinished += commit =>
        {
            if (sculptSession is not { DentalDrag: { } gesture } editor)
                return;
            editor.DentalDrag = null;
            if (commit && gesture.Before != editor.Dental)
            {
                RecordSculptAction(editor, new SculptAction(null, editor.Placements with { Dental = gesture.Before }, editor.Placements));
                UpdateCharacterWorkspace();
                return;
            }
            editor.DraftSaved = gesture.WasSaved;
            editor.Dental = gesture.Before;
            RefreshDentalPlacement(editor);
        };
    }

    private SculptSession? EditableSculptDentition() =>
        !busy && !closing && !characterWorkspaceSwitching && !SculptStrokeActive && sculptPanel.Area != SculptArea.Body &&
        sculptSession is { Dentition: not null, Compare: false, StrokeFinishing: false } editor ? editor : null;

    private void RefreshDentalPlacement(SculptSession editor)
    {
        sculptPanel.DisplayDentalPlacement(editor.Dental);
        RequestSculptPreview(editor);
        UpdateCharacterWorkspace();
    }
}
