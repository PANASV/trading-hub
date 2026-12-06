using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Material.Icons;
using TradingHub.App.Services;
using TradingHub.Feeds.MarketWatch;
using TradingHub.Feeds.WalletWatch;

namespace TradingHub.App.Controls;

/// <summary>
/// 面向跟单交易员的右侧钱包跟踪面板：
/// - 顶部：监控钱包状态 + 账户净值汇总 + 近7天战绩（胜率/盈亏/PF）
/// - 共振横幅：多钱包同向持仓自动高亮
/// - 上半区：当前实时持仓卡片（方向/杠杆/HL标价/保证金占比/成本偏离/实时R:R/SL·TP·强平），点击切图
/// - 下半区：实时信号流（首仓/加仓%/减仓%/清仓/反手/整仓TP·SL），点击切图并自动滚动到信号所在K线
/// </summary>
internal sealed class WalletSignalsPanel : Border
{
    private readonly AppServices _svc;
    private readonly Action<string, string, DateTime?> _onJumpToSymbol;
    private readonly TextBlock _walletsTagText = new() { FontSize = 11, FontWeight = FontWeight.Medium };
    private readonly TextBlock _summaryText = new() { FontSize = 11.5, Foreground = Ui.Text1 };
    private readonly TextBlock _statsText = new() { FontSize = 11, Foreground = Ui.Text2 };
    private readonly TextBlock _statusDotText = new() { Text = "●", FontSize = 11, Foreground = Ui.Up, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _confluenceHost = new() { Spacing = 4 };
    private readonly StackPanel _positionsHost = new() { Spacing = 6 };
    private readonly StackPanel _signalsHost = new() { Spacing = 6 };
    private readonly StackPanel _walletBar = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly StackPanel _scopeBar = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly StackPanel _actionBar = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly DispatcherTimer _refreshTimer;

    private string _activeChartSymbol = "";
    private string _selectedWallet = ""; // "" = 全部钱包
    private bool _onlyCurrentSymbol;
    private string _actionFilter = "all"; // all | entry | exit | tpsl

    private static readonly IBrush GreenBg = new SolidColorBrush(Color.FromArgb(40, 46, 204, 113));
    private static readonly IBrush RedBg = new SolidColorBrush(Color.FromArgb(40, 235, 87, 87));
    private static readonly IBrush AmberBg = new SolidColorBrush(Color.FromArgb(40, 255, 196, 61));
    private static readonly IBrush PurpleBg = new SolidColorBrush(Color.FromArgb(45, 180, 120, 255));
    private static readonly IBrush CyanBg = new SolidColorBrush(Color.FromArgb(35, 56, 189, 248));
    private static readonly IBrush AmberFg = new SolidColorBrush(Color.FromRgb(255, 196, 61));
    private static readonly IBrush PurpleFg = new SolidColorBrush(Color.FromRgb(196, 148, 255));
    private static readonly IBrush CyanFg = new SolidColorBrush(Color.FromRgb(86, 204, 242));

    public WalletSignalsPanel(AppServices svc, Action<string, string, DateTime?> onJumpToSymbol)
    {
        _svc = svc;
        _onJumpToSymbol = onJumpToSymbol;
        Background = Ui.Bg1;
        BorderBrush = Ui.Line;
        BorderThickness = new Thickness(1, 0, 0, 0);

        Child = Build();
        RefreshAll();

        _svc.WalletWatcher.HistorySynced += () => Dispatcher.UIThread.Post(RefreshAll);
        _svc.WalletWatcher.PortfolioUpdated += () => Dispatcher.UIThread.Post(RefreshPositions);
        _svc.WalletWatcher.SignalReceived += _ => Dispatcher.UIThread.Post(RefreshSignalsAndStats);

        _refreshTimer = new DispatcherTimer(TimeSpan.FromSeconds(15), DispatcherPriority.Background, (_, _) =>
        {
            _ = _svc.WalletWatcher.RefreshPortfoliosAsync();
            Dispatcher.UIThread.Post(RefreshSignalsAndStats);
        });
        _refreshTimer.Start();
    }

    public void SetActiveChartSymbol(string symbol)
    {
        if (string.Equals(_activeChartSymbol, symbol, StringComparison.OrdinalIgnoreCase)) return;
        _activeChartSymbol = symbol;
        if (_onlyCurrentSymbol) RefreshSignals();
    }

    public void RefreshAll()
    {
        UpdateWalletHeader();
        BuildFilterBars();
        RefreshPositions();
        RefreshSignalsAndStats();
    }

    private void RefreshSignalsAndStats()
    {
        RefreshStats();
        RefreshSignals();
    }

    private void UpdateWalletHeader()
    {
        var wallets = _svc.WalletWatcher.Wallets;
        _walletsTagText.Text = wallets.Count == 0
            ? "未配置钱包"
            : wallets.Count <= 2
                ? string.Join(", ", wallets.Select(w => w.Label))
                : $"{wallets.Count} 个钱包";
        _walletsTagText.Foreground = AmberFg;
    }

    private Control Build()
    {
        var root = new DockPanel();

        var refreshBtn = new Button
        {
            Classes = { "ghost" },
            Padding = new Thickness(4),
            Content = Ui.Icon(MaterialIconKind.Refresh, 15, Ui.Text1),
        };
        ToolTip.SetTip(refreshBtn, "立即刷新持仓、TP/SL 与信号");
        refreshBtn.Click += (_, _) => _ = _svc.WalletWatcher.RefreshPortfoliosAsync();

        var header = new DockPanel { Margin = new Thickness(12, 10, 8, 4) };
        DockPanel.SetDock(refreshBtn, Dock.Right);
        header.Children.Add(refreshBtn);
        header.Children.Add(Ui.H(6,
            _statusDotText,
            new TextBlock { Text = "跟单信号", FontSize = 13.5, FontWeight = FontWeight.SemiBold, Foreground = Ui.Text0, VerticalAlignment = VerticalAlignment.Center },
            new Border
            {
                Background = AmberBg,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1),
                Child = _walletsTagText,
            }));

        _summaryText.Margin = new Thickness(12, 0, 12, 2);
        _summaryText.Text = "正在同步钱包持仓与历史信号…";
        _statsText.Margin = new Thickness(12, 0, 12, 8);
        _statsText.Text = "7日战绩统计中…";

        _confluenceHost.Margin = new Thickness(10, 6, 10, 0);

        var posTitle = new TextBlock
        {
            Text = "当前实时持仓",
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = Ui.Text2,
            Margin = new Thickness(12, 6, 12, 4),
        };
        var posScroll = new ScrollViewer
        {
            MaxHeight = 290,
            Content = _positionsHost,
            Margin = new Thickness(10, 0, 10, 8),
        };

        BuildFilterBars();
        var filterWrap = new StackPanel
        {
            Spacing = 5,
            Margin = new Thickness(10, 8, 10, 8),
        };
        filterWrap.Children.Add(_walletBar);
        filterWrap.Children.Add(_scopeBar);
        filterWrap.Children.Add(_actionBar);

        var topStack = new StackPanel();
        topStack.Children.Add(header);
        topStack.Children.Add(_summaryText);
        topStack.Children.Add(_statsText);
        topStack.Children.Add(new Border { Height = 1, Background = Ui.Line });
        topStack.Children.Add(_confluenceHost);
        topStack.Children.Add(posTitle);
        topStack.Children.Add(posScroll);
        topStack.Children.Add(new Border { Height = 1, Background = Ui.Line });
        topStack.Children.Add(filterWrap);
        topStack.Children.Add(new Border { Height = 1, Background = Ui.Line });

        DockPanel.SetDock(topStack, Dock.Top);
        root.Children.Add(topStack);

        var sigScroll = new ScrollViewer
        {
            Content = _signalsHost,
            Margin = new Thickness(10, 8, 10, 10),
        };
        root.Children.Add(sigScroll);
        return root;
    }

