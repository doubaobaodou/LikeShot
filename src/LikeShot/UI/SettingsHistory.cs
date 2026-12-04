using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LikeShot.Capture;
using LikeShot.Shell;

namespace LikeShot.UI;

/// <summary>
/// 设置窗口的「历史截图」那一页。
/// 库归 HistoryStore 管，这页只做三件事：摆出来、给每条一个动作、把结果说一句。
/// </summary>
public sealed partial class SettingsWindow
{
    private const double HistoryCardWidth = 160;
    private const double HistoryThumbHeight = 96;
    private const int HistoryThumbBatch = 24;
    // 132 张卡片哪怕缩略图不挂，卡片自己的 Border/TextBlock/星标也是一整棵视觉树。
    // 先铺一屏多一点，滚到底再分批补，首屏和隐藏态都不再为看不见的条目付钱。
    private const int HistoryRenderBatch = 8;

    private readonly TextBox _historySearch = new();
    private readonly PillGroup<string> _historySource = new(
        ["全部", "截图", "长截图", "钉图", "再标注"],
        ["全部", "截图", "长截图", "钉图", "再标注"],
        ["全部历史记录", "框选截取的图片", "滚动拼接的长图", "从钉图窗口保存的", "从历史记录中再次标注的"]);
    private readonly CheckBox _historyFavoritesOnly = Check();
    private readonly PillGroup<int> _historyLimit = new(
        [50, 200, 500], ["50 张", "200 张", "500 张"],
        ["最多保留 50 张，收藏项不计入保留数量", "最多保留 200 张，收藏项不计入保留数量", "最多保留 500 张，收藏项不计入保留数量"]);

