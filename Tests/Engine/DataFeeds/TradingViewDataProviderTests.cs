/*
 * QUANTCONNECT.COM - Democratizing Finance, Empowering Individuals.
 * Lean Algorithmic Trading Engine v2.0. Copyright 2014 QuantConnect Corporation.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Ionic.Zip;
using NUnit.Framework;
using QuantConnect.Lean.Engine.DataFeeds;
using QuantConnect.Securities;

namespace QuantConnect.Tests.Engine.DataFeeds
{
    [TestFixture]
    public class TradingViewDataProviderTests
    {
        private SecurityExchangeHours _exchangeHours;

        [SetUp]
        public void SetUp()
        {
            var tradingDaysOfWeek = new[]
            {
                DayOfWeek.Monday,
                DayOfWeek.Tuesday,
                DayOfWeek.Wednesday,
                DayOfWeek.Thursday,
                DayOfWeek.Friday
            };
            var marketHoursByDay = Enum.GetValues<DayOfWeek>()
                .ToDictionary(day => day, day => tradingDaysOfWeek.Contains(day)
                    ? new LocalMarketHours(
                        day,
                        new MarketHoursSegment(MarketHoursState.Market, new TimeSpan(9, 30, 0), new TimeSpan(11, 30, 0)),
                        new MarketHoursSegment(MarketHoursState.Market, new TimeSpan(13, 0, 0), new TimeSpan(15, 0, 0)))
                    : new LocalMarketHours(day));
            var nationalDayHolidays = new[]
            {
                new DateTime(2026, 10, 1),
                new DateTime(2026, 10, 2),
                new DateTime(2026, 10, 5),
                new DateTime(2026, 10, 6),
                new DateTime(2026, 10, 7)
            };

            _exchangeHours = new SecurityExchangeHours(
                TimeZones.Shanghai,
                nationalDayHolidays,
                marketHoursByDay,
                new Dictionary<DateTime, TimeSpan>(),
                new Dictionary<DateTime, TimeSpan>());
        }

        [TestCase("/Lean/Data/equity/usa/minute/spy/20261106_trade.zip", "equity", "usa", "SPY", "minute", "20261106")]
        [TestCase("/Lean/Data/index/usa/second/spx/20261106_trade.zip", "index", "usa", "SPX", "second", "20261106")]
        public void ParsesIntradayDownloadPath(
            string filePath,
            string expectedSecurityType,
            string expectedMarket,
            string expectedSymbol,
            string expectedResolution,
            string expectedDate)
        {
            Assert.IsTrue(TradingViewDataProvider.TryParseDownloadPath(
                filePath,
                out var securityType,
                out var market,
                out var symbol,
                out var resolution,
                out var date));
            Assert.AreEqual(expectedSecurityType, securityType);
            Assert.AreEqual(expectedMarket, market);
            Assert.AreEqual(expectedSymbol, symbol);
            Assert.AreEqual(expectedResolution, resolution);
            Assert.AreEqual(expectedDate, date);
        }

        [Test]
        public void ParsesIndexDailyDownloadPath()
        {
            Assert.IsTrue(TradingViewDataProvider.TryParseDownloadPath(
                "/Lean/Data/index/usa/daily/spx.zip",
                out var securityType,
                out var market,
                out var symbol,
                out var resolution,
                out var date));
            Assert.AreEqual("index", securityType);
            Assert.AreEqual("usa", market);
            Assert.AreEqual("SPX", symbol);
            Assert.AreEqual("daily", resolution);
            Assert.IsNull(date);
        }

        [Test]
        public void ParsesExactOptionContractMember()
        {
            var parsed = TradingViewDataProvider.TryParseOptionContractPath(
                "/Lean/Data/option/usa/minute/nvda/20261015_quote_american.zip",
                "20261015_nvda_minute_quote_american_call_2200000_20261021.csv",
                out var contract);

            Assert.IsTrue(parsed);
            Assert.AreEqual("NVDA", contract.Ticker);
            Assert.AreEqual("20261015", contract.Date);
            Assert.AreEqual("20261021", contract.Expiration);
            Assert.AreEqual(2200000, contract.Strike);
            Assert.AreEqual("call", contract.Right);
            Assert.AreEqual("quote", contract.Kind);
            Assert.AreEqual("minute", contract.Resolution);
        }

        [Test]
        public void RejectsOptionMemberForDifferentArchive()
        {
            Assert.IsFalse(TradingViewDataProvider.TryParseOptionContractPath(
                "/Lean/Data/option/usa/minute/nvda/20261015_quote_american.zip",
                "20261016_nvda_minute_quote_american_call_2200000_20261021.csv",
                out _));
        }

        [Test]
        public void HolidayDoesNotAdvanceCompletedTradingDay()
        {
            var fileModifiedUtcTime = new DateTime(2026, 9, 30, 8, 0, 0, DateTimeKind.Utc);
            var holidayUtcTime = new DateTime(2026, 10, 4, 1, 0, 0, DateTimeKind.Utc);

            Assert.AreEqual(
                new DateTime(2026, 9, 30),
                TradingViewDataProvider.GetLatestCompletedTradingDay(_exchangeHours, fileModifiedUtcTime));
            Assert.AreEqual(
                new DateTime(2026, 9, 30),
                TradingViewDataProvider.GetLatestCompletedTradingDay(_exchangeHours, holidayUtcTime));
        }

        [TestCase(2, 59)]
        [TestCase(4, 0)]
        [TestCase(6, 59)]
        public void TradingDayDoesNotAdvanceBeforeFinalMarketClose(int utcHour, int utcMinute)
        {
            var utcTime = new DateTime(2026, 10, 8, utcHour, utcMinute, 0, DateTimeKind.Utc);

            Assert.AreEqual(
                new DateTime(2026, 9, 30),
                TradingViewDataProvider.GetLatestCompletedTradingDay(_exchangeHours, utcTime));
        }

        [Test]
        public void TradingDayAdvancesAfterFinalMarketClose()
        {
            var utcTime = new DateTime(2026, 10, 8, 7, 1, 0, DateTimeKind.Utc);

            Assert.AreEqual(
                new DateTime(2026, 10, 8),
                TradingViewDataProvider.GetLatestCompletedTradingDay(_exchangeHours, utcTime));
        }

        [Test]
        public void FileWrittenBeforeCloseIsBehindAfterFinalMarketClose()
        {
            var fileModifiedUtcTime = new DateTime(2026, 10, 8, 6, 0, 0, DateTimeKind.Utc);
            var currentUtcTime = new DateTime(2026, 10, 8, 7, 1, 0, DateTimeKind.Utc);

            Assert.Less(
                TradingViewDataProvider.GetLatestCompletedTradingDay(_exchangeHours, fileModifiedUtcTime),
                TradingViewDataProvider.GetLatestCompletedTradingDay(_exchangeHours, currentUtcTime));
        }

        [Test]
        public void HistoricalDailyRequestUsesRequestEndTimeInsteadOfCurrentTime()
        {
            var currentUtcTime = new DateTime(2026, 10, 8, 8, 0, 0, DateTimeKind.Utc);
            var requestEndTimeUtc = new DateTime(2026, 8, 5, 3, 0, 0, DateTimeKind.Utc);

            Assert.AreEqual(
                new DateTime(2026, 8, 4),
                TradingViewDataProvider.GetRequiredDailyTradingDay(
                    _exchangeHours,
                    currentUtcTime,
                    requestEndTimeUtc));
        }

        [Test]
        public void OpenEndedDailyRequestDoesNotAdvancePastCurrentTime()
        {
            var currentUtcTime = new DateTime(2026, 10, 8, 8, 0, 0, DateTimeKind.Utc);

            Assert.AreEqual(
                new DateTime(2026, 10, 8),
                TradingViewDataProvider.GetRequiredDailyTradingDay(
                    _exchangeHours,
                    currentUtcTime,
                    DateTime.MaxValue));
        }

        [Test]
        public void DailyFileCoverageUsesLatestDataDateAndPersistedQueryWatermark()
        {
            var temporaryDirectory = Directory.CreateTempSubdirectory();
            try
            {
                var dailyFilePath = Path.Combine(temporaryDirectory.FullName, "600176.zip");
                using (var zipFile = new ZipFile())
                {
                    zipFile.AddEntry(
                        "600176.csv",
                        "20260929 00:00,1,1,1,1,1\n20260930 00:00,1,1,1,1,1\n");
                    zipFile.Save(dailyFilePath);
                }

                Assert.AreEqual(
                    new DateTime(2026, 9, 30),
                    TradingViewDataProvider.GetDailyFileCoverageEndDate(dailyFilePath));

                TradingViewDataProvider.WriteDailyFileCoverageEndDate(
                    dailyFilePath,
                    new DateTime(2026, 10, 8));

                Assert.AreEqual(
                    new DateTime(2026, 10, 8),
                    TradingViewDataProvider.GetDailyFileCoverageEndDate(dailyFilePath));
            }
            finally
            {
                temporaryDirectory.Delete(true);
            }
        }
    }
}
