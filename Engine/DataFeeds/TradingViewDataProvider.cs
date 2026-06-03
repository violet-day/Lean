/*
 * TradingViewDataProvider — auto-downloads missing minute equity trade data
 * by calling a local HTTP server on the host machine.
 *
 * Only triggers for:  equity/usa/{resolution}/{symbol}/{YYYYMMDD}_trade.zip
 * Skips silently for: _quote.zip, _openinterest.zip, map files, etc.
 *
 * Configure in lean.json:
 *   "data-provider": "QuantConnect.Lean.Engine.DataFeeds.TradingViewDataProvider"
 *   "tradingview-server-url": "http://host.docker.internal:18888"  (optional)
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
            @"equity/usa/(?<resolution>[^/]+)/(?<symbol>[^/]+)/(?<date>\d{8})_trade\.zip$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly HttpClient _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(5)
        };

        private readonly string _serverUrl;

        public TradingViewDataProvider()
        {
            _serverUrl = Config.Get(
                "tradingview-server-url",
                "http://host.docker.internal:18888");
            Log.Trace($"[TradingView-DL] 初始化，下载服务: {_serverUrl}");
        }

        public override Stream Fetch(string key)
        {
            if (_tradeFileRegex.IsMatch(key) && !File.Exists(key))
                Log.Trace($"[TradingView-DL] 本地缺失: {key}");
            return DownloadOnce(key, Download);
        }

        protected override bool NeedToDownload(string filePath)
        {
            if (!_tradeFileRegex.IsMatch(filePath)) return false;
            if (File.Exists(filePath)) return false;

            var symbol = _tradeFileRegex.Match(filePath).Groups["symbol"].Value.ToUpperInvariant();

            if (ActiveSubscriptions == null)
            {
                Log.Trace($"[TradingView-DL] ActiveSubscriptions=null，无法过滤，继续下载 {symbol}");
                return true;
            }

            var subscribed = ActiveSubscriptions.Any(s =>
                s.Configuration.Symbol.Value.Equals(symbol, StringComparison.OrdinalIgnoreCase));
            Log.Trace($"[TradingView-DL] NeedToDownload {symbol}: subscribed={subscribed}, count={ActiveSubscriptions.Count()}");

            if (!subscribed)
            {
                Log.Trace($"[TradingView-DL] 跳过未订阅 symbol {symbol}");
                return false;
            }
            return true;
        }

        private void Download(string filePath)
        {
            var m = _tradeFileRegex.Match(filePath);
            if (!m.Success) return;

            var symbol     = m.Groups["symbol"].Value.ToUpperInvariant();
            var resolution = m.Groups["resolution"].Value.ToLowerInvariant();
            var date       = m.Groups["date"].Value;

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
