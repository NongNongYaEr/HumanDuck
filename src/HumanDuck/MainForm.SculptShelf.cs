namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly SculptToolShelf sculptToolShelf = new();
    private SculptShelfKeys sculptShelfKeys;
    private bool sculptShelfCollapsed;

    private void WireSculptToolShelf()
    {
        viewportLayout.MountSculptTools(sculptToolShelf);
        sculptPanel.ShelfChanged += UpdateSculptToolShelf;
        sculptPanel.BrushCursorChanged += UpdateSculptToolShelf;
        sculptToolShelf.Invoked += command =>
        {
            SetSculptShelfKeys(SculptShelfKeys.None);
            if (sculptAdjustment is null && !SculptMaskSelectionActive)
                RunSculptCommand(command);
        };
    }

    private bool CloseSculptShelfEditor()
    {
        if (!sculptToolShelf.CloseEditor())
            return false;
        UpdateSculptToolShelf();
        CharacterToolInputSurface.Focus();
        return true;
    }

    private void UpdateSculptShelfVisibility()
    {
        bool visible = sculptSession is not null && !sculptShelfCollapsed;
        if (!visible)
        {
            sculptToolShelf.CloseEditor();
            sculptShelfKeys = SculptShelfKeys.None;
        }
        sculptPanel.SetTextBrushToolsVisible(!visible);
        viewportLayout.ShowSculptTools(visible);
        UpdateSculptToolShelf();
    }

    private void UpdateSculptToolShelf()
    {
        if (sculptSession is null || sculptShelfCollapsed)
            return;
        bool enabled = sculptPanel.ShelfToolsEnabled && !busy && !uploading && !SculptStrokeActive && !closing;
        if (!enabled)
            sculptShelfKeys = SculptShelfKeys.None;
        if (sculptToolShelf.Editing is { } editing && !sculptPanel.ShelfParameterEnabled(editing))
            sculptToolShelf.CloseEditor();
        sculptToolShelf.Enabled = enabled;
        sculptToolShelf.SetCurrentBrush(sculptPanel.ShelfBrush);
        sculptToolShelf.SetKeyHints(SculptShortcut(SculptCommand.BrushShelf), SculptShortcut(SculptCommand.BrushSettings), sculptShelfKeys);
        foreach (var entry in SculptShelfCatalog.Brushes)
            sculptToolShelf.SetTool(entry.Command, sculptPanel.CanSelectShelfBrush(entry.Type), sculptPanel.ShelfBrush == entry.Type,
                SculptShortcut(entry.Command), letter: sculptShelfKeys == SculptShelfKeys.Brushes ? entry.Letter : Keys.None);
        foreach (var entry in SculptShelfCatalog.Parameters)
        {
            bool selected = sculptPanel.ShelfParameterControl(entry.Command) is CheckBox { Checked: true } ||
                sculptToolShelf.Editing == entry.Command;
            bool parameterEnabled = sculptPanel.ShelfParameterEnabled(entry.Command);
            string shortcut = SculptShortcut(entry.Command);
            string adjustment = entry.Command switch
            {
                SculptCommand.RadiusValue => SculptShortcut(SculptCommand.Radius),
                SculptCommand.StrengthValue => SculptShortcut(SculptCommand.Strength),
                _ => ""
            };
            if (adjustment.Length > 0)
                shortcut = $"{shortcut} · {adjustment} 视口调节".TrimStart(' ', '·');
            sculptToolShelf.SetTool(entry.Command, parameterEnabled, selected, shortcut,
                sculptPanel.ShelfParameterValue(entry.Command),
                sculptShelfKeys == SculptShelfKeys.Parameters && parameterEnabled ? entry.Letter : Keys.None);
        }
    }

    private string SculptShortcut(SculptCommand command)
    {
        string shortcut = SculptKeymap.Label(sculptKeymap.Key(sculptKeymap.Definition(command)));
        return shortcut.Length == 0 ? SculptShelfCatalog.Sequence(sculptKeymap, command) : shortcut;
    }

    private void BeginSculptShelfKeys(SculptShelfKeys mode)
    {
        if (!sculptPanel.ShelfToolsEnabled)
            return;
        sculptShelfCollapsed = false;
        if (sculptToolShelf.Editing is not null)
            CharacterToolInputSurface.Focus();
        sculptShelfKeys = mode;
        UpdateSculptShelfVisibility();
    }

    private void SetSculptShelfKeys(SculptShelfKeys mode)
    {
        if (sculptShelfKeys == mode)
            return;
        sculptShelfKeys = mode;
        UpdateSculptToolShelf();
    }

    private bool TryHandleSculptShelfKey(Keys key)
    {
        if (sculptShelfKeys == SculptShelfKeys.None || (key & Keys.KeyCode) is Keys.ShiftKey or Keys.ControlKey or Keys.Menu)
            return false;
        var leader = sculptShelfKeys == SculptShelfKeys.Brushes ? SculptCommand.BrushShelf : SculptCommand.BrushSettings;
        if (key == sculptKeymap.Key(sculptKeymap.Definition(leader)))
        {
            SetSculptShelfKeys(SculptShelfKeys.None);
            return true;
        }
        SculptCommand? command = sculptShelfKeys == SculptShelfKeys.Brushes
            ? SculptShelfCatalog.Brushes.Where(entry => entry.Letter == key).Select(entry => (SculptCommand?)entry.Command).FirstOrDefault()
            : SculptShelfCatalog.Parameters.Where(entry => entry.Letter == key).Select(entry => (SculptCommand?)entry.Command).FirstOrDefault();
        SetSculptShelfKeys(SculptShelfKeys.None);
        if (!CanRunSculptCommand || !HasSculptViewportFocus || command is null)
            return false;
        RunSculptCommand(command.Value);
        return true;
    }

    private void RunSculptShelfParameter(SculptCommand command)
    {
        if (!sculptPanel.ShelfParameterEnabled(command))
            return;
        if (sculptPanel.ShelfParameterControl(command) is CheckBox toggle)
        {
            toggle.Checked = !toggle.Checked;
            CharacterToolInputSurface.Focus();
        }
        else if (sculptPanel.ShelfParameterControl(command) is { } field)
        {
            if (sculptToolShelf.Editing == command)
                CloseSculptShelfEditor();
            else
            {
                if (sculptShelfCollapsed)
                {
                    sculptShelfCollapsed = false;
                    UpdateSculptShelfVisibility();
                }
                string label = SculptShelfCatalog.Parameters.First(entry => entry.Command == command).Label;
                sculptToolShelf.OpenEditor(command, field, label);
            }
        }
        else
        {
            sculptPanel.RunShelfPresetCommand(command);
            CharacterToolInputSurface.Focus();
        }
        UpdateSculptToolShelf();
    }

    private void ShowSculptLipBrushMenu()
    {
        var menu = CreateSculptPopup();
        AddLip("上唇翻卷", SculptMouthRegion.UpperLip);
        AddLip("下唇翻卷", SculptMouthRegion.LowerLip);
        ShowSculptPopup(menu, sculptToolShelf.Visible ? sculptToolShelf.RevealBrush(SculptCommand.LipRoll) : null);

        void AddLip(string label, SculptMouthRegion lip)
        {
            var item = new ToolStripMenuItem(label);
            item.Click += (_, _) => SelectSculptLibraryBrush(SculptBrush.Roll, lip);
            menu.Items.Add(item);
        }
    }
}
