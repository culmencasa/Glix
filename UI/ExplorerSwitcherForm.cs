using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace Glix;

/// <summary>
/// 仿 Windows 11 任务切换器的资源管理器窗口切换器：网格卡片，支持键盘导航与滚动。
/// </summary>
internal sealed class ExplorerSwitcherForm : Form
{
    #region 字段与常量

    private const int OuterPadX = 22;
    private const int OuterPadY = 18;
    private const int HeaderHeight = 10;
    private const int FooterHeight = 78;
    private const int TileGap = 12;
    private const int TileWidth = 192;
    private const int TileHeight = 212;
    private const int PreviewTop = 36;
    private const int PreviewHeight = 148;
    private const int TileRadius = 10;
    private const int ScrollBarWidth = 12;
    private const int AnchorGap = 8;
    private const int MinVisibleRows = 1;
    private const int MaxVisibleRows = 4;
    private const int ThumbnailRetentionMs = 8000;

    private static readonly Color PanelColor = Color.FromArgb(21, 28, 44);
    private static readonly Color PanelBorderColor = Color.FromArgb(44, 55, 75);
    private static readonly Color TileColor = Color.FromArgb(27, 36, 54);
    private static readonly Color TileHoverColor = Color.FromArgb(34, 45, 68);
    private static readonly Color TilePressedColor = Color.FromArgb(52, 88, 152);
    private static readonly Color FocusColor = Color.FromArgb(76, 141, 255);
    private static readonly Color TextColor = Color.FromArgb(242, 244, 248);
    private static readonly Color SubTextColor = Color.FromArgb(138, 148, 166);
    private static readonly Color CloseTextColor = Color.FromArgb(205, 210, 220);
    private static readonly Color CloseHoverColor = Color.FromArgb(232, 17, 35);

    private static readonly (string Text, bool IsKey)[] FooterFirstRow =
    {
        ("Tab", true), ("切换焦点", false), ("shift+tab", true), ("反向切换", false), ("Enter", true), ("切换窗口", false)
    };

    private readonly Font _tileFont = new Font("Segoe UI", 9f, FontStyle.Bold);
    private readonly Font _hintFont = new Font("Segoe UI", 8f);
    private readonly CancellationTokenSource _loadCancellation = new CancellationTokenSource();
    private readonly System.Windows.Forms.Timer _loadTimer = new System.Windows.Forms.Timer();
    private readonly System.Windows.Forms.Timer _thumbnailTimer = new System.Windows.Forms.Timer();
    private readonly List<SwitcherTile> _tiles = new List<SwitcherTile>();
    private readonly List<IntPtr> _thumbnails = new List<IntPtr>();
    private readonly Dictionary<IntPtr, Bitmap> _icons;
    private readonly Panel _tilePanel = new Panel();
    private readonly ThinScrollBar _scrollBar = new ThinScrollBar(PanelColor);
    private IReadOnlyList<ExplorerWindow> _windows;
    private Bitmap _folderIcon;
    private Thread? _loadThread;
    private Dictionary<IntPtr, Bitmap>? _pendingIcons;
    private Bitmap? _pendingFolderIcon;
    private IReadOnlyList<ExplorerWindow>? _pendingWindows;
    private volatile bool _loadReady;
    private bool _disposed;
    private int _tileWidth = TileWidth;
    private int _columns = 1;
    private int _rows = 1;
    private int _visibleRows = 1;
    private int _scrollOffset;
    private int _selectedIndex = -1;
    private IntPtr _windowHandle;
    private IntPtr _previousForeground;
    private Rectangle _targetPosition;
    private PlacementContext _placement;

    #endregion

    #region 构造函数

    /// <summary>
    /// 使用已固定的窗口顺序创建切换器。
    /// </summary>
    /// <param name="windows">按展示顺序排列的资源管理器窗口。</param>
    public ExplorerSwitcherForm(IReadOnlyList<ExplorerWindow> windows)
    {
        _windows = windows;
        _folderIcon = CreateFallbackFolderIcon();
        _icons = CreatePlaceholderIcons(windows, _folderIcon);

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        BackColor = PanelColor;
        Text = string.Empty;
        Icon = AppIcon.Create();
        DoubleBuffered = true;
        KeyPreview = true;

        Click += OnBackdropClicked;
        _tilePanel.Click += OnBackdropClicked;
        _tilePanel.MouseWheel += OnTilePanelMouseWheel;
        _scrollBar.ValueChanged += OnScrollBarValueChanged;
        Controls.Add(_tilePanel);
        Controls.Add(_scrollBar);

        BuildLayout(MinVisibleRows);

        // 先创建句柄，使首次显示无需等待外壳图标与 DWM 初始化。
        CreateControl();
        _windowHandle = Handle;

        _loadTimer.Interval = 30;
        _loadTimer.Tick += OnLoadTimerTick;
        _loadTimer.Start();

        _thumbnailTimer.Interval = ThumbnailRetentionMs;
        _thumbnailTimer.Tick += OnThumbnailTimerTick;

        StartIconLoad(windows);
    }

    #endregion

    #region 公共方法

