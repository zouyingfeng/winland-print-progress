using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinIsland.Core;

namespace PrintProgress;

/// <summary>
/// 岛上的打印进度视图：一棵可视树同时承载「小岛（图标 + 文档名 + 百分比）」和
/// 「大岛（打印机、已打印 / 总页数、进度条、任务状态、队列任务数）」。
///
/// 约定（照官方 WeatherIsland 样例）：
///   1. 展开态元素一开始就在树里，靠 Height=0 + Opacity=0 藏起来，不用 Visibility.Collapsed；
///   2. 形态变化逐帧直接赋值，禁用 Storyboard（动态加载的插件程序集里属性路径动画会抛 COMException）；
///   3. 所有颜色都从共享画刷来，岛体换浅色 / 深色时只改画刷的 Color。
/// </summary>
public sealed class PrintJobView : UserControl, IMorphView
{
    private const double CompactIconSize = 16;
    private const double ExpandedIconSize = 21;
    private const double CompactDocSize = 13.5;
    private const double ExpandedDocSize = 15.5;
    private const double CompactPercentSize = 14;
    private const double ExpandedPercentSize = 19;

    /// <summary>展开态详情区的高度：行一(打印机/页数) + 进度条 + 行三(状态/队列) + 间距 + 上内边距。</summary>
    private const double DetailHeight = 62;

    // 页数还没出来时进度条上来回滑动的一小段（相对整条宽度的比例 / 每帧前进量）
    private const double MarqueeSegment = 0.30;
    private const double MarqueeStep = 0.03;

    private readonly IIslandTheme _theme;

    // 共享画刷：多处引用同一支，主题切换时只改 Color，一次全变
    private readonly SolidColorBrush _strong = new();
    private readonly SolidColorBrush _mid = new();
    private readonly SolidColorBrush _faint = new();
    private readonly SolidColorBrush _accent = new();
    private readonly SolidColorBrush _track = new();

    private readonly FontIcon _icon;
    private readonly TextBlock _document;
    private readonly TextBlock _percent;
    private readonly StackPanel _detail;
    private readonly TextBlock _printer;
    private readonly TextBlock _pages;
    private readonly ColumnDefinition _leadColumn;
    private readonly ColumnDefinition _fillColumn;
    private readonly ColumnDefinition _trailColumn;
    private readonly TextBlock _state;
    private readonly TextBlock _queue;
    private readonly MorphProgress _morph;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _marqueeTimer;
    private double _marqueePhase;
    private bool _marqueeRunning;

    public PrintJobView(IIslandTheme theme)
    {
        _theme = theme;
        ApplyThemeColors();

        _icon = new FontIcon
        {
            Glyph = "\uE749", // 打印机
            FontSize = CompactIconSize,
            Foreground = _accent,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _document = new TextBlock
        {
            Text = "打印任务",
            FontSize = CompactDocSize,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = _strong,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            MaxLines = 1,
        };

        _percent = new TextBlock
        {
            Text = "0%",
            FontSize = CompactPercentSize,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = _accent,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(8, 0, 0, 0),
        };

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(_icon);
        Grid.SetColumn(_document, 1);
        header.Children.Add(_document);
        Grid.SetColumn(_percent, 2);
        header.Children.Add(_percent);

        _printer = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11.5,
            Foreground = _faint,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            MaxLines = 1,
        };

        _pages = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11.5,
            Foreground = _mid,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(8, 0, 0, 0),
        };

        var infoRow = new Grid();
        infoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        infoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        infoRow.Children.Add(_printer);
        Grid.SetColumn(_pages, 1);
        infoRow.Children.Add(_pages);

        // 自绘细进度条：轨道铺满，中间一列是填充（星号比例 = 进度），
        // 页数未知时左右两列留白 + 填充列来回滑动，做成"不确定进度"效果。
        // 不用 ProgressBar 控件，避免它自带的模板动画在插件程序集里的兼容问题。
        _leadColumn = new ColumnDefinition { Width = new GridLength(0, GridUnitType.Star) };
        _fillColumn = new ColumnDefinition { Width = new GridLength(0, GridUnitType.Star) };
        _trailColumn = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
        var bar = new Grid { Height = 5, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center };
        bar.ColumnDefinitions.Add(_leadColumn);
        bar.ColumnDefinitions.Add(_fillColumn);
        bar.ColumnDefinitions.Add(_trailColumn);
        var track = new Border { Background = _track, CornerRadius = new CornerRadius(2.5) };
        Grid.SetColumnSpan(track, 3);
        bar.Children.Add(track);
        var fill = new Border { Background = _accent, CornerRadius = new CornerRadius(2.5) };
        Grid.SetColumn(fill, 1);
        bar.Children.Add(fill);

        _state = new TextBlock
        {
            Text = string.Empty,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = _strong,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            MaxLines = 1,
        };

