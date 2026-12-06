using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Material.Icons;
using TradingHub.App.Services;
using TradingHub.Feeds;
using TradingHub.Feeds.MarketWatch;

namespace TradingHub.App.Controls;

/// <summary>
/// 左侧自选股看盘面板：展示 Favorites（默认预置 Keyshotvv 全部 23 个监控品种），
/// 支持分类筛选、搜索、实时报价刷新，点击即可切换当前 K 线图。
/// </summary>
internal sealed class WatchlistPanel : Border
{
    private readonly AppServices _svc;
    private readonly Action<string, string> _onSelect;
    private readonly TextBox _search = new() { Watermark = "搜索自选品种...", FontSize = 12 };
    private readonly StackPanel _filterBar = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly StackPanel _listHost = new() { Spacing = 1 };
    private readonly Dictionary<string, (TextBlock Price, TextBlock Change, Border Row)> _rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _refreshTimer;
    private string _activeFilter = "all";
    private string? _selectedKey;
    private IReadOnlyDictionary<string, TickerStats> _latestStats = new Dictionary<string, TickerStats>();
    private bool _refreshing;

    private static readonly (string Key, string Label)[] Filters =
    {
        ("all", "全部"),
        ("futures", "期货"),
        ("crypto", "加密"),
        ("forex", "外汇"),
        ("stock", "美股"),
    };

    public WatchlistPanel(AppServices svc, Action<string, string> onSelect)
    {
        _svc = svc;
        _onSelect = onSelect;
        Width = 228;
        Background = Ui.Bg1;
        BorderBrush = Ui.Line;
        BorderThickness = new Thickness(0, 0, 1, 0);

        Child = Build();
        RebuildList();

        _refreshTimer = new DispatcherTimer(TimeSpan.FromSeconds(20), DispatcherPriority.Background, (_, _) => _ = RefreshStatsAsync());
        _refreshTimer.Start();
        _ = RefreshStatsAsync();
    }

    public void SetActiveSymbol(string feedId, string symbol)
    {
        _selectedKey = $"{feedId}:{symbol}";
        foreach (var (k, v) in _rows)
            v.Row.Background = string.Equals(k, _selectedKey, StringComparison.OrdinalIgnoreCase) ? Ui.Bg3 : Brushes.Transparent;
    }

