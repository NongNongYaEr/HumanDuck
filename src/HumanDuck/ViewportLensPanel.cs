namespace HumanDuck;

internal sealed class ViewportLensPanel : TableLayoutPanel
{
    private const decimal NearMinimum = .00001m, FarLimit = 1000m, PlaneGap = .0001m;
    private readonly NumericUpDown focal = Field("viewportFocalLength", 1.09m, 285.05m);
    private readonly NumericUpDown fov = Field("viewportHorizontalFov", 5, 170);
    private readonly NumericUpDown near = Field("viewportNearClip", NearMinimum, FarLimit - 2 * PlaneGap, 5, .01m);
    private readonly NumericUpDown far = Field("viewportFarClip", NearMinimum + PlaneGap, FarLimit, 5, .1m, unlimited: true);
    private readonly CheckBox adaptive = new StudioCheckBox() { Name = "viewportAdaptiveClip", Text = "自适应裁剪", AutoSize = true,
        ForeColor = StudioStyle.Text, Margin = new Padding(2, 4, 2, 1) };
    private readonly Label mode = StudioStyle.Label("", StudioStyle.Muted);
    private bool setting;

    internal event Action<CameraLens>? LensChanged;
    internal event Action<CameraClipping>? ClippingChanged;

    internal ViewportLensPanel()
    {
        Name = "viewportLensPanel";
        BackColor = StudioStyle.Surface;
        ColumnCount = 2;
        Padding = new Padding(8, 4, 8, 5);
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        Add("焦距（mm）", focal, 0);
        Add("水平视场（°）", fov, 1);
        mode.Margin = new Padding(2, 3, 2, 0);
        Controls.Add(mode, 0, 2);
        SetColumnSpan(mode, 2);
        Add("近裁剪（m）", near, 3);
        Add("远裁剪（m）", far, 4);
        far.AccessibleDescription = "输入 0 设为无限远。";
        Controls.Add(adaptive, 0, 5);
        SetColumnSpan(adaptive, 2);
        adaptive.CheckedChanged += (_, _) => UpdateClipping(adaptive.Checked);
        near.ValueChanged += (_, _) => UpdateClipping(false);
        far.ValueChanged += (_, _) => UpdateClipping(false);
        focal.ValueChanged += (_, _) =>
        {
            if (!setting)
                LensChanged?.Invoke(CameraLens.FromFocalLength((float)focal.Value));
        };
        fov.ValueChanged += (_, _) =>
        {
            if (!setting)
                LensChanged?.Invoke(CameraLens.FromHorizontalFov((float)fov.Value));
        };

        void Add(string title, NumericUpDown control, int row)
        {
            var label = StudioStyle.Label(title, StudioStyle.Text);
            label.Anchor = AnchorStyles.Left;
            control.AccessibleName = title;
            Controls.Add(label, 0, row);
            Controls.Add(control, 1, row);
        }
    }

    internal void ShowLens(CameraLens lens, Size size, (float Near, float Far) clip)
    {
        setting = true;
        try
        {
            focal.Value = Math.Clamp(Math.Round((decimal)lens.FocalLengthMm(size), 2), focal.Minimum, focal.Maximum);
            fov.Value = Math.Clamp(Math.Round((decimal)lens.HorizontalFovDegrees(size), 2), fov.Minimum, fov.Maximum);
            mode.Text = lens.IsAutomatic ? "自适应取景" : "Super 35 · 24.89 mm";
            adaptive.Checked = lens.Clipping.IsAutomatic;
            near.Maximum = FarLimit - 2 * PlaneGap;
            far.Minimum = NearMinimum + PlaneGap;
            near.Value = Math.Clamp(Math.Round((decimal)clip.Near, 5), near.Minimum, near.Maximum);
            far.Value = float.IsPositiveInfinity(clip.Far) ? FarLimit :
                Math.Clamp(Math.Round((decimal)clip.Far, 5), near.Value + PlaneGap, FarLimit - PlaneGap);
            UpdateClipRange();
        }
        finally { setting = false; }
    }

    private void UpdateClipping(bool useAdaptive)
    {
        if (setting)
            return;
        setting = true;
        try { UpdateClipRange(); }
        finally { setting = false; }
        ClippingChanged?.Invoke(useAdaptive ? default : CameraClipping.Manual((float)near.Value,
            far.Value == FarLimit ? 0 : (float)far.Value));
    }

    private void UpdateClipRange()
    {
        near.Maximum = Math.Min(FarLimit - 2 * PlaneGap, far.Value - PlaneGap);
        far.Minimum = near.Value + PlaneGap;
    }

    private static NumericUpDown Field(string name, decimal min, decimal max, int decimals = 2, decimal step = .5m,
        bool unlimited = false)
    {
        NumericUpDown field = unlimited ? new FarClipField() : new();
        field.Name = name;
        field.Minimum = min;
        field.Maximum = max;
        field.DecimalPlaces = decimals;
        field.Increment = step;
        field.Dock = DockStyle.Fill;
        field.TextAlign = HorizontalAlignment.Right;
        StudioStyle.Input(field);
        return field;
    }

    private sealed class FarClipField : NumericUpDown
    {
        private const string Infinite = "无限远";

        protected override void UpdateEditText()
        {
            base.UpdateEditText();
            if (!UserEdit && Value == Maximum && Text != Infinite)
            {
                ChangingText = true;
                Text = Infinite;
            }
        }

        protected override void ValidateEditText()
        {
            if (UserEdit && (Text == Infinite || (decimal.TryParse(Text, out decimal distance) && distance == 0)))
            {
                UserEdit = false;
                Value = Maximum;
                UpdateEditText();
            }
            else
                base.ValidateEditText();
        }
    }
}
