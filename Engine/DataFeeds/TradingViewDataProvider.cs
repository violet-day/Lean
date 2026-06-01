/*
 * TradingViewDataProvider — auto-downloads missing minute equity trade data
 * by invoking download_history_from_tw.py inside the container.
 *
 * Only triggers for:  equity/usa/minute/{symbol}/{YYYYMMDD}_trade.zip
 * Skips silently for: _quote.zip, _openinterest.zip, map files, etc.
 *
 * Configure in lean.json:
 *   "data-provider": "QuantConnect.Lean.Engine.DataFeeds.TradingViewDataProvider"
 *   "tradingview-script-path": "/path/to/download_history_from_tw.py"  (optional)
 */

using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using QuantConnect.Configuration;
using QuantConnect.Logging;

namespace QuantConnect.Lean.Engine.DataFeeds
{
    public class TradingViewDataProvider : BaseDownloaderDataProvider
    {
        private static readonly Regex _tradeFileRegex = new(
            @"equity/usa/minute/(?<symbol>[^/]+)/(?<date>\d{8})_trade\.zip$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private readonly string _scriptPath;
        private readonly string _pythonPath;

        public TradingViewDataProvider()
        {
            _scriptPath = Config.Get(
                "tradingview-script-path",
                "/Users/Nemo/Workspace/quant/screen/download/download_history_from_tw.py");
            _pythonPath = Config.Get(
                "tradingview-python-path",
                "/Users/Nemo/Workspace/quant/screen/.venv/bin/python");
            Log.Trace($"[TradingView-DL] 初始化，脚本路径: {_scriptPath}，Python: {_pythonPath}");
        }

        public override Stream Fetch(string key) => DownloadOnce(key, Download);

        protected override bool NeedToDownload(string filePath)
            => _tradeFileRegex.IsMatch(filePath) && !File.Exists(filePath);

        private void Download(string filePath)
        {
            var m = _tradeFileRegex.Match(filePath);
            if (!m.Success) return;

            var symbol = m.Groups["symbol"].Value.ToUpperInvariant();
            var date   = m.Groups["date"].Value;

            Log.Trace($"[TradingView-DL] 开始下载 {symbol} {date} ...");

            var psi = new ProcessStartInfo
            {
                FileName               = _pythonPath,
                Arguments              = $"{_scriptPath} --tickers {symbol} --date {date}",
                UseShellExecute        = false,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                CreateNoWindow         = true
            };

            using var proc = new Process { StartInfo = psi };
            proc.OutputDataReceived += (_, e) => { if (e.Data != null) Log.Trace($"[TradingView-DL] {e.Data}"); };
            proc.ErrorDataReceived  += (_, e) => { if (e.Data != null) Log.Error($"[TradingView-DL] {e.Data}"); };

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            proc.WaitForExit();

            if (proc.ExitCode == 0)
                Log.Trace($"[TradingView-DL] 完成 {symbol} {date}");
            else
                Log.Error($"[TradingView-DL] 失败 {symbol} {date}（exit code {proc.ExitCode}）");
        }
    }
}
