using System.Drawing.Drawing2D;

namespace LanChat.WinForms.Controls;

/// <summary>
/// Red badge that displays an unread message count with optional pulse animation.
/// </summary>
internal sealed class UnreadBadge : Control
{
    private static readonly Color Red = Color.FromArgb(197, 31, 57);
    private static readonly Font BadgeFont = new("Segoe UI", 8.5f, FontStyle.Bold);

    // Pulse animation settings
    private const int PulseFrameCount = 6;
    private const float MaxPulseScale = 1.25f;

    // State
    private int _pulseFrame;       // 0 = idle, >0 = frames remaining
    private int _pulsePhase;       // 0 = idle, 1 = counting up, 2 = counting down
    private float _pulseAmount;    // 0..1
    private float _currentScale = 1f;
    private float _targetScale = 1f;

    // Counters
    private int _lastCount;

    public UnreadBadge()
    {
        SetStyle(
            ControlStyles.SupportsTransparentBackColor
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw,
            true);
        BackColor = Color.Transparent;
        Font = BadgeFont;
        Margin = new Padding(3, 0, 5, 0);
        Anchor = AnchorStyles.Right;
        TabStop = false;
        Visible = false;
        SizeChanged += OnSizeChanged;
        MouseEnter += OnMouseEnter;
        MouseLeave += OnMouseLeave;
        DpiChangedAfterParent += (_, _) => Size = GetPreferredSize(Size.Empty);
    }

    #region Public Events

    public new event EventHandler? Click
    {
        add => base.Click += value;
        remove => base.Click -= value;
    }

    public bool IsPulsing => _pulseFrame > 0;

    #endregion

    #region Public API

    /// <summary>
    /// Sets the badge count and triggers pulse animation for new counts.
    /// </summary>
    public void SetCount(int count)
    {
        var isNew = count > 0 && count != _lastCount;
        _lastCount = count;

        Text = count <= 0 ? "" : count > 99 ? "99+" : count.ToString();
        AccessibleName = count > 0 ? $"{count} tin nhắn chưa đọc" : null;
        Size = GetPreferredSize(Size.Empty);
        Visible = count > 0;

        if (count > 0 && isNew)
        {
            StartPulse();
        }

        Invalidate();
    }

    /// <summary>
    /// Starts the pulse animation effect.
    /// </summary>
    public void StartPulse()
    {
        if (_pulseFrame > 0) return;
        _pulseFrame = PulseFrameCount;
        _pulsePhase = 1;
        _pulseAmount = 0f;
        _currentScale = 1f;
        _targetScale = MaxPulseScale;
        Invalidate();
    }

    /// <summary>
    /// Animates the badge to a new count with a smooth transition.
    /// </summary>
    public void AnimateToCount(int count)
    {
        var prev = _lastCount;
        SetCount(count);
        if (count > 0 && count != prev)
        {
            StartPulse();
        }
    }

    #endregion

    #region Paint

    protected override void OnPaint(PaintEventArgs pe)
    {
        base.OnPaint(pe);
        if (Text.Length == 0 || Width < 2 || Height < 2) return;

        UpdateAnimation();

        var g = pe.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        // Save state, apply scale transform, draw, restore
        var center = new PointF(Width / 2f, Height / 2f);
        var state = g.Save();
        g.TranslateTransform(center.X, center.Y);
        g.ScaleTransform(_currentScale, _currentScale);
        g.TranslateTransform(-center.X, -center.Y);

        try
        {
            DrawBadge(g);
        }
        finally
        {
            g.Restore(state);
        }
    }

    private void DrawBadge(Graphics g)
    {
        var diameter = Math.Min(Height - 1, Width - 1);
        using var pill = new GraphicsPath();
        pill.AddArc(0, 0, diameter, diameter, 90, 180);
        pill.AddArc(Width - 1 - diameter, 0, diameter, diameter, 270, 180);
        pill.CloseFigure();

        using var brush = new SolidBrush(Red);
        g.FillPath(brush, pill);

        TextRenderer.DrawText(
            g,
            Text,
            Font,
            ClientRectangle,
            Color.White,
            TextFormatFlags.HorizontalCenter
            | TextFormatFlags.VerticalCenter
            | TextFormatFlags.NoPadding
            | TextFormatFlags.SingleLine);
    }

    #endregion

    #region Animation

    private void UpdateAnimation()
    {
        // Update pulse animation
        if (_pulseFrame > 0)
        {
            if (_pulsePhase == 1)
            {
                _pulseAmount += 0.02f;
                if (_pulseAmount >= 1f)
                {
                    _pulsePhase = 2;
                    _pulseAmount = 1f;
                }
            }
            else if (_pulsePhase == 2)
            {
                _pulseAmount -= 0.02f;
                if (_pulseAmount <= 0f)
                {
                    _pulseFrame = 0;
                    _pulseAmount = 0f;
                    _currentScale = 1f;
                    _targetScale = 1f;
                    Invalidate();
                    return;
                }
            }

            var t = _pulsePhase == 1 ? _pulseAmount : 1f - _pulseAmount;
            _currentScale = 1f + (MaxPulseScale - 1f) * (float)(t * t * (3f - 2f * t));
        }

        // Update hover scale with easing
        if (Math.Abs(_currentScale - _targetScale) > 0.001f)
        {
            _currentScale += (_targetScale - _currentScale) * 0.3f;
        }

        // Reset scale if not animating
        if (_pulseFrame == 0 && Math.Abs(_currentScale - 1f) > 0.001f)
        {
            _currentScale = 1f;
        }
    }

    private void OnMouseEnter(object? sender, EventArgs e)
    {
        _targetScale = 1.1f;
        Invalidate();
    }

    private void OnMouseLeave(object? sender, EventArgs e)
    {
        _targetScale = 1f;
        Invalidate();
    }

    private void OnSizeChanged(object? sender, EventArgs e)
    {
        _currentScale = 1f;
        _targetScale = 1f;
    }

    #endregion

    #region Static Helpers

    internal static void PaintDot(Graphics graphics, Rectangle bounds, bool whiteOutline = false)
    {
        var smoothing = graphics.SmoothingMode;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        if (whiteOutline) graphics.FillEllipse(Brushes.White, Rectangle.Inflate(bounds, 1, 1));
        using var brush = new SolidBrush(Red);
        graphics.FillEllipse(brush, bounds);
        graphics.SmoothingMode = smoothing;
    }

    #endregion
}
