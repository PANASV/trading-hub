using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace TradingHub.Feeds.WalletWatch;

public sealed record WatchedWallet(string Address, string Label);

public enum WalletActionKind
{
    NewEntry,
    Add,
    Reduce,
    FullClose,
    Flip,
    TpSlSet,
    TpSlTriggered,
    TpSlCancel,
    OrderOther,
}

public sealed record WalletTradeLink(
    DateTime OpenTimeUtc,
    decimal OpenPrice,
    DateTime CloseTimeUtc,
    decimal ClosePrice,
    bool IsLong,
    decimal Pnl);

public sealed record WalletStats(
    int Days,
    int ClosedTrades,
    int Wins,
    int Losses,
    decimal TotalClosedPnl,
    decimal WinRatePct,
    decimal ProfitFactor);

public sealed record WalletConfluence(
    string Coin,
    bool IsLong,
    IReadOnlyList<string> WalletLabels,
    decimal TotalNotionalUsd);

public sealed record WalletPosition(
    string Wallet,
    string Label,
    string Coin,
    bool IsLong,
    decimal Size,
    decimal EntryPrice,
    decimal MarkPrice,
    decimal PositionValue,
    decimal MarginUsed,
    decimal MarginSharePct,
    decimal UnrealizedPnl,
    decimal ReturnOnEquityPct,
    decimal Leverage,
    decimal? LiquidationPrice,
    decimal? StopLossPrice,
    decimal? TakeProfitPrice)
{
    /// <summary>现价相对大佬成本的有利/不利偏离（%）：负数 = 比大佬成本更划算；正数 = 已朝盈利方向偏离（追高/追空风险）。</summary>
    public decimal CostDiffPct => EntryPrice > 0 && MarkPrice > 0
        ? (IsLong ? (MarkPrice - EntryPrice) / EntryPrice * 100m : (EntryPrice - MarkPrice) / EntryPrice * 100m)
        : 0m;

    /// <summary>按当前标价入场到 SL 的止损距离（%，正数表示不利距离）。</summary>
    public decimal? StopLossDistPct => StopLossPrice is { } sl && MarkPrice > 0
        ? (IsLong ? (MarkPrice - sl) / MarkPrice * 100m : (sl - MarkPrice) / MarkPrice * 100m)
        : null;

    /// <summary>按当前标价入场到 TP 的目标距离（%，正数表示有利距离）。</summary>
    public decimal? TakeProfitDistPct => TakeProfitPrice is { } tp && MarkPrice > 0
        ? (IsLong ? (tp - MarkPrice) / MarkPrice * 100m : (MarkPrice - tp) / MarkPrice * 100m)
        : null;

    /// <summary>按当前标价入场的实时盈亏比 R:R（仅当 SL 和 TP 均有效且距离 > 0 时返回）。</summary>
    public decimal? RiskRewardRatio => StopLossDistPct is > 0.01m and var risk && TakeProfitDistPct is > 0.01m and var reward
        ? Math.Round(reward / risk, 2)
        : null;
}

public sealed record WalletTpSlLevel(
    string Wallet,
    string Label,
    string Coin,
    bool IsTakeProfit,
    decimal Price,
    decimal Size,
    DateTime UpdatedAtUtc);

public sealed record WalletPortfolio(
    string Wallet,
    string Label,
    decimal AccountValue,
    decimal TotalMarginUsed,
    IReadOnlyList<WalletPosition> Positions,
    DateTime UpdatedAtUtc);

