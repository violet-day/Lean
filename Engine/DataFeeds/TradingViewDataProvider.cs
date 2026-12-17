/*
 * TradingViewDataProvider — auto-downloads missing equity, index and option data
 * by calling a local HTTP server on the host machine. The server routes
 * USA data to TradingView and China data to QMT.
 *
 * Triggers for:
 *   minute/second — {equity|index}/{market}/{resolution}/{symbol}/{YYYYMMDD}_trade.zip  (file missing)
 *   daily         — {equity|index}/{market}/daily/{symbol}.zip  (file missing OR older than max-age)
 *   option        — option/usa/{minute|second}/{symbol}/{YYYYMMDD}_{quote|trade}_american.zip#contract.csv
 *
 * Skips silently for: _quote.zip, _openinterest.zip, map files, etc.
 *
 * Configure in lean.json:
 *   "data-provider": "QuantConnect.Lean.Engine.DataFeeds.TradingViewDataProvider"
 *   "tradingview-server-url": "http://host.docker.internal:18888"  (optional)
 *   "tradingview-daily-max-age-hours": 24  (optional, default 24)
 */

using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Ionic.Zip;
using Newtonsoft.Json;
using QuantConnect.Configuration;
using QuantConnect.Interfaces;
using QuantConnect.Logging;
using QuantConnect.Securities;
using QuantConnect.Util;

namespace QuantConnect.Lean.Engine.DataFeeds
{
    internal enum TradingViewDataRequestKind
    {
        Unknown,
        Subscription,
        WarmupSubscription,
        History
    }

    internal readonly record struct OptionContractIdentity(
        string Ticker, string Date, string Expiration, long Strike,
        string Right, string Kind, string Resolution);

    public class TradingViewDataProvider : BaseDownloaderDataProvider, IMissingZipEntryDataProvider
    {
        internal static SubscriptionCollection ActiveSubscriptions { get; set; }
        internal static IAlgorithm ActiveAlgorithm { get; set; }

        private static readonly AsyncLocal<TradingViewDataRequestKind> _currentRequestKind = new();
        private static readonly AsyncLocal<DateTime?> _currentRequestEndTimeUtc = new();

        private static readonly Regex _tradeFileRegex = new(
            @"(?<securityType>equity|index)/(?<market>usa|china)/(?<resolution>minute|second)/(?<symbol>[^/]+)/(?<date>\d{8})_trade\.zip$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex _dailyFileRegex = new(
            @"(?<securityType>equity|index)/(?<market>usa|china)/daily/(?<symbol>[^/]+)\.zip$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex _optionArchiveRegex = new(
            @"(?:^|[\\/])option[\\/]usa[\\/](?<resolution>minute|second)[\\/](?<ticker>[^\\/]+)[\\/](?<date>\d{8})_(?<kind>quote|trade)_american\.zip$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex _optionMemberRegex = new(
            @"^(?<date>\d{8})_(?<ticker>.+?)_(?<resolution>minute|second)_(?<kind>quote|trade)_american_(?<right>call|put)_(?<strike>\d+)_(?<expiration>\d{8})\.csv$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private readonly ConcurrentDictionary<string, object> _optionArchiveLocks = new();
        private readonly ConcurrentDictionary<string, byte> _unavailableOptionEntries = new();

        private static readonly HttpClient _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(10)
        };

        private readonly string _serverUrl;
        private readonly TimeSpan _dailyMaxAge;

        public TradingViewDataProvider()
        {
            _serverUrl = Config.Get(
                "tradingview-server-url",
                "http://host.docker.internal:18888");
            var dailyMaxAgeHours = Config.GetInt("tradingview-daily-max-age-hours", 24);
            _dailyMaxAge = TimeSpan.FromHours(dailyMaxAgeHours);
            Log.Trace($"[Auto-DL] 初始化，下载服务: {_serverUrl}，daily 最大缓存: {dailyMaxAgeHours}h");
            ClearDownloadQueue();
        }

