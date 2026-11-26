namespace HumanDuck;

internal sealed class BodyPosePanel : UserControl
{
    private readonly TrackBar[] axes = new TrackBar[7];
    private readonly Label[] degrees = new Label[7];
    private bool updating;

    internal event Action? PoseChanged;

    internal BodyPosePanel()
    {
        Dock = DockStyle.Fill;
        BackColor = StudioStyle.Surface;
        ForeColor = StudioStyle.Text;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, AutoScroll = true, Padding = new(12) };
        layout.ColumnStyles.Add(new(SizeType.Absolute, 95));
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new(SizeType.Absolute, 42));
        var tools = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        AddPreset("抬臂", new(55, 35, 0, 0, 0, 0, 0));
        AddPreset("屈肘", new(0, 0, 75, 65, 0, 0, 0));
        AddPreset("屈膝", new(0, 0, 0, 0, 65, 40, 0));
        AddPreset("转头", new(0, 0, 0, 0, 0, 0, 40));
        AddPreset("复位", default);
        var title = StudioStyle.Heading("身体动作", 12);
        title.Margin = new Padding(0, 0, 0, 9);
        layout.Controls.Add(title, 0, 0);
        layout.SetColumnSpan(title, 3);
        layout.Controls.Add(tools, 0, 1);
        layout.SetColumnSpan(tools, 3);
        string[] names = ["左臂抬起", "右臂抬起", "左肘屈曲", "右肘屈曲", "左膝屈曲", "右膝屈曲", "头颈转向"];
        for (int i = 0; i < names.Length; i++)
        {
            int index = i;
            var name = new Label { Text = names[i], Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
            axes[i] = new StudioTrackBar { Minimum = BodyPose.Minimum(i), Maximum = BodyPose.Maximums[i], Dock = DockStyle.Fill,
                TickStyle = TickStyle.None, AutoSize = false, Height = 33, AccessibleName = names[i], BackColor = StudioStyle.Surface };
            degrees[i] = new Label { Text = "0°", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight,
                ForeColor = StudioStyle.Accent };
            layout.Controls.Add(name, 0, i + 2);
            layout.Controls.Add(axes[i], 1, i + 2);
            layout.Controls.Add(degrees[i], 2, i + 2);
            axes[i].ValueChanged += (_, _) =>
            {
                degrees[index].Text = $"{axes[index].Value}°";
                if (!updating)
                    PoseChanged?.Invoke();
            };
        }
        Controls.Add(layout);

        void AddPreset(string title, BodyPose pose)
        {
            var button = StudioStyle.Button(title);
            button.Click += (_, _) => SetPose(pose);
            tools.Controls.Add(button);
        }
    }

    internal BodyPose Pose => new(axes[0].Value, axes[1].Value, axes[2].Value, axes[3].Value,
        axes[4].Value, axes[5].Value, axes[6].Value);

    internal void SetPose(BodyPose pose, bool notify = true)
    {
        var before = Pose;
        updating = true;
        try
        {
            Span<float> angles = stackalloc float[7];
            pose.CopyAngles(angles);
            for (int i = 0; i < angles.Length; i++)
                axes[i].Value = Math.Clamp((int)MathF.Round(angles[i]), axes[i].Minimum, axes[i].Maximum);
        }
        finally { updating = false; }
        if (notify && Pose != before)
            PoseChanged?.Invoke();
    }
}