    private void BuildFilterBars()
    {
        // 多钱包切换条（仅监控 >= 2 个钱包时显示）
        var wallets = _svc.WalletWatcher.Wallets;
        _walletBar.Children.Clear();
        _walletBar.IsVisible = wallets.Count >= 2;
        if (wallets.Count >= 2)
        {
            if (!string.IsNullOrEmpty(_selectedWallet) && !wallets.Any(w => w.Address.Equals(_selectedWallet, StringComparison.OrdinalIgnoreCase)))
                _selectedWallet = "";
            _walletBar.Children.Add(FilterChip("全部钱包", _selectedWallet == "", () =>
            {
                _selectedWallet = "";
                BuildFilterBars();
                RefreshPositions();
                RefreshSignalsAndStats();
            }));
            foreach (var w in wallets)
            {
                string addr = w.Address;
                _walletBar.Children.Add(FilterChip(w.Label, _selectedWallet.Equals(addr, StringComparison.OrdinalIgnoreCase), () =>
                {
                    _selectedWallet = addr;
                    BuildFilterBars();
                    RefreshPositions();
                    RefreshSignalsAndStats();
                }));
            }
        }

        _scopeBar.Children.Clear();
        _scopeBar.Children.Add(FilterChip("全部品种", !_onlyCurrentSymbol, () =>
        {
            _onlyCurrentSymbol = false;
            BuildFilterBars();
            RefreshSignals();
        }));
        _scopeBar.Children.Add(FilterChip("仅当前图表", _onlyCurrentSymbol, () =>
        {
            _onlyCurrentSymbol = true;
            BuildFilterBars();
            RefreshSignals();
        }));

        _actionBar.Children.Clear();
        foreach (var (key, label) in new[] { ("all", "全部动作"), ("entry", "开仓/加仓"), ("exit", "减仓/清仓"), ("tpsl", "TP / SL") })
        {
            string k = key;
            _actionBar.Children.Add(FilterChip(label, _actionFilter == k, () =>
            {
                _actionFilter = k;
                BuildFilterBars();
                RefreshSignals();
            }));
        }
    }

