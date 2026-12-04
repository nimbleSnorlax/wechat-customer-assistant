using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows.Forms;
using Microsoft.Win32;

internal sealed class WindowStyle
{
    internal readonly bool HighContrast = SystemInformation.HighContrast;
    internal readonly Color Canvas;
    internal readonly Color Panel;
    internal readonly Color Field;
    internal readonly Color Ink;
    internal readonly Color Muted;
    internal readonly Color Danger;
    internal readonly Color Separator;
    internal readonly Color ControlFill;
    internal readonly Color CaptionHighlight;
    internal readonly Color CaptionBase;
    private readonly Color accent;
    private readonly Color onAccent;
    private readonly Color accentHover;
    private readonly Color fill;
    private readonly Color fillHover;

    internal WindowStyle()
    {
        bool dark = !HighContrast && UseDarkColors();
        Canvas = HighContrast ? SystemColors.Control : ColorFromRgb(dark ? 0x1c1c1e : 0xf2f2f7);
        Panel = HighContrast ? SystemColors.Control : ColorFromRgb(dark ? 0x2c2c2e : 0xffffff);
        Field = HighContrast ? SystemColors.Window : ColorFromRgb(dark ? 0x3a3a3c : 0xf7f7fa);
        Separator = HighContrast ? SystemColors.WindowFrame : ColorFromRgb(dark ? 0x48484a : 0xd1d1d6);
        Ink = HighContrast ? SystemColors.ControlText : ColorFromRgb(dark ? 0xf3f5f9 : 0x1a2130);
        Muted = HighContrast ? Ink : ColorFromRgb(dark ? 0xb3bfd0 : 0x526073);
        Danger = HighContrast ? Ink : ColorFromRgb(dark ? 0xffacb5 : 0xaa2933);
        accent = ColorFromRgb(dark ? 0x80b8fc : 0x0866d9);
        onAccent = ColorFromRgb(dark ? 0x111f35 : 0xffffff);
        accentHover = ColorFromRgb(dark ? 0xa4cbff : 0x0456ba);
        fill = ColorFromRgb(dark ? 0x303540 : 0xeaedf4);
        fillHover = ColorFromRgb(dark ? 0x3a4150 : 0xe0e5ee);
        ControlFill = ColorFromRgb(dark ? 0x38383a : 0xe9e9ee);
        bool softenCaption = !HighContrast && PersonalizationValue("EnableTransparency", 1) != 0;
        CaptionHighlight = softenCaption ? ColorFromRgb(dark ? 0x2d2e32 : 0xfcfcff) : Canvas;
        CaptionBase = softenCaption ? ColorFromRgb(dark ? 0x232427 : 0xf2f2f7) : Canvas;
    }

    private static Color ColorFromRgb(int rgb)
    {
        return Color.FromArgb(255, Color.FromArgb(rgb));
    }

    private static bool UseDarkColors()
    {
        return PersonalizationValue("AppsUseLightTheme", 1) == 0;
    }

    private static int PersonalizationValue(string name, int fallback)
    {
        try
        {
            var value = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                name, fallback);
            return value is int ? (int)value : fallback;
        }
        catch (SecurityException) { return fallback; }
        catch (UnauthorizedAccessException) { return fallback; }
    }

    internal void Apply(Form window)
    {
        window.BackColor = Canvas;
        window.ForeColor = Ink;
    }

    internal void StyleButton(Button button, bool primary = false)
    {
        button.AutoSize = true;
        button.MinimumSize = new Size(88, 36);
        button.Padding = new Padding(12, 3, 12, 3);
        if (HighContrast) return;
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = 0;
        button.UseVisualStyleBackColor = false;
        button.BackColor = primary ? accent : fill;
        button.ForeColor = primary ? onAccent : Ink;
        button.FlatAppearance.MouseOverBackColor = button.FlatAppearance.MouseDownBackColor =
            primary ? accentHover : fillHover;
        Round(button, 24);
    }

    internal void Round(Control control, int radius)
    {
        if (HighContrast) return;
        control.SizeChanged += (sender, args) => UpdateCorners(control, radius);
        UpdateCorners(control, radius);
    }

    internal static void UpdateCorners(Control control, int radius)
    {
        Region previous = control.Region;
        if (radius > 0 && control.Width > 1 && control.Height > 1)
        {
            using (var shape = RoundedOutline(new Rectangle(Point.Empty, control.Size), radius))
                control.Region = new Region(shape);
        }
        else control.Region = null;
        if (previous != null) previous.Dispose();
    }

    internal static GraphicsPath RoundedOutline(Rectangle bounds, int radius)
    {
        var shape = new GraphicsPath();
        int diameter = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        int right = bounds.Right - diameter;
        int bottom = bounds.Bottom - diameter;
        shape.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        shape.AddArc(right, bounds.Top, diameter, diameter, 270, 90);
        shape.AddArc(right, bottom, diameter, diameter, 0, 90);
        shape.AddArc(bounds.Left, bottom, diameter, diameter, 90, 90);
        shape.CloseFigure();
        return shape;
    }
}

