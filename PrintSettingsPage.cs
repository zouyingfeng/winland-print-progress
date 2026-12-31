using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinIsland.Core;

namespace PrintProgress;

/// <summary>插件设置页：显示开关、完成提示、刷新间隔，以及当前监视状态。</summary>
public sealed class PrintSettingsPage : UserControl
{
    private static readonly int[] PollOptions = { 500, 1000, 2000 };

    private readonly ISettingsStore _settings;
    private readonly PrintProgressPlugin _plugin;
    private readonly ComboBox _pollBox;
    private readonly TextBlock _status;
    private bool _loading = true;

    public PrintSettingsPage(IPluginContext context, PrintProgressPlugin plugin)
    {
        _settings = context.Settings;
        _plugin = plugin;

        var current = plugin.CurrentPollMs;
        var selected = 0;
        for (var i = 1; i < PollOptions.Length; i++)
        {
            if (Math.Abs(PollOptions[i] - current) < Math.Abs(PollOptions[selected] - current)) selected = i;
        }

        _pollBox = new ComboBox
        {
            Header = "刷新间隔",
            ItemsSource = PollOptions.Select(ms => ms < 1000 ? $"{ms} 毫秒" : $"{ms / 1000} 秒").ToList(),
            SelectedIndex = selected,
            MinWidth = 160,
        };
        _pollBox.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            _settings.Set("poll_ms", PollOptions[Math.Max(0, _pollBox.SelectedIndex)]);
        };

        _status = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Hint(180),
            Text = plugin.StatusSummary,
        };

        Content = BuildContent();
        _loading = false;

        _plugin.StatusChanged += OnStatusChanged;
        Unloaded += (_, _) => _plugin.StatusChanged -= OnStatusChanged;
    }

    private void OnStatusChanged() => _status.Text = _plugin.StatusSummary;

    private UIElement BuildContent()
    {
        var panel = new StackPanel { Spacing = 10 };

        panel.Children.Add(new TextBlock
        {
            Text = _plugin.DisplayName,
            Style = (Style)Application.Current.Resources["TitleTextBlockStyle"],
        });
        panel.Children.Add(new TextBlock
        {
            Text = "有打印任务时，灵动岛会自动出现并显示文档名和百分比；把鼠标移到岛上展开，"
                   + "可以看到打印机、已打印 / 总页数、进度条和队列里的任务数。没有任务时自动收起，不占用小岛。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Hint(180),
        });

        panel.Children.Add(Card(BuildVisibility()));
        panel.Children.Add(Card(BuildMonitoring()));
        panel.Children.Add(Card(BuildStatus()));
        return panel;
    }

    private UIElement BuildVisibility()
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(Header("显示"));

        var enabled = new ToggleSwitch
        {
            Header = "在灵动岛上显示",
            IsOn = _settings.Get("enabled", true),
        };
        enabled.Toggled += (_, _) =>
        {
            if (_loading) return;
            _settings.Set("enabled", enabled.IsOn);
        };
        panel.Children.Add(enabled);

        var notify = new ToggleSwitch
        {
            Header = "打印结束时弹出提示",
            IsOn = _settings.Get("notify", true),
        };
        notify.Toggled += (_, _) =>
        {
            if (_loading) return;
            _settings.Set("notify", notify.IsOn);
        };
        panel.Children.Add(notify);

        panel.Children.Add(new TextBlock
        {
            Text = "关闭「在灵动岛上显示」后不再监视打印队列，也不会占用小岛。"
                   + "多个插件同时有内容时谁上岛由优先级决定，可以在「设置 → 插件管理」里调整。",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Hint(150),
        });

        return panel;
    }

    private UIElement BuildMonitoring()
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(Header("监视"));
        panel.Children.Add(_pollBox);
        panel.Children.Add(new TextBlock
        {
            Text = "每隔多久查一次 Windows 打印队列。改完立即生效；越短越灵敏，但没必要低于 500 毫秒。",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Hint(150),
        });
        return panel;
    }

    private UIElement BuildStatus()
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(Header("当前状态"));
        panel.Children.Add(_status);
        panel.Children.Add(new TextBlock
        {
            Text = "页数和状态来自 Windows 打印后台（Spooler）的「已打印页数 / 总页数」。"
                   + "有些打印机驱动不上报已打印页数，这时进度条为空、只显示任务状态——这是驱动限制，不是插件出错。"
                   + "完成提示根据任务从队列中消失时的最后状态判断（完成 / 已取消 / 出错）。",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Hint(150),
        });
        return panel;
    }

    private static TextBlock Header(string text) => new()
    {
        Text = text,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
    };

    private static Border Card(UIElement child) => new()
    {
        Style = (Style)Application.Current.Resources["SettingsCardStyle"],
        Child = child,
    };

    /// <summary>次级文字：设置窗跟随应用主题，浅色窗里必须用深色（写死白色等于看不见）。</summary>
    private static SolidColorBrush Hint(byte alpha) => new(Application.Current.RequestedTheme == ApplicationTheme.Light
        ? Windows.UI.Color.FromArgb(alpha, 0, 0, 0)
        : Windows.UI.Color.FromArgb(alpha, 255, 255, 255));
}