    /// <summary>
    /// 刷新窗口列表并重建卡片。
    /// </summary>
    /// <param name="windows">新的资源管理器窗口列表。</param>
    public void Update(IReadOnlyList<ExplorerWindow> windows)
    {
        _thumbnailTimer.Stop();
        UnregisterThumbnails();
        _windows = windows;

        foreach (Bitmap icon in _icons.Values)
        {
            icon.Dispose();
        }

        _icons.Clear();

        Dictionary<IntPtr, Bitmap> icons = ExplorerIconResolver.Resolve(windows, _folderIcon);

        foreach (KeyValuePair<IntPtr, Bitmap> pair in icons)
        {
            _icons[pair.Key] = pair.Value;
        }

        BuildLayout(_visibleRows);
    }

    /// <summary>
    /// 将切换器显示在触发按钮下方并显示。
    /// </summary>
    /// <param name="anchor">按钮的屏幕矩形，为空时居中显示。</param>
    /// <param name="hostWindow">按钮所属窗口的句柄，用于确定目标显示器的缩放比例。</param>
    public void Present(Rectangle anchor, IntPtr hostWindow)
    {
        IntPtr foreground = NativeMethods.GetForegroundWindow();
        if (foreground != _windowHandle)
        {
            _previousForeground = foreground;
        }

        _scrollOffset = 0;
        _thumbnailTimer.Stop();
        PreparePlacement(anchor, hostWindow);
        ApplyTargetPosition();

        if (!Visible)
        {
            Show();
            Invalidate(true);
            Update();
        }

        // 跨显示器时系统会重算缩放，按当前 DPI 重新落定布局并校正位置。
        ApplyLayoutMetrics();
        RecalculateTargetPosition();
        ApplyTargetPosition();

        ForceForeground(_windowHandle);

        NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

        if (_thumbnails.Count != _windows.Count || _thumbnails.Contains(IntPtr.Zero))
        {
            RegisterThumbnails();
        }
        else
        {
            SetThumbnailsVisible(true);
        }

        NativeMethods.DwmFlush();
        UpdateThumbnailProperties();
    }

    /// <summary>
    /// 将选中项移动到下一个卡片，循环回绕。供 Ctrl+Tab 导航使用。
    /// </summary>
    public void MoveNext()
    {
        SelectTileWrapped(_selectedIndex + 1);
    }

