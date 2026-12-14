using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace LanChat.WinForms.Controls;

internal sealed class ThemeMenuStrip : ContextMenuStrip
{
    private static readonly ToolStripRenderer ModernRenderer = new MenuRenderer();

    protected override void OnOpening(CancelEventArgs e)
    {
        if (SystemInformation.HighContrast) RenderMode = ToolStripRenderMode.ManagerRenderMode;
        else Renderer = ModernRenderer;
        base.OnOpening(e);
    }

    internal static void ApplyStatusTheme(StatusStrip status)
    {
        if (SystemInformation.HighContrast) status.RenderMode = ToolStripRenderMode.ManagerRenderMode;
        else status.Renderer = ModernRenderer;
        foreach (ToolStripItem item in status.Items)
            item.ForeColor = Theme.Adapt(item.ForeColor);
        status.Invalidate();
    }

    private sealed class MenuRenderer() : ToolStripProfessionalRenderer(new MenuColors())
    {
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) { base.OnRenderMenuItemBackground(e); return; }
            var dpi = e.ToolStrip.DeviceDpi;
            var inset = Math.Max(1, (int)Math.Round(2 * dpi / 96d));
            var bounds = Rectangle.Inflate(new Rectangle(Point.Empty, e.Item.Size), -inset, -1);
            if (bounds.Width < 2 || bounds.Height < 2) { base.OnRenderMenuItemBackground(e); return; }
            var state = e.Graphics.Save();
            try
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using var path = ModernButton.RoundedPath(bounds, (float)Math.Round(5 * dpi / 96d));
                using var brush = new SolidBrush(Theme.Selection);
                e.Graphics.FillPath(brush, path);
            }
            finally { e.Graphics.Restore(state); }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? e.Item is ToolStripStatusLabel ? Theme.Adapt(e.Item.ForeColor) : Theme.Ink : Theme.Disabled;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemImage(ToolStripItemImageRenderEventArgs e)
        {
            if (e.Image is null) return;
            base.OnRenderItemImage(new ToolStripItemImageRenderEventArgs(e.Graphics, e.Item, UiIcons.MenuImage(e.Image), e.ImageRectangle));
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Theme.Ink;
            base.OnRenderArrow(e);
        }
    }

    private sealed class MenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Theme.Surface;
        public override Color StatusStripGradientBegin => Theme.Surface;
        public override Color StatusStripGradientEnd => Theme.Surface;
        public override Color ToolStripGradientBegin => Theme.Surface;
        public override Color ToolStripGradientMiddle => Theme.Surface;
        public override Color ToolStripGradientEnd => Theme.Surface;
        public override Color ButtonSelectedGradientBegin => Theme.Selection;
        public override Color ButtonSelectedGradientMiddle => Theme.Selection;
        public override Color ButtonSelectedGradientEnd => Theme.Selection;
        public override Color ButtonSelectedBorder => Theme.Border;
        public override Color ButtonPressedGradientBegin => Theme.Selection;
        public override Color ButtonPressedGradientMiddle => Theme.Selection;
        public override Color ButtonPressedGradientEnd => Theme.Selection;
        public override Color ImageMarginGradientBegin => Theme.Surface;
        public override Color ImageMarginGradientMiddle => Theme.Surface;
        public override Color ImageMarginGradientEnd => Theme.Surface;
        public override Color MenuBorder => Theme.Border;
        public override Color MenuItemBorder => Theme.Border;
        public override Color MenuItemSelected => Theme.Selection;
        public override Color SeparatorDark => Theme.Border;
        public override Color SeparatorLight => Theme.Surface;
    }
}

internal sealed class BadgeMenuItem(string text, Image image) : ToolStripMenuItem(text, image)
{
    private bool _showBadge;
    internal bool ShowBadge
    {
        get => _showBadge;
        set
        {
            if (_showBadge == value) return;
            _showBadge = value;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (!_showBadge) return;
        var dpi = Owner?.DeviceDpi ?? 96;
        int Scale(int pixels) => (int)Math.Round(pixels * dpi / 96d);
        var diameter = Scale(8);
        var x = RightToLeft == RightToLeft.Yes ? Width - Scale(16) - diameter : Scale(16);
        UnreadBadge.PaintDot(e.Graphics, new Rectangle(x, Scale(3), diameter, diameter), true);
    }
}
