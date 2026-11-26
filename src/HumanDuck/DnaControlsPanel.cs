namespace HumanDuck;

internal sealed class DnaControlsPanel : UserControl
{
    private const int Steps = 1000;
    private sealed record Choice(int Index, string Name)
    {
        public override string ToString() => Name;
    }

    private readonly Label summary = new() { AutoSize = true, Text = "导入 DNA 后显示面部控制器" };
    private readonly TextBox search = new() { Name = "dnaSearch",
        PlaceholderText = "搜索控制器，如 eye、jaw、brow", Dock = DockStyle.Fill };
    private readonly ListBox list = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    private readonly Label value = new() { AutoSize = true };
    private readonly StudioTrackBar slider = new() { Name = "dnaSlider", Minimum = 0, Maximum = Steps, TickStyle = TickStyle.None,
        Dock = DockStyle.Fill, AutoSize = false, Height = 36, SmallChange = 5, LargeChange = 50 };
    private readonly Button reset = StudioStyle.Button("重置全部控制器");
    private DnaControl[] controls = [];
    private float[] values = [];
    private bool syncing;

    internal event Action? PoseChanged;
    internal IReadOnlyList<DnaControl> Channels => controls;

    internal bool FocusSearch() => StudioSearchField.FocusQuery(search);

    internal DnaControlsPanel()
    {
        Dock = DockStyle.Fill;
        BackColor = StudioStyle.Surface;
        ForeColor = StudioStyle.Text;
        var searchField = new StudioSearchField(search) { Margin = new Padding(0, 8, 0, 10) };
        StudioStyle.Input(list);
        summary.ForeColor = StudioStyle.Muted;
        value.ForeColor = StudioStyle.Accent;
        slider.BackColor = StudioStyle.Surface;
        var rows = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6,
            Padding = new Padding(12) };
        rows.RowStyles.Add(new(SizeType.AutoSize));
        rows.RowStyles.Add(new(SizeType.AutoSize));
        rows.RowStyles.Add(new(SizeType.Percent, 100));
        rows.RowStyles.Add(new(SizeType.AutoSize));
        rows.RowStyles.Add(new(SizeType.Absolute, 38));
        rows.RowStyles.Add(new(SizeType.AutoSize));
        rows.Controls.Add(summary, 0, 0);
        rows.Controls.Add(searchField, 0, 1);
        rows.Controls.Add(list, 0, 2);
        rows.Controls.Add(value, 0, 3);
        rows.Controls.Add(slider, 0, 4);
        rows.Controls.Add(reset, 0, 5);
        Controls.Add(rows);
        search.TextChanged += (_, _) => Filter();
        list.SelectedIndexChanged += (_, _) => Sync();
        slider.ValueChanged += (_, _) =>
        {
            if (syncing || list.SelectedItem is not Choice choice)
                return;
            var control = controls[choice.Index];
            float next = control.Minimum + slider.Value / (float)Steps * (control.Maximum - control.Minimum);
            if (Math.Abs(next) < (control.Maximum - control.Minimum) / Steps * 0.51f)
                next = 0;
            ApplyPose([(choice.Index, next)]);
        };
        reset.Click += (_, _) => ResetPose();
        Enabled = false;
    }

    internal float[] Snapshot() => (float[])values.Clone();
    internal float ValueAt(int index) => values[index];

    internal void ApplyPose(ReadOnlySpan<(int Index, float Value)> changes)
    {
        bool changed = false;
        foreach (var (index, value) in changes)
        {
            if ((uint)index >= (uint)values.Length || !float.IsFinite(value))
                continue;
            var range = controls[index];
            float next = Math.Clamp(value, range.Minimum, range.Maximum);
            if (values[index] != next)
            {
                values[index] = next;
                changed = true;
            }
        }
        if (!changed)
            return;
        Sync();
        PoseChanged?.Invoke();
    }

    internal void ResetPose()
    {
        if (values.All(value => value == 0))
            return;
        Array.Clear(values);
        Sync();
        PoseChanged?.Invoke();
    }

    internal void SetDocument(DnaDocument? document, float[]? pose = null)
    {
        controls = document?.Metadata.Controls ?? [];
        values = pose ?? document?.NeutralControls() ?? [];
        summary.Text = document is null ? "导入 DNA 后显示面部控制器" :
            $"{document.Metadata.Name}  ·  {controls.Length} 个控制通道";
        search.Clear();
        Filter();
    }

    private void Filter()
    {
        int previous = (list.SelectedItem as Choice)?.Index ?? -1;
        string query = search.Text.Trim();
        list.BeginUpdate();
        try
        {
            list.Items.Clear();
            list.Items.AddRange(controls.Select((control, index) => new Choice(index, control.Name))
                .Where(choice => choice.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray());
            int selection = list.Items.Cast<Choice>().ToList().FindIndex(choice => choice.Index == previous);
            if (list.Items.Count > 0)
                list.SelectedIndex = Math.Max(0, selection);
        }
        finally
        {
            list.EndUpdate();
            Sync();
        }
    }

    private void Sync()
    {
        syncing = true;
        try
        {
            if (list.SelectedItem is not Choice choice)
            {
                value.Text = "";
                slider.Enabled = false;
                return;
            }
            var control = controls[choice.Index];
            float range = control.Maximum - control.Minimum;
            slider.Enabled = range > 0;
            slider.Value = range > 0
                ? Math.Clamp((int)MathF.Round((values[choice.Index] - control.Minimum) / range * Steps), 0, Steps)
                : 0;
            ShowValue(choice.Index);
        }
        finally
        {
            syncing = false;
        }
    }

    private void ShowValue(int index)
    {
        var control = controls[index];
        value.Text = $"{values[index]:0.000}   [{control.Minimum:0.###}, {control.Maximum:0.###}]";
    }
}