        public override Stream Fetch(string key)
        {
            if (TryParseDownloadPath(key, out _, out _, out _, out _, out _) && !File.Exists(key))
                Log.Trace($"[Auto-DL] 本地缺失: {key}，requestKind={_currentRequestKind.Value}");
            return DownloadOnce(key, Download);
        }

        internal static bool TryParseOptionContractPath(
            string archivePath, string entryName, out OptionContractIdentity contract)
        {
            var archiveMatch = _optionArchiveRegex.Match(archivePath);
            var memberMatch = _optionMemberRegex.Match(entryName ?? string.Empty);
            if (!archiveMatch.Success || !memberMatch.Success
                || !new[] { "ticker", "date", "resolution", "kind" }.All(
                    field => archiveMatch.Groups[field].Value.Equals(
                        memberMatch.Groups[field].Value,
                        StringComparison.OrdinalIgnoreCase))
                || !long.TryParse(memberMatch.Groups["strike"].Value, out var strike)
                || strike <= 0)
            {
                contract = default;
                return false;
            }

            contract = new OptionContractIdentity(
                archiveMatch.Groups["ticker"].Value.ToUpperInvariant(),
                archiveMatch.Groups["date"].Value,
                memberMatch.Groups["expiration"].Value,
                strike,
                memberMatch.Groups["right"].Value.ToLowerInvariant(),
                archiveMatch.Groups["kind"].Value.ToLowerInvariant(),
                archiveMatch.Groups["resolution"].Value.ToLowerInvariant());
            return true;
        }

        public bool TryDownloadMissingZipEntry(string archivePath, string entryName)
        {
            if (!TryParseOptionContractPath(archivePath, entryName, out var contract))
            {
                return false;
            }

            var archiveLock = _optionArchiveLocks.GetOrAdd(archivePath, _ => new object());
            lock (archiveLock)
            {
                if (OptionArchiveContainsEntry(archivePath, entryName))
                {
                    return true;
                }

                var optionEntryKey = archivePath + "#" + entryName;
                if (_unavailableOptionEntries.ContainsKey(optionEntryKey))
                {
                    Log.Trace($"[Option-Entry-DL] 已确认无行情，跳过重复请求: {optionEntryKey}");
                    return false;
                }

                Log.Trace(
                    $"[Option-Entry-DL] 请求合约报价: ticker={contract.Ticker}, " +
                    $"date={contract.Date}, expiration={contract.Expiration}, " +
                    $"strike={contract.Strike}, right={contract.Right}, kind={contract.Kind}, " +
                    $"resolution={contract.Resolution}, archiveExists={File.Exists(archivePath)}");
                var payload = JsonConvert.SerializeObject(new
                {
                    ticker = contract.Ticker,
                    date = contract.Date,
                    expiration = contract.Expiration,
                    strike = contract.Strike,
                    right = contract.Right,
                    kind = contract.Kind,
                    resolution = contract.Resolution
                });
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var response = _httpClient.PostAsync(
                    $"{_serverUrl.TrimEnd('/')}/option-contract/download", content)
                    .GetAwaiter().GetResult();
                var responseBody = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    _unavailableOptionEntries.TryAdd(optionEntryKey, 0);
                    Log.Trace(
                        $"[Option-Entry-DL] ThetaData 无合约行情: entry={entryName}, " +
                        $"response={responseBody}");
                    return false;
                }
                if (!response.IsSuccessStatusCode)
                {
                    throw new InvalidOperationException(
                        $"[Option-Entry-DL] 下载失败: entry={entryName}, " +
                        $"HTTP={(int)response.StatusCode}, response={responseBody}");
                }
                if (!OptionArchiveContainsEntry(archivePath, entryName))
                {
                    throw new FileNotFoundException(
                        $"[Option-Entry-DL] 服务成功但合约成员仍缺失: {archivePath}#{entryName}");
                }
                Log.Trace($"[Option-Entry-DL] 合约成员已补齐: {archivePath}#{entryName}");
                return true;
            }
        }

        private static bool OptionArchiveContainsEntry(string archivePath, string entryName)
        {
            if (!File.Exists(archivePath)) return false;
            using var archive = System.IO.Compression.ZipFile.OpenRead(archivePath);
            return archive.GetEntry(entryName) != null;
        }

