/*
 * TradingViewDataProvider — auto-downloads missing equity trade data
 * by calling a local HTTP server on the host machine.
 *
 * Triggers for:
 *   minute/second — equity/usa/{resolution}/{symbol}/{YYYYMMDD}_trade.zip  (file missing)
 *   daily         — equity/usa/daily/{symbol}.zip  (file missing OR older than max-age)
 *
 * Skips silently for: _quote.zip, _openinterest.zip, map files, etc.
 *
 * Configure in lean.json:
 *   "data-provider": "QuantConnect.Lean.Engine.DataFeeds.TradingViewDataProvider"
 *   "tradingview-server-url": "http://host.docker.internal:18888"  (optional)
 *   "tradingview-daily-max-age-hours": 24  (optional, default 24)
 */

using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using QuantConnect.Configuration;
using QuantConnect.Logging;

namespace QuantConnect.Lean.Engine.DataFeeds
{
    public class TradingViewDataProvider : BaseDownloaderDataProvider
    {
        internal static SubscriptionCollection ActiveSubscriptions { get; set; }

        private static readonly Regex _tradeFileRegex = new(
            @"equity/usa/(?<resolution>minute|second)/(?<symbol>[^/]+)/(?<date>\d{8})_trade\.zip$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex _dailyFileRegex = new(
            @"equity/usa/daily/(?<symbol>[^/]+)\.zip$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly HttpClient _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(5)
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
            Log.Trace($"[TradingView-DL] 初始化，下载服务: {_serverUrl}，daily 最大缓存: {dailyMaxAgeHours}h");
        }

        public override Stream Fetch(string key)
        {
            if ((_tradeFileRegex.IsMatch(key) || _dailyFileRegex.IsMatch(key)) && !File.Exists(key))
                Log.Trace($"[TradingView-DL] 本地缺失: {key}");
            return DownloadOnce(key, Download);
        }

        protected override bool NeedToDownload(string filePath)
        {
            // minute / second：文件不存在才下载
            if (_tradeFileRegex.IsMatch(filePath))
            {
                if (File.Exists(filePath)) return false;
                return IsSubscribed(_tradeFileRegex.Match(filePath).Groups["symbol"].Value);
            }

            // daily：文件不存在，或文件过旧，才下载
            if (_dailyFileRegex.IsMatch(filePath))
            {
                var symbol = _dailyFileRegex.Match(filePath).Groups["symbol"].Value;
                if (!IsSubscribed(symbol)) return false;

                if (!File.Exists(filePath))
                {
                    Log.Trace($"[TradingView-DL] daily 文件不存在，需要下载: {symbol}");
                    return true;
                }

                var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(filePath);
                if (age > _dailyMaxAge)
                {
                    Log.Trace($"[TradingView-DL] daily 文件过旧 ({age.TotalHours:F1}h > {_dailyMaxAge.TotalHours}h)，重新下载: {symbol}");
                    return true;
                }

                Log.Trace($"[TradingView-DL] daily 文件新鲜 ({age.TotalHours:F1}h)，跳过: {symbol}");
                return false;
            }

            return false;
        }

        private bool IsSubscribed(string symbol)
        {
            // 订阅集合为空（null 或 count=0）说明还在 initialize() 阶段，无法过滤，放行
            if (ActiveSubscriptions == null || !ActiveSubscriptions.Any())
            {
                Log.Trace($"[TradingView-DL] ActiveSubscriptions 未就绪，放行 {symbol}");
                return true;
            }

            var subscribed = ActiveSubscriptions.Any(s =>
                s.Configuration.Symbol.Value.Equals(symbol, StringComparison.OrdinalIgnoreCase));
            Log.Trace($"[TradingView-DL] IsSubscribed {symbol}: {subscribed}，订阅数={ActiveSubscriptions.Count()}");

            if (!subscribed)
                Log.Trace($"[TradingView-DL] 跳过未订阅 symbol {symbol}");
            return subscribed;
        }

        private void Download(string filePath)
        {
            string symbol, resolution, date;

            var minuteMatch = _tradeFileRegex.Match(filePath);
            var dailyMatch  = _dailyFileRegex.Match(filePath);

            if (minuteMatch.Success)
            {
                symbol     = minuteMatch.Groups["symbol"].Value.ToUpperInvariant();
                resolution = minuteMatch.Groups["resolution"].Value.ToLowerInvariant();
                date       = minuteMatch.Groups["date"].Value;
            }
            else if (dailyMatch.Success)
            {
                symbol     = dailyMatch.Groups["symbol"].Value.ToUpperInvariant();
                resolution = "daily";
                date       = DateTime.UtcNow.ToString("yyyyMMdd");
            }
            else return;

            Log.Trace($"[TradingView-DL] 开始下载 {symbol} {resolution} {date} ...");

            try
            {
                var url = $"{_serverUrl}/download/{symbol}/{resolution}/{date}";
                var response = _httpClient.GetAsync(url).GetAwaiter().GetResult();
                var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();

                if (response.IsSuccessStatusCode)
                    Log.Trace($"[TradingView-DL] 完成 {symbol} {resolution} {date}");
                else
                    Log.Error($"[TradingView-DL] 失败 {symbol} {resolution} {date}（HTTP {(int)response.StatusCode}: {body}）");
            }
            catch (Exception ex)
            {
                Log.Error($"[TradingView-DL] 请求失败 {symbol} {resolution} {date}: {ex.Message}");
            }
        }
    }
}
