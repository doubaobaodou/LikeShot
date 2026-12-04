using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

using System.Windows.Media.Imaging;
using LikeShot.Capture;
using LikeShot.Drawing;
using LikeShot.Native;

namespace LikeShot.UI;

/// <summary>
/// 一屏一个覆盖层。层内所有绘制坐标先用「物理像素」表达，再由一个
/// 平移+缩放变换映射到这台显示器的 DIP，所以 3200×2000 @175% 上也是逐像素对齐的。
/// </summary>
public sealed class CaptureOverlay : Window
{
    private readonly CaptureSession _session;
    private readonly Display _display;
    private readonly RenderHost _host;
    private readonly Canvas _chrome;
    private readonly ToolbarStrip _toolbar;
    private TextBox? _textEditor;
    private Point _textAnchor;
    private TextAnnotation? _editingText;
    private bool _pickingColor;   // 吸管模式：下一次点击屏幕就是取色
    private Border _propBar = null!;
    private TextBlock _propSizeText = null!;
    private Slider _propRadius = null!;
    private TextBlock _propRadiusValue = null!;
    private CheckBox _propShadow = null!;

    public CaptureOverlay(CaptureSession session, Display display)
    {
        _session = session;
        _display = display;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        AllowsTransparency = false;
        Background = Brushes.Black;
        Cursor = Cursors.Cross;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;

        var rect = display.DIPWindowRect;
        Left = rect.X;
        Top = rect.Y;
        Width = rect.Width;
        Height = rect.Height;

        _host = new RenderHost(this);
        _chrome = new Canvas { IsHitTestVisible = true };
        _toolbar = new ToolbarStrip(session, display) { Visibility = Visibility.Collapsed };
        _chrome.Children.Add(_toolbar);
        _toolbar.ColorPickRequested += () => _pickingColor = true;
        // 状态行会把工具栏撑高，撑高之后要立刻重挑落点，不然多出来那截会被窗口底边裁掉。
        _toolbar.RepositionRequested += PositionToolbar;
        BuildPropBar();

        var root = new Grid();
        root.Children.Add(_host);
        root.Children.Add(_chrome);
        Content = root;

        session.Changed += OnSessionChanged;
        session.TextPlacementRequested += PlaceTextEditor;
        session.TextEditRequested += EditTextEditor;

        MouseLeftButtonDown += OnMouseDown;
        MouseRightButtonDown += OnRightDown;
        MouseMove += OnMove;
        MouseLeftButtonUp += OnUp;
        MouseRightButtonUp += OnUp;
        KeyDown += OnKeyDownLocal;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Tab) e.Handled = true; };
    }

    public CaptureSession Session => _session;
    public Display DisplayInfo => _display;
    public double Scale => _display.Scale;

    /// <summary>自检用：工具栏此刻可不可见、落在哪儿、多宽多高。</summary>
    internal Visibility ToolbarVisibilityForTest => _toolbar.Visibility;
    internal Point ToolbarPositionForTest => new(Canvas.GetLeft(_toolbar), Canvas.GetTop(_toolbar));
    internal Size ToolbarSizeForTest => new(_toolbar.NaturalWidth, _toolbar.NaturalHeight);

    public void FinishSetup()
    {
        Title = "LikeShot 截图";
        Show();
        var hwnd = new WindowInteropHelper(this).Handle;
        // 只置顶，不加 WS_EX_TOOLWINDOW：ShowInTaskbar=false 已经够干净，
        // 而 TOOLWINDOW 会让截图层从窗口枚举里消失，自动化测试抓不到它。
        Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
        // 置顶只保证盖得住，不保证键盘归我们：前台还留在原来那个窗口上时，
        // Enter / Esc / Delete 全打在别人身上，看着就是「截了图但按什么都没反应」。
        Win32.ForceForeground(hwnd);
        Focusable = true;
        Activate();
        Keyboard.Focus(this);
    }

    public Point ToPhysical(Point dip) =>
        new(dip.X * _display.Scale + _display.Bounds.X, dip.Y * _display.Scale + _display.Bounds.Y);

    public Rect ToDip(Int32Rect physical) =>
        new((physical.X - _display.Bounds.X) / _display.Scale,
           (physical.Y - _display.Bounds.Y) / _display.Scale,
            physical.Width / _display.Scale,
            physical.Height / _display.Scale);

    /// <summary>
    /// 工具栏归不归这一层。归属不再靠「锚点落在本屏」判断——选区被拖出屏幕左侧/底侧时，
    /// 下方锚点整个落在桌面外，所有覆盖层都会判「不归我」，工具栏就整条消失了。
    /// 现在先看下方锚点落在哪台屏，落空就按「选区在哪台屏上可见面积最大」定归属。
    /// </summary>
    public bool OwnsToolbarAnchor =>
        _session.HasSelection &&
        ToolbarHostFor(_session.FinalRect(), _session.Displays) is { } host &&
        host.Index == _display.Index;

    internal static Display? ToolbarHostFor(Int32Rect selection, IReadOnlyList<Display> displays)
    {
        var below = new Point(selection.X, selection.Y + selection.Height + 10);
        foreach (var d in displays)
            // 下方锚点落在这台屏、且选区在这台屏上真的露着，才把工具栏交给它。
            // 只认锚点不认交集的话，选区贴着上屏底边时，锚点会掉进下屏那一条缝里，
            // 工具栏跟着被派到一块根本看不见选区的屏上，等于又消失了。
            if (d.Contains((int)below.X, (int)below.Y) && Intersect(selection, d.Bounds).Width > 0)
                return d;

        // 下方没地方：取可见面积最大的那台显示器。两边都用同一份矩形算，
        // 各层得出来的赢家必然只有一个，不会两台屏同时挂一条工具栏。
        Display? best = null;
        long bestArea = 0;
        foreach (var d in displays)
        {
            var visible = Intersect(selection, d.Bounds);
            long area = (long)visible.Width * visible.Height;
            if (area > bestArea) { bestArea = area; best = d; }
        }
        return best;
    }

    /// <summary>选区落在本屏里的那一段；整块都在屏外时返回空矩形。</summary>
    private Int32Rect VisibleSelection() => Intersect(_session.FinalRect(), _display.Bounds);

    internal static Int32Rect Intersect(Int32Rect a, Int32Rect b)
    {
        int left = Math.Max(a.X, b.X), top = Math.Max(a.Y, b.Y);
        int right = Math.Min(a.Right(), b.Right()), bottom = Math.Min(a.Bottom(), b.Bottom());
        return right <= left || bottom <= top
            ? Int32Rect.Empty
            : new Int32Rect(left, top, right - left, bottom - top);
    }

    /// <summary>
    /// 工具栏落位：下方 → 上方 → 压进可见选区底边内侧，最后一档再夹回屏内。
    /// 入参是「可见那一段」，所以选区一半在屏外时照样能算出屏内的合法位置。
    /// internal 供自检直测，不用开真窗口。
    /// </summary>
    internal static Rect ToolbarPlacement(Rect visibleDip, Size toolbar, Size screen)
    {
        double left = Math.Clamp(visibleDip.Right - toolbar.Width, 4,
            Math.Max(4, screen.Width - toolbar.Width - 4));
        double maxTop = Math.Max(4, screen.Height - toolbar.Height - 4);
        double below = visibleDip.Bottom + 10;
        double above = visibleDip.Top - toolbar.Height - 8;
        double inside = visibleDip.Bottom - 1 - toolbar.Height - 8;
        double top = below + toolbar.Height <= screen.Height - 4 ? below
            : above >= 4 ? above
            : Math.Clamp(inside, 4, maxTop);
        return new Rect(left, Math.Clamp(top, 4, maxTop), toolbar.Width, toolbar.Height);
    }

    private void OnSessionChanged()
    {
        Dispatcher.Invoke(() =>
        {
            _host.InvalidateVisual();
            PositionToolbar();
            PositionPropBar();
        });
    }

    // ---------- 选区属性条：尺寸 + 圆角 + 阴影 ----------

    private void BuildPropBar()
    {
        _propSizeText = new TextBlock
        {
            FontSize = 12.5,
            Foreground = Theme.Brush(Theme.LoupeText),
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 72
        };
        _propRadius = new Slider
        {
            Minimum = 0,
            Maximum = 32,
            Width = 90,
            VerticalAlignment = VerticalAlignment.Center,
            IsMoveToPointEnabled = true,
            Style = ToolbarStrip.SliderStyle()
        };
        _propRadius.ValueChanged += (_, e) =>
            _session.SetCornerRadius((int)Math.Round(e.NewValue, MidpointRounding.AwayFromZero));
        _propRadiusValue = new TextBlock
        {
            FontSize = 12,
            Foreground = Theme.Brush(Theme.LoupeText),
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 18,
            TextAlignment = TextAlignment.Center
        };
        _propShadow = MakeShadowCheck();
        _propShadow.Click += (_, _) => _session.SetDropShadow(_propShadow.IsChecked == true);

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(_propSizeText);
        row.Children.Add(new TextBlock
        {
            Text = "圆角",
            FontSize = 11.5,
            Foreground = Theme.Brush(Theme.LoupeMuted),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 6, 0)
        });
        row.Children.Add(_propRadius);
        row.Children.Add(_propRadiusValue);
        row.Children.Add(new TextBlock
        {
            Text = "阴影",
            FontSize = 11.5,
            Foreground = Theme.Brush(Theme.LoupeMuted),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 6, 0)
        });
        row.Children.Add(_propShadow);

        _propBar = new Border
        {
            Background = Theme.Brush(Theme.LoupeBackground),
            BorderBrush = Theme.Brush(Theme.BarBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 5, 10, 5),
            Child = row,
            Visibility = Visibility.Collapsed
        };
        _chrome.Children.Add(_propBar);
    }

    private void PositionPropBar()
    {
        if (!_session.HasSelection || _toolbar.Visibility != Visibility.Visible)
        {
            _propBar.Visibility = Visibility.Collapsed;
            return;
        }

        var sel = _session.FinalRect();
        _propSizeText.Text = $"{sel.Width} × {sel.Height}";
        if ((int)Math.Round(_propRadius.Value, MidpointRounding.AwayFromZero) != _session.CornerRadiusDp)
            _propRadius.Value = _session.CornerRadiusDp;
        _propRadiusValue.Text = _session.CornerRadiusDp.ToString();
        _propShadow.IsChecked = _session.DropShadow;

        // 按可见那一段落位：选区被拖出屏幕左边/底边时，整块选区的坐标会把属性条带到屏外。
        var visible = VisibleSelection();
        if (visible.Width <= 0 || visible.Height <= 0) { _propBar.Visibility = Visibility.Collapsed; return; }
        var dip = _display.ToDip(visible.X, visible.Y);
        double screenW = _display.Bounds.Width / _display.Scale;
        double screenH = _display.Bounds.Height / _display.Scale;
        _propBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double w = _propBar.DesiredSize.Width, h = _propBar.DesiredSize.Height;
        double left = Math.Clamp(dip.X, 4, Math.Max(4, screenW - w - 4));
        double top = dip.Y - h - 8;
        if (top < 4) top = dip.Y + 8;
        // 工具栏在上方那一档会和属性条抢同一个位置：属性条再往上让一层。
        double toolbarTop = Canvas.GetTop(_toolbar);
        if (_toolbar.Visibility == Visibility.Visible && toolbarTop + _toolbar.NaturalHeight <= dip.Y)
            top = Math.Min(top, toolbarTop - h - 6);
        top = Math.Clamp(top, 4, Math.Max(4, screenH - h - 4));
        Canvas.SetLeft(_propBar, left);
        Canvas.SetTop(_propBar, top);
        _propBar.Visibility = Visibility.Visible;
    }

    /// <summary>属性条上的勾选框，和设置窗口那款同一画法，尺寸缩到 15。</summary>
    private static CheckBox MakeShadowCheck()
    {
        var style = new Style(typeof(CheckBox));
        var template = new ControlTemplate(typeof(CheckBox));
        var box = new FrameworkElementFactory(typeof(Border));
        box.Name = "box";
        box.SetValue(Border.WidthProperty, 15.0);
        box.SetValue(Border.HeightProperty, 15.0);
        box.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
        box.SetValue(Border.BackgroundProperty, Theme.Brush(Colors.White));
        box.SetValue(Border.BorderBrushProperty, Theme.Brush(Color.FromRgb(0x8A, 0x8A, 0x8A)));
        box.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        box.SetValue(Border.VerticalAlignmentProperty, VerticalAlignment.Center);

        var check = new FrameworkElementFactory(typeof(TextBlock));
        check.Name = "check";
        check.SetValue(TextBlock.TextProperty, "\uE73E");
        check.SetValue(TextBlock.FontFamilyProperty, new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"));
        check.SetValue(TextBlock.FontSizeProperty, 9.0);
        check.SetValue(TextBlock.ForegroundProperty, Theme.Brush(Colors.White));
        check.SetValue(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        check.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        check.SetValue(TextBlock.MarginProperty, new Thickness(0, 1, 0, 0));
        check.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        box.AppendChild(check);
        template.VisualTree = box;

        var isChecked = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
        isChecked.Setters.Add(new Setter(Border.BackgroundProperty, Theme.Brush(Theme.Accent), "box"));
        isChecked.Setters.Add(new Setter(Border.BorderBrushProperty, Theme.Brush(Theme.Accent), "box"));
        isChecked.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "check"));
        template.Triggers.Add(isChecked);

        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        style.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Hand));
        return new CheckBox { Style = style, VerticalAlignment = VerticalAlignment.Center };
    }

    private void PositionToolbar()
    {
        var visible = VisibleSelection();
        if (!_session.HasSelection || visible.Width <= 0 || visible.Height <= 0 || !OwnsToolbarAnchor)
        {
            _toolbar.Visibility = Visibility.Collapsed;
            return;
        }

        double scale = _display.Scale;
        var screen = new Size(_display.Bounds.Width / scale, _display.Bounds.Height / scale);
        var visibleDip = new Rect(
            (visible.X - _display.Bounds.X) / scale,
            (visible.Y - _display.Bounds.Y) / scale,
            visible.Width / scale,
            visible.Height / scale);
        // 先让它可见再量：Collapsed 状态下 Measure 会给 0，按 0 宽算出来的落点
        // 会偏出一整个工具栏的宽度，要等下一次鼠标移动才修正。
        _toolbar.Visibility = Visibility.Visible;
        var place = ToolbarPlacement(visibleDip, new Size(_toolbar.NaturalWidth, _toolbar.NaturalHeight), screen);
        Canvas.SetLeft(_toolbar, place.X);
        Canvas.SetTop(_toolbar, place.Y);
        _toolbar.Visibility = Visibility.Visible;
    }

    // ---------- 输入 ----------

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        var p = ToPhysical(e.GetPosition(this));

        // 吸管模式：这一下点哪儿，色就从哪儿来，然后交还给工具栏。
        if (_pickingColor)
        {
            var picked = _session.Snapshot.PixelAt((int)p.X, (int)p.Y);
            if (picked.A == 0) picked = Colors.Black;
            _session.SetColor(picked);
            _pickingColor = false;
            e.Handled = true;
            return;
        }

        _session.PointerDown(p, LeftOrRight.Left);
        // 用户已经动手改东西了，上一条回执就该收起来，不然红色错误会一直挂着。
        _toolbar.ClearStatus();
        if (e.ClickCount == 2) _session.DoubleClick(p);
        _host.InvalidateVisual();
    }

    private void OnRightDown(object sender, MouseButtonEventArgs e)
    {
        _session.PointerDown(ToPhysical(e.GetPosition(this)), LeftOrRight.Right);
        _host.InvalidateVisual();
        e.Handled = true;
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        var p = ToPhysical(e.GetPosition(this));
        _session.PointerMove(p);
        UpdateCursor(p);
        _host.InvalidateVisual();
    }

    private void OnUp(object sender, MouseButtonEventArgs e)
    {
        var p = ToPhysical(e.GetPosition(this));
        _session.PointerUp(p);
        _host.InvalidateVisual();
        if (e.ChangedButton == MouseButton.Right && _session.RightClickWasEmpty) ShowContextMenu(p);
    }

    private void ShowContextMenu(Point physical)
    {
        var menu = BuildContextMenu();
        menu.PlacementTarget = this;
        menu.Placement = PlacementMode.RelativePoint;
        menu.HorizontalOffset = (physical.X - _display.Bounds.X) / _display.Scale;
        menu.VerticalOffset = (physical.Y - _display.Bounds.Y) / _display.Scale;
        menu.IsOpen = true;
    }

    /// <summary>
    /// 截图层的右键菜单。和托盘同一个 MenuCard 样式——以前这里是系统默认菜单，
    /// 白底直角没图标，和工具栏、托盘摆在一起像两个程序。自检也直接开这一份，
    /// 保证看版式时走的不是另一套代码。
    /// </summary>
    internal ContextMenu BuildContextMenu()
    {
        var menu = MenuCard.New();
        menu.Items.Add(MenuCard.Item("finish", "完成截图", () => _session.Finish(CopyMode.Clipboard), "双击 / Enter"));
        menu.Items.Add(MenuCard.Item("save", "保存", () => _session.Finish(CopyMode.File), "Ctrl+S"));
        menu.Items.Add(MenuCard.Item("nail", "钉在桌面上", () => _session.Finish(CopyMode.Pin)));
        menu.Items.Add(MenuCard.Sep());
        menu.Items.Add(MenuCard.Item("camera", "重新选择截图区域", () => _session.ResetSelection()));
        menu.Items.Add(MenuCard.Item("undo", "撤销编辑", () => _session.Undo(), "Ctrl+Z"));
        menu.Items.Add(MenuCard.Sep());
        menu.Items.Add(MenuCard.Item("exit", "退出截图", () => _session.Exit(), "Esc", red: true));
        return menu;
    }

    private void OnKeyDownLocal(object sender, KeyEventArgs e)
    {
        // 键盘在任何一个输入框手里时都归打字的人：不只是文字编辑框，
        // 取色器的 RGB 输入框里按 Backspace 是删数字——不能让它变成「删掉选中的标注」，
        // 也不能把按键吞了让框里的字删不掉。
        if (_textEditor != null || Keyboard.FocusedElement is TextBox) return;
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        if (_session.OnKeyDown(e.Key, ctrl, shift)) e.Handled = true;
    }

    private void UpdateCursor(Point physical)
    {
        if (_pickingColor) { Cursor = Cursors.Cross; return; }
        if (!_session.HasSelection) { Cursor = Cursors.Cross; return; }

        // 选中内容的手柄优先于一切：它压在选择区的边框手柄之上，两者挨得很近时先想用户要改谁。
        int itemHandle = _session.HitItemHandle(physical);
        if (itemHandle >= 0) { Cursor = ResizeCursor(itemHandle); return; }
        if (_session.OverItem(physical)) { Cursor = Cursors.SizeAll; return; }
        if (_session.Tool != ToolKind.None) { Cursor = _session.Tool == ToolKind.Text ? Cursors.IBeam : Cursors.Cross; return; }

        // 手柄点和四条边框线都给缩放光标，边框外一 needle 的容差也算数。
        int handle = _session.HitHandle(physical);
        if (handle >= 0) { Cursor = ResizeCursor(handle); return; }

        // 选区外是死区：已有选区时点外面什么也不会发生（要重选走右键菜单），
        // 再挂十字只会让人以为还能拉一个新框。箭头才是实话。
        if (!_session.Inside(physical)) { Cursor = Cursors.Arrow; return; }
        Cursor = Cursors.SizeAll;
    }

    /// <summary>自检用：直接试某个物理坐标该出什么光标，不用真的挪鼠标。</summary>
    internal void UpdateCursorForTest(Point physical) => UpdateCursor(physical);

    private static Cursor ResizeCursor(int handle) => handle switch
    {
        0 or 4 => Cursors.SizeNWSE,
        2 or 6 => Cursors.SizeNESW,
        1 or 5 => Cursors.SizeNS,
        3 or 7 => Cursors.SizeWE,
        _ => Cursors.Arrow
    };

    // ---------- 文字工具 ----------

    private void PlaceTextEditor(Point physical)
    {
        if (!_display.Contains((int)physical.X, (int)physical.Y)) return;
        OpenTextEditor(physical, "", _session.Color, _session.FontSize, editTarget: null);
    }

    /// <summary>取证用：不经真实鼠标，直接把字框开起来，好拍它那份右键菜单。</summary>
    internal void OpenTextEditorForTest(Point physical) =>
        OpenTextEditor(physical, "选中这段字试试右键", _session.Color, _session.FontSize, editTarget: null);

    internal System.Windows.Controls.ContextMenu? TextEditorMenuForTest => _textEditor?.ContextMenu;

    /// <summary>双击已有文字：原字先藏起来，编辑框里垫着旧内容，Enter 替换、Esc 不动。</summary>
    private void EditTextEditor(TextAnnotation target)
    {
        OpenTextEditor(target.Position, target.Text, target.Color, target.FontSize, editTarget: target);
    }

    private void OpenTextEditor(Point physical, string initial, Color color, int fontSizePx, TextAnnotation? editTarget)
    {
        CommitTextEditor();

        var dip = _display.ToDip((int)physical.X, (int)physical.Y);
        _textAnchor = physical;
        _editingText = editTarget;
        if (_editingText != null) _editingText.Hidden = true;
        _textEditor = new TextBox
        {
            Text = initial,
            AcceptsReturn = true,
            Background = new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)),
            Foreground = new SolidColorBrush(color),
            BorderBrush = new SolidColorBrush(color),
            BorderThickness = new Thickness(1, 1, 0, 0),
            FontFamily = new FontFamily("Microsoft YaHei, Segoe UI"),
            FontSize = fontSizePx / _display.Scale,
            Padding = new Thickness(0),
            MinWidth = 24,
            MaxWidth = Math.Max(24, _display.Bounds.Width / _display.Scale - dip.X - 8)
        };
        _textEditor.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { CommitTextEditor(discard: true); e.Handled = true; }
            else if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
            {
                CommitTextEditor();
                e.Handled = true;
            }
        };
        var textMenu = MenuCard.TextMenu(_textEditor);
        textMenu.PlacementTarget = _textEditor;
        _textEditor.ContextMenu = textMenu;
        // 右键只归字框：不拦的话一次右键连截图层的菜单也会一起弹出来。
        _textEditor.PreviewMouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            textMenu.IsOpen = true;
        };
        _chrome.Children.Add(_textEditor);
        Canvas.SetLeft(_textEditor, dip.X);
        Canvas.SetTop(_textEditor, dip.Y - fontSizePx / _display.Scale * 0.12);
        _textEditor.Focus();
        _textEditor.SelectAll();   // 双击改字：进来就全选，直接打字就替换
    }

    private void CommitTextEditor(bool discard = false)
    {
        if (_textEditor == null) return;
        var text = _textEditor.Text.TrimEnd('\r', '\n');
        _chrome.Children.Remove(_textEditor);
        _textEditor = null;
        var target = _editingText;
        _editingText = null;
        if (target != null)
        {
            target.Hidden = false;   // 不管改没改成，旧字都放回来
            if (!discard && text.Length > 0) _session.UpdateText(target, text);
        }
        else if (!discard && text.Length > 0)
        {
            _session.AddText(text, _textAnchor);
        }
        // 不把工具弹回「无」：QQ 落完字文字工具保持选中，点一下就能继续放下一个。
    }

    internal void CommitPendingText() => CommitTextEditor();

    /// <summary>把出图结果写在工具栏下面那句回执上；bad 时红字，旁边可以挂一个补救动作。</summary>
    internal void ShowStatus(string text, bool bad, string? actionLabel = null, Action? action = null)
        => Dispatcher.Invoke(() => _toolbar.ShowStatus(text, bad, actionLabel, action));

    internal void ClearStatus() => Dispatcher.Invoke(_toolbar.ClearStatus);

    /// <summary>
    /// 弹系统对话框期间把遮罩层收起来：截图层是 topmost，模态框会被它压住，
    /// 收起来又不销毁窗口，用户取消之后原样回到刚才的选区。
    /// </summary>
    internal void SetDialogVisible(bool visible) => Dispatcher.Invoke(() =>
    {
        if (visible)
        {
            Show();
            Activate();
            Keyboard.Focus(this);
        }
        else Hide();
    });

    // ---------- 绘制 ----------

    private sealed class RenderHost : FrameworkElement
    {
        private readonly CaptureOverlay _owner;
        public RenderHost(CaptureOverlay owner) => _owner = owner;

        protected override void OnRender(DrawingContext dc)
        {
            var session = _owner._session;
            var display = _owner._display;
            double scale = display.Scale;

            var transform = new TransformGroup();
            transform.Children.Add(new TranslateTransform(-display.Bounds.X, -display.Bounds.Y));
            transform.Children.Add(new ScaleTransform(1 / scale, 1 / scale));
            dc.PushTransform(transform);

            var full = session.Snapshot.VirtualBounds;
            dc.DrawImage(session.Snapshot.Image, new Rect(full.X, full.Y, full.Width, full.Height));

            Int32Rect keep = Int32Rect.Empty;
            Geometry? keepGeometry = null;
            double radiusPx = session.CornerRadiusDp * scale;
            if (session.Phase == CapturePhase.Selected)
            {
                keep = session.FinalRect();
                keepGeometry = session.PolygonPoints is { Count: >= 3 }
                    ? RectExt.ClosedPath(session.PolygonPoints)
                    : radiusPx > 0
                        ? new RectangleGeometry(RectFrom(keep), radiusPx, radiusPx)
                        : new RectangleGeometry(RectFrom(keep));
                DrawDimOutside(dc, full, keepGeometry);
            }
            else if (session.HoverWindow is { } hover)
            {
                DrawDimOutside(dc, full, new RectangleGeometry(RectFrom(hover)));
                DrawWindowSuggestion(dc, hover, scale, display);
            }
            else
            {
                dc.DrawRectangle(Theme.Brush(Theme.DimOutside), null, new Rect(full.X, full.Y, full.Width, full.Height));
            }

            if (session.Phase == CapturePhase.Selected)
            {
                // 阴影实时预览：分层软影直接叠在暗区上；自由截图没有圆角和影子。
                if (session.DropShadow && session.PolygonPoints is not { Count: >= 3 })
                {
                    CaptureSession.DrawSoftShadow(dc, RectFrom(keep), radiusPx, 0, scale);
                }

                var mosaics = session.Mosaics;
                if (mosaics != null)
                {
                    // 标注裁在选区里：画笔拖出去不该漏到暗区上，导出时本来也是裁掉的。
                    dc.PushClip(keepGeometry);
                    session.Layer.DrawAll(dc, new RenderContext(mosaics, scale, mosaics.Region));
                    dc.Pop();
                }
                DrawSelectionChrome(dc, session, scale, keep, display);
                SelectionChrome.Draw(dc, session, scale);
            }

            if (session.ShowingLoupe && App.Config.ShowMagnifier)
                DrawLoupe(dc, session, display, scale);

            dc.Pop();
        }

        private static Rect RectFrom(Int32Rect r) => new(r.X, r.Y, r.Width, r.Height);

        private static void DrawDimOutside(DrawingContext dc, Int32Rect full, Geometry keep)
        {
            var everything = new RectangleGeometry(RectFrom(full));
            var dim = new CombinedGeometry(GeometryCombineMode.Exclude, everything, keep);
            dc.DrawGeometry(Theme.Brush(Theme.DimOutside), null, dim);
        }

        private static void DrawWindowSuggestion(DrawingContext dc, Int32Rect hover, double scale, Display display)
        {
            var pen = new Pen(Theme.Brush(Theme.Accent), Math.Max(1, 2 * scale));
            // 建议框贴着窗口外沿画；整屏建议（桌面、任务栏、全屏应用）时外沿正好落在屏幕边缘，
            // 线会被屏幕裁掉，看着像「什么都没选中」。往里收 2 个 DIP，整屏时也能看见一圈框。
            var rect = RectFrom(hover);
            double inset = Math.Max(1, 2 * scale);
            if (rect.Width > inset * 2 && rect.Height > inset * 2)
                rect.Inflate(-inset, -inset);
            dc.DrawRectangle(null, pen, rect);

            // 只有一圈线，整屏建议和普通桌面背景几乎融在一起；加一枚尺寸签，
            // 桌面、任务栏上也能一眼看出「已经框住整块屏幕，单击就能锁定」。
            bool wholeDisplay = hover.X == display.Bounds.X && hover.Y == display.Bounds.Y &&
                                hover.Width == display.Bounds.Width && hover.Height == display.Bounds.Height;
            string label = wholeDisplay
                ? $"整屏 {hover.Width} × {hover.Height}"
                : $"{hover.Width} × {hover.Height}";
            var text = Text(dc, label, 12 * scale, Theme.LoupeText, scale);
            double labelW = text.Width + 10 * scale, labelH = text.Height + 4 * scale;
            double lx = rect.X + 6 * scale, ly = rect.Y + 6 * scale;
            dc.DrawRectangle(Theme.Brush(Theme.LoupeBackground), null, new Rect(lx, ly, labelW, labelH));
            dc.DrawText(text, new Point(lx + 5 * scale, ly + 2 * scale));
        }

        private static void DrawSelectionChrome(DrawingContext dc, CaptureSession session, double scale, Int32Rect sel, Display display)
        {
            var rect = RectFrom(sel);
            var pen = new Pen(Theme.Brush(Theme.SelectionBorder), Math.Max(1, 1 * scale));

            if (session.PolygonPoints is { Count: >= 3 })
            {
                dc.DrawRectangle(null, pen, rect);
                return;
            }

            double radiusPx = session.CornerRadiusDp * scale;
            if (radiusPx > 0) dc.DrawGeometry(null, pen, new RectangleGeometry(rect, radiusPx, radiusPx));
            else dc.DrawRectangle(null, pen, rect);

            double hs = Math.Max(5, 7 * scale);
            foreach (var p in session.HandleWithPositions().Select(x => x.Point))
                dc.DrawRectangle(Theme.Brush(Theme.HandleFill), pen,
                    new Rect(p.X - hs / 2, p.Y - hs / 2, hs, hs));

            // 尺寸标签贴在选区左上角外侧，放不下就贴内侧；选框拖出屏幕时再夹回本屏，
            // 不然整块标签跟着负坐标跑到桌面外，只剩半截「411 ×」挂在边上。
            string label = $"{sel.Width} × {sel.Height}";
            var text = Text(dc, label, 12 * scale, Theme.LoupeText, scale);
            double labelW = text.Width + 10 * scale, labelH = text.Height + 4 * scale;
            double lx = rect.X, ly = rect.Y - labelH - 4 * scale;
            if (ly < display.Bounds.Y) ly = rect.Y + 2 * scale;
            double minX = display.Bounds.X + 4 * scale;
            double minY = display.Bounds.Y + 4 * scale;
            lx = Math.Clamp(lx, minX, Math.Max(minX, display.Bounds.X + display.Bounds.Width - labelW - 4 * scale));
            ly = Math.Clamp(ly, minY, Math.Max(minY, display.Bounds.Y + display.Bounds.Height - labelH - 4 * scale));
            dc.DrawRectangle(Theme.Brush(Theme.LoupeBackground), null, new Rect(lx, ly, labelW, labelH));
            dc.DrawText(text, new Point(lx + 5 * scale, ly + 2 * scale));
        }

        private static FormattedText Text(DrawingContext dc, string s, double sizePx, Color color, double scale) =>
            new(s,
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Microsoft YaHei, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                sizePx,
                Theme.Brush(color),
                scale);

        private void DrawLoupe(DrawingContext dc, CaptureSession session, Display display, double scale)
        {
            var cursor = session.Cursor;
            var sel = session.FinalRect();
            string sizeLine = session.HasSelection
                ? $"{sel.Width} × {sel.Height}"
                : $"{(int)cursor.X} , {(int)cursor.Y}";
            var color = session.Snapshot.PixelAt((int)cursor.X, (int)cursor.Y);
            string hex = $"#{color.R:X2}{color.G:X2}{color.B:X2}   RGB {color.R},{color.G},{color.B}";

            // 132 是 QQ 的基准宽，但色值行带上 RGB 可能放不下——按最宽一行加宽，
            // 格子尺寸只跟 boxW 走（永远 8×scale 方格），宽一点只是多看几列。
            var sizeText = Text(dc, sizeLine, 12 * scale, Theme.LoupeText, scale);
            var hexText = Text(dc, hex, 12 * scale, Theme.LoupeText, scale);
            var hintText = Text(dc, "按 C 复制色号 · 右键自由截图", 11 * scale, Theme.LoupeMuted, scale);
            double boxW = Math.Max(Theme.LoupeWidth * scale,
                Math.Max(sizeText.Width, Math.Max(hexText.Width, hintText.Width)) + 14 * scale);

            double imgH = Theme.LoupeImageHeight * scale;
            double rowH = 20 * scale;
            double boxH = imgH + rowH * 3 + 10 * scale;

            double x = cursor.X + 24 * scale;
            double y = cursor.Y + 24 * scale;
            var vb = session.Snapshot.VirtualBounds;
            if (x + boxW > vb.X + vb.Width) x = cursor.X - boxW - 24 * scale;
            if (y + boxH > vb.Y + vb.Height) y = cursor.Y - boxH - 24 * scale;

            dc.DrawRectangle(Theme.Brush(Theme.LoupeBackground),
                new Pen(Theme.Brush(Theme.BarBorder), Math.Max(1, scale)),
                new Rect(x, y, boxW, boxH));

            int cw = Math.Max(1, (int)(boxW / (8 * scale)));
            int ch = Math.Max(1, (int)(imgH / (8 * scale)));
            double cell = boxW / cw;
            int originX = (int)cursor.X - cw / 2;
            int originY = (int)cursor.Y - ch / 2;

            var block = session.Snapshot.SampleBlock(originX, originY, cw, ch);
            for (int gy = 0; gy < ch; gy++)
                for (int gx = 0; gx < cw; gx++)
                {
                    int i = (gy * cw + gx) * 4;
                    var c = block[i + 3] == 0
                        ? Colors.Black
                        : Color.FromRgb(block[i + 2], block[i + 1], block[i]);
                    dc.DrawRectangle(new SolidColorBrush(c), null,
                        new Rect(x + gx * cell, y + 5 * scale + gy * cell, cell + 0.5, cell + 0.5));
                }

            double cx = x + (cw / 2d) * cell, cy = y + 5 * scale + (ch / 2d) * cell;
            var cross = new Pen(new SolidColorBrush(Color.FromArgb(0x90, 0xFF, 0x40, 0x40)), Math.Max(1, scale));
            dc.DrawLine(cross, new Point(x, cy), new Point(x + boxW, cy));
            dc.DrawLine(cross, new Point(cx, y + 5 * scale), new Point(cx, y + 5 * scale + imgH));

            double ty = y + 8 * scale + imgH;

            dc.DrawText(sizeText, new Point(x + 6 * scale, ty));
            dc.DrawText(hexText, new Point(x + 6 * scale, ty + rowH));
            dc.DrawText(hintText, new Point(x + 6 * scale, ty + rowH * 2));
        }
    }
}
