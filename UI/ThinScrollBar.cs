using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Glix;

/// <summary>
/// 自绘的细窄垂直滚动条，用于替换系统自带的宽滚动条。
/// </summary>
internal sealed class ThinScrollBar : Control
{
    private const int ThumbWidth = 5;
    private const int MinimumThumbHeight = 26;

    private static readonly Color ThumbIdleColor = Color.FromArgb(92, 108, 134);
    private static readonly Color ThumbHoverColor = Color.FromArgb(156, 174, 200);

    private readonly Color _background;
    private int _value;
    private int _maximum;
    private int _viewportSize = 1;
    private int _step = 1;
    private bool _hover;
    private bool _dragging;
    private int _dragOffset;

    /// <summary>
    /// 创建细窄滚动条。
    /// </summary>
    /// <param name="background">滚动条所在区域的背景色。</param>
    public ThinScrollBar(Color background)
    {
        _background = background;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.UserPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw,
            true);
        BackColor = background;
        Cursor = Cursors.Hand;
    }

    /// <summary>
    /// 滚动位置发生变化时触发。
    /// </summary>
    public event EventHandler? ValueChanged;

    /// <summary>
    /// 滚动的最小步长，滚动位置始终吸附到该步长的整数倍。
    /// </summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Step
    {
        get
        {
            return _step;
        }
        set
        {
            _step = Math.Max(1, value);
            SetValue(_value, true);
        }
    }

    /// <summary>
    /// 可滚动的最大偏移量，单位为像素。
    /// </summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Maximum
    {
        get
        {
            return _maximum;
        }
        set
        {
            _maximum = Math.Max(0, value);
            _value = SnapToStep(Math.Clamp(_value, 0, _maximum));
            Invalidate();
        }
    }

    /// <summary>
    /// 可视区域高度，用于计算滑块长度比例。
    /// </summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int ViewportSize
    {
        get
        {
            return _viewportSize;
        }
        set
        {
            _viewportSize = Math.Max(1, value);
            Invalidate();
        }
    }

    /// <summary>
    /// 当前滚动偏移量，单位为像素。
    /// </summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Value
    {
        get
        {
            return _value;
        }
        set
        {
            SetValue(value, true);
        }
    }

    /// <summary>
    /// 设置滚动范围与当前位置。
    /// </summary>
    /// <param name="maximum">可滚动的最大偏移量。</param>
    /// <param name="viewportSize">可视区域高度。</param>
    /// <param name="value">当前偏移量。</param>
    public void SetRange(int maximum, int viewportSize, int value)
    {
        _maximum = Math.Max(0, maximum);
        _viewportSize = Math.Max(1, viewportSize);
        _value = SnapToStep(Math.Clamp(value, 0, _maximum));
        Invalidate();
    }

    /// <summary>
    /// 按固定步长滚动。
    /// </summary>
    /// <param name="delta">滚动偏移量增量。</param>
    public void ScrollBy(int delta)
    {
        SetValue(_value + delta, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(_background);

        if (_maximum <= 0)
        {
            return;
        }

        Rectangle thumb = ComputeThumbBounds();
        using (GraphicsPath path = CreateRoundedPath(thumb, ThumbWidth / 2f))
        using (SolidBrush brush = new SolidBrush(_hover || _dragging ? ThumbHoverColor : ThumbIdleColor))
        {
            e.Graphics.FillPath(brush, path);
        }
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hover = true;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = false;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);

        if (e.Button != MouseButtons.Left || _maximum <= 0)
        {
            return;
        }

        Rectangle thumb = ComputeThumbBounds();
        _dragging = true;
        Capture = true;

        if (thumb.Contains(e.Location))
        {
            _dragOffset = e.Y - thumb.Top;
        }
        else
        {
            _dragOffset = thumb.Height / 2;
            UpdateFromPointer(e.Y);
        }

        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (_dragging)
        {
            UpdateFromPointer(e.Y);
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);

        if (_dragging)
        {
            _dragging = false;
            Capture = false;
            Invalidate();
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);

        int delta = _step;

        if (e.Delta > 0)
        {
            delta = -_step;
        }

        ScrollBy(delta);
    }

    private void UpdateFromPointer(int pointerY)
    {
        int travel = Height - ComputeThumbHeight();

        if (travel <= 0)
        {
            return;
        }

        int top = Math.Clamp(pointerY - _dragOffset, 0, travel);
        SetValue((int)((long)top * _maximum / travel), true);
    }

    private void SetValue(int value, bool notify)
    {
        int clamped = SnapToStep(Math.Clamp(value, 0, _maximum));

        if (clamped == _value)
        {
            return;
        }

        _value = clamped;
        Invalidate();

        if (notify)
        {
            ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private int SnapToStep(int value)
    {
        if (_step <= 1)
        {
            return value;
        }

        long snapped = (long)Math.Round(value / (double)_step) * _step;
        return (int)Math.Clamp(snapped, 0, _maximum);
    }

    private int ComputeThumbHeight()
    {
        int total = _viewportSize + _maximum;

        if (total <= 0)
        {
            return Height;
        }

        int height = (int)((long)Height * _viewportSize / total);
        return Math.Clamp(height, MinimumThumbHeight, Height);
    }

    private Rectangle ComputeThumbBounds()
    {
        int thumbHeight = ComputeThumbHeight();
        int travel = Height - thumbHeight;
        int top = travel <= 0 ? 0 : (int)((long)_value * travel / _maximum);
        return new Rectangle((Width - ThumbWidth) / 2, top, ThumbWidth, thumbHeight);
    }

    private static GraphicsPath CreateRoundedPath(Rectangle bounds, float radius)
    {
        GraphicsPath path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, radius, radius, 180, 90);
        path.AddArc(bounds.Right - radius, bounds.Y, radius, radius, 270, 90);
        path.AddArc(bounds.Right - radius, bounds.Bottom - radius, radius, radius, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - radius, radius, radius, 90, 90);
        path.CloseFigure();
        return path;
    }
}
