using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using System.Linq;
using LikeShot.Capture;

namespace LikeShot.UI;

/// <summary>
/// 设置页的导航过渡：页面按左侧导航的上下顺序进出，同时做淡入淡出和反向模糊。
/// 每个页面都拿自己的位图效果，不能用同一份 Effect 去改两个页面——那样只能得到同向的模糊。
/// </summary>
public sealed partial class SettingsWindow
{
    private const double PageTransitionOffset = 30;
    private const double PageTransitionBlur = 6;
    private static readonly TimeSpan PageTransitionDuration = TimeSpan.FromMilliseconds(240);

    private readonly Dictionary<FrameworkElement, TranslateTransform> _pageTranslations = [];
    private readonly Dictionary<FrameworkElement, BlurEffect> _pageBlurEffects = [];
    private DispatcherTimer? _pageTransitionTimer;
    private bool _pageTransitionActive;
    private FrameworkElement? _transitionFrom;
    private FrameworkElement? _transitionTo;
    private int _transitionFromIndex = -1;

    private static bool PageAnimationsEnabled => SystemParameters.ClientAreaAnimation;

    internal bool PageAnimationsEnabledForTest => PageAnimationsEnabled;
    internal bool PageTransitionActiveForTest => _pageTransitionActive;
    internal int VisiblePageCountForTest => _pages.Count(page => page.Visibility == Visibility.Visible);

    internal double PageOpacityForTest(int index) => _pages[index].Opacity;

    internal double PageOffsetForTest(int index) =>
        _pageTranslations.TryGetValue(_pages[index], out var translation) ? translation.Y : 0;

    internal double PageBlurForTest(int index) =>
        _pages[index].Effect is BlurEffect blur ? blur.Radius : 0;

    private bool IsLeavingHistoryTransition =>
        _pageTransitionActive && _transitionFromIndex == HistorySectionIndex && _transitionFrom != null;

    private void UpdateNavSelection(int index)
    {
        for (int i = 0; i < _navItems.Count; i++) _navItems[i].Selected = i == index;
    }

    private TranslateTransform TranslationFor(FrameworkElement page)
    {
        if (_pageTranslations.TryGetValue(page, out var existing)) return existing;

        if (page.RenderTransform is TranslateTransform direct)
        {
            _pageTranslations[page] = direct;
            return direct;
        }

        var group = new TransformGroup();
        if (page.RenderTransform != null && page.RenderTransform != Transform.Identity)
            group.Children.Add(page.RenderTransform);
        var translation = new TranslateTransform();
        group.Children.Add(translation);
        page.RenderTransform = group;
        _pageTranslations[page] = translation;
        return translation;
    }

    private BlurEffect BlurFor(FrameworkElement page)
    {
        if (_pageBlurEffects.TryGetValue(page, out var blur))
        {
            page.Effect = blur;
            return blur;
        }

        blur = new BlurEffect
        {
            Radius = 0,
            KernelType = KernelType.Gaussian,
            RenderingBias = RenderingBias.Performance
        };
        _pageBlurEffects[page] = blur;
        page.Effect = blur;
        return blur;
    }

    private void ResetPageVisual(FrameworkElement page)
    {
        page.BeginAnimation(UIElement.OpacityProperty, null);
        page.Opacity = 1;
        if (_pageTranslations.TryGetValue(page, out var translation))
        {
            translation.BeginAnimation(TranslateTransform.YProperty, null);
            translation.Y = 0;
        }
        if (_pageBlurEffects.TryGetValue(page, out var cached))
        {
            cached.BeginAnimation(BlurEffect.RadiusProperty, null);
            cached.Radius = 0;
        }
        else if (page.Effect is BlurEffect existing)
        {
            existing.BeginAnimation(BlurEffect.RadiusProperty, null);
            existing.Radius = 0;
        }
    }

    private void ShowPageImmediate(int index)
    {
        for (int i = 0; i < _pages.Count; i++)
        {
            var page = _pages[i];
            ResetPageVisual(page);
            page.Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
            Panel.SetZIndex(page, 0);
        }
    }