internal class RoundedWindow : Form
{
    private const int NcCalcSize = 0x0083;
    private const int NcHitTest = 0x0084;
    private const int GetMinMaxInfo = 0x0024;
    private const int SystemCommand = 0x0112;
    private const int MinimizeCommand = 0xf020;
    private const int MaximizeCommand = 0xf030;
    private const int RestoreCommand = 0xf120;
    private const int SystemMenuStyle = 0x00080000;
    private const int ResizeStyle = 0x00040000;
    private const int MinMaxStyle = 0x00030000;
    private const int Grip = 6;
    private const int Corner = 22;
    private const int DwmWindowCornerPreference = 33;
    private const int DwmBorderColor = 34;
    protected readonly WindowStyle Style = new WindowStyle();
    protected readonly Panel Content = new Panel { Dock = DockStyle.Fill };
    private readonly bool resizable;
    private readonly bool customFrame;
    private readonly Panel caption;
    private readonly WindowButton maximize;
    private Size roundedSize;
    private Size normalSize;
    private bool wasMaximized;
    private bool leftNormal;
    private bool restoringSize;
    private bool usesSystemWindowShape;

    protected RoundedWindow(bool resizable)
    {
        this.resizable = resizable;
        customFrame = !Style.HighContrast;
        Style.Apply(this);
        Content.BackColor = Style.Canvas;
        Controls.Add(Content);
        MinimizeBox = MaximizeBox = resizable;
        FormBorderStyle = customFrame ? FormBorderStyle.None
            : resizable ? FormBorderStyle.Sizable : FormBorderStyle.FixedDialog;
        if (!customFrame) return;

        Padding = new Padding(resizable ? Grip : 1, 1, resizable ? Grip : 1, resizable ? Grip : 1);
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        caption = new CaptionPanel(Style) { Dock = DockStyle.Top, Height = 47 };
        caption.Paint += PaintCaption;
        var commands = new FlowLayoutPanel
        {
            Dock = DockStyle.Right, FlowDirection = FlowDirection.LeftToRight, WrapContents = false,
            Width = resizable ? 120 : 44, Padding = new Padding(2, 8, 4, 0), BackColor = Color.Transparent,
        };
        if (resizable)
        {
            commands.Controls.Add(CaptionButton(WindowAction.Minimize, "最小化", () => RunWindowCommand(MinimizeCommand)));
            maximize = CaptionButton(WindowAction.Maximize, "最大化", () =>
                RunWindowCommand(WindowState == FormWindowState.Maximized ? RestoreCommand : MaximizeCommand));
            commands.Controls.Add(maximize);
        }
        commands.Controls.Add(CaptionButton(WindowAction.Close, "关闭", Close));
        caption.Controls.Add(commands);
        Controls.Add(caption);
    }

    private void RunWindowCommand(int command)
    {
        SendMessage(Handle, SystemCommand, new IntPtr(command), IntPtr.Zero);
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    protected override void OnHandleCreated(EventArgs args)
    {
        base.OnHandleCreated(args);
        if (!customFrame) return;

        const int noBorder = unchecked((int)0xfffffffe);
        int border = noBorder;
        usesSystemWindowShape = DwmSetWindowAttribute(Handle, DwmBorderColor, ref border, sizeof(int)) >= 0;
        if (usesSystemWindowShape)
        {
            // Window regions prevent DWM from rounding the outer edge on Windows 11.
            WindowStyle.UpdateCorners(this, 0);
            int roundCorners = 2;
            DwmSetWindowAttribute(Handle, DwmWindowCornerPreference, ref roundCorners, sizeof(int));
        }
        else if (WindowState != FormWindowState.Minimized)
        {
            WindowStyle.UpdateCorners(this, WindowState == FormWindowState.Maximized ? 0 : Corner);
        }
    }

    internal static void ShowMessage(string title, string text, IWin32Window owner = null)
    {
        using (var dialog = new RoundedWindow(resizable: false))
        {
            dialog.Text = title;
            dialog.StartPosition = owner == null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent;
            dialog.ShowInTaskbar = owner == null;
            dialog.ClientSize = new Size(470, 214);
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 2,
            };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var message = new TextBox
            {
                Text = text, AccessibleName = title, Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
                ScrollBars = ScrollBars.Vertical, BackColor = dialog.Style.Panel, ForeColor = dialog.Style.Ink,
                BorderStyle = dialog.Style.HighContrast ? BorderStyle.FixedSingle : BorderStyle.None,
            };
            var close = new Button
            {
                Text = "确定", DialogResult = DialogResult.OK, Anchor = AnchorStyles.Right,
                Margin = new Padding(0, 8, 0, 0),
            };
            dialog.Style.StyleButton(close, primary: true);
            layout.Controls.Add(message, 0, 0);
            layout.Controls.Add(close, 0, 1);
            dialog.Content.Controls.Add(layout);
            dialog.AcceptButton = dialog.CancelButton = close;
            dialog.ActiveControl = close;
            dialog.ShowDialog(owner);
        }
    }