public sealed record WalletSignal(
    string Id,
    DateTime TimeUtc,
    string Wallet,
    string Label,
    string Coin,
    string Direction,
    bool IsBuy,
    bool IsEntry,
    decimal AvgPrice,
    decimal TotalSize,
    decimal NotionalUsd,
    decimal ClosedPnl,
    int FillCount,
    WalletActionKind ActionKind = WalletActionKind.NewEntry,
    decimal? SizeChangePct = null)
{
    /// <summary>是否为高优先级跟单动作（首仓、反手、清仓、TP/SL 设定或触发、大额加减仓 >= $25K）。</summary>
    public bool IsHighPriority => ActionKind switch
    {
        WalletActionKind.NewEntry or WalletActionKind.Flip or WalletActionKind.FullClose
            or WalletActionKind.TpSlSet or WalletActionKind.TpSlTriggered => true,
        WalletActionKind.Add or WalletActionKind.Reduce => NotionalUsd >= 25_000m,
        _ => false,
    };

    /// <summary>右侧跟单面板展示的语义化动作徽章（首仓/加仓%/减仓%/清仓/反手/TP·SL）。</summary>
    public string SemanticBadge => ActionKind switch
    {
        WalletActionKind.NewEntry => IsBuy ? "首仓多" : "首仓空",
        WalletActionKind.Add => SizeChangePct is > 0 and var p
            ? $"{(IsBuy ? "加多" : "加空")} +{p:0}%"
            : (IsBuy ? "加多" : "加空"),
        WalletActionKind.Reduce => SizeChangePct is > 0 and var p
            ? $"{(IsBuy ? "减空" : "减多")} -{p:0}%"
            : (IsBuy ? "减空" : "减多"),
        WalletActionKind.FullClose => IsBuy ? "清仓空" : "清仓多",
        WalletActionKind.Flip => Direction == "Long > Short" ? "反手多→空" : "反手空→多",
        _ => Direction,
    };

    public string ShortLabel
    {
        get
        {
            string dirShort = ActionKind switch
            {
                WalletActionKind.NewEntry => IsBuy ? "Long" : "Short",
                WalletActionKind.Add => IsBuy ? "+Long" : "+Short",
                WalletActionKind.Reduce => IsBuy ? "-Short" : "-Long",
                WalletActionKind.FullClose => IsBuy ? "Close Short" : "Close Long",
                WalletActionKind.Flip => Direction == "Long > Short" ? "L>S" : "S>L",
                _ => Direction switch
                {
                    "Open Long" => "Long",
                    "Close Long" => "Close Long",
                    "Open Short" => "Short",
                    "Close Short" => "Close Short",
                    "Long > Short" => "L>S",
                    "Short > Long" => "S>L",
                    "Buy" => "Buy",
                    "Sell" => "Sell",
                    "设止盈 TP" or "整仓TP" => "TP",
                    "触发止盈 TP" or "触发整仓TP" => "TP Hit",
                    "撤止盈 TP" or "撤整仓TP" => "Cancel TP",
                    "设止损 SL" or "整仓SL" => "SL",
                    "触发止损 SL" or "触发整仓SL" => "SL Hit",
                    "撤止损 SL" or "撤整仓SL" => "Cancel SL",
                    _ => Direction,
                },
            };
            string px = AvgPrice.ToString("0.####", CultureInfo.InvariantCulture);
            if (TotalSize <= 0) return $"{dirShort} @{px}";
            string qty = TotalSize.ToString("0.####", CultureInfo.InvariantCulture);
            return $"{dirShort} {qty}@{px}";
        }
    }

    public string DetailTooltip
    {
        get
        {
            var sb = new StringBuilder();
            sb.AppendLine($"钱包信号 · {Label}");
            sb.AppendLine($"{Coin} · {SemanticBadge} ({Direction})");
            if (TotalSize <= 0)
                sb.AppendLine($"触发价: {AvgPrice.ToString("0.####", CultureInfo.InvariantCulture)} (整仓)");
            else
                sb.AppendLine($"均价: {AvgPrice.ToString("0.####", CultureInfo.InvariantCulture)}  数量: {TotalSize.ToString("0.####", CultureInfo.InvariantCulture)}");
            if (NotionalUsd > 0)
                sb.AppendLine($"名义金额: {FormatNotional(NotionalUsd)} ({FillCount} 笔聚合)");
            if (ClosedPnl != 0)
                sb.AppendLine($"已实现盈亏: {(ClosedPnl >= 0 ? "+" : "")}${ClosedPnl:0.##}");
            var etTime = ToEasternTime(TimeUtc);
            sb.Append($"时间(美东): {etTime:yyyy-MM-dd HH:mm:ss} ET");
            return sb.ToString();
        }
    }

    private static readonly TimeZoneInfo EasternTz = ResolveEasternTz();

    private static TimeZoneInfo ResolveEasternTz()
    {
        foreach (var id in new[] { "America/New_York", "Eastern Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch { }
        }
        return TimeZoneInfo.Utc;
    }

    public static DateTime ToEasternTime(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), EasternTz);

    private static string FormatNotional(decimal usd)
    {
        decimal a = Math.Abs(usd);
        if (a >= 1_000_000m) return $"${usd / 1_000_000m:0.##}M";
        if (a >= 1_000m) return $"${usd / 1_000m:0.#}K";
        return $"${usd:0}";
    }
}

/// <summary>
/// 直连 Hyperliquid 公开 REST + WebSocket 监听目标钱包（与 hl-wallet-watch 同源，无需 API Key）：
/// - 启动时通过 POST /info (userFills) 拉取历史成交并按 1.5s 聚合，用于 K 线历史回填标注
/// - 通过 wss://api.hyperliquid.xyz/ws 订阅 userFills 实时推送，收到新成交即刻通知图表标注
/// </summary>
public sealed class HyperliquidWalletWatcher : IDisposable
{
    private const string RestUrl = "https://api.hyperliquid.xyz/info";
    private const string WsUrl = "wss://api.hyperliquid.xyz/ws";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly string? _storageFile;
    private List<WatchedWallet> _wallets;
    private readonly ConcurrentDictionary<string, byte> _seenTids = new();
    private readonly ConcurrentDictionary<string, byte> _seenOrders = new();
    private readonly HashSet<string> _seenSignalIds = new(StringComparer.Ordinal);
    private readonly List<WalletSignal> _signals = new();
    private readonly Dictionary<string, WalletPortfolio> _portfolios = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<WalletTpSlLevel>> _tpSlByWallet = new(StringComparer.OrdinalIgnoreCase);
    private List<string>? _cachedDexNames;
    private readonly object _lock = new();
    private readonly object _fileLock = new();
    private CancellationTokenSource? _cts;

    public event Action<WalletSignal>? SignalReceived;
    public event Action? HistorySynced;
    public event Action? PortfolioUpdated;
    public event Action<string>? StatusChanged;

    public HyperliquidWalletWatcher(IEnumerable<string> walletSpecs, string? storageDir = null)
    {
        _wallets = ParseWallets(walletSpecs);
        if (!string.IsNullOrWhiteSpace(storageDir))
        {
            Directory.CreateDirectory(storageDir);
            _storageFile = Path.Combine(storageDir, "signals.jsonl");
            LoadPersistedSignals();
        }
    }

    public string? StorageFilePath => _storageFile;

    private void LoadPersistedSignals()
    {
        if (string.IsNullOrEmpty(_storageFile) || !File.Exists(_storageFile)) return;
        var loaded = new List<WalletSignal>();
        try
        {
            foreach (var line in File.ReadLines(_storageFile, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var sig = JsonSerializer.Deserialize<WalletSignal>(line);
                    if (sig == null || string.IsNullOrEmpty(sig.Id)) continue;
                    if (_seenSignalIds.Add(sig.Id))
                    {
                        loaded.Add(sig);
                        if (sig.Id.StartsWith("ord-", StringComparison.Ordinal))
                            _seenOrders.TryAdd(sig.Id[4..], 0);
                        else
                            _seenTids.TryAdd(sig.Id, 0);
                    }
                }
                catch { /* skip corrupted line */ }
            }
        }
        catch { /* ignore read error */ }

        if (loaded.Count > 0)
        {
            loaded.Sort((a, b) => a.TimeUtc.CompareTo(b.TimeUtc));
            lock (_lock) _signals.AddRange(loaded);
        }
    }

    private void PersistSignals(IEnumerable<WalletSignal> newSignals)
    {
        if (string.IsNullOrEmpty(_storageFile)) return;
        try
        {
            var sb = new StringBuilder();
            foreach (var s in newSignals)
                sb.AppendLine(JsonSerializer.Serialize(s));
            if (sb.Length == 0) return;
            lock (_fileLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_storageFile)!);
                File.AppendAllText(_storageFile, sb.ToString(), Encoding.UTF8);
            }
        }
        catch { /* ignore write error */ }
    }

    public IReadOnlyList<WatchedWallet> Wallets
    {
        get { lock (_lock) return _wallets.ToList(); }
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_wallets.Count == 0 || _cts != null) return;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _ = Task.Run(() => RunAsync(ct), ct);
        }
    }

    /// <summary>在设置页修改监控钱包列表后热重载监听，无需重启 App。</summary>
    public void UpdateWallets(IEnumerable<string> walletSpecs)
    {
        var parsed = ParseWallets(walletSpecs);
        CancellationTokenSource? oldCts;
        lock (_lock)
        {
            oldCts = _cts;
            _cts = null;
            _wallets = parsed;
            _portfolios.Clear();
            _tpSlByWallet.Clear();
        }

        try { oldCts?.Cancel(); } catch { }
        oldCts?.Dispose();

        HistorySynced?.Invoke();
        PortfolioUpdated?.Invoke();

        if (parsed.Count > 0) Start();
    }

    /// <summary>统计最近 N 天的平仓战绩（胜率、总盈亏、盈亏比）。</summary>
    public WalletStats GetRecentStats(int days = 7, string? walletAddress = null)
    {
        var cutoff = DateTime.UtcNow.AddDays(-days);
        List<WalletSignal> closes;
        lock (_lock)
        {
            closes = _signals
                .Where(s => s.TimeUtc >= cutoff
                    && s.ClosedPnl != 0
                    && (string.IsNullOrEmpty(walletAddress) || string.Equals(s.Wallet, walletAddress, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        int wins = closes.Count(s => s.ClosedPnl > 0);
        int losses = closes.Count(s => s.ClosedPnl < 0);
        decimal grossWin = closes.Where(s => s.ClosedPnl > 0).Sum(s => s.ClosedPnl);
        decimal grossLoss = Math.Abs(closes.Where(s => s.ClosedPnl < 0).Sum(s => s.ClosedPnl));
        decimal totalPnl = closes.Sum(s => s.ClosedPnl);
        int total = wins + losses;
        decimal winRate = total > 0 ? Math.Round(wins * 100m / total, 1) : 0m;
        decimal pf = grossLoss > 0 ? Math.Round(grossWin / grossLoss, 2) : (grossWin > 0 ? 99m : 0m);
        return new WalletStats(days, total, wins, losses, totalPnl, winRate, pf);
    }

    /// <summary>将匹配当前图表品种的历史开仓→平仓配对成连线（供 K 线图绘制绿赢红亏虚线）。</summary>
    public IReadOnlyList<WalletTradeLink> GetTradeLinksForSymbol(string chartSymbol)
    {
        List<WalletSignal> list;
        lock (_lock)
        {
            list = _signals
                .Where(s => MatchesChartSymbol(s.Coin, chartSymbol)
                    && s.ActionKind is WalletActionKind.NewEntry or WalletActionKind.Add or WalletActionKind.Reduce or WalletActionKind.FullClose or WalletActionKind.Flip)
                .OrderBy(s => s.TimeUtc)
                .ToList();
        }

        var links = new List<WalletTradeLink>();
        // 按 (wallet, coin) 跟踪当前持仓的开仓时间和加权均价
        var openState = new Dictionary<string, (DateTime Time, decimal AvgPx, decimal Qty, bool IsLong)>(StringComparer.OrdinalIgnoreCase);

        foreach (var s in list)
        {
            string key = $"{s.Wallet}|{s.Coin}";
            if (s.ActionKind is WalletActionKind.NewEntry or WalletActionKind.Add)
            {
                bool isLong = s.IsBuy;
                if (openState.TryGetValue(key, out var cur) && cur.IsLong == isLong && cur.Qty > 0)
                {
                    decimal newQty = cur.Qty + s.TotalSize;
                    decimal newAvg = newQty > 0 ? (cur.AvgPx * cur.Qty + s.AvgPrice * s.TotalSize) / newQty : s.AvgPrice;
                    openState[key] = (cur.Time, newAvg, newQty, isLong);
                }
                else
                {
                    openState[key] = (s.TimeUtc, s.AvgPrice, s.TotalSize, isLong);
                }
            }
            else if (s.ActionKind is WalletActionKind.Reduce or WalletActionKind.FullClose or WalletActionKind.Flip)
            {
                if (openState.TryGetValue(key, out var cur) && cur.Qty > 0)
                {
                    links.Add(new WalletTradeLink(cur.Time, cur.AvgPx, s.TimeUtc, s.AvgPrice, cur.IsLong, s.ClosedPnl));
                    decimal rem = Math.Max(0m, cur.Qty - s.TotalSize);
                    if (s.ActionKind == WalletActionKind.FullClose || rem <= 0.000001m)
                        openState.Remove(key);
                    else if (s.ActionKind == WalletActionKind.Flip)
                        openState[key] = (s.TimeUtc, s.AvgPrice, s.TotalSize, s.IsBuy);
                    else
                        openState[key] = (cur.Time, cur.AvgPx, rem, cur.IsLong);
                }
            }
        }

        return links;
    }

    /// <summary>检测多钱包共振：当 >= 2 个不同监控钱包同时持有同方向仓位时返回共振列表。</summary>
    public IReadOnlyList<WalletConfluence> GetConfluence()
    {
        lock (_lock)
        {
            if (_portfolios.Count < 2) return Array.Empty<WalletConfluence>();
            var allPos = _portfolios.Values.SelectMany(p => p.Positions).ToList();
            return allPos
                .GroupBy(p => (Coin: NormalizeBase(p.Coin), p.IsLong))
                .Where(g => g.Select(x => x.Wallet).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= 2)
                .Select(g => new WalletConfluence(
                    g.First().Coin,
                    g.Key.IsLong,
                    g.Select(x => x.Label).Distinct().ToList(),
                    g.Sum(x => x.PositionValue)))
                .OrderByDescending(c => c.TotalNotionalUsd)
                .ToList();
        }
    }

    public IReadOnlyList<WalletSignal> GetAllSignals()
    {
        lock (_lock) return _signals.ToList();
    }

    public IReadOnlyList<WalletPortfolio> GetPortfolios()
    {
        lock (_lock) return _portfolios.Values.ToList();
    }

    /// <summary>获取匹配当前图表品种的最新活跃 TP/SL 价格（每个钱包每种类型取最新一根）与当前持仓。</summary>
    public (IReadOnlyList<WalletPosition> Positions, IReadOnlyList<WalletTpSlLevel> TpSlLevels) GetActiveLevelsForSymbol(string chartSymbol)
    {
        lock (_lock)
        {
            var pos = _portfolios.Values
                .SelectMany(p => p.Positions)
                .Where(p => MatchesChartSymbol(p.Coin, chartSymbol))
                .ToList();
            var tpsl = _tpSlByWallet.Values
                .SelectMany(x => x)
                .Where(x => MatchesChartSymbol(x.Coin, chartSymbol))
                .GroupBy(x => (x.Wallet, x.Coin, x.IsTakeProfit))
                .Select(g => g.OrderByDescending(x => x.UpdatedAtUtc).First())
                .ToList();
            return (pos, tpsl);
        }
    }

    private async Task<List<string>> GetDexNamesAsync(CancellationToken ct)
    {
        if (_cachedDexNames != null) return _cachedDexNames;
        var list = new List<string> { "" }; // "" 表示 Hyperliquid 主永续盘
        try
        {
            using var content = new StringContent("{\"type\":\"perpDexs\"}", Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(RestUrl, content, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("name", out var nEl))
                        {
                            var name = nEl.GetString();
                            if (!string.IsNullOrWhiteSpace(name) && !list.Contains(name, StringComparer.OrdinalIgnoreCase))
                                list.Add(name);
                        }
                    }
                }
            }
        }
        catch { /* ignore */ }

        if (!list.Contains("xyz", StringComparer.OrdinalIgnoreCase))
            list.Add("xyz");
        _cachedDexNames = list;
        return list;
    }

    public async Task RefreshPortfoliosAsync(CancellationToken ct = default)
    {
        var dexNames = await GetDexNamesAsync(ct).ConfigureAwait(false);
        bool changed = false;

        foreach (var w in _wallets)
        {
            try
            {
                decimal accountVal = 0m, marginUsed = 0m;
                var positions = new List<WalletPosition>();
                var walletTpSl = new List<WalletTpSlLevel>();

                foreach (var dex in dexNames)
                {
                    try
                    {
                        string statePayload = string.IsNullOrEmpty(dex)
                            ? JsonSerializer.Serialize(new { type = "clearinghouseState", user = w.Address })
                            : JsonSerializer.Serialize(new { type = "clearinghouseState", user = w.Address, dex });
                        using var stateContent = new StringContent(statePayload, Encoding.UTF8, "application/json");
                        using var stateResp = await _http.PostAsync(RestUrl, stateContent, ct).ConfigureAwait(false);
                        if (!stateResp.IsSuccessStatusCode) continue;
                        var stateBody = await stateResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        using var stateDoc = JsonDocument.Parse(stateBody);

                        // 同时查该 dex 的挂单以提取 SL / TP 触发价
                        var slByCoin = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
                        var tpByCoin = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
                        try
                        {
                            string ordPayload = string.IsNullOrEmpty(dex)
                                ? JsonSerializer.Serialize(new { type = "frontendOpenOrders", user = w.Address })
                                : JsonSerializer.Serialize(new { type = "frontendOpenOrders", user = w.Address, dex });
                            using var ordContent = new StringContent(ordPayload, Encoding.UTF8, "application/json");
                            using var ordResp = await _http.PostAsync(RestUrl, ordContent, ct).ConfigureAwait(false);
                            if (ordResp.IsSuccessStatusCode)
                            {
                                var ordBody = await ordResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                                using var ordDoc = JsonDocument.Parse(ordBody);
                                if (ordDoc.RootElement.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var o in ordDoc.RootElement.EnumerateArray())
                                    {
                                        string coin = o.TryGetProperty("coin", out var ce) ? (ce.GetString() ?? "") : "";
                                        if (string.IsNullOrEmpty(coin)) continue;
                                        string orderType = o.TryGetProperty("orderType", out var ot) ? (ot.GetString() ?? "") : "";
                                        decimal triggerPx = o.TryGetProperty("triggerPx", out var tpx) ? ParseDec(tpx) : 0m;
                                        if (triggerPx <= 0) continue;
                                        decimal sz = o.TryGetProperty("sz", out var szEl) ? ParseDec(szEl) : 0m;
                                        long tsMs = o.TryGetProperty("timestamp", out var tsEl) && tsEl.ValueKind == JsonValueKind.Number
                                            ? tsEl.GetInt64()
                                            : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                        var updatedAt = DateTimeOffset.FromUnixTimeMilliseconds(tsMs).UtcDateTime;

                                        if (orderType.Contains("Stop", StringComparison.OrdinalIgnoreCase))
                                        {
                                            slByCoin[coin] = triggerPx;
                                            walletTpSl.Add(new WalletTpSlLevel(w.Address, w.Label, coin, IsTakeProfit: false, triggerPx, sz, updatedAt));
                                        }
                                        else if (orderType.Contains("Take Profit", StringComparison.OrdinalIgnoreCase))
                                        {
                                            tpByCoin[coin] = triggerPx;
                                            walletTpSl.Add(new WalletTpSlLevel(w.Address, w.Label, coin, IsTakeProfit: true, triggerPx, sz, updatedAt));
                                        }
                                    }
                                }
                            }
                        }
                        catch { /* ignore open orders fetch failure */ }

                        if (stateDoc.RootElement.TryGetProperty("marginSummary", out var ms))
                        {
                            if (ms.TryGetProperty("accountValue", out var av)) accountVal += ParseDec(av);
                            if (ms.TryGetProperty("totalMarginUsed", out var mu)) marginUsed += ParseDec(mu);
                        }

                        if (stateDoc.RootElement.TryGetProperty("assetPositions", out var ap) && ap.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in ap.EnumerateArray())
                            {
                                if (!item.TryGetProperty("position", out var pos)) continue;
                                decimal szi = pos.TryGetProperty("szi", out var sziEl) ? ParseDec(sziEl) : 0m;
                                if (szi == 0) continue;
                                string coin = pos.TryGetProperty("coin", out var coinEl) ? (coinEl.GetString() ?? "") : "";
                                decimal entryPx = pos.TryGetProperty("entryPx", out var epEl) ? ParseDec(epEl) : 0m;
                                decimal posVal = pos.TryGetProperty("positionValue", out var pvEl) ? Math.Abs(ParseDec(pvEl)) : Math.Abs(szi * entryPx);
                                decimal markPx = Math.Abs(szi) > 0 && posVal > 0 ? posVal / Math.Abs(szi) : entryPx;
                                decimal marginPos = pos.TryGetProperty("marginUsed", out var muEl) ? ParseDec(muEl) : 0m;
                                decimal uPnl = pos.TryGetProperty("unrealizedPnl", out var upEl) ? ParseDec(upEl) : 0m;
                                decimal roe = pos.TryGetProperty("returnOnEquity", out var roeEl) ? ParseDec(roeEl) * 100m : 0m;
                                decimal lev = 1m;
                                if (pos.TryGetProperty("leverage", out var levEl) && levEl.ValueKind == JsonValueKind.Object && levEl.TryGetProperty("value", out var lv))
                                    lev = ParseDec(lv);
                                decimal? liqPx = null;
                                if (pos.TryGetProperty("liquidationPx", out var lqEl) && lqEl.ValueKind != JsonValueKind.Null)
                                {
                                    decimal lq = ParseDec(lqEl);
                                    if (lq > 0) liqPx = lq;
                                }

                                positions.Add(new WalletPosition(
                                    Wallet: w.Address,
                                    Label: w.Label,
                                    Coin: coin,
                                    IsLong: szi > 0,
                                    Size: Math.Abs(szi),
                                    EntryPrice: entryPx,
                                    MarkPrice: markPx,
                                    PositionValue: posVal,
                                    MarginUsed: marginPos,
                                    MarginSharePct: 0m,
                                    UnrealizedPnl: uPnl,
                                    ReturnOnEquityPct: roe,
                                    Leverage: lev,
                                    LiquidationPrice: liqPx,
                                    StopLossPrice: slByCoin.TryGetValue(coin, out var sl) ? sl : null,
                                    TakeProfitPrice: tpByCoin.TryGetValue(coin, out var tp) ? tp : null));
                            }
                        }
                    }
                    catch
                    {
                        // ignore single dex failure
                    }
                }

                // 用该钱包总净值回填每个持仓的保证金占比
                if (accountVal > 0)
                {
                    for (int i = 0; i < positions.Count; i++)
                    {
                        var p = positions[i];
                        decimal share = Math.Round(p.MarginUsed / accountVal * 100m, 1);
                        positions[i] = p with { MarginSharePct = share };
                    }
                }

                positions.Sort((a, b) => b.PositionValue.CompareTo(a.PositionValue));
                lock (_lock)
                {
                    _portfolios[w.Address] = new WalletPortfolio(w.Address, w.Label, accountVal, marginUsed, positions, DateTime.UtcNow);
                    _tpSlByWallet[w.Address] = walletTpSl;
                }
                changed = true;
            }
            catch
            {
                // ignore single wallet failure
            }
        }

        if (changed) PortfolioUpdated?.Invoke();
    }

    public IReadOnlyList<WalletSignal> GetSignalsForSymbol(string chartSymbol)
    {
        lock (_lock)
        {
            return _signals.Where(s => MatchesChartSymbol(s.Coin, chartSymbol)).ToList();
        }
    }

    /// <summary>判断 Hyperliquid 币种/标的（如 BTC、HYPE、xyz:CL、GOLD）是否匹配图表品种（如 BTC、BTCUSDT、MGC、MNQ）。</summary>
    public static bool MatchesChartSymbol(string signalCoin, string chartSymbol)
    {
        if (string.IsNullOrWhiteSpace(signalCoin) || string.IsNullOrWhiteSpace(chartSymbol)) return false;
        string a = NormalizeBase(signalCoin);
        string b = NormalizeBase(chartSymbol);
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;

        // 常见别名组（Hyperliquid HIP-3 / 期货微合约 / 现货）
        return AliasGroup(a) is { } ga && AliasGroup(b) is { } gb && ga == gb;
    }

    private static string NormalizeBase(string raw)
    {
        string s = raw.Trim().ToUpperInvariant();
        int colon = s.IndexOf(':');
        if (colon >= 0 && colon < s.Length - 1) s = s[(colon + 1)..];
        foreach (var suffix in new[] { "USDT", "USDC", "USD", "=F", "=X", "-PERP", "PERP" })
        {
            if (s.Length > suffix.Length && s.EndsWith(suffix, StringComparison.Ordinal))
            {
                // 避免把 EURUSD / GBPUSD / AUDUSD 砍成 3 字符后和其它冲突；仅对加密/常见后缀裁切
                if (suffix == "USD" && s.Length == 6 && (s.StartsWith("EUR") || s.StartsWith("GBP") || s.StartsWith("AUD") || s.StartsWith("NZD")))
                    break;
                s = s[..^suffix.Length];
                break;
            }
        }
        return s;
    }

    private static string? AliasGroup(string baseSym) => baseSym switch
    {
        "NQ" or "MNQ" or "NDX" or "NAS100" or "USTEC" or "XYZ100" or "USA100" => "NAS100",
        "ES" or "MES" or "SPX" or "SP500" or "US500" or "USA500" => "SP500",
        "YM" or "MYM" or "DJI" or "US30" => "US30",
        "RTY" or "M2K" or "US2000" => "US2000",
        "GC" or "MGC" or "GOLD" or "XAU" or "PAXG" => "GOLD",
        "SI" or "SIL" or "SILVER" or "XAG" => "SILVER",
        "CL" or "MCL" or "USOIL" or "WTI" or "OIL" => "WTI",
        "NKD" or "JP225" or "NIKKEI" => "JP225",
        "BTC" or "XBT" or "WBTC" => "BTC",
        "ETH" or "WETH" => "ETH",
        _ => null,
    };

    private static List<WatchedWallet> ParseWallets(IEnumerable<string> specs)
    {
        var list = new List<WatchedWallet>();
        foreach (var raw in specs)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var parts = raw.Split(':', 2);
            var addr = parts[0].Trim().ToLowerInvariant();
            if (!addr.StartsWith("0x", StringComparison.Ordinal) || addr.Length < 10) continue;
            var label = parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1])
                ? parts[1].Trim()
                : addr[..6] + "…" + addr[^4..];
            list.Add(new WatchedWallet(addr, label));
        }
        return list;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        // 1) 启动时先拉历史成交与当前持仓快照
        await SyncHistoryAsync(emitLiveEvent: false, ct).ConfigureAwait(false);
        await RefreshPortfoliosAsync(ct).ConfigureAwait(false);
        HistorySynced?.Invoke();

        // 2) 建立 WebSocket 实时监听
        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(12));
                await ws.ConnectAsync(new Uri(WsUrl), connectCts.Token).ConfigureAwait(false);

                foreach (var w in _wallets)
                {
                    foreach (var subType in new[] { "userFills", "orderUpdates" })
                    {
                        var sub = JsonSerializer.Serialize(new
                        {
                            method = "subscribe",
                            subscription = new { type = subType, user = w.Address },
                        });
                        var bytes = Encoding.UTF8.GetBytes(sub);
                        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                    }
                }

                StatusChanged?.Invoke($"钱包监控已连接 ({_wallets.Count} 个地址)");
                if (attempt > 0)
                {
                    // 断线重连后补拉可能遗漏的成交
                    await SyncHistoryAsync(emitLiveEvent: true, ct).ConfigureAwait(false);
                }
                attempt = 0;

                // 心跳任务
                using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var pingToken = pingCts.Token;
                var pingTask = Task.Run(async () =>
                {
                    var pingBytes = Encoding.UTF8.GetBytes("{\"method\":\"ping\"}");
                    try
                    {
                        while (!pingToken.IsCancellationRequested && ws.State == WebSocketState.Open)
                        {
                            await Task.Delay(TimeSpan.FromSeconds(25), pingToken).ConfigureAwait(false);
                            if (ws.State == WebSocketState.Open)
                                await ws.SendAsync(pingBytes, WebSocketMessageType.Text, true, pingToken).ConfigureAwait(false);
                        }
                    }
                    catch { /* ignore cancellation/disposal */ }
                }, pingToken);

                var buf = new byte[16384];
                using var ms = new MemoryStream();
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult r;
                    do
                    {
                        r = await ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
                        if (r.MessageType == WebSocketMessageType.Close) break;
                        ms.Write(buf, 0, r.Count);
                    } while (!r.EndOfMessage);

                    if (r.MessageType == WebSocketMessageType.Close) break;
                    if (ms.Length == 0) continue;

                    HandleWsMessage(ms.GetBuffer(), (int)ms.Length);
                }

                pingCts.Cancel();
                try { await pingTask.ConfigureAwait(false); } catch { /* ignore */ }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                attempt++;
                StatusChanged?.Invoke($"钱包监控重连中 ({ex.Message})");
                try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 * attempt)), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task SyncHistoryAsync(bool emitLiveEvent, CancellationToken ct)
    {
        foreach (var w in _wallets)
        {
            try
            {
                var payload = JsonSerializer.Serialize(new { type = "userFills", user = w.Address });
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var resp = await _http.PostAsync(RestUrl, content, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;

                var rawFills = ParseFillsArray(doc.RootElement, w);
                IngestRawFills(rawFills, emitLiveEvent);
            }
            catch
            {
                // ignore single wallet sync failure
            }
        }
    }

    private void HandleWsMessage(byte[] buffer, int length)
    {
        try
        {
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, length));
            var root = doc.RootElement;
            if (!root.TryGetProperty("channel", out var chEl)) return;
            string ch = chEl.GetString() ?? "";
            if (!root.TryGetProperty("data", out var data)) return;

            if (ch == "orderUpdates" && data.ValueKind == JsonValueKind.Array)
            {
                var rawJson = data.GetRawText();
                _ = Task.Run(() => HandleOrderUpdatesAsync(rawJson));
                return;
            }

            if (ch != "userFills" || data.ValueKind != JsonValueKind.Object)
                return;

            // isSnapshot=true 是刚订阅时服务器发的历史快照，避免重复弹窗
            bool isSnapshot = data.TryGetProperty("isSnapshot", out var snapEl) && snapEl.ValueKind == JsonValueKind.True;
            string user = data.TryGetProperty("user", out var uEl) ? (uEl.GetString() ?? "").ToLowerInvariant() : "";
            var wallet = _wallets.FirstOrDefault(w => w.Address == user) ?? _wallets.FirstOrDefault();
            if (wallet == null) return;
            if (!data.TryGetProperty("fills", out var fillsEl) || fillsEl.ValueKind != JsonValueKind.Array) return;

            var rawFills = ParseFillsArray(fillsEl, wallet);
            IngestRawFills(rawFills, emitLiveEvent: !isSnapshot);
        }
        catch
        {
            // ignore malformed frame
        }
    }

    private async Task HandleOrderUpdatesAsync(string rawArrayJson)
    {
        var wallet = _wallets.FirstOrDefault();
        if (wallet == null) return;

        bool needPortfolioRefresh = false;
        try
        {
            using var doc = JsonDocument.Parse(rawArrayJson);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                string status = item.TryGetProperty("status", out var stEl) ? (stEl.GetString() ?? "") : "";
                if (status.Equals("filled", StringComparison.OrdinalIgnoreCase)) continue;
                if (!item.TryGetProperty("order", out var ord) || ord.ValueKind != JsonValueKind.Object) continue;

                long oidNum = 0;
                string oid = "";
                if (ord.TryGetProperty("oid", out var oidEl))
                {
                    oid = oidEl.ToString();
                    if (oidEl.ValueKind == JsonValueKind.Number) oidEl.TryGetInt64(out oidNum);
                    else long.TryParse(oid, out oidNum);
                }

                string dedupKey = $"{oid}:{status}";
                if (!string.IsNullOrEmpty(oid) && !_seenOrders.TryAdd(dedupKey, 0)) continue;

                string coin = ord.TryGetProperty("coin", out var cEl) ? (cEl.GetString() ?? "") : "";
                if (string.IsNullOrEmpty(coin)) continue;
                string side = ord.TryGetProperty("side", out var sEl) ? (sEl.GetString() ?? "B") : "B";
                decimal limitPx = ord.TryGetProperty("limitPx", out var lpEl) ? ParseDec(lpEl) : 0m;
                decimal triggerPx = ord.TryGetProperty("triggerPx", out var tpEl) ? ParseDec(tpEl) : 0m;
                decimal sz = ord.TryGetProperty("sz", out var szEl) ? ParseDec(szEl) : 0m;
                if (sz <= 0 && ord.TryGetProperty("origSz", out var oszEl)) sz = ParseDec(oszEl);
                string orderType = ord.TryGetProperty("orderType", out var otEl) ? (otEl.GetString() ?? "") : "";
                bool isPositionTpsl = ord.TryGetProperty("isPositionTpsl", out var iptEl) && iptEl.ValueKind == JsonValueKind.True;
                long tsMs = item.TryGetProperty("statusTimestamp", out var tsEl) && tsEl.ValueKind == JsonValueKind.Number
                    ? tsEl.GetInt64()
                    : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                // Hyperliquid WS orderUpdates 不带 orderType / triggerPx / isPositionTpsl，通过 orderStatus REST 补查真实触发价
                if (oidNum > 0 && (string.IsNullOrEmpty(orderType) || triggerPx <= 0 || sz <= 0))
                {
                    var enriched = await FetchOrderStatusAsync(wallet.Address, oidNum).ConfigureAwait(false);
                    if (enriched != null)
                    {
                        if (!string.IsNullOrEmpty(enriched.Value.OrderType)) orderType = enriched.Value.OrderType;
                        if (enriched.Value.TriggerPx > 0) triggerPx = enriched.Value.TriggerPx;
                        if (enriched.Value.IsPositionTpsl) isPositionTpsl = true;
                        if (sz <= 0 && enriched.Value.OrigSz > 0) sz = enriched.Value.OrigSz;
                    }
                }

                decimal px = triggerPx > 0 ? triggerPx : limitPx;
                if (px <= 0) continue;

                bool isTp = orderType.Contains("Take Profit", StringComparison.OrdinalIgnoreCase);
                bool isSl = orderType.Contains("Stop", StringComparison.OrdinalIgnoreCase);
                bool isBuy = side.Equals("B", StringComparison.OrdinalIgnoreCase);
                bool isWholePos = isPositionTpsl || ((isTp || isSl) && sz <= 0);

                string dirLabel = (isTp, isSl, isWholePos, status.ToLowerInvariant()) switch
                {
                    (true, _, true, "open") => "整仓TP",
                    (true, _, false, "open") => "设止盈 TP",
                    (true, _, true, "triggered") => "触发整仓TP",
                    (true, _, false, "triggered") => "触发止盈 TP",
                    (true, _, true, var st) when st.Contains("cancel") => "撤整仓TP",
                    (true, _, false, var st) when st.Contains("cancel") => "撤止盈 TP",
                    (_, true, true, "open") => "整仓SL",
                    (_, true, false, "open") => "设止损 SL",
                    (_, true, true, "triggered") => "触发整仓SL",
                    (_, true, false, "triggered") => "触发止损 SL",
                    (_, true, true, var st) when st.Contains("cancel") => "撤整仓SL",
                    (_, true, false, var st) when st.Contains("cancel") => "撤止损 SL",
                    (_, _, _, "open") => isBuy ? "挂买单" : "挂卖单",
                    (_, _, _, "triggered") => "条件单触发",
                    (_, _, _, var st) when st.Contains("cancel") => "撤挂单",
                    _ => $"挂单 {status}",
                };

                var actionKind = (isTp || isSl, status.ToLowerInvariant()) switch
                {
                    (true, "open") => WalletActionKind.TpSlSet,
                    (true, "triggered") => WalletActionKind.TpSlTriggered,
                    (true, var st) when st.Contains("cancel") => WalletActionKind.TpSlCancel,
                    _ => WalletActionKind.OrderOther,
                };

                var sig = new WalletSignal(
                    Id: $"ord-{dedupKey}",
                    TimeUtc: DateTimeOffset.FromUnixTimeMilliseconds(tsMs).UtcDateTime,
                    Wallet: wallet.Address,
                    Label: wallet.Label,
                    Coin: coin,
                    Direction: dirLabel,
                    IsBuy: isBuy,
                    IsEntry: !isTp && !isSl && status.Equals("open", StringComparison.OrdinalIgnoreCase),
                    AvgPrice: px,
                    TotalSize: isWholePos ? 0m : sz,
                    NotionalUsd: isWholePos ? 0m : px * sz,
                    ClosedPnl: 0m,
                    FillCount: 1,
                    ActionKind: actionKind);

                bool added;
                lock (_lock)
                {
                    added = _seenSignalIds.Add(sig.Id);
                    if (added)
                    {
                        _signals.Add(sig);
                        _signals.Sort((a, b) => a.TimeUtc.CompareTo(b.TimeUtc));
                    }
                }

                if (added)
                {
                    PersistSignals(new[] { sig });
                    SignalReceived?.Invoke(sig);
                }
                needPortfolioRefresh = true;
            }
        }
        catch
        {
            // ignore order update processing error
        }

        if (needPortfolioRefresh)
            await RefreshPortfoliosAsync().ConfigureAwait(false);
    }

    private async Task<(string OrderType, decimal TriggerPx, bool IsPositionTpsl, decimal OrigSz)?> FetchOrderStatusAsync(string user, long oid)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new { type = "orderStatus", user, oid });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(RestUrl, content).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("order", out var wrap) || wrap.ValueKind != JsonValueKind.Object) return null;
            if (!wrap.TryGetProperty("order", out var ord) || ord.ValueKind != JsonValueKind.Object) return null;

            string orderType = ord.TryGetProperty("orderType", out var ot) ? (ot.GetString() ?? "") : "";
            decimal triggerPx = ord.TryGetProperty("triggerPx", out var tp) ? ParseDec(tp) : 0m;
            bool isPosTpsl = ord.TryGetProperty("isPositionTpsl", out var ipt) && ipt.ValueKind == JsonValueKind.True;
            decimal origSz = ord.TryGetProperty("origSz", out var osz) ? ParseDec(osz) : 0m;
            return (orderType, triggerPx, isPosTpsl, origSz);
        }
        catch
        {
            return null;
        }
    }

    private readonly record struct RawFill(string Tid, long TimeMs, WatchedWallet Wallet, string Coin, string Dir, string Side, decimal Px, decimal Sz, decimal ClosedPnl, decimal StartPos);

    private List<RawFill> ParseFillsArray(JsonElement arr, WatchedWallet wallet)
    {
        var list = new List<RawFill>();
        foreach (var f in arr.EnumerateArray())
        {
            if (!f.TryGetProperty("coin", out var coinEl) || !f.TryGetProperty("px", out var pxEl) || !f.TryGetProperty("sz", out var szEl))
                continue;
            long timeMs = f.TryGetProperty("time", out var tEl) ? tEl.GetInt64() : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string tid = f.TryGetProperty("tid", out var tidEl) ? tidEl.ToString() : $"{wallet.Address}:{timeMs}:{coinEl.GetString()}";
            if (!_seenTids.TryAdd(tid, 0)) continue;

            string coin = coinEl.GetString() ?? "";
            string side = f.TryGetProperty("side", out var sEl) ? (sEl.GetString() ?? "B") : "B";
            string dir = f.TryGetProperty("dir", out var dEl) ? (dEl.GetString() ?? (side == "B" ? "Buy" : "Sell")) : (side == "B" ? "Buy" : "Sell");
            decimal px = ParseDec(pxEl);
            decimal sz = ParseDec(szEl);
            decimal pnl = f.TryGetProperty("closedPnl", out var pnlEl) ? ParseDec(pnlEl) : 0m;
            decimal startPos = f.TryGetProperty("startPosition", out var spEl) ? ParseDec(spEl) : 0m;
            if (px <= 0 || sz <= 0) continue;
            list.Add(new RawFill(tid, timeMs, wallet, coin, dir, side, px, sz, pnl, startPos));
        }
        return list;
    }

    /// <summary>按 1.5s 窗口将同 (wallet, coin, dir) 的碎单聚合成一条干净的信号。</summary>
    private void IngestRawFills(List<RawFill> rawFills, bool emitLiveEvent)
    {
        if (rawFills.Count == 0) return;
        rawFills.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));

        var aggregated = new List<WalletSignal>();
        var groups = new List<List<RawFill>>();
        foreach (var f in rawFills)
        {
            List<RawFill>? match = null;
            for (int i = groups.Count - 1; i >= 0; i--)
            {
                var g = groups[i];
                var last = g[^1];
                if (f.TimeMs - last.TimeMs > 1500) break;
                if (last.Wallet.Address == f.Wallet.Address &&
                    string.Equals(last.Coin, f.Coin, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(last.Dir, f.Dir, StringComparison.OrdinalIgnoreCase))
                {
                    match = g;
                    break;
                }
            }
            if (match != null) match.Add(f);
            else groups.Add(new List<RawFill> { f });
        }

        foreach (var g in groups)
        {
            var first = g[0];
            var last = g[^1];
            decimal totalSz = 0m, totalNotional = 0m, totalPnl = 0m;
            foreach (var f in g)
            {
                totalSz += f.Sz;
                totalNotional += f.Px * f.Sz;
                totalPnl += f.ClosedPnl;
            }
            decimal avgPx = totalSz > 0 ? totalNotional / totalSz : first.Px;
            bool isBuy = first.Side.Equals("B", StringComparison.OrdinalIgnoreCase) ||
                         first.Dir.Contains("Open Long", StringComparison.OrdinalIgnoreCase) ||
                         first.Dir.Contains("Close Short", StringComparison.OrdinalIgnoreCase) ||
                         first.Dir.Equals("Buy", StringComparison.OrdinalIgnoreCase);
            bool isEntry = !first.Dir.Contains("Close", StringComparison.OrdinalIgnoreCase);

            // 利用 Hyperliquid startPosition 精准区分：首仓建仓 / 加仓+% / 减仓-% / 清仓 / 反手
            decimal startAbs = Math.Abs(first.StartPos);
            decimal delta = isBuy ? totalSz : -totalSz;
            decimal endPos = first.StartPos + delta;
            decimal endAbs = Math.Abs(endPos);

            WalletActionKind kind;
            decimal? changePct = null;
            if (first.Dir.Contains(">", StringComparison.Ordinal))
            {
                kind = WalletActionKind.Flip;
            }
            else if (isEntry)
            {
                if (startAbs <= 0.000001m)
                {
                    kind = WalletActionKind.NewEntry;
                }
                else
                {
                    kind = WalletActionKind.Add;
                    changePct = Math.Round(totalSz / startAbs * 100m, 0);
                }
            }
            else
            {
                if (endAbs <= 0.000001m || endAbs < startAbs * 0.01m)
                {
                    kind = WalletActionKind.FullClose;
                    changePct = 100m;
                }
                else
                {
                    kind = WalletActionKind.Reduce;
                    changePct = startAbs > 0 ? Math.Round(totalSz / startAbs * 100m, 0) : null;
                }
            }

            var sig = new WalletSignal(
                Id: first.Tid,
                TimeUtc: DateTimeOffset.FromUnixTimeMilliseconds(last.TimeMs).UtcDateTime,
                Wallet: first.Wallet.Address,
                Label: first.Wallet.Label,
                Coin: first.Coin,
                Direction: first.Dir,
                IsBuy: isBuy,
                IsEntry: isEntry,
                AvgPrice: avgPx,
                TotalSize: totalSz,
                NotionalUsd: totalNotional,
                ClosedPnl: totalPnl,
                FillCount: g.Count,
                ActionKind: kind,
                SizeChangePct: changePct);
            aggregated.Add(sig);
        }

        var newlyAdded = new List<WalletSignal>();
        lock (_lock)
        {
            foreach (var sig in aggregated)
            {
                if (_seenSignalIds.Add(sig.Id))
                {
                    _signals.Add(sig);
                    newlyAdded.Add(sig);
                }
            }
            if (newlyAdded.Count > 0)
                _signals.Sort((a, b) => a.TimeUtc.CompareTo(b.TimeUtc));
        }

        if (newlyAdded.Count > 0)
            PersistSignals(newlyAdded);

        if (emitLiveEvent && newlyAdded.Count > 0)
        {
            foreach (var sig in newlyAdded)
                SignalReceived?.Invoke(sig);
            _ = RefreshPortfoliosAsync();
        }
    }

    private static decimal ParseDec(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Number) return e.GetDecimal();
        if (e.ValueKind == JsonValueKind.String && decimal.TryParse(e.GetString(), NumberStyles.Float, Inv, out var v)) return v;
        return 0m;
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _http.Dispose();
    }
}