        _queue = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11.5,
            Foreground = _faint,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(8, 0, 0, 0),
        };

        var stateRow = new Grid();
        stateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        stateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        stateRow.Children.Add(_state);
        Grid.SetColumn(_queue, 1);
        stateRow.Children.Add(_queue);

        _detail = new StackPanel
        {
            Height = 0,
            Opacity = 0,
            Spacing = 6,
            Padding = new Thickness(0, 9, 0, 0),
            Children = { infoRow, bar, stateRow },
        };

        Content = new StackPanel
        {
            Padding = new Thickness(16, 0, 16, 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children = { header, _detail },
        };

        _morph = new MorphProgress(ApplyMorph);
        Unloaded += (_, _) =>
        {
            _morph.Stop();
            StopMarquee();
        };
    }

    public UIElement View => this;

    /// <summary>把主任务与队列里的任务数铺到界面上（UI 线程调用）。</summary>
    public void Apply(PrintJobInfo job, int queueCount)
    {
        _document.Text = job.Document;
        _printer.Text = job.PrinterName;
        _pages.Text = PrintJobDisplay.PagesText(job);

        // 任务在动、但还拿不到页数 → 滑动进度条 + 三字状态标签；其它情况都是确定进度
        _percent.Text = PrintJobDisplay.PercentText(job);
        if (PrintJobDisplay.IsIndeterminate(job)) StartMarquee();
        else SetFill(job.Fraction ?? 0);

        var state = PrintJobStates.Describe(job.State);
        // 有些驱动只在 pStatus 文本里写原因，状态位却是空的：补在后面
        if (job.State == PrintJobState.Queued && job.StatusText.Length > 0)
            state = $"{state} · {Truncate(job.StatusText, 26)}";
        _state.Text = state;

        _queue.Text = queueCount > 1 ? $"另有 {queueCount - 1} 个任务" : string.Empty;
    }

    /// <summary>任务结束、内容从岛上收起后复位，下次出现时从紧凑态开始。</summary>
    public void Reset()
    {
        _morph.Snap(0);
        StopMarquee();
        _document.Text = "打印任务";
        _percent.Text = string.Empty;
        _printer.Text = string.Empty;
        _pages.Text = string.Empty;
        _state.Text = string.Empty;
        _queue.Text = string.Empty;
        SetFill(0);
    }

    /// <summary>岛体换浅色 / 深色时重刷中性色（画刷是共享的，改一次全变）。</summary>
    public void RefreshTheme() => ApplyThemeColors();

    public void AnimateToExpanded(TimeSpan duration) => _morph.To(1, duration);

    public void AnimateToCompact(TimeSpan duration) => _morph.To(0, duration);

    private void ApplyMorph(double progress)
    {
        var p = Math.Clamp(progress, 0, 1);

        // Height 会被缓动推成负数，必须夹住
        _detail.Height = Math.Max(0, DetailHeight * p);
        _detail.Opacity = p;

        _icon.FontSize = CompactIconSize + (ExpandedIconSize - CompactIconSize) * p;
        _document.FontSize = CompactDocSize + (ExpandedDocSize - CompactDocSize) * p;
        _percent.FontSize = CompactPercentSize + (ExpandedPercentSize - CompactPercentSize) * p;
    }

    /// <summary>确定进度的填充：从头开始铺到 fraction（会顺带停掉滑动动画）。</summary>
    private void SetFill(double fraction)
    {
        StopMarquee();
        var value = Math.Clamp(fraction, 0, 1);
        SetBar(0, value, 1 - value);
    }

    private void SetBar(double lead, double fill, double trail)
    {
        _leadColumn.Width = new GridLength(Math.Max(0, lead), GridUnitType.Star);
        _fillColumn.Width = new GridLength(Math.Max(0, fill), GridUnitType.Star);
        _trailColumn.Width = new GridLength(Math.Max(0, trail), GridUnitType.Star);
    }

    /// <summary>页数还没出来时让一小段填充在轨道上来回滑动，表示「任务在动，只是还数不出百分比」。</summary>
    private void StartMarquee()
    {
        if (_marqueeRunning) return;

        if (_marqueeTimer is null)
        {
            var queue = DispatcherQueue ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            if (queue is null)
            {
                SetFill(0); // 拿不到 UI 队列就退化成静态空进度条，不影响其它信息
                return;
            }

            _marqueeTimer = queue.CreateTimer();
            _marqueeTimer.Interval = TimeSpan.FromMilliseconds(33);
            _marqueeTimer.IsRepeating = true;
            _marqueeTimer.Tick += (_, _) => AdvanceMarquee();
        }

        _marqueeRunning = true;
        _marqueePhase = 0;
        ApplyMarquee();
        _marqueeTimer.Start();
    }

    private void StopMarquee()
    {
        if (!_marqueeRunning) return;
        _marqueeRunning = false;
        _marqueeTimer?.Stop();
    }

    private void AdvanceMarquee()
    {
        if (!_marqueeRunning) return; // 已切回确定进度 / 已停止：迟到的 tick 不再改进度条
        _marqueePhase += MarqueeStep;
        if (_marqueePhase >= 1) _marqueePhase -= 1;
        ApplyMarquee();
    }

    private void ApplyMarquee()
    {
        // 0→1 往返：先从左滑到右，再滑回来，和系统的不确定进度条一样来回跑
        var t = _marqueePhase < 0.5 ? _marqueePhase * 2 : (1 - _marqueePhase) * 2;
        var lead = t * (1 - MarqueeSegment);
        SetBar(lead, MarqueeSegment, 1 - lead - MarqueeSegment);
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    private void ApplyThemeColors()
    {
        _strong.Color = Neutral(255);
        _mid.Color = Neutral(195);
        _faint.Color = Neutral(150);
        _track.Color = Neutral(40);
        _accent.Color = _theme.IsLight
            ? Windows.UI.Color.FromArgb(255, 0, 120, 212)
            : Windows.UI.Color.FromArgb(255, 76, 194, 255);
    }

    /// <summary>中性色：岛体深色时用白色系，浅色（Fluent + 浅色系统）时用黑色系。</summary>
    private Windows.UI.Color Neutral(byte alpha) => _theme.IsLight
        ? Windows.UI.Color.FromArgb(alpha, 0, 0, 0)
        : Windows.UI.Color.FromArgb(alpha, 255, 255, 255);
}