    private WindowButton CaptionButton(WindowAction icon, string name, Action action)
    {
        var button = new WindowButton(Style, icon)
        {
            AccessibleName = name, Width = 31, Height = 30, Margin = new Padding(2, 0, 2, 0),
        };
        button.Click += (sender, args) => action();
        return button;
    }

    private void PaintCaption(object sender, PaintEventArgs args)
    {
        int inset = Math.Min(caption.Width / 3, resizable ? 126 : 48);
        var title = new Rectangle(inset, 0, caption.Width - 2 * inset, caption.Height - 1);
        TextRenderer.DrawText(args.Graphics, Text, Font, title, Style.Ink,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        using (var line = new Pen(Style.Separator))
            args.Graphics.DrawLine(line, 0, caption.Height - 1, caption.Width, caption.Height - 1);
    }

    protected override void OnTextChanged(EventArgs args)
    {
        base.OnTextChanged(args);
        if (caption != null) caption.Invalidate();
    }

    protected override void OnResize(EventArgs args)
    {
        base.OnResize(args);
        if (!customFrame) return;
        if (WindowState != FormWindowState.Normal) leftNormal = true;
        else if (leftNormal)
        {
            leftNormal = false;
            if (normalSize.Width > 0 && IsHandleCreated)
            {
                // WinForms counts the sizing frame in its restore rectangle, even with a full client area.
                restoringSize = true;
                BeginInvoke((Action)(() =>
                {
                    if (WindowState == FormWindowState.Normal && Size != normalSize) Size = normalSize;
                    restoringSize = false;
                }));
            }
        }
        else if (!restoringSize) normalSize = Size;

        if (WindowState == FormWindowState.Minimized) return;
        bool isMaximized = WindowState == FormWindowState.Maximized;
        if (roundedSize == Size && isMaximized == wasMaximized) return;
        roundedSize = Size;
        wasMaximized = isMaximized;
        if (!usesSystemWindowShape) WindowStyle.UpdateCorners(this, isMaximized ? 0 : Corner);
        if (maximize != null)
        {
            maximize.Icon = isMaximized ? WindowAction.Restore : WindowAction.Maximize;
            maximize.AccessibleName = isMaximized ? "还原" : "最大化";
            maximize.Invalidate();
        }
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            if (customFrame) parameters.Style |= SystemMenuStyle | (resizable ? ResizeStyle | MinMaxStyle : 0);
            return parameters;
        }
    }

    protected override void WndProc(ref Message message)
    {
        if (customFrame && message.Msg == NcCalcSize)
        {
            message.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref message);
        if (!customFrame) return;
        if (message.Msg == GetMinMaxInfo && resizable)
        {
            var monitor = Screen.FromHandle(message.HWnd);
            var work = monitor.WorkingArea;
            var info = (WindowLimits)Marshal.PtrToStructure(message.LParam, typeof(WindowLimits));
            info.MaxPosition = new Point(work.Left - monitor.Bounds.Left, work.Top - monitor.Bounds.Top);
            info.MaxSize = work.Size;
            Marshal.StructureToPtr(info, message.LParam, false);
        }
        if (message.Msg != NcHitTest || message.Result.ToInt32() != 1 || caption == null) return;
        int position = unchecked((int)message.LParam.ToInt64());
        var point = PointToClient(new Point((short)position, (short)(position >> 16)));
        if (resizable && WindowState == FormWindowState.Normal)
        {
            int edge = ResizeEdge(point);
            if (edge != 0)
            {
                message.Result = new IntPtr(edge);
                return;
            }
        }
        if (caption.Bounds.Contains(point)) message.Result = new IntPtr(2);
    }