    /// <summary>
    /// 激活当前选中项对应的资源管理器窗口并关闭切换器。供松开 Ctrl 时提交使用。
    /// </summary>
    public void ActivateSelected()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _windows.Count)
        {
            return;
        }

        ActivateWindow(_windows[_selectedIndex].Handle);
    }

    /// <summary>
    /// 切换器隐藏时通知宿主，便于暂停手势触发。
    /// </summary>
    public event Action? Hidden;

    /// <summary>
    /// 判断物理屏幕坐标是否落在切换器窗口内。
    /// </summary>
    /// <param name="point">物理屏幕坐标。</param>
    /// <returns>命中切换器返回 <c>true</c>。</returns>
    public bool ContainsScreenPoint(Point point)
    {
        if (_windowHandle == IntPtr.Zero || !NativeMethods.GetWindowRect(_windowHandle, out NativeMethods.RECT rect))
        {
            return false;
        }

        return point.X >= rect.Left && point.X < rect.Right && point.Y >= rect.Top && point.Y < rect.Bottom;
    }

    /// <summary>
    /// 隐藏切换器，缩略图随同一窗口一并隐藏。
    /// </summary>
    public void HideAll()
    {
        HideAll(true);
    }

    private void HideAll(bool restoreForeground)
    {
        // 保留缩略图句柄，仅切换可见性并等待 DWM 完成合成，避免快速切换时反复注册产生残影。
        SetThumbnailsVisible(false);
        NativeMethods.DwmFlush();
        Invalidate(true);
        Update();
        Hide();

        // 延迟释放：缓存期内再次弹出可直接复用，超时才真正注销缩略图。
        _thumbnailTimer.Stop();
        _thumbnailTimer.Start();

        foreach (SwitcherTile tile in _tiles)
        {
            tile.ResetPressed();
        }

        if (restoreForeground && _previousForeground != IntPtr.Zero && NativeMethods.IsWindow(_previousForeground))
        {
            NativeMethods.SetForegroundWindow(_previousForeground);
        }

        Hidden?.Invoke();
    }

    #endregion

    #region 私有方法

    private void OnThumbnailTimerTick(object? sender, EventArgs e)
    {
        _thumbnailTimer.Stop();

        if (Visible)
        {
            return;
        }

        UnregisterThumbnails();
    }

    private void RegisterThumbnails()
    {
        UnregisterThumbnails();

        if (!IsHandleCreated)
        {
            return;
        }

        foreach (ExplorerWindow window in _windows)
        {
            IntPtr thumbnail = IntPtr.Zero;

            if (NativeMethods.IsWindow(window.Handle) &&
                NativeMethods.DwmRegisterThumbnail(Handle, window.Handle, out thumbnail) == 0)
            {
                _thumbnails.Add(thumbnail);
            }
            else
            {
                _thumbnails.Add(IntPtr.Zero);
            }
        }

        UpdateThumbnailProperties();
    }

    private void UnregisterThumbnails()
    {
        foreach (IntPtr thumbnail in _thumbnails)
        {
            if (thumbnail != IntPtr.Zero)
            {
                NativeMethods.DwmUnregisterThumbnail(thumbnail);
            }
        }

        _thumbnails.Clear();
    }

    /// <summary>
    /// 统一设置所有缩略图的可见性。
    /// </summary>
    /// <param name="visible">是否可见。</param>
    private void SetThumbnailsVisible(bool visible)
    {
        if (!IsHandleCreated)
        {
            return;
        }

        NativeMethods.DWM_THUMBNAIL_PROPERTIES properties = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
        {
            DwFlags = NativeMethods.DWM_TNP_VISIBLE,
            FVisible = visible
        };

        foreach (IntPtr thumbnail in _thumbnails)
        {
            if (thumbnail != IntPtr.Zero)
            {
                NativeMethods.DwmUpdateThumbnailProperties(thumbnail, ref properties);
            }
        }
    }

    private void UpdateThumbnailProperties()
    {
        if (!IsHandleCreated)
        {
            return;
        }

        Point clientOrigin = PointToScreen(Point.Empty);
        Rectangle viewport = GetViewportRect(clientOrigin);

        for (int index = 0; index < _thumbnails.Count && index < _tiles.Count; index++)
        {
            IntPtr thumbnail = _thumbnails[index];

            if (thumbnail == IntPtr.Zero)
            {
                continue;
            }

            SwitcherTile tile = _tiles[index];
            Point topLeft = tile.PointToScreen(new Point(8, PreviewTop));
            Point bottomRight = tile.PointToScreen(new Point(tile.Width - 8, PreviewTop + PreviewHeight));
            int left = topLeft.X - clientOrigin.X;
            int top = topLeft.Y - clientOrigin.Y;
            int width = bottomRight.X - topLeft.X;
            int height = bottomRight.Y - topLeft.Y;

            NativeMethods.DWM_THUMBNAIL_PROPERTIES properties = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
            {
                DwFlags = NativeMethods.DWM_TNP_RECTDESTINATION | NativeMethods.DWM_TNP_VISIBLE,
                RcDestination = new NativeMethods.RECT
                {
                    Left = left,
                    Top = top,
                    Right = left + width,
                    Bottom = top + height
                },
                Opacity = 255,
                FVisible = viewport.Contains(new Rectangle(left, top, width, height)),
                FSourceClientAreaOnly = false
            };
            NativeMethods.DwmUpdateThumbnailProperties(thumbnail, ref properties);
        }
    }

    /// <summary>
    /// 获取卡片可视区域在客户区内的物理像素矩形。
    /// </summary>
    /// <param name="clientOrigin">窗口客户区原点的屏幕坐标。</param>
    /// <returns>可视区域的物理像素矩形。</returns>
    private Rectangle GetViewportRect(Point clientOrigin)
    {
        Point panelOrigin = _tilePanel.PointToScreen(Point.Empty);
        Point panelBottomRight = _tilePanel.PointToScreen(new Point(_tilePanel.Width, _tilePanel.Height));

        return new Rectangle(
            panelOrigin.X - clientOrigin.X,
            panelOrigin.Y - clientOrigin.Y,
            panelBottomRight.X - panelOrigin.X,
            panelBottomRight.Y - panelOrigin.Y);
    }

    private void OnScrollBarValueChanged(object? sender, EventArgs e)
    {
        _scrollOffset = _scrollBar.Value;
        PositionTiles();
        UpdateThumbnailProperties();
    }

    private void BuildLayout(int visibleRows)
    {
        SuspendLayout();

        int count = _windows.Count;
        _columns = count <= 2 ? count : count <= 4 ? 2 : count <= 9 ? 3 : 4;
        _rows = (count + _columns - 1) / _columns;
        _visibleRows = Math.Clamp(visibleRows, MinVisibleRows, Math.Max(MinVisibleRows, _rows));

        foreach (SwitcherTile tile in _tiles)
        {
            _tilePanel.Controls.Remove(tile);
            tile.Dispose();
        }

        _tiles.Clear();
        _selectedIndex = -1;

        for (int index = 0; index < count; index++)
        {
            SwitcherTile tile = new SwitcherTile(this, _windows[index], index);
            _tiles.Add(tile);
            _tilePanel.Controls.Add(tile);
        }

        ResumeLayout(false);
        ApplyLayoutMetrics();
        SelectTile(0);
    }

    /// <summary>
    /// 按当前行数与卡片宽度重新计算窗口尺寸及各区域几何位置。
    /// </summary>
    private void ApplyLayoutMetrics()
    {
        bool scrollable = _rows > _visibleRows;
        int scrollbarSpace = scrollable ? ScrollBarWidth + 1 : 0;

Rectangle workArea = _placement.WorkArea.IsEmpty
            ? GetWorkArea(new Rectangle(Cursor.Position, Size.Empty))
            : _placement.WorkArea;
        int maxWidth = workArea.Width - 40;
        _tileWidth = TileWidth;

        int naturalWidth = OuterPadX * 2 + _columns * TileWidth + (_columns - 1) * TileGap + scrollbarSpace;

        if (naturalWidth > maxWidth)
        {
            _tileWidth = Math.Max(120, (maxWidth - OuterPadX * 2 - (_columns - 1) * TileGap - scrollbarSpace) / _columns);
        }

        int width = OuterPadX * 2 + _columns * _tileWidth + (_columns - 1) * TileGap + scrollbarSpace;
        width = Math.Max(width, MeasureFooterWidth() + 40);

        int panelHeight = _visibleRows * TileHeight + (_visibleRows - 1) * TileGap;

        ClientSize = new Size(
            width,
            OuterPadY * 2 + HeaderHeight + panelHeight + FooterHeight);

        _tilePanel.Location = new Point(0, OuterPadY + HeaderHeight);
        _tilePanel.Size = new Size(ClientSize.Width - scrollbarSpace, panelHeight);
        _tilePanel.BackColor = PanelColor;

        _scrollBar.Visible = scrollable;
        _scrollBar.Step = TileHeight + TileGap;
        _scrollBar.Location = new Point(ClientSize.Width - ScrollBarWidth - 1, _tilePanel.Top);
        _scrollBar.Size = new Size(ScrollBarWidth, panelHeight);

        foreach (SwitcherTile tile in _tiles)
        {
            tile.Size = new Size(_tileWidth, TileHeight);
        }

        ApplyTilePositions();
    }

    /// <summary>
    /// 测量底部第一行提示所需的宽度，用作窗口宽度下限。
    /// </summary>
    /// <returns>提示文字占用的像素宽度。</returns>
    private int MeasureFooterWidth()
    {
        using Bitmap bitmap = new Bitmap(1, 1);
        using Graphics graphics = Graphics.FromImage(bitmap);

        int width = 0;

        foreach ((string text, bool isKey) in FooterFirstRow)
        {
            width += (int)graphics.MeasureString(text, _hintFont).Width + (isKey ? 17 : 10);
        }

        return width;
    }

    private void ApplyTilePositions()
    {
        int contentHeight = _rows * TileHeight + (_rows - 1) * TileGap;
        int maxOffset = Math.Max(0, contentHeight - _tilePanel.Height);

        _scrollBar.SetRange(maxOffset, _tilePanel.Height, _scrollOffset);
        _scrollOffset = _scrollBar.Value;
        PositionTiles();
    }

    /// <summary>
    /// 按当前滚动偏移量摆放所有卡片。
    /// </summary>
    private void PositionTiles()
    {
        int rowStep = TileHeight + TileGap;

        for (int index = 0; index < _tiles.Count; index++)
        {
            int column = index % _columns;
            int row = index / _columns;
            int x = OuterPadX + column * (_tileWidth + TileGap);
            int y = row * rowStep - _scrollOffset;

            _tiles[index].Location = new Point(x, y);
        }
    }

    /// <summary>
    /// 根据锚点位置计算可见行数与目标屏幕坐标，全部使用物理像素。
    /// </summary>
    /// <param name="anchor">按钮的屏幕矩形，为空时居中显示。</param>
    /// <param name="hostWindow">按钮所属窗口句柄，用于确定目标显示器的缩放比例。</param>
    private void PreparePlacement(Rectangle anchor, IntPtr hostWindow)
    {
        float scale = GetScale(hostWindow);
        int chrome = OuterPadY * 2 + HeaderHeight + FooterHeight;
        int rowStep = TileHeight + TileGap;

        if (anchor.IsEmpty)
        {
            NativeMethods.GetCursorPos(out NativeMethods.POINT cursor);
            Rectangle cursorArea = GetWorkArea(new Rectangle(cursor.X, cursor.Y, 1, 1));
            _placement = new PlacementContext(Rectangle.Empty, cursorArea, false, scale);

            int fitRows = FitRows(cursorArea.Height - AnchorGap * 2, scale, chrome, rowStep);
            BuildLayoutForPlacement(Math.Clamp(fitRows, MinVisibleRows, MaxVisibleRows));
            RecalculateTargetPosition();

            return;
        }

        Rectangle workArea = GetWorkArea(anchor);
        int belowSpace = workArea.Bottom - (anchor.Bottom + AnchorGap);
        int aboveSpace = anchor.Top - workArea.Top - AnchorGap;
        int belowRows = FitRows(belowSpace, scale, chrome, rowStep);
        int aboveRows = FitRows(aboveSpace, scale, chrome, rowStep);

        int visibleRows;
        bool placeAbove;

        if (belowRows >= MinVisibleRows)
        {
            visibleRows = belowRows;
            placeAbove = false;
        }
        else if (aboveRows >= MinVisibleRows)
        {
            visibleRows = aboveRows;
            placeAbove = true;
        }
        else
        {
            visibleRows = MinVisibleRows;
            placeAbove = false;
        }

        visibleRows = Math.Clamp(visibleRows, MinVisibleRows, Math.Min(MaxVisibleRows, Math.Max(MinVisibleRows, _rows)));

        _placement = new PlacementContext(anchor, workArea, placeAbove, scale);
        BuildLayoutForPlacement(visibleRows);
        RecalculateTargetPosition();
    }

    /// <summary>
    /// 按放置结果决定可见行数，必要时重建卡片。
    /// </summary>
    /// <param name="visibleRows">期望的可见行数，为零时沿用当前行数。</param>
    private void BuildLayoutForPlacement(int visibleRows = 0)
    {
        if (visibleRows <= 0)
        {
            visibleRows = _visibleRows;
        }

        if (visibleRows != _visibleRows)
        {
            BuildLayout(visibleRows);
        }
    }

    /// <summary>
    /// 依据窗口的实际物理尺寸重新计算目标屏幕坐标。
    /// </summary>
    private void RecalculateTargetPosition()
    {
        Size physicalSize = GetPhysicalSize();
        Rectangle workArea = _placement.WorkArea;

        if (_placement.Anchor.IsEmpty)
        {
            int centeredLeft = workArea.Left + (workArea.Width - physicalSize.Width) / 2;
            int centeredTop = workArea.Top + (workArea.Height - physicalSize.Height) / 2;
            _targetPosition = new Rectangle(centeredLeft, centeredTop, 0, 0);

            return;
        }

        Rectangle anchor = _placement.Anchor;
        int left = anchor.Left + (anchor.Width - physicalSize.Width) / 2;
        int top = _placement.PlaceAbove
            ? anchor.Top - AnchorGap - physicalSize.Height
            : anchor.Bottom + AnchorGap;

        left = Math.Clamp(left, workArea.Left, Math.Max(workArea.Left, workArea.Right - physicalSize.Width));
        top = Math.Clamp(top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - physicalSize.Height));

        _targetPosition = new Rectangle(left, top, 0, 0);
    }

    /// <summary>
    /// 获取切换器当前的物理尺寸。
    /// </summary>
    /// <returns>物理像素尺寸。</returns>
    private Size GetPhysicalSize()
    {
        if (IsHandleCreated && NativeMethods.GetWindowRect(_windowHandle, out NativeMethods.RECT rect))
        {
            return new Size(rect.Right - rect.Left, rect.Bottom - rect.Top);
        }

        return new Size(
            (int)Math.Round(Width * _placement.Scale),
            (int)Math.Round(Height * _placement.Scale));
    }

    private void ApplyTargetPosition()
    {
        if (!IsHandleCreated)
        {
            return;
        }

        NativeMethods.SetWindowPos(_windowHandle, NativeMethods.HWND_TOPMOST,
            _targetPosition.Left, _targetPosition.Top, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    /// <summary>
    /// 计算指定物理空间内可容纳的卡片行数。
    /// </summary>
    /// <param name="space">可用物理像素高度。</param>
    /// <param name="scale">目标显示器的缩放比例。</param>
    /// <param name="chrome">除卡片外的固定逻辑高度。</param>
    /// <param name="rowStep">单行卡片占用的逻辑高度。</param>
    /// <returns>可容纳的行数，可能为负数。</returns>
    private static int FitRows(int space, float scale, int chrome, int rowStep)
    {
        if (space <= 0)
        {
            return -1;
        }

        float logicalSpace = space / Math.Max(0.1f, scale);
        return (int)Math.Floor((logicalSpace - chrome) / rowStep);
    }

    /// <summary>
    /// 获取指定物理矩形所在显示器的工作区。
    /// </summary>
    /// <param name="rect">物理屏幕矩形。</param>
    /// <returns>工作区的物理像素矩形。</returns>
    private static Rectangle GetWorkArea(Rectangle rect)
    {
        NativeMethods.RECT native = new NativeMethods.RECT
        {
            Left = rect.Left,
            Top = rect.Top,
            Right = rect.Right,
            Bottom = rect.Bottom
        };

        IntPtr monitor = NativeMethods.MonitorFromRect(native, NativeMethods.MONITOR_DEFAULTTONEAREST);

        if (monitor != IntPtr.Zero)
        {
            NativeMethods.MONITORINFO info = new NativeMethods.MONITORINFO
            {
                CbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>()
            };

            if (NativeMethods.GetMonitorInfo(monitor, ref info))
            {
                return new Rectangle(
                    info.RcWork.Left,
                    info.RcWork.Top,
                    info.RcWork.Right - info.RcWork.Left,
                    info.RcWork.Bottom - info.RcWork.Top);
            }
        }

        return Screen.FromRectangle(rect).WorkingArea;
    }

    /// <summary>
    /// 获取目标显示器的缩放比例。
    /// </summary>
    /// <param name="hostWindow">参考窗口句柄，为空时使用系统缩放比例。</param>
    /// <returns>相对 96 DPI 的缩放比例。</returns>
    private static float GetScale(IntPtr hostWindow)
    {
        uint dpi = hostWindow != IntPtr.Zero
            ? NativeMethods.GetDpiForWindow(hostWindow)
            : NativeMethods.GetDpiForSystem();

        return dpi <= 0 ? 1f : dpi / 96f;
    }

    private void SelectTile(int index)
    {
        if (_tiles.Count == 0)
        {
            return;
        }

        // 方向键导航不循环：越界时保持当前选中项。
        if (index < 0 || index >= _tiles.Count)
        {
            return;
        }

        if (index == _selectedIndex)
        {
            return;
        }

        if (_selectedIndex >= 0)
        {
            _tiles[_selectedIndex].IsSelected = false;
            _tiles[_selectedIndex].Invalidate();
        }

        _selectedIndex = index;
        _tiles[_selectedIndex].IsSelected = true;
        _tiles[_selectedIndex].Invalidate();
        EnsureTileVisible(index);
    }

    /// <summary>
    /// 以循环方式移动选中项，供 Tab 与 Ctrl+Tab 导航使用。
    /// </summary>
    /// <param name="index">目标索引，越界时回绕到另一端。</param>
    private void SelectTileWrapped(int index)
    {
        if (_tiles.Count == 0)
        {
            return;
        }

        if (index < 0)
        {
            index = _tiles.Count - 1;
        }
        else if (index >= _tiles.Count)
        {
            index = 0;
        }

        SelectTile(index);
    }

    /// <summary>
    /// 若选中卡片不在可视行内，则滚动到包含该卡片的一页。
    /// </summary>
    /// <param name="index">卡片索引。</param>
    private void EnsureTileVisible(int index)
    {
        if (_rows <= _visibleRows)
        {
            return;
        }

        int rowStep = TileHeight + TileGap;
        int row = index / _columns;
        int firstRow = _scrollOffset / rowStep;
        int lastRow = firstRow + _visibleRows - 1;

        if (row < firstRow)
        {
            SetScrollOffset(row * rowStep);
        }
        else if (row > lastRow)
        {
            SetScrollOffset((row - _visibleRows + 1) * rowStep);
        }
    }

    private void SetScrollOffset(int offset)
    {
        _scrollBar.Value = offset;
    }

    private static Region CreateRoundedRegion(int width, int height, float radius)
    {
        using GraphicsPath path = new GraphicsPath();
        path.AddArc(0, 0, radius, radius, 180, 90);
        path.AddArc(width - radius, 0, radius, radius, 270, 90);
        path.AddArc(width - radius, height - radius, radius, radius, 0, 90);
        path.AddArc(0, height - radius, radius, radius, 90, 90);
        path.CloseFigure();

        return new Region(path);
    }

    private static Dictionary<IntPtr, Bitmap> CreatePlaceholderIcons(IReadOnlyList<ExplorerWindow> windows, Bitmap fallback)
    {
        Dictionary<IntPtr, Bitmap> icons = new Dictionary<IntPtr, Bitmap>();

        foreach (ExplorerWindow window in windows)
        {
            icons[window.Handle] = new Bitmap(fallback);
        }

        return icons;
    }

    private void StartIconLoad(IReadOnlyList<ExplorerWindow> windows)
    {
        _loadThread = new Thread(() => LoadIcons(windows))
        {
            IsBackground = true,
            Name = "Glix.SwitcherIconLoad"
        };
        _loadThread.SetApartmentState(ApartmentState.STA);
        _loadThread.Start();
    }

    private void LoadIcons(IReadOnlyList<ExplorerWindow> windows)
    {
        Bitmap? folderIcon = null;
        Dictionary<IntPtr, Bitmap>? icons = null;

        try
        {
            if (_loadCancellation.IsCancellationRequested)
            {
                return;
            }

            folderIcon = GetFolderIcon();

            if (_loadCancellation.IsCancellationRequested)
            {
                return;
            }

            icons = ExplorerIconResolver.Resolve(windows, folderIcon);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // 外壳图标解析失败时沿用占位内容，切换器仍可正常显示。
        }

        if (_loadCancellation.IsCancellationRequested)
        {
            DisposeIconSet(folderIcon, icons);

            return;
        }

        _pendingFolderIcon = folderIcon;
        _pendingIcons = icons;
        _pendingWindows = windows;
        _loadReady = true;
    }

    private void OnLoadTimerTick(object? sender, EventArgs e)
    {
        if (!_loadReady)
        {
            return;
        }

        _loadReady = false;
        _loadTimer.Stop();

        Bitmap? folderIcon = _pendingFolderIcon;
        Dictionary<IntPtr, Bitmap>? icons = _pendingIcons;
        IReadOnlyList<ExplorerWindow>? windows = _pendingWindows;

        _pendingFolderIcon = null;
        _pendingIcons = null;
        _pendingWindows = null;

        ApplyLoadedIcons(folderIcon, icons, windows);
    }

    private void ApplyLoadedIcons(Bitmap? folderIcon, Dictionary<IntPtr, Bitmap>? icons, IReadOnlyList<ExplorerWindow>? windows)
    {
        if (folderIcon is null || icons is null || !ReferenceEquals(_windows, windows))
        {
            DisposeIconSet(folderIcon, icons);

            return;
        }

        _folderIcon.Dispose();
        _folderIcon = folderIcon;

        foreach (Bitmap icon in _icons.Values)
        {
            icon.Dispose();
        }

        _icons.Clear();

        foreach (KeyValuePair<IntPtr, Bitmap> pair in icons)
        {
            _icons[pair.Key] = pair.Value;
        }

        foreach (SwitcherTile tile in _tiles)
        {
            tile.Invalidate();
        }
    }

    private static void DisposeIconSet(Bitmap? folderIcon, Dictionary<IntPtr, Bitmap>? icons)
    {
        folderIcon?.Dispose();

        if (icons is null)
        {
            return;
        }

        foreach (Bitmap icon in icons.Values)
        {
            icon.Dispose();
        }

        icons.Clear();
    }

    private void DisposePendingIcons()
    {
        Bitmap? folderIcon = _pendingFolderIcon;
        Dictionary<IntPtr, Bitmap>? icons = _pendingIcons;

        _pendingFolderIcon = null;
        _pendingIcons = null;
        _pendingWindows = null;

        DisposeIconSet(folderIcon, icons);
    }

    private static Bitmap GetFolderIcon()
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Glix");
        Directory.CreateDirectory(path);
        NativeMethods.SHFILEINFO info = new NativeMethods.SHFILEINFO();
        IntPtr result = NativeMethods.SHGetFileInfo(
            path,
            NativeMethods.FILE_ATTRIBUTE_DIRECTORY,
            ref info,
            (uint)Marshal.SizeOf<NativeMethods.SHFILEINFO>(),
            NativeMethods.SHGFI_ICON | NativeMethods.SHGFI_SMALLICON);

        if (result != IntPtr.Zero && info.HIcon != IntPtr.Zero)
        {
            try
            {
                using Icon icon = Icon.FromHandle(info.HIcon);
                Bitmap bitmap = icon.ToBitmap();

                return new Bitmap(bitmap, new Size(28, 28));
            }
            finally
            {
                NativeMethods.DestroyIcon(info.HIcon);
            }
        }

        return CreateFallbackFolderIcon();
    }

    private static Bitmap CreateFallbackFolderIcon()
    {
        Bitmap bitmap = new Bitmap(28, 28, PixelFormat.Format32bppArgb);

        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.Transparent);

            using Brush brush = new SolidBrush(Color.FromArgb(240, 190, 70));
            graphics.FillRectangle(brush, 2, 9, 24, 16);
            graphics.FillRectangle(brush, 2, 5, 10, 5);

            using Pen pen = new Pen(Color.FromArgb(170, 130, 40));
            graphics.DrawRectangle(pen, 2, 9, 24, 16);
        }

        return bitmap;
    }

    private static void ForceForeground(IntPtr handle)
    {
        IntPtr foreground = NativeMethods.GetForegroundWindow();
        uint foregroundThread = NativeMethods.GetWindowThreadProcessId(foreground, out _);
        uint currentThread = NativeMethods.GetCurrentThreadId();
        bool attached = false;

        if (foregroundThread != currentThread)
        {
            attached = NativeMethods.AttachThreadInput(currentThread, foregroundThread, true);
        }

        try
        {
            NativeMethods.BringWindowToTop(handle);
            NativeMethods.SetForegroundWindow(handle);
        }
        finally
        {
            if (attached)
            {
                NativeMethods.AttachThreadInput(currentThread, foregroundThread, false);
            }
        }
    }

    private void ActivateWindow(IntPtr handle)
    {
        if (!NativeMethods.IsWindow(handle))
        {
            return;
        }

        // 先隐藏并清屏，再激活目标窗口，避免切换器以 topmost 姿态在目标窗口上多留一帧。
        HideAll(false);

        if (NativeMethods.IsIconic(handle))
        {
            NativeMethods.ShowWindow(handle, NativeMethods.SW_RESTORE);
        }

        ForceForeground(handle);
    }

    private void CloseWindow(IntPtr handle)
    {
        if (NativeMethods.IsWindow(handle))
        {
            NativeMethods.PostMessage(handle, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }

        HideAll();
    }

    #endregion

    #region 嵌套类型

    private sealed class SwitcherTile : Panel
    {
        private readonly ExplorerSwitcherForm _owner;
        private readonly ExplorerWindow _window;
        private readonly int _index;
        private readonly CloseButton _close;
        private bool _pressed;

        public SwitcherTile(ExplorerSwitcherForm owner, ExplorerWindow window, int index)
        {
            _owner = owner;
            _window = window;
            _index = index;

            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);

            _close = new CloseButton
            {
                Location = new Point(Width - 28, 6),
                Size = new Size(20, 20),
                Visible = false
            };
            Controls.Add(_close);

            MouseEnter += (_, _) => _owner.SelectTile(_index);
            Click += (_, _) => _owner.ActivateWindow(_window.Handle);
            _close.Click += (_, _) => _owner.CloseWindow(_window.Handle);
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool IsSelected { get; set; }

        /// <summary>
        /// 清除按下状态，避免切换器隐藏期间鼠标释放事件丢失导致下次显示时残留。
        /// </summary>
        public void ResetPressed()
        {
            if (!_pressed)
            {
                return;
            }

            _pressed = false;
            Invalidate();
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            Region = CreateRoundedRegion(Width, Height, TileRadius);
            _close.Location = new Point(Width - 28, 6);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Color background;

            if (_pressed)
            {
                background = TilePressedColor;
            }
            else if (IsSelected)
            {
                background = TileHoverColor;
            }
            else
            {
                background = TileColor;
            }

            e.Graphics.Clear(background);

            using (Pen border = new Pen(IsSelected ? FocusColor : PanelBorderColor, 2f))
            {
                using GraphicsPath path = new GraphicsPath();
                path.AddArc(1, 1, TileRadius, TileRadius, 180, 90);
                path.AddArc(Width - TileRadius - 1, 1, TileRadius, TileRadius, 270, 90);
                path.AddArc(Width - TileRadius - 1, Height - TileRadius - 1, TileRadius, TileRadius, 0, 90);
                path.AddArc(1, Height - TileRadius - 1, TileRadius, TileRadius, 90, 90);
                path.CloseFigure();
                e.Graphics.DrawPath(border, path);
            }

            e.Graphics.DrawImage(_owner._icons[_window.Handle], new Rectangle(9, 9, 14, 14));

            using (Brush text = new SolidBrush(TextColor))
            {
                e.Graphics.DrawString(_window.Title, _owner._tileFont, text, new Rectangle(28, 7, Width - 56, 22));

                string number = (_index + 1).ToString();
                SizeF numberSize = e.Graphics.MeasureString(number, _owner._tileFont);
                float x = (Width - numberSize.Width) / 2f;
                float y = PreviewTop + PreviewHeight + 4f;
                e.Graphics.DrawString(number, _owner._tileFont, text, x, y);
            }

            _close.Visible = IsSelected;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);

            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            _pressed = true;
            Capture = true;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);

            if (!_pressed)
            {
                return;
            }

            _pressed = false;
            Capture = false;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);

            if (_pressed)
            {
                _pressed = false;
                Invalidate();
            }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            _owner.ScrollByWheel(e.Delta);
        }
    }

    private readonly record struct PlacementContext(Rectangle Anchor, Rectangle WorkArea, bool PlaceAbove, float Scale);

    private sealed class CloseButton : Button
    {
        public CloseButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
            FlatStyle = FlatStyle.Flat;
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            BackColor = CloseHoverColor;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            BackColor = Color.Transparent;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(BackColor);

            using Pen pen = new Pen(BackColor == CloseHoverColor ? Color.White : CloseTextColor, 1.5f);
            e.Graphics.DrawLine(pen, 6, 6, Width - 6, Height - 6);
            e.Graphics.DrawLine(pen, Width - 6, 6, 6, Height - 6);
        }
    }

    #endregion

    #region 事件重写

    private void OnBackdropClicked(object? sender, EventArgs e)
    {
        HideAll();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);

        using (Pen border = new Pen(PanelBorderColor, 1f))
        {
            e.Graphics.DrawRectangle(border, 1, 1, Width - 3, Height - 3);
        }

        DrawFooter(e.Graphics);
    }

    private void DrawFooter(Graphics graphics)
    {
        int top = Height - FooterHeight + 6;
        DrawFooterRow(graphics, top, FooterFirstRow);
        DrawFooterRow(graphics, top + 22, ("Esc", true), ("关闭", false));
        DrawFooterRow(graphics, top + 44, ("点击空白区域关闭", false));
    }

    private void DrawFooterRow(Graphics graphics, int y, params (string Text, bool IsKey)[] items)
    {
        int width = 0;

        foreach ((string text, bool isKey) in items)
        {
            width += (int)graphics.MeasureString(text, _hintFont).Width + (isKey ? 17 : 10);
        }

        int x = (Width - width) / 2;

        foreach ((string text, bool isKey) in items)
        {
            if (isKey)
            {
                DrawKey(graphics, ref x, y, text);
            }
            else
            {
                DrawHint(graphics, ref x, y, text);
            }
        }
    }

    private void DrawKey(Graphics graphics, ref int x, int y, string text)
    {
        SizeF size = graphics.MeasureString(text, _hintFont);
        int width = (int)size.Width + 12;

        using (Brush brush = new SolidBrush(PanelBorderColor))
        {
            graphics.FillRectangle(brush, x, y, width, 18);
        }

        using (Brush brush = new SolidBrush(TextColor))
        {
            graphics.DrawString(text, _hintFont, brush, x + 6, y + 3);
        }

        x += width + 5;
    }

    private void DrawHint(Graphics graphics, ref int x, int y, string text)
    {
        using Brush brush = new SolidBrush(SubTextColor);
        graphics.DrawString(text, _hintFont, brush, x, y + 3);
        x += (int)graphics.MeasureString(text, _hintFont).Width + 10;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        ScrollByWheel(e.Delta);
    }

    private void OnTilePanelMouseWheel(object? sender, MouseEventArgs e)
    {
        ScrollByWheel(e.Delta);
    }

    private void ScrollByWheel(int delta)
    {
        if (_rows <= _visibleRows || delta == 0)
        {
            return;
        }

        int direction = delta > 0 ? -1 : 1;
        _scrollBar.ScrollBy(direction * (TileHeight + TileGap));
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // Ctrl+Tab 由全局键盘钩子统一处理，避免与导航会话重复移动选中项。
        if ((keyData & Keys.Control) != 0 && keyData == (Keys.Tab | Keys.Control))
        {
            return true;
        }

        if (keyData == Keys.Tab)
        {
            SelectTileWrapped(_selectedIndex + 1);

            return true;
        }

        if (keyData == (Keys.Tab | Keys.Shift))
        {
            SelectTileWrapped(_selectedIndex - 1);

            return true;
        }

        if (keyData == Keys.Right)
        {
            SelectTile(_selectedIndex + 1);

            return true;
        }

        if (keyData == Keys.Left)
        {
            SelectTile(_selectedIndex - 1);

            return true;
        }

        if (keyData == Keys.Down)
        {
            SelectTile(_selectedIndex + _columns);

            return true;
        }

        if (keyData == Keys.Up)
        {
            SelectTile(_selectedIndex - _columns);

            return true;
        }

        if (keyData == Keys.Enter)
        {
            ActivateWindow(_windows[_selectedIndex].Handle);

            return true;
        }

        if (keyData == Keys.Escape)
        {
            HideAll();

            return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    #endregion

    #region 释放

    /// <summary>
    /// 释放缩略图、图标与字体资源。
    /// </summary>
    /// <param name="disposing">是否释放托管资源。</param>
    protected override void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        if (disposing)
        {
            _disposed = true;
            _loadCancellation.Cancel();
            _loadTimer.Stop();

            Thread? loadThread = _loadThread;

            if (loadThread is not null && loadThread.IsAlive && !ReferenceEquals(loadThread, Thread.CurrentThread))
            {
                if (!loadThread.Join(TimeSpan.FromSeconds(2)))
                {
                    // 超时后不释放后台线程仍可能访问的资源，交由进程退出回收。
                    base.Dispose(disposing);

                    return;
                }
            }

_loadTimer.Dispose();
        _thumbnailTimer.Stop();
        _thumbnailTimer.Dispose();
        _loadCancellation.Dispose();
        DisposePendingIcons();
        UnregisterThumbnails();

            foreach (Bitmap icon in _icons.Values)
            {
                icon.Dispose();
            }

            _icons.Clear();
            _folderIcon.Dispose();
            _tileFont.Dispose();
            _hintFont.Dispose();
        }

        base.Dispose(disposing);
    }

    #endregion
}
