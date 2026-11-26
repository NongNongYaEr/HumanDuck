namespace HumanDuck;

internal enum UnrealAssemblyProfile { Full = 0, Realtime = 2, Distance = 4 }

internal sealed class UnrealAssemblyPanel : UserControl
{
    private readonly TextBox project = new() { Name = "characterAssemblyProject" };
    private readonly TextBox editor = new() { Name = "characterAssemblyEditor" };
    private readonly StudioFileField projectRow, editorRow;
    private readonly Button remember = StudioStyle.Button("记住目标");
    private readonly Button send = StudioStyle.Button("发送到 UE", primary: true);
    private readonly Label readiness = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Label outcome = StudioStyle.Label("", StudioStyle.Text);
    private readonly CheckBox nativeFacialGrooms = FacialGroomOption("characterAssemblyNativeFacialGrooms");
    private readonly ComboBox profile = new() { Name = "characterAssemblyProfile", AccessibleName = "装配细节",
        DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 4) };
    private readonly Label profileDetail = Note("");
    private bool interactive, hasCharacter, targetLoaded;
    private UnrealTarget? selectedTarget;

    internal event Action<UnrealTarget>? RememberRequested;
    internal event Action<UnrealTarget, UnrealAssemblyProfile>? SendRequested;
    internal event Action<bool>? NativeFacialGroomsChanged;

    internal UnrealAssemblyPanel()
    {
        Name = "characterAssemblyPage";
        BackColor = StudioStyle.Surface;
        ForeColor = StudioStyle.Text;
        var content = Rows(DockStyle.Top);
        var title = StudioStyle.Heading("本机 UE 项目", 11);
        title.Margin = new Padding(0, 5, 0, 8);
        content.Controls.Add(title);
        projectRow = new StudioFileField("目标项目", project, ".uproject");
        editorRow = new StudioFileField("本机命令行编辑器", editor, ".exe", "UnrealEditor-Cmd.exe");
        content.Controls.Add(projectRow);
        content.Controls.Add(editorRow);
        remember.Name = "characterAssemblyUnrealTarget";
        content.Controls.Add(remember);
        content.Controls.Add(StudioStyle.Label("装配细节", StudioStyle.Muted));
        StudioStyle.Input(profile);
        content.Controls.Add(profile);
        content.Controls.Add(profileDetail);
        profile.SelectedIndexChanged += (_, _) =>
            profileDetail.Text = Profile switch
            {
                UnrealAssemblyProfile.Realtime => "最细使用面部 LOD 2、身体 LOD 1，随距离继续切换。",
                UnrealAssemblyProfile.Distance => "最细使用面部 LOD 4、身体 LOD 2，随距离继续切换。",
                _ => "允许使用最高细节，随距离自动切换。"
            };
        SetProfileChoices(0);
        content.Controls.Add(nativeFacialGrooms);
        content.Controls.Add(Note("发送前请关闭目标项目。完成后在 Content/HumanDuck 打开角色蓝图。"));
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        scroll.Controls.Add(content);

        var footer = Rows(DockStyle.Bottom);
        footer.BackColor = StudioStyle.Raised;
        send.Name = "characterAssemblySendUnreal";
        send.AutoSize = false;
        send.Dock = DockStyle.Top;
        send.Height = LogicalToDeviceUnits(36);
        send.Margin = new Padding(0, 5, 0, 4);
        readiness.Name = "characterAssemblyReadiness";
        outcome.Name = "characterAssemblyOutcome";
        readiness.MaximumSize = outcome.MaximumSize = new Size(320, 0);
        outcome.Visible = false;
        footer.Controls.Add(readiness);
        footer.Controls.Add(send);
        footer.Controls.Add(outcome);
        Controls.Add(scroll);
        Controls.Add(footer);

        project.TextChanged += (_, _) => TargetChanged();
        editor.TextChanged += (_, _) => TargetChanged();
        nativeFacialGrooms.CheckedChanged += (_, _) => NativeFacialGroomsChanged?.Invoke(nativeFacialGrooms.Checked);
        remember.Click += (_, _) =>
        {
            TargetChanged();
            if (selectedTarget is { } target)
                RememberRequested?.Invoke(target);
        };
        send.Click += (_, _) =>
        {
            TargetChanged();
            if (hasCharacter && selectedTarget is { } target)
                SendRequested?.Invoke(target, Profile);
        };
        UpdateAvailability();
    }

    internal void LoadTarget(UnrealTarget? target)
    {
        if (targetLoaded)
            return;
        targetLoaded = true;
        if (target is not null)
            SetTarget(target);
    }

    internal void SetTarget(UnrealTarget target)
    {
        project.Text = target.Project;
        editor.Text = target.Editor;
    }

    internal UnrealAssemblyProfile Profile => (profile.SelectedItem as ProfileItem)?.Value ?? UnrealAssemblyProfile.Full;

    internal void SetInteractive(bool enabled, bool canSend, bool canUseGrooms, bool useGrooms, int maximumMinimumLod)
    {
        interactive = enabled;
        hasCharacter = canSend;
        projectRow.Enabled = editorRow.Enabled = enabled;
        nativeFacialGrooms.Visible = canUseGrooms;
        nativeFacialGrooms.Enabled = enabled && canUseGrooms;
        nativeFacialGrooms.Checked = useGrooms;
        SetProfileChoices(maximumMinimumLod);
        profile.Enabled = enabled && canSend && profile.Items.Count > 1;
        UpdateAvailability();
    }

    private sealed record ProfileItem(UnrealAssemblyProfile Value, string Label)
    {
        public override string ToString() => Label;
    }

    private void SetProfileChoices(int maximumMinimumLod)
    {
        int count = maximumMinimumLod >= 4 ? 3 : maximumMinimumLod >= 2 ? 2 : 1;
        if (profile.Items.Count == count)
            return;
        int previous = Math.Max(0, profile.SelectedIndex);
        profile.Items.Clear();
        profile.Items.Add(new ProfileItem(UnrealAssemblyProfile.Full, "完整细节"));
        if (count >= 2)
            profile.Items.Add(new ProfileItem(UnrealAssemblyProfile.Realtime, "实时预览"));
        if (count == 3)
            profile.Items.Add(new ProfileItem(UnrealAssemblyProfile.Distance, "远景角色"));
        profile.SelectedIndex = previous < count ? previous : 0;
    }

    internal static CheckBox FacialGroomOption(string name) => new StudioCheckBox()
    {
        Name = name, Text = "面部配饰使用 UE 原生 Groom", AutoSize = true, Visible = false,
        AccessibleDescription = "将眉毛、胡须和毳毛导出为 UE 毛发曲线，需接收器 2.4 或更高版本。",
        Margin = new Padding(0, 4, 0, 6)
    };

    internal void SetOutcome(string text, bool error = false)
    {
        outcome.Text = text;
        outcome.ForeColor = error ? StudioStyle.Second : StudioStyle.Text;
        outcome.Visible = text.Length != 0;
    }

    private void TargetChanged()
    {
        var candidate = new UnrealTarget(project.Text.Trim(), editor.Text.Trim());
        var next = candidate.IsAvailable ? candidate : null;
        if (selectedTarget != next)
            SetOutcome("");
        selectedTarget = next;
        UpdateAvailability();
    }

    private void UpdateAvailability()
    {
        remember.Enabled = interactive && selectedTarget is not null;
        send.Enabled = interactive && hasCharacter && selectedTarget is not null;
        readiness.Text = selectedTarget is null
            ? "选择有效的 .uproject 和 UnrealEditor-Cmd.exe。"
            : hasCharacter ? "头身绑定齐全，可以装配。" : "加载带头身绑定的整人后可发送。";
    }

    private static Label Note(string text)
    {
        var note = StudioStyle.Label(text, StudioStyle.Muted);
        note.MaximumSize = new Size(320, 0);
        note.Margin = new Padding(0, 5, 0, 5);
        return note;
    }

    private static TableLayoutPanel Rows(DockStyle dock) => new()
    {
        Dock = dock, AutoSize = true, ColumnCount = 1, Padding = new Padding(12, 7, 12, 8)
    };
}