    private int ResizeEdge(Point point)
    {
        bool left = point.X < Grip;
        bool right = point.X >= ClientSize.Width - Grip;
        if (point.Y < Grip) return left ? 13 : right ? 14 : 12;
        if (point.Y >= ClientSize.Height - Grip) return left ? 16 : right ? 17 : 15;
        return left ? 10 : right ? 11 : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowLimits
    {
        internal Point Reserved;
        internal Size MaxSize;
        internal Point MaxPosition;
        internal Size MinTrackSize;
        internal Size MaxTrackSize;
    }

    private enum WindowAction { Minimize, Maximize, Restore, Close }

    private sealed class WindowButton : Button
    {
        private readonly WindowStyle style;
        private bool hovered;
        internal WindowAction Icon;

        internal WindowButton(WindowStyle style, WindowAction icon)
        {
            this.style = style;
            Icon = icon;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            BackColor = style.Canvas;
            Cursor = Cursors.Arrow;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnMouseEnter(EventArgs args)
        {
            base.OnMouseEnter(args);
            hovered = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs args)
        {
            base.OnMouseLeave(args);
            hovered = false;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs args)
        {
            var graphics = args.Graphics;
            if (Width < 8 || Height < 8) return;
            if (Parent != null && Parent.Parent is CaptionPanel)
                PaintCaptionWash(graphics, ClientRectangle, Parent.Parent.ClientSize.Height, Top + Parent.Top, style);
            else graphics.Clear(style.Canvas);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            bool focused = Focused && ShowFocusCues;
            bool closeHover = hovered && Icon == WindowAction.Close;
            if (hovered || focused)
            {
                using (var shape = WindowStyle.RoundedOutline(new Rectangle(1, 1, Width - 2, Height - 2), Height / 3))
                {
                    var background = closeHover ? Color.FromArgb(25, style.Danger) : style.ControlFill;
                    using (var fill = new SolidBrush(background)) graphics.FillPath(fill, shape);
                    if (focused)
                        using (var outline = new Pen(style.Muted)) graphics.DrawPath(outline, shape);
                }
            }

            float scale = Math.Min(Width, Height) / 30f;
            graphics.TranslateTransform(Width / 2f, Height / 2f);
            graphics.ScaleTransform(scale, scale);
            using (var stroke = new Pen(closeHover ? style.Danger : style.Ink, 1.4f))
            {
                stroke.StartCap = stroke.EndCap = LineCap.Round;
                stroke.LineJoin = LineJoin.Round;
                switch (Icon)
                {
                    case WindowAction.Minimize:
                        graphics.DrawLine(stroke, -4.5f, 0, 4.5f, 0);
                        break;
                    case WindowAction.Maximize:
                        graphics.DrawRectangle(stroke, -4.25f, -4.25f, 8.5f, 8.5f);
                        break;
                    case WindowAction.Restore:
                        graphics.DrawLines(stroke, new[] { new PointF(-1, -4.75f), new PointF(4.75f, -4.75f), new PointF(4.75f, 1) });
                        graphics.DrawRectangle(stroke, -4.75f, -1.5f, 6.25f, 6.25f);
                        break;
                    case WindowAction.Close:
                        graphics.DrawLine(stroke, -3.75f, -3.75f, 3.75f, 3.75f);
                        graphics.DrawLine(stroke, -3.75f, 3.75f, 3.75f, -3.75f);
                        break;
                }
            }
        }
    }

    private static void PaintCaptionWash(Graphics graphics, Rectangle area, int height, int offset, WindowStyle style)
    {
        if (area.Width < 1 || area.Height < 1 || height < 1) return;
        var band = new Rectangle(area.X, -offset, area.Width, height);
        using (var wash = new LinearGradientBrush(band, style.CaptionHighlight, style.CaptionBase, LinearGradientMode.Vertical))
            graphics.FillRectangle(wash, area);
    }

    private sealed class CaptionPanel : Panel
    {
        private readonly WindowStyle style;

        internal CaptionPanel(WindowStyle style)
        {
            this.style = style;
            BackColor = style.Canvas;
        }

        protected override void OnPaintBackground(PaintEventArgs args)
        {
            PaintCaptionWash(args.Graphics, ClientRectangle, ClientSize.Height, 0, style);
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == NcHitTest) message.Result = new IntPtr(-1);
            else base.WndProc(ref message);
        }
    }
}
