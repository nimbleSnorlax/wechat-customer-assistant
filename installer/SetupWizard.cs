using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class SetupProgress
{
    internal readonly string Message;
    internal readonly int? Percentage;

    internal SetupProgress(string message, int? percentage)
    {
        Message = message;
        Percentage = percentage;
    }
}

internal sealed class SetupWizard : RoundedWindow
{
    private readonly TextBox directory = new TextBox();
    private readonly Button browse = new Button { Text = "浏览…" };
    private readonly Button install = new Button { Text = "安装" };
    private readonly Button cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel };
    private readonly Button copy = new Button { Text = "复制诊断", Visible = false };
    private readonly TextBox details = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };
    private readonly Label status = new Label();
    private readonly ProgressBar progressBar = new ProgressBar { Dock = DockStyle.Fill, Height = 12, Visible = false };
    private WindowStyle style { get { return Style; } }
    private readonly Action<string, IProgress<SetupProgress>> apply;
    private readonly bool existing;
    private bool busy;
    private bool expanded;

    internal SetupWizard(string target, bool existing, Action<string, IProgress<SetupProgress>> apply) : base(resizable: false)
    {
        this.apply = apply;
        this.existing = existing;
        Text = "微信客服助手安装向导";
        Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        MinimizeBox = false;
        AutoScaleMode = AutoScaleMode.Font;
        Font = SystemFonts.MessageBoxFont;
        ClientSize = new Size(620, 354);

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(22), ColumnCount = 1, RowCount = 3
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var headingFont = new Font(Font.FontFamily, Font.Size + 8, FontStyle.Bold);
        var heading = new Label
        {
            Text = "安装微信客服助手", AutoSize = true, Margin = new Padding(0, 0, 0, 12), Font = headingFont
        };
        heading.Disposed += (sender, args) => headingFont.Dispose();
        body.Controls.Add(heading, 0, 0);

        var card = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 5, Margin = Padding.Empty,
            Padding = new Padding(16), BackColor = style.Panel,
        };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        card.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        for (int row = 0; row < 4; row++) card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        card.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        style.Round(card, 20);
        body.Controls.Add(card, 0, 1);

        var label = new Label { Text = "安装目录", AutoSize = true, Margin = new Padding(0, 0, 0, 6) };
        card.Controls.Add(label, 0, 0);
        directory.Text = target;
        directory.AccessibleName = label.Text;
        directory.ReadOnly = existing;
        directory.Dock = DockStyle.Top;
        directory.BackColor = style.Field;
        directory.ForeColor = style.HighContrast ? SystemColors.WindowText : style.Ink;
        if (!style.HighContrast) directory.BorderStyle = BorderStyle.None;
        var pathField = new Panel
        {
            Dock = DockStyle.Fill, Padding = new Padding(10, 9, 10, 0), Margin = new Padding(0, 0, 8, 0),
            Height = 36, BackColor = style.Field,
        };
        pathField.Controls.Add(directory);
        style.Round(pathField, 11);
        card.Controls.Add(pathField, 0, 1);
        style.StyleButton(browse);
        browse.Margin = Padding.Empty;
        browse.Enabled = !existing;
        browse.Click += Browse;
        card.Controls.Add(browse, 1, 1);
        status.Dock = DockStyle.Fill;
        status.AutoSize = true;
        status.MaximumSize = new Size(530, 0);
        status.Margin = new Padding(0, 10, 0, 8);
        status.ForeColor = style.Muted;
        status.Text = existing ? "已找到原来的安装目录，继续时会保留现有配置和数据。"
                               : "直接点「安装」即可使用默认目录。也可以输入新路径或点「浏览」。";
        card.Controls.Add(status, 0, 2);
        card.SetColumnSpan(status, 2);
        card.Controls.Add(progressBar, 0, 3);
        card.SetColumnSpan(progressBar, 2);
        details.Dock = DockStyle.Fill;
        details.Visible = false;
        details.AccessibleName = "安装诊断";
        details.BackColor = style.Field;
        details.ForeColor = directory.ForeColor;
        if (!style.HighContrast) details.BorderStyle = BorderStyle.None;
        card.Controls.Add(details, 0, 4);
        card.SetColumnSpan(details, 2);
        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill,
            Margin = new Padding(0, 12, 0, 0), WrapContents = false
        };
        style.StyleButton(install, primary: true);
        style.StyleButton(cancel);
        style.StyleButton(copy);
        install.Text = existing ? "继续" : "安装";
        install.Click += Apply;
        copy.Click += Copy;
        buttons.Controls.Add(install);
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(copy);
        body.Controls.Add(buttons, 0, 2);
        Content.Controls.Add(body);
        AcceptButton = install;
        CancelButton = cancel;
        ActiveControl = install;
    }

    private void Browse(object sender, EventArgs args)
    {
        using (var picker = new FolderBrowserDialog())
        {
            picker.Description = "选择上一级文件夹，安装器会使用其中的 WeChatAssistant 文件夹。";
            if (Directory.Exists(directory.Text))
                picker.SelectedPath = Path.GetDirectoryName(directory.Text.Trim()) ?? directory.Text;
            if (picker.ShowDialog(this) == DialogResult.OK)
                directory.Text = Path.Combine(picker.SelectedPath, "WeChatAssistant");
        }
    }

    private async void Apply(object sender, EventArgs args)
    {
        string selected = directory.Text;
        SetBusy(true);
        details.Visible = false;
        copy.Visible = false;
        status.ForeColor = style.Muted;
        status.Text = "正在检查安装目录…";
        progressBar.Style = ProgressBarStyle.Marquee;
        progressBar.Value = 0;
        var progress = new Progress<SetupProgress>(ShowProgress);
        var failure = await Task.Run(() =>
        {
            try
            {
                apply(selected, progress);
                return null;
            }
            catch (Exception error) { return SetupFailure.Record(selected, error); }
        });
        SetBusy(false);
        if (failure == null)
        {
            DialogResult = DialogResult.OK;
            Close();
            return;
        }
        install.Text = "重试";
        status.ForeColor = style.Danger;
        status.Text = failure.Advice;
        details.Text = failure.Summary;
        if (!expanded)
        {
            Height += Font.Height * 10;
            expanded = true;
        }
        details.Visible = true;
        copy.Tag = failure.Details;
        copy.Visible = true;
    }

    private void ShowProgress(SetupProgress progress)
    {
        if (!busy) return;
        status.Text = progress.Message;
        if (progress.Percentage.HasValue)
        {
            progressBar.Style = ProgressBarStyle.Blocks;
            progressBar.Value = progress.Percentage.Value;
        }
    }

    private void SetBusy(bool value)
    {
        busy = value;
        directory.ReadOnly = existing || busy;
        browse.Enabled = !existing && !busy;
        install.Enabled = !busy;
        cancel.Enabled = !busy;
        progressBar.Visible = busy;
        UseWaitCursor = busy;
    }

    private void Copy(object sender, EventArgs args)
    {
        try { Clipboard.SetText((string)copy.Tag); }
        catch (ExternalException)
        {
            ShowMessage(Text, "剪贴板暂时不可用，可以选中诊断文字后再复制。", this);
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs args)
    {
        if (busy) args.Cancel = true;
        base.OnFormClosing(args);
    }
}