        internal static bool TryParseDownloadPath(
            string filePath,
            out string securityType,
            out string market,
            out string symbol,
            out string resolution,
            out string date)
        {
            var fileMatch = _tradeFileRegex.Match(filePath);
            if (fileMatch.Success)
            {
                securityType = fileMatch.Groups["securityType"].Value.ToLowerInvariant();
                market = fileMatch.Groups["market"].Value.ToLowerInvariant();
                symbol = fileMatch.Groups["symbol"].Value.ToUpperInvariant();
                resolution = fileMatch.Groups["resolution"].Value.ToLowerInvariant();
                date = fileMatch.Groups["date"].Value;
                return true;
            }

            fileMatch = _dailyFileRegex.Match(filePath);
            if (fileMatch.Success)
            {
                securityType = fileMatch.Groups["securityType"].Value.ToLowerInvariant();
                market = fileMatch.Groups["market"].Value.ToLowerInvariant();
                symbol = fileMatch.Groups["symbol"].Value.ToUpperInvariant();
                resolution = "daily";
                date = null;
                return true;
            }

            securityType = null;
            market = null;
            symbol = null;
            resolution = null;
            date = null;
            return false;
        }

        internal static IEnumerator<T> CreateRequestKindEnumerator<T>(
            IEnumerator<T> enumerator,
            TradingViewDataRequestKind requestKind,
            DateTime? requestEndTimeUtc = null)
        {
            return new RequestKindEnumerator<T>(enumerator, requestKind, requestEndTimeUtc);
        }