    private static Button FilterChip(string text, bool active, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            FontSize = 11,
            Padding = new Thickness(7, 2.5),
            Background = active ? Ui.Bg3 : Brushes.Transparent,
            Foreground = active ? Ui.Text0 : Ui.Text2,
            BorderBrush = active ? Ui.Line : Brushes.Transparent,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void RefreshStats()
    {
        var st = _svc.WalletWatcher.GetRecentStats(7, string.IsNullOrEmpty(_selectedWallet) ? null : _selectedWallet);
        if (st.ClosedTrades == 0)
        {
            _statsText.Text = "近7日暂无平仓记录";
            _statsText.Foreground = Ui.Text2;
            return;
        }

        string pnlSign = st.TotalClosedPnl >= 0 ? "+" : "";
        _statsText.Text = $"7日战绩: {pnlSign}{FormatUsd(st.TotalClosedPnl)} · 胜率 {st.WinRatePct:0.0}% ({st.Wins}胜/{st.Losses}负) · PF {st.ProfitFactor:0.##}";
        _statsText.Foreground = st.TotalClosedPnl >= 0 ? Ui.Up : Ui.Down;
    }

    private void RefreshPositions()
    {
        _positionsHost.Children.Clear();
        _confluenceHost.Children.Clear();

        // 多钱包共振横幅
        var confluences = _svc.WalletWatcher.GetConfluence();
        _confluenceHost.IsVisible = confluences.Count > 0;
        foreach (var c in confluences)
        {
            var banner = new Border
            {
                Background = AmberBg,
                BorderBrush = AmberFg,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 5),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = new TextBlock
                {
                    Text = $"⚡ 多钱包共振 {(c.IsLong ? "做多" : "做空")} {c.Coin} · {string.Join("+", c.WalletLabels)} ({FormatUsd(c.TotalNotionalUsd)})",
                    FontSize = 11,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = AmberFg,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            };
            banner.PointerPressed += (_, _) => JumpToCoin(c.Coin, null);
            _confluenceHost.Children.Add(banner);
        }

        var portfolios = _svc.WalletWatcher.GetPortfolios();
        if (!string.IsNullOrEmpty(_selectedWallet))
            portfolios = portfolios.Where(p => p.Wallet.Equals(_selectedWallet, StringComparison.OrdinalIgnoreCase)).ToList();

        if (portfolios.Count == 0)
        {
            _summaryText.Text = "等待 Hyperliquid 持仓快照…";
            _positionsHost.Children.Add(EmptyHint("暂无持仓数据"));
            return;
        }

        decimal totalEquity = portfolios.Sum(p => p.AccountValue);
        decimal totalMargin = portfolios.Sum(p => p.TotalMarginUsed);
        var allPositions = portfolios.SelectMany(p => p.Positions).OrderByDescending(p => p.PositionValue).ToList();
        decimal totalUpnl = allPositions.Sum(p => p.UnrealizedPnl);

        _summaryText.Text = $"净值 {FormatUsd(totalEquity)} · 持仓 {allPositions.Count} · 浮盈 {(totalUpnl >= 0 ? "+" : "")}{FormatUsd(totalUpnl)} · 保证金 {FormatUsd(totalMargin)}";

        if (allPositions.Count == 0)
        {
            _positionsHost.Children.Add(EmptyHint("当前空仓（无活跃持仓）"));
            return;
        }

        bool multiWallet = _svc.WalletWatcher.Wallets.Count >= 2;
        foreach (var pos in allPositions)
            _positionsHost.Children.Add(BuildPositionCard(pos, multiWallet));
    }

    private Control BuildPositionCard(WalletPosition pos, bool showWalletLabel)
    {
        var dirBadge = new Border
        {
            Background = pos.IsLong ? GreenBg : RedBg,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2),
            Child = new TextBlock
            {
                Text = $"{(pos.IsLong ? "多" : "空")} {pos.Leverage:0.#}x",
                FontSize = 11,
                FontWeight = FontWeight.Bold,
                Foreground = pos.IsLong ? Ui.Up : Ui.Down,
            },
        };

        var coinTitle = showWalletLabel ? $"{pos.Coin} · {pos.Label}" : pos.Coin;
        var coinText = new TextBlock
        {
            Text = coinTitle,
            FontSize = 13,
            FontWeight = FontWeight.Bold,
            Foreground = Ui.Text0,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
        };

        var pnlText = new TextBlock
        {
            Text = $"{(pos.UnrealizedPnl >= 0 ? "+" : "")}{FormatUsd(pos.UnrealizedPnl)} ({(pos.ReturnOnEquityPct >= 0 ? "+" : "")}{pos.ReturnOnEquityPct:0.0}%)",
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = pos.UnrealizedPnl >= 0 ? Ui.Up : Ui.Down,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        var row1 = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*") };
        row1.Children.Add(dirBadge);
        Grid.SetColumn(coinText, 1);
        row1.Children.Add(coinText);
        Grid.SetColumn(pnlText, 2);
        row1.Children.Add(pnlText);

        var marginPart = pos.MarginSharePct > 0 ? $" · 占净值 {pos.MarginSharePct:0.#}%" : "";
        var row2 = new TextBlock
        {
            Text = $"均价 {FormatPx(pos.EntryPrice)} · 标价 {FormatPx(pos.MarkPrice)} · 仓位 {FormatUsd(pos.PositionValue)}{marginPart}",
            FontSize = 10.8,
            Foreground = Ui.Text1,
            TextWrapping = TextWrapping.Wrap,
        };

        // 跟单决策条：成本偏离度 + 实时盈亏比 R:R
        var decisionRow = new WrapPanel { ItemSpacing = 5, LineSpacing = 3 };
        decimal diff = pos.CostDiffPct;
        if (diff <= -0.1m)
        {
            decisionRow.Children.Add(LevelTag($"比大佬划算 {Math.Abs(diff):0.2}% · 好位置", GreenBg, Ui.Up));
        }
        else if (diff <= 0.35m)
        {
            decisionRow.Children.Add(LevelTag($"贴近成本 {(diff >= 0 ? "+" : "")}{diff:0.2}% · 可跟", CyanBg, CyanFg));
        }
        else if (diff <= 1.2m)
        {
            decisionRow.Children.Add(LevelTag($"已偏离成本 +{diff:0.2}%", AmberBg, AmberFg));
        }
        else
        {
            decisionRow.Children.Add(LevelTag($"偏离 +{diff:0.2}% · 慎追", RedBg, Ui.Down));
        }

        if (pos.RiskRewardRatio is { } rr && pos.StopLossDistPct is { } slDist && pos.TakeProfitDistPct is { } tpDist)
        {
            var rrBg = rr >= 2m ? GreenBg : rr >= 1m ? AmberBg : RedBg;
            var rrFg = rr >= 2m ? Ui.Up : rr >= 1m ? AmberFg : Ui.Down;
            decisionRow.Children.Add(LevelTag($"R:R {rr:0.0} (SL -{slDist:0.1}% / TP +{tpDist:0.1}%)", rrBg, rrFg));
        }

        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(row1);
        stack.Children.Add(row2);
        stack.Children.Add(decisionRow);

        if (pos.StopLossPrice.HasValue || pos.TakeProfitPrice.HasValue || pos.LiquidationPrice.HasValue)
        {
            var pills = new WrapPanel { ItemSpacing = 6, LineSpacing = 3 };
            if (pos.TakeProfitPrice.HasValue)
                pills.Children.Add(LevelTag($"TP {FormatPx(pos.TakeProfitPrice.Value)}", GreenBg, Ui.Up));
            if (pos.StopLossPrice.HasValue)
                pills.Children.Add(LevelTag($"SL {FormatPx(pos.StopLossPrice.Value)}", RedBg, Ui.Down));
            if (pos.LiquidationPrice.HasValue)
                pills.Children.Add(LevelTag($"强平 {FormatPx(pos.LiquidationPrice.Value)}", Ui.Bg3, Ui.Text2));
            stack.Children.Add(pills);
        }

        var card = new Border
        {
            Background = Ui.Bg2,
            BorderBrush = Ui.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(9, 7),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = stack,
        };

        card.PointerPressed += (_, _) => JumpToCoin(pos.Coin, null);
        return card;
    }

    private void RefreshSignals()
    {
        _signalsHost.Children.Clear();
        var all = _svc.WalletWatcher.GetAllSignals();
        IEnumerable<WalletSignal> filtered = all;

        if (!string.IsNullOrEmpty(_selectedWallet))
            filtered = filtered.Where(s => s.Wallet.Equals(_selectedWallet, StringComparison.OrdinalIgnoreCase));

        if (_onlyCurrentSymbol && !string.IsNullOrWhiteSpace(_activeChartSymbol))
            filtered = filtered.Where(s => HyperliquidWalletWatcher.MatchesChartSymbol(s.Coin, _activeChartSymbol));

        filtered = _actionFilter switch
        {
            "entry" => filtered.Where(s => s.ActionKind is WalletActionKind.NewEntry or WalletActionKind.Add or WalletActionKind.Flip),
            "exit" => filtered.Where(s => s.ActionKind is WalletActionKind.Reduce or WalletActionKind.FullClose),
            "tpsl" => filtered.Where(s => s.ActionKind is WalletActionKind.TpSlSet or WalletActionKind.TpSlTriggered or WalletActionKind.TpSlCancel),
            _ => filtered,
        };

        var latest = filtered.OrderByDescending(s => s.TimeUtc).Take(80).ToList();
        if (latest.Count == 0)
        {
            _signalsHost.Children.Add(EmptyHint(_onlyCurrentSymbol
                ? $"当前品种 ({_activeChartSymbol}) 暂无钱包信号"
                : "暂无符合条件的钱包信号"));
            return;
        }

        bool multiWallet = _svc.WalletWatcher.Wallets.Count >= 2;
        foreach (var sig in latest)
            _signalsHost.Children.Add(BuildSignalCard(sig, multiWallet));
    }

    private Control BuildSignalCard(WalletSignal sig, bool showWalletLabel)
    {
        bool isTp = sig.Direction.Contains("TP", StringComparison.OrdinalIgnoreCase);
        bool isSl = sig.Direction.Contains("SL", StringComparison.OrdinalIgnoreCase);

        IBrush accentFg;
        IBrush badgeBg;

        if (isTp)
        {
            accentFg = Ui.Up;
            badgeBg = GreenBg;
        }
        else if (isSl)
        {
            accentFg = Ui.Down;
            badgeBg = RedBg;
        }
        else if (sig.ActionKind == WalletActionKind.Flip)
        {
            accentFg = PurpleFg;
            badgeBg = PurpleBg;
        }
        else if (sig.ActionKind is WalletActionKind.Reduce or WalletActionKind.FullClose)
        {
            accentFg = AmberFg;
            badgeBg = AmberBg;
        }
        else
        {
            accentFg = sig.IsBuy ? Ui.Up : Ui.Down;
            badgeBg = sig.IsBuy ? GreenBg : RedBg;
        }

        var badge = new Border
        {
            Background = badgeBg,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1.5),
            Child = new TextBlock { Text = sig.SemanticBadge, FontSize = 11, FontWeight = FontWeight.Bold, Foreground = accentFg },
        };

        var coinText = new TextBlock
        {
            Text = showWalletLabel ? $"{sig.Coin} · {sig.Label}" : sig.Coin,
            FontSize = 12.5,
            FontWeight = FontWeight.Bold,
            Foreground = Ui.Text0,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var notionalText = new TextBlock
        {
            Text = sig.NotionalUsd > 0 ? FormatUsd(sig.NotionalUsd) : "",
            FontSize = 12,
            FontWeight = sig.NotionalUsd >= 50_000m ? FontWeight.Bold : FontWeight.Medium,
            Foreground = sig.NotionalUsd >= 50_000m ? AmberFg : Ui.Text0,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var timeText = new TextBlock
        {
            Text = FormatRelativeTime(sig.TimeUtc),
            FontSize = 10.5,
            Foreground = Ui.Text2,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var row1 = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*") };
        row1.Children.Add(badge);
        Grid.SetColumn(coinText, 1);
        row1.Children.Add(coinText);
        Grid.SetColumn(notionalText, 2);
        row1.Children.Add(notionalText);
        Grid.SetColumn(timeText, 3);
        row1.Children.Add(timeText);

        var detailLine = sig.TotalSize <= 0
            ? $"触发价 {FormatPx(sig.AvgPrice)}  ·  整仓"
            : $"均价 {FormatPx(sig.AvgPrice)}  ·  量 {sig.TotalSize:0.####}";
        if (sig.FillCount > 1) detailLine += $" ({sig.FillCount}笔)";

        var row2Left = new TextBlock { Text = detailLine, FontSize = 11, Foreground = Ui.Text1 };
        var row2 = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row2.Children.Add(row2Left);
        if (sig.ClosedPnl != 0)
        {
            var pnl = new TextBlock
            {
                Text = $"盈亏 {(sig.ClosedPnl >= 0 ? "+" : "")}{FormatUsd(sig.ClosedPnl)}",
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = sig.ClosedPnl >= 0 ? Ui.Up : Ui.Down,
            };
            Grid.SetColumn(pnl, 1);
            row2.Children.Add(pnl);
        }

        var content = new StackPanel { Spacing = 4 };
        content.Children.Add(row1);
        content.Children.Add(row2);

        var strip = new Border { Width = 3, Background = accentFg, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 1, 8, 1) };
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        body.Children.Add(strip);
        Grid.SetColumn(content, 1);
        body.Children.Add(content);

        var card = new Border
        {
            Background = Ui.Bg2,
            BorderBrush = Ui.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(8, 7),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = body,
        };
        ToolTip.SetTip(card, sig.DetailTooltip + "\n(点击跳转到对应 K 线时刻)");
        card.PointerPressed += (_, _) => JumpToCoin(sig.Coin, sig.TimeUtc);
        return card;
    }

    private void JumpToCoin(string coin, DateTime? targetTimeUtc)
    {
        foreach (var item in MarketWatchFeed.DefaultWatchlist)
        {
            if (HyperliquidWalletWatcher.MatchesChartSymbol(coin, item.Symbol))
            {
                _onJumpToSymbol(MarketWatchFeed.FeedId, item.Symbol, targetTimeUtc);
                return;
            }
        }
    }

    private static Border LevelTag(string text, IBrush bg, IBrush fg) => new()
    {
        Background = bg,
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(5, 1.5),
        Child = new TextBlock { Text = text, FontSize = 10.5, FontWeight = FontWeight.Medium, Foreground = fg },
    };

    private static TextBlock EmptyHint(string text) => new()
    {
        Text = text,
        FontSize = 11.5,
        Foreground = Ui.Text2,
        HorizontalAlignment = HorizontalAlignment.Center,
        Margin = new Thickness(0, 12, 0, 12),
    };

    private static string FormatPx(decimal px) => px.ToString("0.####", CultureInfo.InvariantCulture);

    private static string FormatUsd(decimal usd)
    {
        decimal a = Math.Abs(usd);
        string sign = usd < 0 ? "-" : "";
        if (a >= 1_000_000m) return $"{sign}${a / 1_000_000m:0.##}M";
        if (a >= 1_000m) return $"{sign}${a / 1_000m:0.#}K";
        return $"{sign}${a:0.##}";
    }

    private static string FormatRelativeTime(DateTime utc)
    {
        var diff = DateTime.UtcNow - utc;
        if (diff.TotalSeconds < 60) return "刚刚";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}分钟前";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours}小时前";
        return WalletSignal.ToEasternTime(utc).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) + " ET";
    }

    public void Stop() => _refreshTimer.Stop();
}
