using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using TradingHub.Market;

namespace TradingHub.Feeds.MarketWatch;

public enum MarketWatchSource
{
    Yahoo,
    Binance,
    Hyperliquid,
}

public sealed record MarketWatchItem(
    string Symbol,
    string AssetClass,
    MarketWatchSource Source,
    string SourceSymbol,
    decimal TickSize,
    decimal VolumeStep,
    decimal PointValue,
    string Exchange,
    string Description);

/// <summary>
/// 统一免费看盘行情源（参考 Keyshotvv）：
/// - 加密货币：Binance 公开镜像 REST (data-api.binance.vision / api.binance.com) + 实时 WebSocket
/// - 期货 / 外汇 / 美股：Yahoo Finance 公开 Chart REST (query1.finance.yahoo.com) + 定时实时轮询
/// 无需任何 API Key，内置全部 23 个监控品种。
/// </summary>
public sealed class MarketWatchFeed : IMarketDataFeed, IKlineHistory, ISessionAwareFeed, ITickerStatsProvider
{
    public const string FeedId = "market-watch";
    private const string BinanceVisionRest = "https://data-api.binance.vision";
    private const string BinanceMainRest = "https://api.binance.com";
    private const string YahooBase = "https://query1.finance.yahoo.com";
    private const string HyperliquidRest = "https://api.hyperliquid.xyz/info";
    private const string HyperliquidWs = "wss://api.hyperliquid.xyz/ws";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static readonly IReadOnlyList<MarketWatchItem> DefaultWatchlist = new MarketWatchItem[]
    {
        // Futures (Hyperliquid xyz + Yahoo fallback for YM/RTY)
        new("MNQ", "futures", MarketWatchSource.Hyperliquid, "xyz:XYZ100", 0.25m, 0.001m, 1m, "Hyperliquid", "Nasdaq-100 Perp (xyz:XYZ100)"),
        new("MYM", "futures", MarketWatchSource.Yahoo, "YM=F", 1m, 1m, 0.5m, "CBOT", "Micro E-mini Dow (YM=F)"),
        new("MES", "futures", MarketWatchSource.Hyperliquid, "xyz:SP500", 0.1m, 0.001m, 1m, "Hyperliquid", "S&P 500 Perp (xyz:SP500)"),
        new("M2K", "futures", MarketWatchSource.Yahoo, "RTY=F", 0.1m, 1m, 5m, "CME", "Micro E-mini Russell 2000 (RTY=F)"),
        new("MGC", "futures", MarketWatchSource.Hyperliquid, "xyz:GOLD", 0.1m, 0.001m, 1m, "Hyperliquid", "Gold Perp (xyz:GOLD)"),
        new("SIL", "futures", MarketWatchSource.Hyperliquid, "xyz:SILVER", 0.001m, 0.01m, 1m, "Hyperliquid", "Silver Perp (xyz:SILVER)"),
        new("CL", "futures", MarketWatchSource.Hyperliquid, "xyz:CL", 0.01m, 0.01m, 1m, "Hyperliquid", "WTI Crude Oil Perp (xyz:CL)"),
        new("NKD", "futures", MarketWatchSource.Hyperliquid, "xyz:JP225", 1m, 0.001m, 1m, "Hyperliquid", "Nikkei 225 Perp (xyz:JP225)"),

        // Crypto (Hyperliquid)
        new("BTC", "crypto", MarketWatchSource.Hyperliquid, "BTC", 0.1m, 0.0001m, 1m, "Hyperliquid", "Bitcoin Perp (HL)"),
        new("ETH", "crypto", MarketWatchSource.Hyperliquid, "ETH", 0.01m, 0.001m, 1m, "Hyperliquid", "Ethereum Perp (HL)"),
        new("HYPE", "crypto", MarketWatchSource.Hyperliquid, "HYPE", 0.001m, 0.01m, 1m, "Hyperliquid", "Hyperliquid Perp (HL)"),
        new("SOL", "crypto", MarketWatchSource.Hyperliquid, "SOL", 0.01m, 0.01m, 1m, "Hyperliquid", "Solana Perp (HL)"),
        new("ZEC", "crypto", MarketWatchSource.Hyperliquid, "ZEC", 0.01m, 0.01m, 1m, "Hyperliquid", "Zcash Perp (HL)"),

        // Forex (Yahoo)
        new("EURUSD", "forex", MarketWatchSource.Yahoo, "EURUSD=X", 0.0001m, 1000m, 1m, "FX", "Euro / US Dollar"),
        new("GBPUSD", "forex", MarketWatchSource.Yahoo, "GBPUSD=X", 0.0001m, 1000m, 1m, "FX", "British Pound / US Dollar"),
        new("USDJPY", "forex", MarketWatchSource.Yahoo, "USDJPY=X", 0.001m, 1000m, 1m, "FX", "US Dollar / Japanese Yen"),
        new("AUDUSD", "forex", MarketWatchSource.Yahoo, "AUDUSD=X", 0.0001m, 1000m, 1m, "FX", "Australian Dollar / US Dollar"),

        // Stocks (Hyperliquid xyz)
        new("AAPL", "stock", MarketWatchSource.Hyperliquid, "xyz:AAPL", 0.01m, 0.01m, 1m, "Hyperliquid", "Apple Perp (xyz:AAPL)"),
        new("MSFT", "stock", MarketWatchSource.Hyperliquid, "xyz:MSFT", 0.01m, 0.01m, 1m, "Hyperliquid", "Microsoft Perp (xyz:MSFT)"),
        new("GOOGL", "stock", MarketWatchSource.Hyperliquid, "xyz:GOOGL", 0.01m, 0.01m, 1m, "Hyperliquid", "Alphabet Perp (xyz:GOOGL)"),
        new("AMZN", "stock", MarketWatchSource.Hyperliquid, "xyz:AMZN", 0.01m, 0.01m, 1m, "Hyperliquid", "Amazon Perp (xyz:AMZN)"),
        new("NVDA", "stock", MarketWatchSource.Hyperliquid, "xyz:NVDA", 0.01m, 0.01m, 1m, "Hyperliquid", "NVIDIA Perp (xyz:NVDA)"),
        new("META", "stock", MarketWatchSource.Hyperliquid, "xyz:META", 0.01m, 0.01m, 1m, "Hyperliquid", "Meta Perp (xyz:META)"),
        new("TSLA", "stock", MarketWatchSource.Hyperliquid, "xyz:TSLA", 0.01m, 0.01m, 1m, "Hyperliquid", "Tesla Perp (xyz:TSLA)"),
        new("ANT", "stock", MarketWatchSource.Hyperliquid, "xyz:ANT", 0.01m, 0.01m, 1m, "Hyperliquid", "ANT Perp (xyz:ANT)"),
    };