        protected override bool NeedToDownload(string filePath)
        {
            // minute / second：文件不存在就下载（Lean 只会请求真正需要的文件）
            var tradeFileMatch = _tradeFileRegex.Match(filePath);
            if (tradeFileMatch.Success)
            {
                var symbol = tradeFileMatch.Groups["symbol"].Value;
                var date = DateTime.ParseExact(
                    tradeFileMatch.Groups["date"].Value,
                    "yyyyMMdd",
                    System.Globalization.CultureInfo.InvariantCulture);
                if (!CanDownloadTradeFileForRequest(symbol, date)) return false;

                return !File.Exists(filePath);
            }

            // daily：有请求范围时按缓存覆盖水位判断；没有请求范围时保留 TTL 兜底
            var dailyFileMatch = _dailyFileRegex.Match(filePath);
            if (dailyFileMatch.Success)
            {
                var securityType = dailyFileMatch.Groups["securityType"].Value.ToLowerInvariant();
                var leanSecurityType = securityType == "index"
                    ? SecurityType.Index
                    : SecurityType.Equity;
                var market = dailyFileMatch.Groups["market"].Value.ToLowerInvariant();
                var symbol = dailyFileMatch.Groups["symbol"].Value;
                if (!CanDownloadForRequest(symbol)) return false;

                if (!File.Exists(filePath))
                {
                    Log.Trace(
                        $"[Auto-DL] daily 文件不存在，需要下载: symbol={symbol}，" +
                        $"requestKind={_currentRequestKind.Value}，" +
                        $"requestEndUtc={_currentRequestEndTimeUtc.Value:yyyy-MM-dd HH:mm:ss}");
                    return true;
                }

                var currentUtcTime = DateTime.UtcNow;
                var fileModifiedUtcTime = File.GetLastWriteTimeUtc(filePath);
                var age = currentUtcTime - fileModifiedUtcTime;

                if (_currentRequestEndTimeUtc.Value.HasValue
                    && MarketHoursDatabase.FromDataFolder().TryGetEntry(
                        market,
                        (Symbol)null,
                        leanSecurityType,
                        out var requestedMarketHoursEntry))
                {
                    var requiredCompletedTradingDay = GetRequiredDailyTradingDay(
                        requestedMarketHoursEntry.ExchangeHours,
                        currentUtcTime,
                        _currentRequestEndTimeUtc.Value);
                    var cachedThroughTradingDay = GetDailyFileCoverageEndDate(filePath);
                    var cacheCoversRequest = cachedThroughTradingDay.HasValue
                        && cachedThroughTradingDay.Value >= requiredCompletedTradingDay;
                    Log.Trace(
                        $"[Auto-DL] daily 覆盖判断: symbol={symbol}，" +
                        $"requestKind={_currentRequestKind.Value}，" +
                        $"requestEndUtc={_currentRequestEndTimeUtc.Value:yyyy-MM-dd HH:mm:ss}，" +
                        $"requiredThrough={requiredCompletedTradingDay:yyyy-MM-dd}，" +
                        $"cachedThrough={cachedThroughTradingDay:yyyy-MM-dd}，" +
                        $"action={(cacheCoversRequest ? "使用缓存" : "下载")}");
                    return !cacheCoversRequest;
                }

                if (age <= _dailyMaxAge)
                {
                    Log.Trace($"[Auto-DL] daily 文件新鲜 ({age.TotalHours:F1}h)，跳过: {symbol}，requestKind={_currentRequestKind.Value}");
                    return false;
                }

                try
                {
                    if (!MarketHoursDatabase.FromDataFolder().TryGetEntry(
                        market,
                        (Symbol)null,
                        leanSecurityType,
                        out var marketHoursEntry))
                    {
                        Log.Trace($"[Auto-DL] daily 文件过旧 ({age.TotalHours:F1}h > {_dailyMaxAge.TotalHours}h)，{market} 交易日历不可用，按 TTL 重新下载: {symbol}，requestKind={_currentRequestKind.Value}");
                        return true;
                    }

                    var completedTradingDayAtFileWrite = GetLatestCompletedTradingDay(
                        marketHoursEntry.ExchangeHours,
                        fileModifiedUtcTime);
                    var latestCompletedTradingDay = GetRequiredDailyTradingDay(
                        marketHoursEntry.ExchangeHours,
                        currentUtcTime,
                        _currentRequestEndTimeUtc.Value);
                    if (latestCompletedTradingDay <= completedTradingDayAtFileWrite)
                    {
                        Log.Trace($"[Auto-DL] daily 文件虽过旧 ({age.TotalHours:F1}h > {_dailyMaxAge.TotalHours}h)，但没有新的已完成交易日（仍为 {latestCompletedTradingDay:yyyy-MM-dd}），跳过: {symbol}，requestKind={_currentRequestKind.Value}");
                        return false;
                    }

                    Log.Trace($"[Auto-DL] daily 文件过旧 ({age.TotalHours:F1}h > {_dailyMaxAge.TotalHours}h)，已完成交易日从 {completedTradingDayAtFileWrite:yyyy-MM-dd} 推进到 {latestCompletedTradingDay:yyyy-MM-dd}，重新下载: {symbol}，requestKind={_currentRequestKind.Value}");
                    return true;
                }
                catch (Exception exception)
                {
                    Log.Trace($"[Auto-DL] daily 文件过旧 ({age.TotalHours:F1}h > {_dailyMaxAge.TotalHours}h)，交易日判断失败（{exception.Message}），按 TTL 重新下载: {symbol}，requestKind={_currentRequestKind.Value}");
                    return true;
                }
            }

            return false;
        }

        internal static DateTime GetLatestCompletedTradingDay(
            SecurityExchangeHours exchangeHours,
            DateTime utcTime)
        {
            var exchangeLocalTime = utcTime.ConvertFromUtc(exchangeHours.TimeZone);
            if (!exchangeHours.IsDateOpen(exchangeLocalTime.Date)
                || exchangeLocalTime < exchangeHours.GetLastDailyMarketClose(exchangeLocalTime.Date, false))
            {
                return exchangeHours.GetPreviousTradingDay(exchangeLocalTime.Date);
            }

            return exchangeLocalTime.Date;
        }

        internal static DateTime GetRequiredDailyTradingDay(
            SecurityExchangeHours exchangeHours,
            DateTime currentUtcTime,
            DateTime? requestEndTimeUtc)
        {
            var requiredEndTimeUtc = requestEndTimeUtc.HasValue
                && requestEndTimeUtc.Value < currentUtcTime
                    ? requestEndTimeUtc.Value
                    : currentUtcTime;
            return GetLatestCompletedTradingDay(exchangeHours, requiredEndTimeUtc);
        }