    private void BeginPageTransition(int previous, int index)
    {
        var from = _pages[previous];
        var to = _pages[index];
        _transitionFrom = from;
        _transitionTo = to;
        _transitionFromIndex = previous;

        for (int i = 0; i < _pages.Count; i++)
        {
            if (i == previous || i == index) continue;
            _pages[i].Visibility = Visibility.Collapsed;
            ResetPageVisual(_pages[i]);
        }

        from.Visibility = Visibility.Visible;
        to.Visibility = Visibility.Visible;
        Panel.SetZIndex(from, 0);
        Panel.SetZIndex(to, 1);

        var fromTranslation = TranslationFor(from);
        var toTranslation = TranslationFor(to);
        // 同一个页面复用同一个 BlurEffect。每次过渡都 new 一个会留下 WPF 渲染表面，
        // 连续切页时任务管理器里的提交内存会一路增长。
        var fromBlur = BlurFor(from);
        var toBlur = BlurFor(to);
        fromBlur.BeginAnimation(BlurEffect.RadiusProperty, null);
        toBlur.BeginAnimation(BlurEffect.RadiusProperty, null);
        fromBlur.Radius = 0;
        toBlur.Radius = PageTransitionBlur;

        var distance = Math.Abs(index - previous);
        var direction = Math.Sign(index - previous);
        var offset = PageTransitionOffset + Math.Min(24, Math.Max(0, distance - 1) * 6);
        var easing = new CubicEase { EasingMode = EasingMode.EaseInOut };

        from.Opacity = 1;
        fromTranslation.Y = 0;
        to.Opacity = 0;
        toTranslation.Y = direction * offset;

        // 每个属性单独 BeginAnimation，不把页面对象和 Transform/Effect 混进一个 Storyboard。
        // 页面的 Opacity 可以走 Storyboard，但 Freezable 目标在部分 WPF 组合下不会跟着时钟走。
        from.BeginAnimation(UIElement.OpacityProperty, Animate(1, 0, easing));
        to.BeginAnimation(UIElement.OpacityProperty, Animate(0, 1, easing));
        fromTranslation.BeginAnimation(TranslateTransform.YProperty, Animate(0, -direction * offset, easing));
        toTranslation.BeginAnimation(TranslateTransform.YProperty, Animate(direction * offset, 0, easing));
        fromBlur.BeginAnimation(BlurEffect.RadiusProperty, Animate(0, PageTransitionBlur, easing));
        toBlur.BeginAnimation(BlurEffect.RadiusProperty, Animate(PageTransitionBlur, 0, easing));

        _pageTransitionActive = true;
        _pageTransitionTimer ??= new DispatcherTimer { Interval = PageTransitionDuration };
        _pageTransitionTimer.Stop();
        _pageTransitionTimer.Tick -= OnPageTransitionTick;
        _pageTransitionTimer.Tick += OnPageTransitionTick;
        _pageTransitionTimer.Start();
    }