    private readonly WrapPanel _historyGrid = new();
    private readonly TextBlock _historyCount = new();
    private readonly TextBlock _historyWarning = new();
    private readonly Border _historyBatch = new();
    private readonly TextBlock _historyBatchText = new();
    private ScrollViewer? _historyScroll;
    private readonly Dictionary<string, Border> _historyCards = new();
    private readonly Dictionary<string, Image> _historyThumbs = new();
    private readonly HashSet<string> _historySelected = new();
    private List<HistoryEntry> _historyShown = [];
    private int _historyRenderedCount;
    private Button? _historyMore;
    private int _historyLoadSeq;
    private int _historyShownVersion = -1;
    private int _historyRefreshCount;
    private bool _historyDirty = true;
    private bool _historyRefreshQueued;
    private int _currentSection = -1;
    private readonly DispatcherTimer _historyPreviewTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(260)
    };
    private HistoryEntry? _historyPreviewPending;
    private HistoryPreviewWindow? _historyPreview;

    /// <summary>托盘菜单「历史截图…」要从这一页进来，序号只在这儿定死一次。</summary>
    internal const int HistorySectionIndex = 4;

    private UIElement BuildHistoryPage()
    {
        // 命名处理器：窗口关掉时要退订，否则关掉的窗连同整页图库一起留在托管堆里。
        // 缓存的缩略图也只伺候这一页，关窗就清——下次打开重新解码，几十毫秒的事。
        HistoryStore.Shared.Changed += OnHistoryStoreChanged;
        Closed += (_, _) =>
        {
            HistoryStore.Shared.Changed -= OnHistoryStoreChanged;
            CancelHistoryPreviewTimer();
            _historyPreview?.Close();
            _historyPreview = null;
            SuspendHistoryThumbs();
            ReleaseHistoryVisuals();
            HistoryStore.Shared.ClearThumbCache();
        };
        _historyPreviewTimer.Tick += (_, _) =>
        {
            _historyPreviewTimer.Stop();
            if (_historyPreviewPending is HistoryEntry pending) OpenHistoryPreview(pending);
        };
        PreviewKeyDown += OnHistoryKeyDown;
        _historySource.Select("全部");

        var title = new TextBlock
        {
            Text = "历史截图",
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            Foreground = Theme.Brush(SettingsTheme.TextPrimary)
        };
        var openDir = StandardButton("打开历史文件夹");
        openDir.Click += (_, _) =>
        {
            var error = FolderActions.OpenFolder(HistoryStore.Shared.Root);
            _status.Text = error == null ? "已在文件资源管理器中打开历史文件夹" : $"无法打开文件夹：{error}";
        };
        var clear = StandardButton("清空历史记录");
        clear.Click += (_, _) => ClearHistory();

        var titleButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        titleButtons.Children.Add(openDir);
        titleButtons.Children.Add(new Border { Width = 8 });
        titleButtons.Children.Add(clear);

        var titleRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(title, 0);
        Grid.SetColumn(titleButtons, 1);
        titleRow.Children.Add(title);
        titleRow.Children.Add(titleButtons);

        _historySearch.Style = FieldStyle();
        _historySearch.Width = 200;
        _historySearch.ContextMenu = MenuCard.TextMenu(_historySearch);
        _historySearch.ToolTip = "按日期、尺寸或来源搜索，例如 11-06 或 3200";
        _historySearch.TextChanged += (_, _) => RefreshHistory();
        _historySource.Changed += RefreshHistory;
        _historyFavoritesOnly.Checked += (_, _) => RefreshHistory();
        _historyFavoritesOnly.Unchecked += (_, _) => RefreshHistory();

        var batchDelete = StandardButton("删除所选");
        batchDelete.Click += (_, _) => DeleteSelected();
        var batchFavorite = StandardButton("收藏所选");
        batchFavorite.Click += (_, _) => FavoriteSelected();
        var batchClear = StandardButton("取消选择");
        batchClear.Click += (_, _) => { _historySelected.Clear(); UpdateHistoryChrome(HistoryStore.Shared.Entries); };

        _historyBatchText.VerticalAlignment = VerticalAlignment.Center;
        _historyBatchText.FontSize = 12.5;
        var batchButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        batchButtons.Children.Add(batchFavorite);
        batchButtons.Children.Add(new Border { Width = 6 });
        batchButtons.Children.Add(batchDelete);
        batchButtons.Children.Add(new Border { Width = 6 });
        batchButtons.Children.Add(batchClear);
        var batchGrid = new Grid { Margin = new Thickness(12, 6, 12, 6) };
        batchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        batchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_historyBatchText, 0);
        Grid.SetColumn(batchButtons, 1);
        batchGrid.Children.Add(_historyBatchText);
        batchGrid.Children.Add(batchButtons);
        _historyBatch.Child = batchGrid;
        _historyBatch.Background = Theme.Brush(SettingsTheme.NavSelected);
        _historyBatch.CornerRadius = new CornerRadius(5);
        _historyBatch.BorderBrush = Theme.Brush(SettingsTheme.ControlBorder);
        _historyBatch.BorderThickness = new Thickness(1);
        _historyBatch.Visibility = Visibility.Collapsed;

        _historyWarning.FontSize = 12;
        _historyWarning.TextWrapping = TextWrapping.Wrap;
        _historyWarning.Foreground = Theme.Brush(SettingsTheme.Bad);
        _historyWarning.Visibility = Visibility.Collapsed;

        var header = new StackPanel();
        header.Children.Add(titleRow);
        header.Children.Add(FilterCard(
            MiniRow("搜索", _historySearch),
            MiniRow("来源", _historySource.Host, trailing: WrapLabel(_historyFavoritesOnly, "只看收藏")),
            MiniRow("保留", _historyLimit.Host, trailing: _historyCount)));
        header.Children.Add(new Border { Height = 8 });
        header.Children.Add(_historyBatch);
        header.Children.Add(_historyWarning);
        header.Children.Add(new Border { Height = 8 });

        _historyMore = StandardButton("加载更多");
        _historyMore.Width = HistoryCardWidth - 8;
        _historyMore.Height = 34;
        _historyMore.Margin = new Thickness(0, 0, 8, 8);
        _historyMore.Visibility = Visibility.Collapsed;
        _historyMore.Click += (_, _) => RenderHistoryBatch();

        var grid = new ScrollViewer
        {
            Content = _historyGrid,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 0, 4, 12)
        };
        grid.ScrollChanged += OnHistoryScrollChanged;
        grid.Loaded += (_, _) => UpdateHistoryThumbWindow();
        grid.SizeChanged += (_, _) => UpdateHistoryThumbWindow();
        _historyScroll = grid;

        var dock = new DockPanel { Margin = new Thickness(28, 16, 24, 0) };
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);
        dock.Children.Add(grid);
        return dock;
    }

    /// <summary>空态要说清「这儿本该有什么」，筛空了还要说清下一步动哪个筛选条件。</summary>
    private static FrameworkElement HistoryEmptyNote(int total) => new TextBlock
    {
        Text = total == 0
            ? "暂无历史截图。完成的截图会自动保存在此处；如果复制或保存失败，可从这里找回。"
            : $"历史记录共 {total} 张，但没有符合当前筛选条件的结果。请清空搜索、将来源切换为「全部」，或取消「只看收藏」。",
        FontSize = 12.5,
        Foreground = Theme.Brush(SettingsTheme.TextSecondary),
        Margin = new Thickness(2, 6, 2, 6),
        TextWrapping = TextWrapping.Wrap
    };

    private static Border FilterCard(params UIElement[] rows)
    {
        var stack = new StackPanel { Margin = new Thickness(14, 10, 14, 10) };
        foreach (var row in rows) stack.Children.Add(row);
        return new Border
        {
            Background = Theme.Brush(SettingsTheme.Card),
            BorderBrush = Theme.Brush(SettingsTheme.CardBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Child = stack
        };
    }

    /// <summary>筛选条里的一行：窄标签 + 控件 + 可选的右侧部件。</summary>
    private static FrameworkElement MiniRow(string label, FrameworkElement control, FrameworkElement? trailing = null)
    {
        var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12.5,
            Foreground = Theme.Brush(SettingsTheme.TextSecondary),
            VerticalAlignment = VerticalAlignment.Center
        });
        control.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        row.Children.Add(control);
        if (trailing != null)
        {
            trailing.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(trailing, 2);
            row.Children.Add(trailing);
        }
        return row;
    }

    private static FrameworkElement WrapLabel(FrameworkElement control, string label)
    {
        var stack = new StackPanel { Orientation = Orientation.Horizontal };
        stack.Children.Add(control);
        stack.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12.5,
            Foreground = Theme.Brush(SettingsTheme.TextSecondary),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        });
        return stack;
    }

    // ---------- 列表 ----------

    private bool IsHistoryVisible => _currentSection == HistorySectionIndex;

    private void OnHistoryStoreChanged()
    {
        _historyDirty = true;
        // 历史页没露出来时只记脏，不重建卡片。以前每次入库都顺手刷一遍隐藏页，
        // 132 张缩略图加上一整页控件会在用户看不见的地方反复分配。
        if (!IsHistoryVisible)
        {
            // 正在从历史页滑出去时先别摘图，旧页面还要再演完这 240ms；
            // 等过渡收尾再 Suspend，避免画面在半路突然变空。
            if (!IsLeavingHistoryTransition) SuspendHistoryThumbs();
            return;
        }
        if (_historyRefreshQueued) return;
        _historyRefreshQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _historyRefreshQueued = false;
            if (IsHistoryVisible && _historyDirty) RefreshHistory();
        }));
    }

    private void RefreshHistory()
    {
        if (!IsHistoryVisible)
        {
            _historyDirty = true;
            if (!IsLeavingHistoryTransition) SuspendHistoryThumbs();
            return;
        }

        var store = HistoryStore.Shared;
        bool favoritesOnly = _historyFavoritesOnly.IsChecked == true;
        int version = store.Version;
        var all = store.Entries;
        var shown = all
            .Where(e => HistoryStore.Matches(e, _historySearch.Text, _historySource.Selected, favoritesOnly))
            .OrderByDescending(e => e.Favorite)
            .ThenByDescending(e => e.Time)
            .ToList();

        _historySelected.RemoveWhere(id => !shown.Any(e => e.Id == id));
        // 先把旧图从 Image 上摘掉，再拆视觉树；否则 WPF 还会替这些已经不在页面上的
        // 位图保留引用，来回切几趟历史页，任务管理器里的数字就一路往上走。
        foreach (var image in _historyThumbs.Values) image.Source = null;
        _historyGrid.Children.Clear();
        _historyCards.Clear();
        _historyThumbs.Clear();
        _historyRenderedCount = 0;
        _historyShown = shown;
        if (shown.Count == 0)
        {
            _historyGrid.Children.Add(HistoryEmptyNote(all.Count));
        }
        else
        {
            RenderHistoryBatch();
        }
        _historyShownVersion = version;
        _historyDirty = false;
        _historyRefreshCount++;

        int seq = ++_historyLoadSeq;
        // 只预先解已经铺出来的卡片，别为还没铺的卡片提前解码。
        _ = LoadThumbsAsync(seq, shown.Take(Math.Min(HistoryThumbBatch, _historyRenderedCount)).ToList());
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateHistoryThumbWindow));
        UpdateHistoryChrome(all);
    }

    /// <summary>卡片分页铺：一次只建 8 张，滚到底或点「加载更多」再补下一批。</summary>
    private void RenderHistoryBatch()
    {
        if (_historyShown.Count == 0) return;
        int target = Math.Min(_historyShown.Count, _historyRenderedCount + HistoryRenderBatch);
        for (int i = _historyRenderedCount; i < target; i++)
            _historyGrid.Children.Add(HistoryCard(_historyShown[i]));
        _historyRenderedCount = target;

        if (_historyMore != null)
        {
            _historyGrid.Children.Remove(_historyMore);
            if (_historyRenderedCount < _historyShown.Count)
            {
                _historyMore.Content = $"加载更多（还剩 {_historyShown.Count - _historyRenderedCount} 张）";
                _historyMore.Visibility = Visibility.Visible;
                _historyGrid.Children.Add(_historyMore);
            }
            else
            {
                _historyMore.Visibility = Visibility.Collapsed;
            }
        }
    }

    /// <summary>切回历史页：库没变就复用现有卡片，只把离开时摘掉的缩略图重新挂上。</summary>
    private void EnsureHistoryReady()
    {
        int version = HistoryStore.Shared.Version;
        if (_historyDirty || _historyShownVersion != version || _historyCards.Count == 0)
        {
            RefreshHistory();
            return;
        }

        bool missing = _historyThumbs.Count == 0 ||
                       _historyThumbs.Values.Any(image => image.Source == null);
        if (!missing) return;
        _ = LoadThumbsAsync(++_historyLoadSeq,
            _historyShown.Take(Math.Min(HistoryThumbBatch, _historyRenderedCount)).ToList());
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateHistoryThumbWindow));
    }

    /// <summary>离开历史页或库在后台变化时，把缩略图从控件上摘掉并停掉未完成的解码。</summary>
    private void SuspendHistoryThumbs()
    {
        ++_historyLoadSeq;
        foreach (var image in _historyThumbs.Values) image.Source = null;
        HistoryStore.Shared.ClearThumbCache();
    }

    /// <summary>
    /// 彻底拆掉历史页的卡片视觉树。缩略图摘掉只放掉位图，132 张卡片本身
    /// 还挂着一整棵控件树；离开历史页后不应该继续占着这部分内存。
    /// </summary>
    private void ReleaseHistoryVisuals()
    {
        foreach (var image in _historyThumbs.Values) image.Source = null;
        _historyGrid.Children.Clear();
        _historyCards.Clear();
        _historyThumbs.Clear();
        _historyDirty = true;
        _historyShownVersion = -1;
    }

    private void ScheduleHistoryPreview(HistoryEntry entry)
    {
        CancelHistoryPreviewTimer();
        _historyPreviewPending = entry;
        _historyPreviewTimer.Start();
    }

    private void CancelHistoryPreviewTimer()
    {
        _historyPreviewTimer.Stop();
        _historyPreviewPending = null;
    }

    private void OpenHistoryPreview(HistoryEntry entry)
    {
        CancelHistoryPreviewTimer();
        if (_historyPreview is { IsVisible: true })
        {
            _historyPreview.Close();
            _historyPreview = null;
        }

        var image = HistoryStore.Shared.LoadPreview(entry);
        if (image == null)
        {
            _status.Text = "该文件已不在历史记录中，无法预览。";
            RefreshHistory();
            return;
        }

        var preview = new HistoryPreviewWindow(entry, image, this, HistoryReplay);
        _historyPreview = preview;
        preview.Closed += (_, _) =>
        {
            if (ReferenceEquals(_historyPreview, preview)) _historyPreview = null;
        };
        preview.Show();
        preview.Activate();
    }

    private void UpdateHistoryChrome(IReadOnlyList<HistoryEntry> all)
    {
        var store = HistoryStore.Shared;
        _historyCount.Text = $"共 {all.Count} 张 · 收藏 {all.Count(e => e.Favorite)} 张 · {FormatBytes(all.Sum(e => e.Bytes))}";

        _historyBatchText.Text = _historySelected.Count == 0 ? "" : $"已选 {_historySelected.Count} 张";
        _historyBatch.Visibility = _historySelected.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // 入库失败只在真失败时占一行，平时不地方占。
        if (store.LastError is string error)
        {
            _historyWarning.Text = $"最近有一张图片未能保存到历史记录：{error}。截图本身未丢失，可另存为文件。";
            _historyWarning.Visibility = Visibility.Visible;
        }
        else _historyWarning.Visibility = Visibility.Collapsed;

        foreach (var (id, card) in _historyCards)
        {
            bool picked = _historySelected.Contains(id);
            card.BorderBrush = Theme.Brush(picked ? SettingsTheme.Accent : SettingsTheme.CardBorder);
            card.BorderThickness = new Thickness(picked ? 2 : 1);
        }
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024.0 / 1024.0:0.##} GB",
        >= 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:0.##} MB",
        _ => $"{bytes / 1024.0:0.#} KB"
    };

    private FrameworkElement HistoryCard(HistoryEntry e)
    {
        var image = new Image { Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        _historyThumbs[e.Id] = image;

        var thumb = new Border
        {
            Width = HistoryCardWidth - 16,
            Height = HistoryThumbHeight,
            Background = Theme.Brush(Color.FromRgb(0xF5, 0xF5, 0xF5)),
            CornerRadius = new CornerRadius(3),
            ClipToBounds = true,
            Child = image,
            Cursor = Cursors.Hand,
            ToolTip = "单击：预览；双击：重新标注；Ctrl+单击：多选"
        };
        thumb.PreviewMouseLeftButtonUp += (_, ev) =>
        {
            if (ev.ClickCount >= 2) return;
            bool toggle = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            PickCard(e, toggle: toggle);
            if (!toggle) ScheduleHistoryPreview(e);
        };
        thumb.PreviewMouseLeftButtonDown += (_, ev) =>
        {
            if (ev.ClickCount != 2) return;
            CancelHistoryPreviewTimer();
            HistoryReplay(e);
        };

        // 星标挂在缩略图右上角：收藏是这条记录自己的属性，不该去占底部动作那一排。
        var star = new Button
        {
            Content = Glyph(e.Favorite ? "star-fill" : "star",
                e.Favorite ? Color.FromRgb(0xD9, 0x9A, 0x00) : Color.FromRgb(0x8C, 0x8C, 0x8C), 13),
            Width = 22,
            Height = 22,
            Padding = new Thickness(0),
            Background = Theme.Brush(Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            ToolTip = e.Favorite ? "取消收藏" : "收藏（不受保留数量限制）",
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 2, 0)
        };
        star.Click += (_, _) => ToggleFavorite(e);

        var cover = new Grid();
        cover.Children.Add(thumb);
        cover.Children.Add(star);

        string path = HistoryStore.Shared.FullPathOf(e);
        var detail = new TextBlock
        {
            Text = $"{e.Source} · {FormatBytes(e.Bytes)}",
            FontSize = 11.5,
            Foreground = Theme.Brush(SettingsTheme.TextSecondary),
            ToolTip = path
        };
        var info = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        info.Children.Add(new TextBlock
        {
            Text = $"{e.Time:MM-dd HH:mm:ss}  {e.Width}×{e.Height}",
            FontSize = 12,
            Foreground = Theme.Brush(SettingsTheme.TextPrimary)
        });
        info.Children.Add(detail);

        var actions = new Border
        {
            Height = 28,
            Margin = new Thickness(0, 4, 0, 0)
        };

        var body = new StackPanel();
        body.Children.Add(cover);
        body.Children.Add(info);
        body.Children.Add(actions);

        var card = new Border
        {
            Width = HistoryCardWidth,
            Margin = new Thickness(0, 0, 8, 8),
            Padding = new Thickness(7, 7, 7, 5),
            Background = Theme.Brush(SettingsTheme.Card),
            BorderBrush = Theme.Brush(SettingsTheme.CardBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Child = body,
            Tag = e
        };
        // 卡片菜单里也有图标和菜单项，132 张全提前建出来会白占一大块内存；
        // 第一次右键时再建，菜单没打开过的卡片就只付一个空引用。
        card.PreviewMouseRightButtonUp += (_, ev) =>
        {
            var menu = HistoryMenuForCard(card, e, path);
            menu.PlacementTarget = card;
            menu.IsOpen = true;
            ev.Handled = true;
        };
        // 六枚图标按钮也有各自的 Path/Button 视觉；132 张全铺开时会白占一大截。
        // 鼠标进入卡片时再建，离开就摘掉，卡片高度保持不变。
        card.MouseEnter += (_, _) => EnsureHistoryActions(actions, e);
        card.MouseLeave += (_, _) =>
        {
            if (!card.IsMouseOver) actions.Child = null;
        };
        _historyCards[e.Id] = card;
        return card;
    }

    private void EnsureHistoryActions(Border host, HistoryEntry e)
    {
        if (host.Child != null) return;
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        actions.Children.Add(IconAction("zoom-in", "预览", () => OpenHistoryPreview(e)));
        actions.Children.Add(IconAction("copy", "复制到剪贴板", () => HistoryCopy(e)));
        actions.Children.Add(IconAction("nail", "钉到桌面", () => HistoryPin(e)));
        actions.Children.Add(IconAction("edit", "再标注", () => HistoryReplay(e)));
        actions.Children.Add(IconAction("save", "另存为", () => HistorySaveAs(e)));
        actions.Children.Add(IconAction("trash", "删除", () => HistoryStore.Shared.Remove([e.Id]), danger: true));
        host.Child = actions;
    }

    private ContextMenu HistoryMenuForCard(Border card, HistoryEntry entry, string path)
    {
        if (card.ContextMenu is { } existing) return existing;
        var menu = HistoryMenu(entry, path);
        card.ContextMenu = menu;
        return menu;
    }

    /// <summary>卡片上的小图标：和工具栏同一套 Lucide 路径，按边长现缩放，不另画一份。</summary>
    private static FrameworkElement Glyph(string key, Color color, double size = 15)
    {
        var canvas = new Canvas { Width = size, Height = size };
        var brush = Theme.Brush(color);
        if (Icons.StrokePaths.TryGetValue(key, out var stroke))
            canvas.Children.Add(new System.Windows.Shapes.Path
            {
                Data = Icons.Parse(stroke, size),
                Stroke = brush,
                StrokeThickness = 1.6,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            });
        if (Icons.FillPaths.TryGetValue(key, out var fill))
            canvas.Children.Add(new System.Windows.Shapes.Path { Data = Icons.Parse(fill, size), Fill = brush });
        return canvas;
    }

    private ContextMenu HistoryMenu(HistoryEntry e, string path)
    {
        // 卡片上那排按钮用的同一套图标，右键菜单也走 MenuCard，样式和托盘对齐。
        var menu = MenuCard.New();
        menu.Items.Add(MenuCard.Item("folder", "打开所在文件夹", () =>
        {
            var error = FolderActions.Reveal(path);
            if (error != null) _status.Text = $"无法打开：{error}";
        }));
        menu.Items.Add(MenuCard.Item("copy", "复制文件路径", () =>
        {
            var error = Exporter.TrySetText(path);
            _status.Text = error == null ? "路径已复制到剪贴板" : $"无法复制路径：{error}";
        }));
        menu.Items.Add(MenuCard.Sep());
        menu.Items.Add(MenuCard.Item(e.Favorite ? "star-fill" : "star",
            e.Favorite ? "取消收藏" : "收藏此截图", () => ToggleFavorite(e)));
        return menu;
    }

    /// <summary>收藏翻转要有回执：星标本身变了，但底部那句得说清它从此不参与自动清理。</summary>
    private void ToggleFavorite(HistoryEntry e)
    {
        bool on = !e.Favorite;
        if (!HistoryStore.Shared.SetFavorite(e.Id, on))
        {
            _status.Text = "该截图已不在历史记录中。";
            RefreshHistory();
            return;
        }
        _status.Text = on ? "已收藏，收藏项不受保留数量限制。" : "已取消收藏，将按保留数量自动清理。";
    }

    private Button IconAction(string iconKey, string tooltip, Action action, bool danger = false)
    {
        var btn = new Button
        {
            Content = Glyph(iconKey, danger ? SettingsTheme.Bad : Color.FromRgb(0x4A, 0x4A, 0x4A)),
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Focusable = false
        };
        btn.Click += (_, _) => action();
        return btn;
    }

    private void PickCard(HistoryEntry e, bool toggle)
    {
        CancelHistoryPreviewTimer();
        if (toggle)
        {
            if (!_historySelected.Add(e.Id)) _historySelected.Remove(e.Id);
        }
        else
        {
            _historySelected.Clear();
            _historySelected.Add(e.Id);
        }
        UpdateHistoryChrome(HistoryStore.Shared.Entries);
    }

    private void OnHistoryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || _historySelected.Count == 0) return;
        if (_pages[HistorySectionIndex].Visibility != Visibility.Visible) return;
        if (Keyboard.FocusedElement is TextBox) return;   // 搜索框里删字不该删图
        DeleteSelected();
        e.Handled = true;
    }

    private void DeleteSelected()
    {
        CancelHistoryPreviewTimer();
        int n = HistoryStore.Shared.Remove(_historySelected.ToArray());
        _historySelected.Clear();
        _status.Text = n > 0 ? $"已删除 {n} 张。" : "未能删除任何文件，文件可能正被其他程序占用。";
    }

    private void FavoriteSelected()
    {
        int n = _historySelected.Count(id => HistoryStore.Shared.SetFavorite(id, true));
        _status.Text = n > 0 ? $"已收藏 {n} 张，收藏项不受保留数量限制。" : "收藏失败。";
    }

    private void ClearHistory()
    {
        var store = HistoryStore.Shared;
        var all = store.Entries;
        if (all.Count == 0) { _status.Text = "历史记录为空。"; return; }
        int favorites = all.Count(e => e.Favorite);
        string scope = favorites > 0 ? $"其中 {favorites} 张为收藏项，也会一并删除" : "删除后无法恢复";
        var answer = MessageBox.Show(this, $"确定要清空历史记录吗？共 {all.Count} 张，{scope}。",
            "清空历史记录", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        _historySelected.Clear();
        int removed = store.Clear(includeFavorites: true);
        _status.Text = $"已清空 {removed} 张。";
    }

    // ---------- 单条动作 ----------

    private BitmapSource? LoadForAction(HistoryEntry e)
    {
        var image = HistoryStore.Shared.LoadFull(e);
        if (image == null)
        {
            _status.Text = "该文件已不在历史记录中，列表已更新。";
            RefreshHistory();
        }
        return image;
    }

    private void HistoryCopy(HistoryEntry e)
    {
        CancelHistoryPreviewTimer();
        if (LoadForAction(e) is not BitmapSource image) return;
        var error = Exporter.TryCopyImage(image);
        _status.Text = error == null ? $"已复制 {e.Width}×{e.Height} 到剪贴板。" : $"复制失败：{error}";
    }

    private void HistoryPin(HistoryEntry e)
    {
        CancelHistoryPreviewTimer();
        if (LoadForAction(e) is not BitmapSource image) return;
        if (Application.Current is not App app || app.Controller is not CaptureController controller)
        {
            _status.Text = "截图模块尚未就绪，无法钉到桌面。";
            return;
        }
        controller.PinFromHistory(image);
        _status.Text = "已钉到桌面。";
    }

    private void HistoryReplay(HistoryEntry e)
    {
        CancelHistoryPreviewTimer();
        if (LoadForAction(e) is not BitmapSource image) return;
        if (Application.Current is not App app || app.Controller is not CaptureController controller)
        {
            _status.Text = "截图模块尚未就绪，无法重新标注。";
            return;
        }
        if (controller.IsActive)
        {
            _status.Text = "截图界面已打开，请先关闭后再重新标注。";
            return;
        }
        // 截图层是全屏置顶的，把这扇窗最小化；标完之后从任务栏点回来还是这张列表。
        WindowState = WindowState.Minimized;
        controller.BeginReplay(image);
    }

    private void HistorySaveAs(HistoryEntry e)
    {
        CancelHistoryPreviewTimer();
        if (LoadForAction(e) is not BitmapSource image) return;
        var path = Exporter.SaveDialog(image, App.Config, out var error);
        _status.Text = error != null ? $"保存失败：{error}"
            : path == null ? "已取消保存。"
            : $"已另存为 {path}";
    }

    // ---------- 缩略图 ----------

    /// <summary>
    /// 缩略图逐张在后台线程解码，解完回主线程填。200 张一次在界面上解会把整扇窗冻住，
    /// 所以这里只保证「卡片先摆出来、图陆续出现」；列表刷过一轮之后，旧的回执一律丢弃。
    /// </summary>
    private void OnHistoryScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!IsHistoryVisible) return;
        UpdateHistoryThumbWindow();

        // 滚到接近底部就把下一批卡片铺出来，不逼用户去点「加载更多」；
        // 但只有真滚到那儿才付下一批卡片的钱。
        // 只有用户真的往下滚才补下一批。页面初次布局、卡片批次变高时
        // ScrollChanged 也会来一遍，那几种情况下 VerticalChange 是 0，
        // 不挡掉就会在首屏一路把 132 张全铺出来，分批加载等于没做。
        if (e.VerticalChange > 0 &&
            e.ExtentHeight > 0 &&
            e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 160 &&
            _historyRenderedCount < _historyShown.Count)
        {
            RenderHistoryBatch();
        }
    }

    /// <summary>
    /// 只保留视口上下各一屏的缩略图：滚到历史深处时把已经离开视口的位图摘掉，
    /// 这样 132 张历史全滚一遍也不会把所有缩略图都堆在内存里。
    /// </summary>
    private void UpdateHistoryThumbWindow()
    {
        if (!IsHistoryVisible || _historyScroll == null || _historyCards.Count == 0) return;

        double top = _historyScroll.VerticalOffset - 180;
        double bottom = _historyScroll.VerticalOffset + _historyScroll.ViewportHeight + 180;
        var load = new List<HistoryEntry>();
        foreach (var (id, card) in _historyCards)
        {
            if (card.Tag is not HistoryEntry entry) continue;
            double y;
            try
            {
                y = card.TranslatePoint(new Point(0, 0), _historyGrid).Y;
            }
            catch
            {
                y = 0;
            }
            bool visible = y + card.ActualHeight >= top && y <= bottom;
            if (_historyThumbs.TryGetValue(id, out var image) is false) continue;
            if (!visible)
            {
                image.Source = null;
                continue;
            }
            if (image.Source == null) load.Add(entry);
        }

        if (load.Count > 0) _ = LoadThumbsAsync(_historyLoadSeq, load);
    }

    private async System.Threading.Tasks.Task LoadThumbsAsync(int seq, System.Collections.Generic.List<HistoryEntry> entries)
    {
        foreach (var e in entries)
        {
            if (seq != _historyLoadSeq || !IsHistoryVisible) return;
            if (_historyThumbs.TryGetValue(e.Id, out var existing) && existing.Source != null) continue;
            var bitmap = await System.Threading.Tasks.Task.Run(() => HistoryStore.Shared.Thumbnail(e));
            if (seq != _historyLoadSeq || bitmap == null) continue;
            if (_historyThumbs.TryGetValue(e.Id, out var image)) image.Source = bitmap;
        }
    }

    // ---------- 自检钩子：这一页的动作得能在不摸鼠标的前提下点一遍 ----------

    internal int HistoryCardCount => _historyShown.Count;
    internal int HistoryVisualCardCountForTest => _historyCards.Count;
    internal int HistorySelectedCount => _historySelected.Count;
    internal string HistoryStatusForTest => _status.Text;
    internal string HistoryCountTextForTest => _historyCount.Text;
    internal bool HistoryShowsEmptyNote => _historyGrid.Children.Count > 0 && _historyGrid.Children[0] is TextBlock;
    internal int HistoryRefreshCountForTest => _historyRefreshCount;
    internal int HistoryThumbSourceCountForTest => _historyThumbs.Values.Count(image => image.Source != null);
    internal bool HistoryPreviewOpenForTest => _historyPreview is { IsVisible: true };
    internal double HistoryPreviewZoomForTest => _historyPreview?.ZoomForTest ?? 0;
    internal Window? HistoryPreviewWindowForTest => _historyPreview;

    internal void HistorySearchForTest(string text)
    {
        _historySearch.Text = text;
        RefreshHistory();
    }

    internal void HistorySourceForTest(string source)
    {
        _historySource.Select(source);
        RefreshHistory();
    }

    internal void HistoryFavoritesOnlyForTest(bool on)
    {
        _historyFavoritesOnly.IsChecked = on;
        RefreshHistory();
    }

    internal void HistoryPickForTest(int index, bool toggle) => PickCard(_historyShown[index], toggle);

    /// <summary>自检用：把某张卡片真实的右键菜单取出来（不另建一份，免得测的和用的不是同一个）。</summary>
    internal ContextMenu? CardMenuForTest(int index)
    {
        if (index >= _historyShown.Count) return null;
        var entry = _historyShown[index];
        return _historyCards.TryGetValue(entry.Id, out var card)
            ? HistoryMenuForCard(card, entry, HistoryStore.Shared.FullPathOf(entry))
            : null;
    }

    /// <summary>按名字点卡片底部那个动作，返回界面当时说的那句回执。</summary>
    internal string HistoryDoForTest(string action, int index)
    {
        var entry = _historyShown[index];
        switch (action)
        {
            case "copy": HistoryCopy(entry); break;
            case "pin": HistoryPin(entry); break;
            case "replay": HistoryReplay(entry); break;
            case "favorite": ToggleFavorite(entry); break;
            case "delete": HistoryStore.Shared.Remove([entry.Id]); break;
            case "deleteSelected": DeleteSelected(); break;
            default: throw new System.ArgumentException($"未知的历史页动作：{action}");
        }
        return _status.Text;
    }

    internal void HistoryPreviewForTest(int index) => OpenHistoryPreview(_historyShown[index]);
    internal void HistoryPreviewZoomInForTest() => _historyPreview?.ZoomInForTest();
    internal void HistoryPreviewZoomOutForTest() => _historyPreview?.ZoomOutForTest();
    internal void HistoryPreviewFitForTest() => _historyPreview?.FitForTest();
    internal void HistoryPreviewCloseForTest() => _historyPreview?.Close();
}