    public void RebuildList()
    {
        _listHost.Children.Clear();
        _rows.Clear();
        var q = (_search.Text ?? "").Trim();

        // 从 Settings.Favorites 读取所有自选（若为空则直接用默认 23 个）
        var keys = _svc.Settings.Favorites.Count > 0
            ? _svc.Settings.Favorites
            : MarketWatchFeed.DefaultWatchlist.Select(x => $"{MarketWatchFeed.FeedId}:{x.Symbol}").ToList();

        foreach (var key in keys)
        {
            var idx = key.IndexOf(':');
            if (idx <= 0 || idx >= key.Length - 1) continue;
            var feedId = key[..idx];
            var symbol = key[(idx + 1)..];
            var item = MarketWatchFeed.FindItem(symbol);
            var assetClass = item?.AssetClass ?? "other";

            if (_activeFilter != "all" && !string.Equals(assetClass, _activeFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            if (q.Length > 0 &&
                !symbol.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !(item?.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
                continue;

            var row = BuildRow(key, feedId, symbol, item);
            _listHost.Children.Add(row);
        }

        ApplyStatsToRows();
    }

    private Control Build()
    {
        var dock = new DockPanel();

        // 顶部标题 + 刷新按钮
        var title = new TextBlock
        {
            Text = "自选股",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = Ui.Text0,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var refreshBtn = new Button
        {
            Classes = { "ghost" },
            Padding = new Thickness(4),
            Content = Ui.Icon(MaterialIconKind.Refresh, 14, Ui.Text1),
        };
        ToolTip.SetTip(refreshBtn, "刷新最新报价");
        refreshBtn.Click += (_, _) => _ = RefreshStatsAsync();

        var header = new DockPanel { Margin = new Thickness(10, 8, 8, 6) };
        DockPanel.SetDock(refreshBtn, Dock.Right);
        header.Children.Add(refreshBtn);
        header.Children.Add(title);

        // 搜索框
        _search.Margin = new Thickness(8, 0, 8, 6);
        _search.TextChanged += (_, _) => RebuildList();

        // 分类筛选栏
        _filterBar.Margin = new Thickness(8, 0, 8, 8);
        BuildFilterButtons();

        var topBox = new StackPanel();
        topBox.Children.Add(header);
        topBox.Children.Add(_search);
        topBox.Children.Add(_filterBar);
        topBox.Children.Add(new Border { Height = 1, Background = Ui.Line });

        DockPanel.SetDock(topBox, Dock.Top);
        dock.Children.Add(topBox);

        var scroll = new ScrollViewer
        {
            Content = _listHost,
            Margin = new Thickness(4, 4, 4, 4),
        };
        dock.Children.Add(scroll);
        return dock;
    }

    private void BuildFilterButtons()
    {
        _filterBar.Children.Clear();
        foreach (var (key, label) in Filters)
        {
            bool active = _activeFilter == key;
            var btn = new Button
            {
                Content = label,
                FontSize = 11,
                Padding = new Thickness(6, 2),
                Background = active ? Ui.Bg3 : Brushes.Transparent,
                Foreground = active ? Ui.Text0 : Ui.Text2,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(4),
            };
            btn.Click += (_, _) =>
            {
                _activeFilter = key;
                BuildFilterButtons();
                RebuildList();
            };
            _filterBar.Children.Add(btn);
        }
    }

    private Control BuildRow(string key, string feedId, string symbol, MarketWatchItem? item)
    {
        var symText = new TextBlock
        {
            Text = symbol,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = Ui.Text0,
        };
        var subText = new TextBlock
        {
            Text = item != null ? $"{item.Exchange} · {item.SourceSymbol}" : feedId,
            FontSize = 10,
            Foreground = Ui.Text2,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var left = new StackPanel { Spacing = 1 };
        left.Children.Add(symText);
        left.Children.Add(subText);

        var priceText = new TextBlock
        {
            Text = "—",
            FontSize = 12,
            FontWeight = FontWeight.Medium,
            Foreground = Ui.Text0,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var changeText = new TextBlock
        {
            Text = "",
            FontSize = 10.5,
            Foreground = Ui.Text2,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var right = new StackPanel { Spacing = 1, HorizontalAlignment = HorizontalAlignment.Right };
        right.Children.Add(priceText);
        right.Children.Add(changeText);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(left);
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);

        var row = new Border
        {
            Child = grid,
            Padding = new Thickness(8, 6),
            CornerRadius = new CornerRadius(6),
            Cursor = new Cursor(StandardCursorType.Hand),
            Background = string.Equals(key, _selectedKey, StringComparison.OrdinalIgnoreCase) ? Ui.Bg3 : Brushes.Transparent,
        };

        row.PointerEntered += (_, _) =>
        {
            if (!string.Equals(key, _selectedKey, StringComparison.OrdinalIgnoreCase))
                row.Background = Ui.Bg2;
        };
        row.PointerExited += (_, _) =>
        {
            if (!string.Equals(key, _selectedKey, StringComparison.OrdinalIgnoreCase))
                row.Background = Brushes.Transparent;
        };
        row.PointerPressed += (_, _) =>
        {
            SetActiveSymbol(feedId, symbol);
            _onSelect(feedId, symbol);
        };

        _rows[key] = (priceText, changeText, row);
        return row;
    }

    private async Task RefreshStatsAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var profile = _svc.Connections.Find(MarketWatchFeed.FeedId);
            if (profile == null || !profile.Enabled) return;
            if (_svc.Connections.GetFeed(profile.Id) is ITickerStatsProvider provider)
            {
                var stats = await provider.GetTickerStatsAsync(CancellationToken.None).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    _latestStats = stats;
                    ApplyStatsToRows();
                });
            }
        }
        catch
        {
            // ignore background refresh errors
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void ApplyStatsToRows()
    {
        foreach (var (key, ui) in _rows)
        {
            var idx = key.IndexOf(':');
            if (idx < 0) continue;
            var sym = key[(idx + 1)..];
            if (!_latestStats.TryGetValue(sym, out var st)) continue;

            var item = MarketWatchFeed.FindItem(sym);
            int dec = item != null ? TradingHub.Market.Instrument.DecimalPlaces(item.TickSize) : 2;
            ui.Price.Text = st.LastPrice.ToString("F" + dec, System.Globalization.CultureInfo.InvariantCulture);
            ui.Change.Text = $"{(st.ChangePercent >= 0 ? "+" : "")}{st.ChangePercent:0.00}%";
            ui.Change.Foreground = st.ChangePercent >= 0 ? Ui.Up : Ui.Down;
        }
    }

    public void Stop() => _refreshTimer.Stop();
}
