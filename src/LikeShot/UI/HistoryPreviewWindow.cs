using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using LikeShot.Capture;

namespace LikeShot.UI;

/// <summary>
/// 历史截图的查看窗：整张图按窗口大小铺开，滚轮或底部按钮缩放，按住图片拖动平移。
/// 这里只负责「看清楚」；复制、另存和重新标注仍走历史库和设置页原来的出口。
/// </summary>
internal sealed class HistoryPreviewWindow : Window
{
    private const double MinZoom = 0.1;
    private const double MaxZoom = 8.0;

    private readonly HistoryEntry _entry;
    private BitmapSource? _image;
    private readonly Action<HistoryEntry>? _onReplay;
    private readonly Image _view;
    private readonly Grid _stage;
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly TranslateTransform _pan = new();
    private readonly TextBlock _zoomText = new();
    private readonly TextBlock _status = new();

    private bool _fit = true;
    private bool _dragging;
    private Point _dragStart;
    private double _panStartX;
    private double _panStartY;
    private double _fitScale = 1;

    public HistoryPreviewWindow(HistoryEntry entry, BitmapSource image, Window owner,
        Action<HistoryEntry>? onReplay = null)
    {
        _entry = entry;
        _image = image;
        _onReplay = onReplay;

        Title = "查看截图 · LikeShot";
        Width = 1000;
        Height = 760;
        MinWidth = 620;
        MinHeight = 460;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Owner = owner;
        ShowInTaskbar = false;
        Background = Brush(Color.FromRgb(0x1E, 0x20, 0x24));
        Foreground = Brush(Color.FromRgb(0xF2, 0xF3, 0xF5));
        FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI, Microsoft YaHei UI");
        FontSize = 13;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });

        _view = new Image
        {
            Source = _image,
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
            IsHitTestVisible = false
        };
        var transform = new TransformGroup();
        transform.Children.Add(_scale);
        transform.Children.Add(_pan);
        _view.RenderTransform = transform;

        _stage = new Grid
        {
            ClipToBounds = true,
            Background = Brush(Color.FromRgb(0x11, 0x13, 0x18))
        };
        _stage.Children.Add(_view);
        _stage.MouseWheel += OnWheel;
        _stage.MouseLeftButtonDown += OnStageDown;
        _stage.MouseLeftButtonUp += OnStageUp;
        _stage.MouseMove += OnStageMove;
        _stage.LostMouseCapture += (_, _) => EndDrag();

        Content = BuildRoot();
        Loaded += (_, _) =>
        {
            UpdateFitScale();
            Fit();
            Focus();
        };
        SizeChanged += (_, _) =>
        {
            UpdateFitScale();
            if (_fit) ResetFitTransform();
            UpdateZoomLabel();
        };
        PreviewKeyDown += OnKeyDown;
        Closed += (_, _) =>
        {
            _view.Source = null;
            _image = null;
            // 预览窗这个尺寸一开就是几十 MB 的位图和渲染缓冲，关掉后等空闲优先级再收一次，
            // 把工作集还给系统；只靠 GC 的话任务管理器里的数字会长期挂在峰值。
            CaptureController.ScheduleSettle();
        };
    }

    private UIElement BuildRoot()
    {
        var root = new Border
        {
            Background = Brush(Color.FromRgb(0x1E, 0x20, 0x24)),
            BorderBrush = Brush(Color.FromRgb(0x3A, 0x3F, 0x46)),
            BorderThickness = new Thickness(1)
        };
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(58) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(54) });
        grid.Children.Add(BuildHeader());
        Grid.SetRow(_stage, 1);
        grid.Children.Add(_stage);
        grid.Children.Add(BuildFooter());
        Grid.SetRow((FrameworkElement)grid.Children[2], 2);
        root.Child = grid;
        return root;
    }

    private UIElement BuildHeader()
    {
        var header = new Grid
        {
            Background = Brush(Color.FromRgb(0x24, 0x27, 0x2C)),
            Margin = new Thickness(0)
        };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(22, 0, 0, 0)
        };
        titleStack.Children.Add(new TextBlock
        {
            Text = "查看截图",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brush(Color.FromRgb(0xF5, 0xF6, 0xF8))
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = $"{_entry.Time:yyyy-MM-dd HH:mm:ss}  ·  {_entry.Source}  ·  {_entry.Width}×{_entry.Height}",
            FontSize = 11.5,
            Foreground = Brush(Color.FromRgb(0x9A, 0xA3, 0xAF)),
            Margin = new Thickness(0, 3, 0, 0)
        });
        header.Children.Add(titleStack);

        var close = ToolButton("exit", "", "关闭 (Esc)", Close);
        close.Margin = new Thickness(0, 12, 12, 0);
        close.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(close, 1);
        header.Children.Add(close);

        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && FindAncestor<Button>(source) != null) return;
            if (e.ChangedButton != MouseButton.Left) return;
            try { DragMove(); } catch (InvalidOperationException) { /* 窗口已经进入关闭流程 */ }
        };
        return header;
    }

    private UIElement BuildFooter()
    {
        var footer = new Border
        {
            Background = Brush(Color.FromRgb(0x24, 0x27, 0x2C)),
            BorderBrush = Brush(Color.FromRgb(0x3A, 0x3F, 0x46)),
            BorderThickness = new Thickness(0, 1, 0, 0)
        };
        var grid = new Grid { Margin = new Thickness(14, 0, 14, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _status.Text = "滚轮缩放，按住图片拖动";
        _status.FontSize = 11.5;
        _status.Foreground = Brush(Color.FromRgb(0x9A, 0xA3, 0xAF));
        _status.VerticalAlignment = VerticalAlignment.Center;
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        grid.Children.Add(_status);

        var zoomBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        zoomBar.Children.Add(ToolButton("zoom-out", "", "缩小 (-)", () => SetZoom(_scale.ScaleX / 1.25)));
        _zoomText.Text = "100%";
        _zoomText.Width = 54;
        _zoomText.FontSize = 11.5;
        _zoomText.TextAlignment = TextAlignment.Center;
        _zoomText.VerticalAlignment = VerticalAlignment.Center;
        _zoomText.Foreground = Brush(Color.FromRgb(0xD7, 0xDB, 0xE1));
        zoomBar.Children.Add(_zoomText);
        zoomBar.Children.Add(ToolButton("zoom-in", "", "放大 (+)", () => SetZoom(_scale.ScaleX * 1.25)));
        zoomBar.Children.Add(new Border { Width = 8 });
        zoomBar.Children.Add(ToolButton("fit", "适应窗口", "适应窗口 (0)", Fit));
        zoomBar.Children.Add(ToolButton(null, "1:1", "按原始像素显示 (1)", ActualSize));
        Grid.SetColumn(zoomBar, 1);
        grid.Children.Add(zoomBar);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        actions.Children.Add(ToolButton("copy", "复制", "复制原图到剪贴板 (Ctrl+C)", CopyImage));
        actions.Children.Add(ToolButton("save", "另存为", "另存为文件", SaveAs));
        if (_onReplay != null) actions.Children.Add(ToolButton("edit", "重新标注", "把这张图放回截图层继续标注", Replay));
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        footer.Child = grid;
        return footer;
    }

    private static Button ToolButton(string? iconKey, string text, string tooltip, Action action)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        if (iconKey != null)
        {
            content.Children.Add(new Border
            {
                Child = Glyph(iconKey, Color.FromRgb(0xD7, 0xDB, 0xE1), 14),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, text.Length > 0 ? 6 : 0, 0)
            });
        }
        if (text.Length > 0)
            content.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            });

        var button = new Button
        {
            Content = content,
            Height = 30,
            MinWidth = text.Length == 0 ? 30 : 0,
            Padding = new Thickness(8, 0, 8, 0),
            Margin = new Thickness(2, 0, 2, 0),
            Background = Brush(Color.FromRgb(0x2B, 0x2E, 0x34)),
            BorderBrush = Brush(Color.FromRgb(0x40, 0x45, 0x4D)),
            BorderThickness = new Thickness(1),
            Foreground = Brush(Color.FromRgb(0xE8, 0xEA, 0xED)),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Focusable = false
        };
        button.Click += (_, _) => action();
        button.MouseEnter += (_, _) => button.Background = Brush(Color.FromRgb(0x3A, 0x3E, 0x45));
        button.MouseLeave += (_, _) => button.Background = Brush(Color.FromRgb(0x2B, 0x2E, 0x34));
        return button;
    }

    private static FrameworkElement Glyph(string key, Color color, double size)
    {
        var canvas = new Canvas { Width = size, Height = size };
        var brush = Brush(color);
        if (Icons.StrokePaths.TryGetValue(key, out var stroke))
            canvas.Children.Add(new System.Windows.Shapes.Path
            {
                Data = Icons.Parse(stroke, size),
                Stroke = brush,
                StrokeThickness = 1.5,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            });
        if (Icons.FillPaths.TryGetValue(key, out var fill))
            canvas.Children.Add(new System.Windows.Shapes.Path { Data = Icons.Parse(fill, size), Fill = brush });
        return canvas;
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0) return;
        SetZoom(_scale.ScaleX * (e.Delta > 0 ? 1.15 : 1 / 1.15));
        e.Handled = true;
    }

    private void OnStageDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (e.ClickCount == 2)
        {
            Fit();
            return;
        }
        _dragging = true;
        _dragStart = e.GetPosition(_stage);
        _panStartX = _pan.X;
        _panStartY = _pan.Y;
        _stage.CaptureMouse();
        _stage.Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    private void OnStageMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var point = e.GetPosition(_stage);
        _pan.X = _panStartX + point.X - _dragStart.X;
        _pan.Y = _panStartY + point.Y - _dragStart.Y;
    }

    private void OnStageUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) EndDrag();
    }

    private void EndDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        _stage.ReleaseMouseCapture();
        _stage.Cursor = Cursors.Arrow;
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Close();
                e.Handled = true;
                break;
            case Key.Add or Key.OemPlus:
                SetZoom(_scale.ScaleX * 1.25);
                e.Handled = true;
                break;
            case Key.Subtract or Key.OemMinus:
                SetZoom(_scale.ScaleX / 1.25);
                e.Handled = true;
                break;
            case Key.D0 or Key.NumPad0:
                Fit();
                e.Handled = true;
                break;
            case Key.D1 or Key.NumPad1:
                ActualSize();
                e.Handled = true;
                break;
            case Key.C when Keyboard.Modifiers.HasFlag(ModifierKeys.Control):
                CopyImage();
                e.Handled = true;
                break;
        }
    }

    private void SetZoom(double target)
    {
        _fit = false;
        double value = Math.Clamp(target, MinZoom, MaxZoom);
        _scale.ScaleX = value;
        _scale.ScaleY = value;
        UpdateZoomLabel();
    }

    private void Fit()
    {
        _fit = true;
        ResetFitTransform();
        UpdateZoomLabel();
    }

    private void ResetFitTransform()
    {
        _scale.ScaleX = 1;
        _scale.ScaleY = 1;
        _pan.X = 0;
        _pan.Y = 0;
    }

    private void ActualSize()
    {
        UpdateFitScale();
        if (_fitScale <= 0.0001) return;
        SetZoom(1 / _fitScale);
        _pan.X = 0;
        _pan.Y = 0;
    }

    private void UpdateFitScale()
    {
        if (_stage == null || _image == null) return;
        double imageW = _image.PixelWidth * 96.0 / Math.Max(1, _image.DpiX);
        double imageH = _image.PixelHeight * 96.0 / Math.Max(1, _image.DpiY);
        double stageW = _stage.ActualWidth;
        double stageH = _stage.ActualHeight;
        if (imageW <= 0 || imageH <= 0 || stageW <= 0 || stageH <= 0)
        {
            _fitScale = 1;
            return;
        }
        _fitScale = Math.Min(1, Math.Min(stageW / imageW, stageH / imageH));
    }

    private void UpdateZoomLabel()
    {
        if (_zoomText == null) return;
        double percent = _fitScale * _scale.ScaleX * 100;
        _zoomText.Text = $"{percent:0}%";
    }

    private void CopyImage()
    {
        var full = HistoryStore.Shared.LoadFull(_entry) ?? _image!;
        var error = Exporter.TryCopyImage(full);
        SetStatus(error == null ? "已复制原图到剪贴板。" : $"复制失败：{error}", error != null);
    }

    private void SaveAs()
    {
        var full = HistoryStore.Shared.LoadFull(_entry) ?? _image!;
        var path = Exporter.SaveDialog(full, App.Config, out var error);
        SetStatus(error != null ? $"保存失败：{error}"
            : path == null ? "已取消保存。"
            : $"已另存为 {path}", error != null);
    }

    private void Replay()
    {
        if (_onReplay == null) return;
        Close();
        _onReplay(_entry);
    }

    private void SetStatus(string text, bool bad)
    {
        _status.Text = text;
        _status.Foreground = Brush(bad ? SettingsTheme.Bad : Color.FromRgb(0x9A, 0xA3, 0xAF));
    }

    internal double ZoomForTest => _fitScale * _scale.ScaleX;
    internal void ZoomInForTest() => SetZoom(_scale.ScaleX * 1.25);
    internal void ZoomOutForTest() => SetZoom(_scale.ScaleX / 1.25);
    internal void FitForTest() => Fit();

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node != null)
        {
            if (node is T match) return match;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    private static SolidColorBrush Brush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
