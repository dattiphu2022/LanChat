namespace LanChat.WinForms.Controls;

internal static partial class Theme
{
    private static readonly Dictionary<(float Size, bool Bold), Font> Fonts = [];
    public static Color Warning => Adapt(Color.FromArgb(142, 83, 0));
    public static Color Success => Adapt(Color.FromArgb(28, 110, 65));
    public static Color Error => Adapt(Color.FromArgb(174, 43, 43));
    public static Color Blue => Adapt(Color.FromArgb(35, 100, 220));
    public static Color Ink => Adapt(Color.FromArgb(30, 42, 61));
    public static Color Muted => Adapt(Color.FromArgb(89, 105, 126));
    public static readonly Font DefaultFont = GetFont(10, false);
    public static Color Rail => Adapt(Color.FromArgb(21, 73, 159));
    public static Color Border => Adapt(Color.FromArgb(221, 229, 239));
    public static Color Selection => Adapt(Color.FromArgb(231, 241, 255));
    public static Color Canvas => Adapt(Color.FromArgb(245, 247, 251));
    public static IconButton Button(string text, UiIcon icon)
    {
        var button = new IconButton(icon) { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(90, 36),
            FlatStyle = FlatStyle.Flat, BackColor = Primary, ForeColor = Color.White, Cursor = Cursors.Hand, Padding = new Padding(8, 3, 8, 3), Margin = new Padding(5) };
        if (!SystemInformation.HighContrast)
        {
            button.FlatAppearance.BorderColor = Primary;
            button.FlatAppearance.MouseOverBackColor = PrimaryHover;
            button.FlatAppearance.MouseDownBackColor = PrimaryPressed;
        }
        return button;
    }
    public static IconButton Secondary(string text, UiIcon icon)
    {
        var button = Button(text, icon);
        button.BackColor = Surface;
        button.ForeColor = Ink;
        button.FlatAppearance.BorderColor = Border;
        button.FlatAppearance.MouseOverBackColor = Selection;
        button.FlatAppearance.MouseDownBackColor = Adapt(Color.FromArgb(213, 229, 252));
        return button;
    }

    public static IconButton Icon(UiIcon icon, string accessibleName, bool primary = false)
    {
        var button = primary ? Button("", icon) : Secondary("", icon);
        button.AccessibleName = accessibleName;
        button.MinimumSize = new Size(32, 28);
        button.Padding = new Padding(3);
        return button;
    }

    public static Label Label(string text, float size = 10, bool bold = false) => new() { Text = text, AutoSize = true,
        ForeColor = Ink, Font = GetFont(size, bold), Margin = new Padding(5, 1, 5, 1), Dock = DockStyle.Fill };

    public static PersonNameLabel NameLabel(string text, float size = 10, bool bold = false) => new()
    {
        Text = text, AutoEllipsis = true, UseMnemonic = false, ForeColor = Ink,
        Font = GetFont(size, bold), Margin = new Padding(5, 1, 5, 1), Dock = DockStyle.Fill
    };

    internal static Font GetFont(float size, bool bold)
    {
        var key = (size, bold);
        if (!Fonts.TryGetValue(key, out var font))
        {
            font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular);
            Fonts.Add(key, font);
        }
        return font;
    }

    public static TableLayoutPanel Stack(int rows)
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = rows, BackColor = Surface };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return layout;
    }

    public static FlowLayoutPanel Toolbar() => new BufferedFlowLayoutPanel
    {
        Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink
    };

    // Controls inserted after a form has loaded missed its initial layout scaling pass.
    public static void AddAtCurrentDpi(Control parent, Control child)
    {
        var scale = parent.LayoutDpi() / 96f;
        if (scale != 1f) child.Scale(new SizeF(scale, scale));
        parent.Controls.Add(child);
    }

    // WinForms can report 96 DPI on a child HWND even after scaling its layout.
    public static int LayoutDpi(this Control control)
    {
        var form = control.FindForm();
        if (form is null) return control.DeviceDpi;
        if (form is Forms.DpiForm { SimulatedLayoutDpi: int simulated }) return simulated;
        if ((form.TopLevelControl as Forms.DpiForm)?.SimulatedLayoutDpi is int topLevelDpi) return topLevelDpi;
        if (form.AutoScaleMode != AutoScaleMode.Dpi) return 96;
        return (form.TopLevelControl ?? form).DeviceDpi;
    }

    public static int ScalePixels(this Control control, int logicalPixels) =>
        (int)Math.Round(logicalPixels * control.LayoutDpi() / 96d);
}

internal sealed class BufferedPanel : Panel
{
    public BufferedPanel() => DoubleBuffered = true;
}

internal sealed class BufferedFlowLayoutPanel : FlowLayoutPanel
{
    public BufferedFlowLayoutPanel() => DoubleBuffered = true;
}