        internal static DateTime? GetDailyFileCoverageEndDate(string filePath)
        {
            DateTime? persistedCoverageEndDate = null;
            var coverageFilePath = filePath + ".coverage";
            try
            {
                if (File.Exists(coverageFilePath))
                {
                    var coverageParts = File.ReadAllText(coverageFilePath).Trim().Split(',');
                    if (coverageParts.Length == 2
                        && long.TryParse(coverageParts[0], out var recordedFileModifiedUtcTicks)
                        && recordedFileModifiedUtcTicks == File.GetLastWriteTimeUtc(filePath).Ticks
                        && DateTime.TryParseExact(
                            coverageParts[1],
                            "yyyyMMdd",
                            System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.None,
                            out var parsedCoverageEndDate))
                    {
                        persistedCoverageEndDate = parsedCoverageEndDate;
                    }
                }
            }
            catch (Exception exception)
            {
                Log.Trace(
                    $"[Auto-DL] daily 覆盖水位文件读取失败: " +
                    $"file={coverageFilePath}，error={exception.Message}");
                persistedCoverageEndDate = null;
            }

            DateTime? latestDataDate = null;
            try
            {
                using (var zipFile = ZipFile.Read(filePath))
                {
                    var dailyDataEntry = zipFile.Entries.FirstOrDefault(entry =>
                        entry.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase));
                    if (dailyDataEntry != null)
                    {
                        using var streamReader = new StreamReader(dailyDataEntry.OpenReader());
                        string line;
                        while ((line = streamReader.ReadLine()) != null)
                        {
                            if (line.Length >= 8
                                && DateTime.TryParseExact(
                                    line.Substring(0, 8),
                                    "yyyyMMdd",
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    System.Globalization.DateTimeStyles.None,
                                    out var parsedDataDate)
                                && (!latestDataDate.HasValue || parsedDataDate > latestDataDate.Value))
                            {
                                latestDataDate = parsedDataDate;
                            }
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                Log.Trace(
                    $"[Auto-DL] daily ZIP 覆盖日期读取失败: " +
                    $"file={filePath}，error={exception.Message}");
                latestDataDate = null;
            }

            if (!persistedCoverageEndDate.HasValue) return latestDataDate;
            if (!latestDataDate.HasValue) return persistedCoverageEndDate;
            return persistedCoverageEndDate.Value > latestDataDate.Value
                ? persistedCoverageEndDate
                : latestDataDate;
        }

        internal static void WriteDailyFileCoverageEndDate(string filePath, DateTime coverageEndDate)
        {
            File.WriteAllText(
                filePath + ".coverage",
                $"{File.GetLastWriteTimeUtc(filePath).Ticks},{coverageEndDate:yyyyMMdd}");
        }

        private bool CanDownloadTradeFileForRequest(string symbol, DateTime date)
        {
            var requestKind = _currentRequestKind.Value;
            if (requestKind == TradingViewDataRequestKind.Subscription
                && ActiveAlgorithm != null
                && date.Date > ActiveAlgorithm.Time.Date)
            {
                Log.Trace($"[Auto-DL] 跳过未来订阅文件 {symbol} {date:yyyyMMdd}，算法时间={ActiveAlgorithm.Time:yyyy-MM-dd HH:mm:ss}，requestKind={requestKind}");
                return false;
            }

            return CanDownloadForRequest(symbol);
        }

        private bool CanDownloadForRequest(string symbol)
        {
            var requestKind = _currentRequestKind.Value;
            if (requestKind == TradingViewDataRequestKind.WarmupSubscription
                || requestKind == TradingViewDataRequestKind.History)
            {
                Log.Trace($"[Auto-DL] {requestKind} 请求放行 {symbol}，不按 ActiveSubscriptions 过滤");
                return true;
            }

            return IsSubscribed(symbol);
        }

        private bool IsSubscribed(string symbol)
        {
            // 订阅集合为空（null 或 count=0）说明还在 initialize() 阶段，无法过滤，放行
            if (ActiveSubscriptions == null || !ActiveSubscriptions.Any())
            {
                Log.Trace($"[Auto-DL] ActiveSubscriptions 未就绪，放行 {symbol}，requestKind={_currentRequestKind.Value}");
                return true;
            }

            var subscribed = ActiveSubscriptions.Any(s =>
                s.Configuration.Symbol.Value.Equals(symbol, StringComparison.OrdinalIgnoreCase));
            Log.Trace($"[Auto-DL] IsSubscribed {symbol}: {subscribed}，订阅数={ActiveSubscriptions.Count()}，requestKind={_currentRequestKind.Value}");

            if (!subscribed)
                Log.Trace($"[Auto-DL] 跳过未订阅 symbol {symbol}，requestKind={_currentRequestKind.Value}");
            return subscribed;
        }

        private void Download(string filePath)
        {
            if (!TryParseDownloadPath(
                filePath,
                out var securityType,
                out var market,
                out var symbol,
                out var resolution,
                out var date)) return;

            var isDaily = date == null;
            if (isDaily)
            {
                var leanSecurityType = securityType == "index"
                    ? SecurityType.Index
                    : SecurityType.Equity;
                date = GetRequiredDailyTradingDay(market, leanSecurityType).ToString(
                    "yyyyMMdd",
                    System.Globalization.CultureInfo.InvariantCulture);
            }

            var downloadLogPrefix = market == "china" ? "[QMT-DL]" : "[TradingView-DL]";
            Log.Trace($"{downloadLogPrefix} 开始下载 {securityType} {symbol} {resolution} {date} ...");

            try
            {
                var url = $"{_serverUrl}/download/{Uri.EscapeDataString(symbol)}/{resolution}/{date}" +
                    $"?market={Uri.EscapeDataString(market)}&security_type={Uri.EscapeDataString(securityType)}";
                var response = _httpClient.GetAsync(url).GetAwaiter().GetResult();
                var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();

                if (response.IsSuccessStatusCode)
                {
                    Log.Trace($"{downloadLogPrefix} 完成 {symbol} {resolution} {date}");
                    WaitForDownloadedZipReady(filePath, symbol, resolution, date, downloadLogPrefix);
                    if (isDaily)
                    {
                        try
                        {
                            var coverageEndDate = DateTime.ParseExact(
                                date,
                                "yyyyMMdd",
                                System.Globalization.CultureInfo.InvariantCulture);
                            WriteDailyFileCoverageEndDate(filePath, coverageEndDate);
                            Log.Trace(
                                $"{downloadLogPrefix} daily 覆盖水位已记录: " +
                                $"symbol={symbol}，coveredThrough={coverageEndDate:yyyy-MM-dd}");
                        }
                        catch (Exception exception)
                        {
                            Log.Error(
                                $"{downloadLogPrefix} daily 覆盖水位记录失败: " +
                                $"symbol={symbol}，date={date}，error={exception.Message}");
                        }
                    }
                }
                else
                {
                    Log.Error($"{downloadLogPrefix} 失败 {symbol} {resolution} {date}（HTTP {(int)response.StatusCode}: {body}）");
                }
            }
            catch (Exception ex)
            {
                Log.Error($"{downloadLogPrefix} 请求失败 {symbol} {resolution} {date}: {ex.Message}");
            }
        }

        private static DateTime GetRequiredDailyTradingDay(string market, SecurityType securityType)
        {
            var currentUtcTime = DateTime.UtcNow;
            if (MarketHoursDatabase.FromDataFolder().TryGetEntry(
                market,
                (Symbol)null,
                securityType,
                out var marketHoursEntry))
            {
                return GetRequiredDailyTradingDay(
                    marketHoursEntry.ExchangeHours,
                    currentUtcTime,
                    _currentRequestEndTimeUtc.Value);
            }

            var requestEndTimeUtc = _currentRequestEndTimeUtc.Value;
            return requestEndTimeUtc.HasValue && requestEndTimeUtc.Value < currentUtcTime
                ? requestEndTimeUtc.Value.Date
                : currentUtcTime.Date;
        }

        private void WaitForDownloadedZipReady(string filePath, string symbol, string resolution, string date, string downloadLogPrefix)
        {
            const int maximumAttemptCount = 30;
            const int retryDelayMilliseconds = 100;

            for (var attemptNumber = 1; attemptNumber <= maximumAttemptCount; attemptNumber++)
            {
                try
                {
                    var fileInfo = new FileInfo(filePath);
                    if (!fileInfo.Exists)
                    {
                        Log.Trace($"{downloadLogPrefix} 等待 zip 可读 {symbol} {resolution} {date}: 文件不存在，attempt={attemptNumber}/{maximumAttemptCount}");
                    }
                    else if (fileInfo.Length == 0)
                    {
                        Log.Trace($"{downloadLogPrefix} 等待 zip 可读 {symbol} {resolution} {date}: 文件为空，attempt={attemptNumber}/{maximumAttemptCount}");
                    }
                    else
                    {
                        using var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                        using var zipFile = ZipFile.Read(fileStream);
                        var entryCount = zipFile.Entries.Count;
                        Log.Trace($"{downloadLogPrefix} zip 已可读 {symbol} {resolution} {date}: size={fileInfo.Length}, entries={entryCount}, attempt={attemptNumber}/{maximumAttemptCount}");
                        return;
                    }
                }
                catch (Exception exception)
                {
                    Log.Trace($"{downloadLogPrefix} 等待 zip 可读 {symbol} {resolution} {date}: {exception.GetType().Name}: {exception.Message}，attempt={attemptNumber}/{maximumAttemptCount}");
                }

                Thread.Sleep(retryDelayMilliseconds);
            }

            Log.Error($"{downloadLogPrefix} zip 等待后仍不可读 {symbol} {resolution} {date}: {filePath}");
        }

        private void ClearDownloadQueue()
        {
            var url = $"{_serverUrl.TrimEnd('/')}/queue/clear";

            try
            {
                using var content = new ByteArrayContent(Array.Empty<byte>());
                var response = _httpClient.PostAsync(url, content).GetAwaiter().GetResult();
                var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();

                if (response.IsSuccessStatusCode)
                {
                    Log.Trace($"[Auto-DL] 初始化清空下载队列完成: {body}");
                }
                else
                {
                    Log.Error($"[Auto-DL] 初始化清空下载队列失败（HTTP {(int)response.StatusCode}: {body}）");
                }
            }
            catch (Exception ex)
            {
                Log.Error($"[Auto-DL] 初始化清空下载队列请求失败: {ex.Message}");
            }
        }

        private class RequestKindEnumerator<T> : IEnumerator<T>
        {
            private readonly IEnumerator<T> _enumerator;
            private readonly TradingViewDataRequestKind _requestKind;
            private readonly DateTime? _requestEndTimeUtc;

            public RequestKindEnumerator(
                IEnumerator<T> enumerator,
                TradingViewDataRequestKind requestKind,
                DateTime? requestEndTimeUtc)
            {
                _enumerator = enumerator;
                _requestKind = requestKind;
                _requestEndTimeUtc = requestEndTimeUtc;
            }

            public T Current => _enumerator.Current;

            object System.Collections.IEnumerator.Current => Current;

            public bool MoveNext()
            {
                var previousRequestKind = _currentRequestKind.Value;
                var previousRequestEndTimeUtc = _currentRequestEndTimeUtc.Value;
                _currentRequestKind.Value = _requestKind;
                _currentRequestEndTimeUtc.Value = _requestEndTimeUtc;
                try
                {
                    return _enumerator.MoveNext();
                }
                finally
                {
                    _currentRequestKind.Value = previousRequestKind;
                    _currentRequestEndTimeUtc.Value = previousRequestEndTimeUtc;
                }
            }

            public void Reset()
            {
                _enumerator.Reset();
            }

            public void Dispose()
            {
                _enumerator.Dispose();
            }
        }
    }
}
