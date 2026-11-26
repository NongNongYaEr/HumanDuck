using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace HumanDuck;

internal sealed class LiveFacePreviewPanel : TableLayoutPanel
{
    private readonly ComboBox address = new() { Name = "liveFaceAddress", AccessibleName = "接收地址",
        DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top };
    private readonly NumericUpDown port = new() { Name = "liveFacePort", AccessibleName = "UDP 端口",
        Minimum = 1024, Maximum = 65535, Value = AppleArkitLiveLinkSession.DefaultPort, Dock = DockStyle.Top };
    private readonly TextBox sender = new() { Name = "liveFaceSender", AccessibleName = "限制设备 IPv4（可选）",
        PlaceholderText = "留空接收所选网卡上的设备", MaxLength = 15, Dock = DockStyle.Top };
    private readonly ComboBox subject = new() { Name = "liveFaceSubject", AccessibleName = "Live Link 主体",
        DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top };
    private readonly Label status = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Label help = StudioStyle.Label("在 iOS Live Link Face 的 ARKit 模式添加上方地址和端口。收到数据后，选择主体。",
        StudioStyle.Muted);
    private readonly CheckBox headRotation = new StudioCheckBox() { Name = "liveFaceHeadRotation", Text = "跟随头部旋转", AutoSize = true,
        ForeColor = StudioStyle.Text };
    private readonly Label headRotationHint = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Button start = StudioStyle.Button("开始接收", primary: true);
    private readonly Button stop = StudioStyle.Button("停止接收");
    private bool updating;
    private AppleArkitLiveLinkSubject[] subjects = [];

    internal event Action? StartRequested, StopRequested, HeadRotationChanged;
    internal event Action<AppleArkitLiveLinkSubject?>? SubjectChanged;
    internal bool FollowsHeadRotation => headRotation.Enabled && headRotation.Checked;

    internal LiveFacePreviewPanel()
    {
        Name = "liveFacePanel";
        AccessibleName = "ARKit Live Link 面部预览";
        ColumnCount = 1;
        ColumnStyles.Add(new(SizeType.Percent, 100));
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Dock = DockStyle.Top;
        Margin = Padding.Empty;
        start.Name = "liveFaceStart";
        stop.Name = "liveFaceStop";
        status.Name = "liveFaceStatus";
        foreach (var control in new Control[] { address, port, sender, subject })
            StudioStyle.Input(control);
        Add(StudioStyle.Label("本机接收 IPv4", StudioStyle.Text), 3);
        Add(address, 8);
        Add(StudioStyle.Label("UDP 端口", StudioStyle.Text), 3);
        Add(port, 8);
        Add(StudioStyle.Label("限制设备 IPv4（可选）", StudioStyle.Text), 3);
        Add(sender, 8);
        Add(help, 9);
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, Margin = Padding.Empty };
        actions.Controls.AddRange([start, stop]);
        Add(actions, 8);
        Add(StudioStyle.Label("Live Link 主体", StudioStyle.Text), 3);
        Add(subject, 8);
        Add(headRotation, 3);
        Add(headRotationHint, 8);
        Add(status, 9);
        start.Click += (_, _) => StartRequested?.Invoke();
        stop.Click += (_, _) => StopRequested?.Invoke();
        subject.SelectedIndexChanged += (_, _) =>
        {
            if (!updating)
                SubjectChanged?.Invoke(SelectedSubject);
        };
        headRotation.CheckedChanged += (_, _) => HeadRotationChanged?.Invoke();
        ShowSubjects([]);
        SetListening(false);
        ResetHeadRotation(false);
        SetStatus("启动后从本机 UE 读取表情映射。");
    }

    private AppleArkitLiveLinkSubject? SelectedSubject => (subject.SelectedItem as SubjectItem)?.Subject;

    private sealed record AddressItem(IPAddress Address, string Name)
    {
        public override string ToString() => $"{Address} · {Name}";
    }

    private sealed record SubjectItem(AppleArkitLiveLinkSubject? Subject)
    {
        public override string ToString() => Subject is { } key ? $"{key.Name} · {key.Device} · {key.Sender}" : "请选择主体";
    }

    internal void RefreshAddresses()
    {
        IPAddress? previous = (address.SelectedItem as AddressItem)?.Address;
        address.Items.Clear();
        address.Items.Add(new AddressItem(IPAddress.Loopback, "本机回放"));
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces()
                .Where(item => item.OperationalStatus == OperationalStatus.Up && item.NetworkInterfaceType != NetworkInterfaceType.Loopback))
            foreach (var ip in adapter.GetIPProperties().UnicastAddresses
                .Select(item => item.Address).Where(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip)))
            {
                if (!address.Items.Cast<AddressItem>().Any(item => item.Address.Equals(ip)))
                    address.Items.Add(new AddressItem(ip, adapter.Name));
            }
        }
        catch (NetworkInformationException) { }
        int index = address.Items.Cast<AddressItem>().TakeWhile(item => !item.Address.Equals(previous)).Count();
        address.SelectedIndex = index < address.Items.Count ? index : 0;
    }

    internal (IPAddress Address, int Port, IPAddress? Sender) ReadEndpoint()
    {
        if (address.SelectedItem is not AddressItem target)
            throw new InvalidDataException("请选择本机接收地址。");
        IPAddress? allowedSender = null;
        if (!string.IsNullOrWhiteSpace(sender.Text) &&
            (!IPAddress.TryParse(sender.Text.Trim(), out allowedSender) || allowedSender.AddressFamily != AddressFamily.InterNetwork))
            throw new InvalidDataException("设备地址需要是 IPv4。");
        return (target.Address, (int)port.Value, allowedSender);
    }

    internal void ShowSubjects(AppleArkitLiveLinkSubject[] available)
    {
        if (subject.Items.Count != 0 && subjects.SequenceEqual(available))
            return;
        var previous = SelectedSubject;
        updating = true;
        try
        {
            subject.Items.Clear();
            subject.Items.Add(new SubjectItem(null));
            int selected = 0;
            foreach (var key in available)
            {
                if (previous is { } current && current.Matches(key))
                    selected = subject.Items.Count;
                subject.Items.Add(new SubjectItem(key));
            }
            subject.SelectedIndex = selected;
            subjects = available;
        }
        finally { updating = false; }
    }

    internal void SetListening(bool listening)
    {
        address.Enabled = port.Enabled = sender.Enabled = start.Enabled = !listening;
        stop.Enabled = subject.Enabled = listening;
    }

    internal void ResetHeadRotation(bool whole)
    {
        headRotation.Checked = false;
        headRotation.Enabled = whole;
        headRotationHint.Text = whole
            ? $"左右转头叠加到手动姿态，限制为 ±55°。俯仰和滚转各限 ±{LiveHeadTilt.Limit:0}°。仅用于预览。"
            : "跟随头部旋转需在整人视图中使用。当前仍可接收表情。";
    }

    internal void SetStatus(string text, bool error = false)
    {
        status.ForeColor = error ? Color.Salmon : StudioStyle.Muted;
        if (status.Text != text)
            status.Text = text;
    }

    internal void SetTextWidth(int width) => status.MaximumSize = help.MaximumSize = headRotationHint.MaximumSize = new(width, 0);

    private void Add(Control control, int gap)
    {
        control.Margin = new(0, 0, 0, gap);
        Controls.Add(control, 0, RowCount++);
    }
}