    private static DoubleAnimation Animate(double from, double to, IEasingFunction easing) =>
        new(from, to, new Duration(PageTransitionDuration))
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.HoldEnd
        };

    private void OnPageTransitionTick(object? sender, EventArgs e)
    {
        _pageTransitionTimer?.Stop();
        int fromIndex = _transitionFromIndex;
        FinishPageTransition(runCleanup: true);
        // 模糊效果会给 WPF 渲染线程留下一块中间表面；每段过渡后顺手压一次，
        // 否则连续切页时任务管理器里的工作集会停在动画峰值上。
        // 离开历史页的收尾已经会压一次，这里不重复。
        if (fromIndex != HistorySectionIndex) CaptureController.ScheduleSettle();
    }

    /// <summary>
    /// 结束当前过渡。切换得太快时，先把上一段收干净，再从当前页开始下一段；
    /// 不能把上一段的对象留在 Opacity/Effect 动画里，否则后面的页面会继承一帧脏状态。
    /// </summary>
    private void FinishPageTransition(bool runCleanup)
    {
        _pageTransitionTimer?.Stop();
        bool wasActive = _pageTransitionActive;
        _pageTransitionActive = false;

        var from = _transitionFrom;
        var to = _transitionTo;
        int fromIndex = _transitionFromIndex;
        _transitionFrom = null;
        _transitionTo = null;
        _transitionFromIndex = -1;

        if (from != null)
        {
            from.BeginAnimation(UIElement.OpacityProperty, null);
            from.Opacity = 1;
            if (_pageTranslations.TryGetValue(from, out var fromTranslation))
            {
                fromTranslation.BeginAnimation(TranslateTransform.YProperty, null);
                fromTranslation.Y = 0;
            }
            if (_pageBlurEffects.TryGetValue(from, out var fromBlur))
            {
                fromBlur.BeginAnimation(BlurEffect.RadiusProperty, null);
                fromBlur.Radius = 0;
            }
            // 效果对象留在字典里复用，但页面本身先摘掉 Effect。
            // 半径归零的 BlurEffect 仍然可能占着 WPF 的离屏表面，叠两个页面就很明显。
            from.Effect = null;
            from.Visibility = Visibility.Collapsed;
        }
        if (to != null)
        {
            to.BeginAnimation(UIElement.OpacityProperty, null);
            to.Opacity = 1;
            if (_pageTranslations.TryGetValue(to, out var toTranslation))
            {
                toTranslation.BeginAnimation(TranslateTransform.YProperty, null);
                toTranslation.Y = 0;
            }
            if (_pageBlurEffects.TryGetValue(to, out var toBlur))
            {
                toBlur.BeginAnimation(BlurEffect.RadiusProperty, null);
                toBlur.Radius = 0;
            }
            to.Effect = null;
            Panel.SetZIndex(to, 0);
        }

        if (wasActive && runCleanup && fromIndex >= 0) OnPageLeaveEnd(fromIndex);
    }

    /// <summary>离开历史页的开始部分：预览窗不该跟着页面一起飞出屏幕，先收掉。</summary>
    private void OnPageLeaveBegin(int previous)
    {
        if (previous != HistorySectionIndex) return;
        CancelHistoryPreviewTimer();
        _historyPreview?.Close();
        _historyPreview = null;
    }

    /// <summary>离开历史页的收尾部分：等位移动画走完再摘缩略图，旧页面才不会在半路变成空白。</summary>
    private void OnPageLeaveEnd(int previous)
    {
        if (previous == HistorySectionIndex)
        {
            // 用户很快又点回历史页时，当前页还是它，不能把新铺的卡片当成旧页资源拆掉。
            if (_currentSection == HistorySectionIndex) return;
            SuspendHistoryThumbs();
            ReleaseHistoryVisuals();
            CaptureController.ScheduleSettle();
            return;
        }

        // 普通设置页也拆掉。页面控件本身是字段，值会留着，下次点回来重建
        // 只是一层壳；不拆的话「快捷键」页那棵树会一直挂在隐藏页上，
        // 一进历史页就变成两页内存叠加。
        ReleasePageVisual(previous);
        CaptureController.ScheduleSettle();
    }

    private void ReleasePageVisual(int index)
    {
        if (index < 0 || index >= _pages.Count || index == HistorySectionIndex) return;
        // 连续点导航时，上一段过渡的收尾可能晚于新目标页的切换；当前页不能拆。
        if (index == _currentSection || _pages[index].Visibility == Visibility.Visible) return;
        if (_pages[index] is Border host)
        {
            // 只摘这一页里的字段控件。字段会被新页面“接管”，如果这里不看归属、
            // 把全局字段统统从父级摘掉，就会把刚建好的当前页输入框/开关一起摘掉，
            // 表现就是切页后只闪一帧，控件全没了。
            DetachReusablePageControls(host);
            DetachVisual(host.Child);
            host.Child = null;
            _builtSections.Remove(index);

            // 页面都拆了，就别再让动画字典替它保管 Transform/Effect；
            // 这两类 Freezable 会拖住渲染侧的缓存。下次点回来重新建。
            var page = _pages[index];
            _pageTranslations.Remove(page);
            _pageBlurEffects.Remove(page);
            page.RenderTransform = null;
            page.Effect = null;
        }
    }

    private void DetachReusablePageControls()
    {
        foreach (var control in ReusablePageControls()) DetachFromParent(control);
    }

    /// <summary>
    /// 只把还挂在这一页上的字段控件摘下来。切页时字段会被新页面自动接管，
    /// 不能因为旧页收尾就把新页上的输入框、开关一起摘掉。
    /// </summary>
    private void DetachReusablePageControls(DependencyObject page)
    {
        foreach (var control in ReusablePageControls())
        {
            if (IsDescendantOf(control, page)) DetachFromParent(control);
        }
    }

    private IEnumerable<FrameworkElement?> ReusablePageControls()
    {
        yield return _chord;
        yield return _yieldNames;
        yield return _saveDir;
        yield return _fileName;
        yield return _chordHint;
        yield return _magnifier;
        yield return _copyAfterSave;
        yield return _autoStart;
        yield return _checkUpdates;
        yield return _format.Host;
        yield return _poll.Host;
        yield return _notches.Host;
        yield return _captureTheme.Host;
        yield return _aboutVersion;
        yield return _updateStatus;
        yield return _checkButton;
        yield return _installButton;
        yield return _releasePageButton;
        yield return _githubLink;
    }

    private static bool IsDescendantOf(DependencyObject? node, DependencyObject ancestor)
    {
        while (node != null)
        {
            if (ReferenceEquals(node, ancestor)) return true;
            node = (node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : null) ?? LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    private static void DetachFromParent(FrameworkElement? control)
    {
        if (control?.Parent is Panel panel) panel.Children.Remove(control);
        else if (control?.Parent is Decorator decorator && ReferenceEquals(decorator.Child, control)) decorator.Child = null;
        else if (control?.Parent is ContentControl contentControl && ReferenceEquals(contentControl.Content, control)) contentControl.Content = null;
        else if (control?.Parent is ContentPresenter presenter && ReferenceEquals(presenter.Content, control)) presenter.Content = null;
    }

    /// <summary>
    /// 把一页的视觉树从父容器上摘干净。只把 host.Child 置空不够：
    /// 输入框、下拉控件这些字段还保留着 Parent 指针，父面板会被反向拽住，
    /// 下次重建时也会因为「已有逻辑父级」而抛异常。
    /// </summary>
    private static void DetachVisual(DependencyObject? node)
    {
        switch (node)
        {
            case null:
                return;
            case Border border:
            {
                var child = border.Child;
                border.Child = null;
                DetachVisual(child);
                return;
            }
            case Panel panel:
            {
                var children = panel.Children.Cast<UIElement>().ToArray();
                panel.Children.Clear();
                foreach (var child in children) DetachVisual(child);
                return;
            }
            case Decorator decorator:
            {
                var child = decorator.Child;
                decorator.Child = null;
                DetachVisual(child);
                return;
            }
            case ContentControl contentControl:
            {
                if (contentControl.Content is DependencyObject content)
                {
                    contentControl.Content = null;
                    DetachVisual(content);
                }
                return;
            }
            case TextBlock textBlock:
                textBlock.Inlines.Clear();
                return;
            case Image image:
                image.Source = null;
                return;
            case ItemsControl itemsControl:
                itemsControl.ItemsSource = null;
                return;
        }
    }

    private void OnPageShown(int index)
    {
        if (index == HistorySectionIndex) EnsureHistoryReady();
    }

    private void OnWindowClosed()
    {
        if (_pageTransitionActive || _transitionFrom != null) FinishPageTransition(runCleanup: false);

        // 关窗时也别把七页里已经建过的视觉树一起带进关闭后的 GC。
        // 先把字段控件摘出来，再拆页面；窗口不会再打开，所以拆完不用管重建。
        DetachReusablePageControls();
        ReleaseHistoryVisuals();
        foreach (var page in _pages)
        {
            if (page is Border host)
            {
                DetachVisual(host.Child);
                host.Child = null;
            }
            if (_pageBlurEffects.TryGetValue(page, out var blur))
            {
                blur.BeginAnimation(BlurEffect.RadiusProperty, null);
                page.Effect = null;
            }
            page.RenderTransform = null;
        }
        _pageBlurEffects.Clear();
        _pageTranslations.Clear();
    }
}