    private static readonly Dictionary<string, MarketWatchItem> BySymbol =
        DefaultWatchlist.ToDictionary(x => x.Symbol, StringComparer.OrdinalIgnoreCase);

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, DateTime> _lastTradeCache = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, TickerStats>? _statsCache;
    private DateTime _statsCacheTime;
    private readonly SemaphoreSlim _statsLock = new(1, 1);

    public MarketWatchFeed()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36");
    }

    public string Id => FeedId;
    public string DisplayName => "Yahoo + Binance";
    public bool SupportsHistory => true;
    public bool IsLive => true;
    public string CacheTag => "mw-v1";

    public static MarketWatchItem? FindItem(string symbol)
    {
        if (BySymbol.TryGetValue(symbol, out var item)) return item;
        // 兼容直接传入 BTCUSDT 或 NQ=F
        foreach (var w in DefaultWatchlist)
            if (string.Equals(w.SourceSymbol, symbol, StringComparison.OrdinalIgnoreCase))
                return w;
        return null;
    }

    public static Instrument ToInstrument(MarketWatchItem w) => new()
    {
        Symbol = w.Symbol,
        FeedId = FeedId,
        Exchange = w.Exchange,
        TickSize = w.TickSize,
        VolumeStep = w.VolumeStep,
        PointValue = w.PointValue,
        BaseAsset = w.Symbol,
        QuoteAsset = w.Source == MarketWatchSource.Binance ? "USDT" : "USD",
        Description = $"{w.Description} · {w.AssetClass}",
    };

    public Task<IReadOnlyList<Instrument>> GetInstrumentsAsync(CancellationToken ct)
    {
        IReadOnlyList<Instrument> list = DefaultWatchlist.Select(ToInstrument).ToList();
        return Task.FromResult(list);
    }

    // ===================================================================== History (Trades & Klines)

    public async Task LoadTradesAsync(Instrument instrument, DateTime fromUtc, DateTime toUtc, long? fromId,
        Func<IReadOnlyList<Trade>, bool> onBatch, IProgress<double>? progress, CancellationToken ct)
    {
        var item = ResolveItem(instrument.Symbol);
        long lastId = fromId ?? 0;
        var klines = item.Source switch
        {
            MarketWatchSource.Binance => await FetchBinanceKlinesAsync(item.SourceSymbol, "1m", fromUtc, toUtc, ct).ConfigureAwait(false),
            MarketWatchSource.Hyperliquid => await FetchHyperliquidKlinesAsync(item.SourceSymbol, "1m", fromUtc, toUtc, ct).ConfigureAwait(false),
            _ => await FetchYahooKlinesAsync(item.SourceSymbol, 1, fromUtc, toUtc, ct).ConfigureAwait(false),
        };

        if (klines.Count == 0)
        {
            progress?.Report(1);
            return;
        }

        var trades = new List<Trade>(klines.Count * 4);
        var step = TimeSpan.FromMinutes(1);
        foreach (var k in klines)
        {
            var t = DateTimeOffset.FromUnixTimeMilliseconds(k.OpenTimeMs).UtcDateTime;
            if (t < fromUtc || t >= toUtc) continue;
            HistoryBuilder.Synthesize(t, step, k.Open, k.High, k.Low, k.Close, Math.Max(1m, k.Volume), instrument, ref lastId, trades);
        }

        if (trades.Count > 0) onBatch(trades);
        progress?.Report(1);
    }

    public Task<DateTime?> FirstAvailableAsync(Instrument instrument, CancellationToken ct) =>
        Task.FromResult<DateTime?>(DateTime.UtcNow.AddYears(-2));

    public async Task LoadKlinesAsync(Instrument instrument, DateTime fromUtc, DateTime toUtc, int minutes, decimal endPrice,
        Func<IReadOnlyList<Kline>, bool> onBatch, IProgress<double>? progress, CancellationToken ct)
    {
        var item = ResolveItem(instrument.Symbol);
        List<Kline> klines;
        if (item.Source is MarketWatchSource.Binance or MarketWatchSource.Hyperliquid)
        {
            string interval = minutes switch
            {
                >= 1440 => "1d",
                >= 240 => "4h",
                >= 60 => "1h",
                >= 15 => "15m",
                >= 5 => "5m",
                _ => "1m",
            };
            klines = item.Source == MarketWatchSource.Binance
                ? await FetchBinanceKlinesAsync(item.SourceSymbol, interval, fromUtc, toUtc, ct).ConfigureAwait(false)
                : await FetchHyperliquidKlinesAsync(item.SourceSymbol, interval, fromUtc, toUtc, ct).ConfigureAwait(false);
        }
        else
        {
            klines = await FetchYahooKlinesAsync(item.SourceSymbol, minutes, fromUtc, toUtc, ct).ConfigureAwait(false);
        }

        if (klines.Count > 0)
            onBatch(klines);
        progress?.Report(1);
    }

    public async Task<DateTime?> LastTradeTimeAsync(Instrument instrument, CancellationToken ct)
    {
        var item = ResolveItem(instrument.Symbol);
        if (item.Source is MarketWatchSource.Binance or MarketWatchSource.Hyperliquid)
            return DateTime.UtcNow;

        if (_lastTradeCache.TryGetValue(item.Symbol, out var cached) && (DateTime.UtcNow - cached) < TimeSpan.FromMinutes(2))
            return cached;

        try
        {
            var url = $"{YahooBase}/v8/finance/chart/{Uri.EscapeDataString(item.SourceSymbol)}?interval=5m&range=5d&includePrePost=true";
            using var doc = await GetJsonAsync(url, ct).ConfigureAwait(false);
            if (TryGetYahooResult(doc, out var res))
            {
                if (res.TryGetProperty("timestamp", out var ts) && ts.ValueKind == JsonValueKind.Array && ts.GetArrayLength() > 0)
                {
                    long lastSec = ts[ts.GetArrayLength() - 1].GetInt64();
                    var dt = DateTimeOffset.FromUnixTimeSeconds(lastSec).UtcDateTime;
                    _lastTradeCache[item.Symbol] = dt;
                    return dt;
                }
            }
        }
        catch
        {
            // ignore
        }

        return null;
    }

    // ===================================================================== Live Subscription

    public IDisposable Subscribe(Instrument instrument, IMarketDataSink sink)
    {
        var item = ResolveItem(instrument.Symbol);
        var cts = new CancellationTokenSource();
        if (item.Source == MarketWatchSource.Binance)
            _ = Task.Run(() => RunBinanceLiveAsync(instrument, item, sink, cts.Token), cts.Token);
        else if (item.Source == MarketWatchSource.Hyperliquid)
            _ = Task.Run(() => RunHyperliquidLiveAsync(instrument, item, sink, cts.Token), cts.Token);
        else
            _ = Task.Run(() => RunYahooLiveAsync(instrument, item, sink, cts.Token), cts.Token);

        return new ActionDisposable(() =>
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        });
    }

    private async Task RunBinanceLiveAsync(Instrument inst, MarketWatchItem item, IMarketDataSink sink, CancellationToken ct)
    {
        string streamSym = item.SourceSymbol.ToLowerInvariant();
        string[] wsUrls =
        {
            $"wss://data-stream.binance.vision/ws/{streamSym}@trade",
            $"wss://stream.binance.com:9443/ws/{streamSym}@trade",
        };
        int attempt = 0;
        long liveId = 0;
        decimal lastPrice = 0;

        while (!ct.IsCancellationRequested)
        {
            sink.OnStatus(inst, attempt == 0 ? FeedStatus.Connecting : FeedStatus.Reconnecting, "Binance WS");
            string url = wsUrls[attempt % wsUrls.Length];
            attempt++;
            try
            {
                using var ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(10));
                await ws.ConnectAsync(new Uri(url), connectCts.Token).ConfigureAwait(false);
                sink.OnStatus(inst, FeedStatus.Connected, "Binance");
                attempt = 0;

                var buf = new byte[8192];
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

                    using var doc = JsonDocument.Parse(ms.GetBuffer().AsMemory(0, (int)ms.Length));
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("p", out var pEl) || !root.TryGetProperty("q", out var qEl)) continue;
                    decimal price = inst.RoundPrice(ParseDec(pEl));
                    decimal qty = ParseDec(qEl);
                    long timeMs = root.TryGetProperty("T", out var tmEl) ? tmEl.GetInt64() : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var tradeTime = DateTimeOffset.FromUnixTimeMilliseconds(timeMs).UtcDateTime;
                    long tid = HistoryBuilder.TimeId(tradeTime, ref liveId);
                    bool buyerIsMaker = root.TryGetProperty("m", out var mEl) && mEl.GetBoolean();
                    var side = buyerIsMaker ? TradeSide.Sell : TradeSide.Buy;
                    lastPrice = price;

                    sink.OnTrades(inst, new[] { new Trade(tid, tradeTime, price, qty, side) });
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                sink.OnStatus(inst, FeedStatus.Reconnecting, $"Binance WS: {ex.Message}");
                // WS 失败时回退做一次 REST 报价更新，保证界面不断流
                try
                {
                    var klines = await FetchBinanceKlinesAsync(item.SourceSymbol, "1m", DateTime.UtcNow.AddMinutes(-3), DateTime.UtcNow.AddMinutes(1), ct).ConfigureAwait(false);
                    if (klines.Count > 0)
                    {
                        var last = klines[^1];
                        decimal p = inst.RoundPrice(last.Close);
                        if (p > 0 && p != lastPrice)
                        {
                            var side = lastPrice == 0 || p >= lastPrice ? TradeSide.Buy : TradeSide.Sell;
                            lastPrice = p;
                            var now = DateTime.UtcNow;
                            sink.OnTrades(inst, new[] { new Trade(HistoryBuilder.TimeId(now, ref liveId), now, p, Math.Max(inst.VolumeStep, 1m), side) });
                        }
                        sink.OnStatus(inst, FeedStatus.Connected, "Binance REST");
                    }
                }
                catch { /* ignore */ }

                try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(15, 2 + attempt * 2)), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task RunYahooLiveAsync(Instrument inst, MarketWatchItem item, IMarketDataSink sink, CancellationToken ct)
    {
        sink.OnStatus(inst, FeedStatus.Connecting, "Yahoo Finance");
        long lastId = 0;
        decimal lastPrice = 0;
        TradeSide lastSide = TradeSide.Buy;
        long lastBarTs = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var url = $"{YahooBase}/v8/finance/chart/{Uri.EscapeDataString(item.SourceSymbol)}?interval=1m&range=1d&includePrePost=true";
                using var doc = await GetJsonAsync(url, ct).ConfigureAwait(false);
                if (TryGetYahooResult(doc, out var res))
                {
                    sink.OnStatus(inst, FeedStatus.Connected, "Yahoo Finance");
                    var trades = new List<Trade>();

                    // 1) 优先用最新 1m 蜡烛更新（如果是新的一分钟）
                    var bars = ParseYahooBars(res);
                    if (bars.Count > 0)
                    {
                        var latest = bars[^1];
                        var latestTime = DateTimeOffset.FromUnixTimeMilliseconds(latest.OpenTimeMs).UtcDateTime;
                        _lastTradeCache[item.Symbol] = latestTime;
                        if (latest.OpenTimeMs > lastBarTs)
                        {
                            lastBarTs = latest.OpenTimeMs;
                            if (lastPrice > 0)
                            {
                                HistoryBuilder.Synthesize(latestTime, TimeSpan.FromMinutes(1), latest.Open, latest.High, latest.Low, latest.Close, Math.Max(1m, latest.Volume), inst, ref lastId, trades);
                            }
                            lastPrice = inst.RoundPrice(latest.Close);
                        }
                    }

                    // 2) 再检查 meta.regularMarketPrice 实时跳价
                    if (res.TryGetProperty("meta", out var meta) &&
                        meta.TryGetProperty("regularMarketPrice", out var rmpEl) &&
                        rmpEl.ValueKind == JsonValueKind.Number)
                    {
                        decimal price = inst.RoundPrice(rmpEl.GetDecimal());
                        if (price > 0 && price != lastPrice)
                        {
                            var side = HistoryBuilder.TickRule(price, ref lastPrice, ref lastSide);
                            var now = DateTime.UtcNow;
                            long id = HistoryBuilder.TimeId(now, ref lastId);
                            trades.Add(new Trade(id, now, price, Math.Max(inst.VolumeStep, 1m), side));
                        }
                    }

                    if (trades.Count > 0)
                        sink.OnTrades(inst, trades);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                sink.OnStatus(inst, FeedStatus.Reconnecting, $"Yahoo: {ex.Message}");
            }

            try { await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    // ===================================================================== Ticker Stats (24h Price & Change%)

    public async Task<IReadOnlyDictionary<string, TickerStats>> GetTickerStatsAsync(CancellationToken ct)
    {
        if (_statsCache != null && (DateTime.UtcNow - _statsCacheTime) < TimeSpan.FromSeconds(15))
            return _statsCache;

        await _statsLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_statsCache != null && (DateTime.UtcNow - _statsCacheTime) < TimeSpan.FromSeconds(15))
                return _statsCache;

            var map = new ConcurrentDictionary<string, TickerStats>(StringComparer.OrdinalIgnoreCase);

            // 1) Binance 批量 24h ticker
            var cryptoItems = DefaultWatchlist.Where(x => x.Source == MarketWatchSource.Binance).ToList();
            if (cryptoItems.Count > 0)
            {
                try
                {
                    var symsJson = "[" + string.Join(",", cryptoItems.Select(x => $"\"{x.SourceSymbol}\"")) + "]";
                    var path = $"/api/v3/ticker/24hr?symbols={Uri.EscapeDataString(symsJson)}";
                    using var doc = await GetBinanceJsonAsync(path, ct).ConfigureAwait(false);
                    var bySource = cryptoItems.ToDictionary(x => x.SourceSymbol, StringComparer.OrdinalIgnoreCase);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in doc.RootElement.EnumerateArray())
                        {
                            var sym = el.GetProperty("symbol").GetString() ?? "";
                            if (!bySource.TryGetValue(sym, out var item)) continue;
                            decimal last = ParseDec(el.GetProperty("lastPrice"));
                            decimal pct = ParseDec(el.GetProperty("priceChangePercent"));
                            decimal qvol = ParseDec(el.GetProperty("quoteVolume"));
                            decimal high = ParseDec(el.GetProperty("highPrice"));
                            decimal low = ParseDec(el.GetProperty("lowPrice"));
                            map[item.Symbol] = new TickerStats(item.Symbol, last, pct, qvol, high, low);
                        }
                    }
                }
                catch { /* ignore */ }
            }

            // 2.5) Hyperliquid 品种并发拉取 24h 报价（限并发 6）
            var hlItems = DefaultWatchlist.Where(x => x.Source == MarketWatchSource.Hyperliquid).ToList();
            using (var hlGate = new SemaphoreSlim(6))
            {
                var hlTasks = hlItems.Select(async item =>
                {
                    await hlGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var now = DateTime.UtcNow;
                        var ks = await FetchHyperliquidKlinesAsync(item.SourceSymbol, "1h", now.AddHours(-25), now.AddMinutes(1), ct).ConfigureAwait(false);
                        if (ks.Count > 0)
                        {
                            decimal open24 = ks[0].Open;
                            decimal last = ks[^1].Close;
                            decimal high = ks.Max(k => k.High);
                            decimal low = ks.Min(k => k.Low);
                            decimal vol = ks.Sum(k => k.Volume);
                            decimal pct = open24 > 0 ? Math.Round((last - open24) / open24 * 100m, 2) : 0m;
                            map[item.Symbol] = new TickerStats(item.Symbol, last, pct, vol, high, low);
                        }
                    }
                    catch { /* ignore */ }
                    finally { hlGate.Release(); }
                });
                await Task.WhenAll(hlTasks).ConfigureAwait(false);
            }

            // 3) Yahoo 品种并发拉取最新报价（限并发 6）
            var yahooItems = DefaultWatchlist.Where(x => x.Source == MarketWatchSource.Yahoo).ToList();
            using var gate = new SemaphoreSlim(6);
            var tasks = yahooItems.Select(async item =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var url = $"{YahooBase}/v8/finance/chart/{Uri.EscapeDataString(item.SourceSymbol)}?interval=1d&range=5d&includePrePost=true";
                    using var doc = await GetJsonAsync(url, ct).ConfigureAwait(false);
                    if (!TryGetYahooResult(doc, out var res)) return;
                    if (!res.TryGetProperty("meta", out var meta)) return;
                    decimal last = meta.TryGetProperty("regularMarketPrice", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDecimal() : 0m;
                    decimal prev = meta.TryGetProperty("chartPreviousClose", out var pc) && pc.ValueKind == JsonValueKind.Number ? pc.GetDecimal() : 0m;
                    if (meta.TryGetProperty("previousClose", out var pc2) && pc2.ValueKind == JsonValueKind.Number && pc2.GetDecimal() > 0)
                        prev = pc2.GetDecimal();
                    decimal high = meta.TryGetProperty("regularMarketDayHigh", out var h) && h.ValueKind == JsonValueKind.Number ? h.GetDecimal() : last;
                    decimal low = meta.TryGetProperty("regularMarketDayLow", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetDecimal() : last;
                    decimal vol = meta.TryGetProperty("regularMarketVolume", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : 0m;
                    decimal pct = prev > 0 ? Math.Round((last - prev) / prev * 100m, 2) : 0m;
                    if (last > 0)
                        map[item.Symbol] = new TickerStats(item.Symbol, last, pct, vol, high, low);
                }
                catch { /* ignore individual symbol failure */ }
                finally
                {
                    gate.Release();
                }
            });
            await Task.WhenAll(tasks).ConfigureAwait(false);

            var result = new Dictionary<string, TickerStats>(map, StringComparer.OrdinalIgnoreCase);
            _statsCache = result;
            _statsCacheTime = DateTime.UtcNow;
            return result;
        }
        finally
        {
            _statsLock.Release();
        }
    }

    // ===================================================================== REST Helpers

    private async Task RunHyperliquidLiveAsync(Instrument inst, MarketWatchItem item, IMarketDataSink sink, CancellationToken ct)
    {
        int attempt = 0;
        long liveId = 0;
        decimal lastPrice = 0;

        while (!ct.IsCancellationRequested)
        {
            sink.OnStatus(inst, attempt == 0 ? FeedStatus.Connecting : FeedStatus.Reconnecting, "Hyperliquid WS");
            attempt++;
            try
            {
                using var ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(12));
                await ws.ConnectAsync(new Uri(HyperliquidWs), connectCts.Token).ConfigureAwait(false);

                var sub = JsonSerializer.Serialize(new
                {
                    method = "subscribe",
                    subscription = new { type = "trades", coin = item.SourceSymbol },
                });
                await ws.SendAsync(Encoding.UTF8.GetBytes(sub), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                sink.OnStatus(inst, FeedStatus.Connected, "Hyperliquid");
                attempt = 0;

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

                    using var doc = JsonDocument.Parse(ms.GetBuffer().AsMemory(0, (int)ms.Length));
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("channel", out var chEl) || chEl.GetString() != "trades") continue;
                    if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) continue;

                    var batch = new List<Trade>();
                    foreach (var t in data.EnumerateArray())
                    {
                        if (!t.TryGetProperty("px", out var pxEl) || !t.TryGetProperty("sz", out var szEl)) continue;
                        decimal price = inst.RoundPrice(ParseDec(pxEl));
                        decimal qty = ParseDec(szEl);
                        if (price <= 0 || qty <= 0) continue;
                        long timeMs = t.TryGetProperty("time", out var tmEl) ? tmEl.GetInt64() : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        var tradeTime = DateTimeOffset.FromUnixTimeMilliseconds(timeMs).UtcDateTime;
                        long tid = HistoryBuilder.TimeId(tradeTime, ref liveId);
                        string sideStr = t.TryGetProperty("side", out var sEl) ? (sEl.GetString() ?? "B") : "B";
                        var side = sideStr.Equals("B", StringComparison.OrdinalIgnoreCase) ? TradeSide.Buy : TradeSide.Sell;
                        lastPrice = price;
                        batch.Add(new Trade(tid, tradeTime, price, qty, side));
                    }

                    if (batch.Count > 0) sink.OnTrades(inst, batch);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                sink.OnStatus(inst, FeedStatus.Reconnecting, $"Hyperliquid WS: {ex.Message}");
                try
                {
                    var now = DateTime.UtcNow;
                    var ks = await FetchHyperliquidKlinesAsync(item.SourceSymbol, "1m", now.AddMinutes(-3), now.AddMinutes(1), ct).ConfigureAwait(false);
                    if (ks.Count > 0)
                    {
                        decimal p = inst.RoundPrice(ks[^1].Close);
                        if (p > 0 && p != lastPrice)
                        {
                            var side = lastPrice == 0 || p >= lastPrice ? TradeSide.Buy : TradeSide.Sell;
                            lastPrice = p;
                            sink.OnTrades(inst, new[] { new Trade(HistoryBuilder.TimeId(now, ref liveId), now, p, Math.Max(inst.VolumeStep, 1m), side) });
                        }
                    }
                }
                catch { /* ignore */ }

                try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(15, 2 + attempt * 2)), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task<List<Kline>> FetchHyperliquidKlinesAsync(string coin, string interval, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var result = new List<Kline>();
        long startMs = new DateTimeOffset(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        long endMs = new DateTimeOffset(DateTime.SpecifyKind(toUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        if (endMs <= startMs) return result;

        // Hyperliquid 单次 candleSnapshot 最多返回 ~5000 根，按时间跨度安全分段
        var payload = JsonSerializer.Serialize(new
        {
            type = "candleSnapshot",
            req = new { coin, interval, startTime = startMs, endTime = endMs },
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(HyperliquidRest, content, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return result;
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;

        foreach (var row in doc.RootElement.EnumerateArray())
        {
            if (!row.TryGetProperty("t", out var tEl) ||
                !row.TryGetProperty("o", out var oEl) ||
                !row.TryGetProperty("h", out var hEl) ||
                !row.TryGetProperty("l", out var lEl) ||
                !row.TryGetProperty("c", out var cEl))
                continue;
            long openMs = tEl.GetInt64();
            decimal o = ParseDec(oEl);
            decimal h = ParseDec(hEl);
            decimal l = ParseDec(lEl);
            decimal c = ParseDec(cEl);
            decimal v = row.TryGetProperty("v", out var vEl) ? ParseDec(vEl) : 1m;
            if (o <= 0 || h <= 0 || l <= 0 || c <= 0) continue;
            result.Add(new Kline(openMs, o, h, l, c, Math.Max(1m, v), 0m, false));
        }

        result.Sort((a, b) => a.OpenTimeMs.CompareTo(b.OpenTimeMs));
        return result;
    }

    private async Task<List<Kline>> FetchBinanceKlinesAsync(string sourceSymbol, string interval, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var result = new List<Kline>();
        long startMs = new DateTimeOffset(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        long endMs = new DateTimeOffset(DateTime.SpecifyKind(toUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        if (endMs <= startMs) return result;

        long cursor = startMs;
        int guard = 0;
        while (cursor < endMs && guard++ < 50 && !ct.IsCancellationRequested)
        {
            var path = $"/api/v3/klines?symbol={Uri.EscapeDataString(sourceSymbol)}&interval={interval}&startTime={cursor}&endTime={endMs}&limit=1000";
            using var doc = await GetBinanceJsonAsync(path, ct).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                break;

            long lastOpen = cursor;
            int added = 0;
            foreach (var row in doc.RootElement.EnumerateArray())
            {
                if (row.GetArrayLength() < 10) continue;
                long openMs = row[0].GetInt64();
                if (openMs >= endMs) continue;
                decimal o = ParseDec(row[1]);
                decimal h = ParseDec(row[2]);
                decimal l = ParseDec(row[3]);
                decimal c = ParseDec(row[4]);
                decimal vol = ParseDec(row[5]);
                decimal buyVol = ParseDec(row[9]);
                result.Add(new Kline(openMs, o, h, l, c, vol, buyVol, true));
                lastOpen = openMs;
                added++;
            }

            if (added < 1000 || lastOpen < cursor) break;
            cursor = lastOpen + 1;
        }

        return result;
    }

    private async Task<List<Kline>> FetchYahooKlinesAsync(string sourceSymbol, int requestedMinutes, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (toUtc > now) toUtc = now;
        if (fromUtc >= toUtc) return new List<Kline>();

        // 按 Yahoo Finance 官方限制选择安全粒度与最大时间窗口
        string interval;
        TimeSpan maxLookback;
        if (requestedMinutes >= 1440)
        {
            interval = "1d";
            maxLookback = TimeSpan.FromDays(3650);
        }
        else if (requestedMinutes >= 60)
        {
            interval = "60m";
            maxLookback = TimeSpan.FromDays(720);
        }
        else if (requestedMinutes >= 15)
        {
            interval = "15m";
            maxLookback = TimeSpan.FromDays(58);
        }
        else if (requestedMinutes >= 5)
        {
            interval = "5m";
            maxLookback = TimeSpan.FromDays(58);
        }
        else
        {
            interval = "1m";
            maxLookback = TimeSpan.FromDays(6.5);
        }

        var earliestAllowed = now - maxLookback;
        if (fromUtc < earliestAllowed)
        {
            // 如果请求范围超出该粒度上限，自动降级到更粗的可用粒度（如 1m -> 5m -> 60m -> 1d）
            var span = now - fromUtc;
            if (span <= TimeSpan.FromDays(58))
                interval = requestedMinutes <= 5 ? "5m" : "15m";
            else if (span <= TimeSpan.FromDays(720))
                interval = "60m";
            else
                interval = "1d";
        }

        long p1 = new DateTimeOffset(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        long p2 = new DateTimeOffset(DateTime.SpecifyKind(toUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var url = $"{YahooBase}/v8/finance/chart/{Uri.EscapeDataString(sourceSymbol)}?interval={interval}&period1={p1}&period2={p2}&includePrePost=true";

        try
        {
            using var doc = await GetJsonAsync(url, ct).ConfigureAwait(false);
            if (!TryGetYahooResult(doc, out var res)) return new List<Kline>();
            return ParseYahooBars(res);
        }
        catch
        {
            // 若 period1/period2 失败，回退用 range 参数
            string range = interval switch
            {
                "1m" => "5d",
                "5m" or "15m" => "1mo",
                "60m" => "6mo",
                _ => "2y",
            };
            var fallbackUrl = $"{YahooBase}/v8/finance/chart/{Uri.EscapeDataString(sourceSymbol)}?interval={interval}&range={range}&includePrePost=true";
            using var doc = await GetJsonAsync(fallbackUrl, ct).ConfigureAwait(false);
            if (!TryGetYahooResult(doc, out var res)) return new List<Kline>();
            return ParseYahooBars(res);
        }
    }

    private static bool TryGetYahooResult(JsonDocument doc, out JsonElement result)
    {
        result = default;
        if (!doc.RootElement.TryGetProperty("chart", out var chart)) return false;
        if (!chart.TryGetProperty("result", out var results) || results.ValueKind != JsonValueKind.Array || results.GetArrayLength() == 0)
            return false;
        result = results[0];
        return true;
    }

    private static List<Kline> ParseYahooBars(JsonElement result)
    {
        var list = new List<Kline>();
        if (!result.TryGetProperty("timestamp", out var tsArr) || tsArr.ValueKind != JsonValueKind.Array)
            return list;
        if (!result.TryGetProperty("indicators", out var ind) ||
            !ind.TryGetProperty("quote", out var quotes) ||
            quotes.ValueKind != JsonValueKind.Array || quotes.GetArrayLength() == 0)
            return list;

        var q = quotes[0];
        if (!q.TryGetProperty("open", out var opens) ||
            !q.TryGetProperty("high", out var highs) ||
            !q.TryGetProperty("low", out var lows) ||
            !q.TryGetProperty("close", out var closes))
            return list;
        q.TryGetProperty("volume", out var vols);

        int n = tsArr.GetArrayLength();
        for (int i = 0; i < n; i++)
        {
            if (opens[i].ValueKind != JsonValueKind.Number ||
                highs[i].ValueKind != JsonValueKind.Number ||
                lows[i].ValueKind != JsonValueKind.Number ||
                closes[i].ValueKind != JsonValueKind.Number)
                continue;

            long openMs = tsArr[i].GetInt64() * 1000L;
            decimal o = opens[i].GetDecimal();
            decimal h = highs[i].GetDecimal();
            decimal l = lows[i].GetDecimal();
            decimal c = closes[i].GetDecimal();
            decimal v = vols.ValueKind == JsonValueKind.Array && i < vols.GetArrayLength() && vols[i].ValueKind == JsonValueKind.Number
                ? vols[i].GetDecimal()
                : 1m;
            if (o <= 0 || h <= 0 || l <= 0 || c <= 0) continue;
            list.Add(new Kline(openMs, o, h, l, c, Math.Max(1m, v), 0m, false));
        }

        return list;
    }

    private async Task<JsonDocument> GetBinanceJsonAsync(string path, CancellationToken ct)
    {
        try
        {
            return await GetJsonAsync(BinanceVisionRest + path, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return await GetJsonAsync(BinanceMainRest + path, ct).ConfigureAwait(false);
        }
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode}: {url}");
        return JsonDocument.Parse(body);
    }

    private static MarketWatchItem ResolveItem(string symbol)
    {
        if (FindItem(symbol) is { } found) return found;
        bool isCrypto = symbol.EndsWith("USDT", StringComparison.OrdinalIgnoreCase);
        return new MarketWatchItem(
            symbol,
            isCrypto ? "crypto" : "stock",
            isCrypto ? MarketWatchSource.Binance : MarketWatchSource.Yahoo,
            symbol,
            0.01m,
            isCrypto ? 0.001m : 1m,
            1m,
            isCrypto ? "Binance" : "Yahoo",
            symbol);
    }

    private static decimal ParseDec(JsonElement e) =>
        e.ValueKind == JsonValueKind.String
            ? decimal.Parse(e.GetString()!, NumberStyles.Float, Inv)
            : e.GetDecimal();

    public void Dispose()
    {
        _http.Dispose();
        _statsLock.Dispose();
    }

    private sealed class ActionDisposable(Action action) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) action();
        }
    }
}
