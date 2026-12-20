// =============================================================================
// BullWave 5 v2 — Multi-Symbol Automated cTrader cBot (Gann Sloped S3 Edition)
// =============================================================================
// Target Broker : FundingPips 2-Step Standard (5% Daily Loss) — cTrader
// Cloud Ready   : Single multi-symbol instance (fits cTrader Cloud 1-bot demo cap)
// Restart Safe  : Reconstructs 1R, Gann H4 slope steps & H1 peaks after 7d restarts
// Zero Lookahead: Evaluates strictly on completed H1 / H4 / D1 candles
//
// 5 Long-Only Sleeves:
//   S1 (NDX100) : Donchian Tail H4 Breakout  | Fixed +3.0R TP
//   S2 (USOIL)  : Trend Pullback H4 Bounce   | Fixed +4.0R TP
//   S3 (XAUUSD) : Donchian Tail H4 Breakout  | Toggleable:
//                   [ON]  Gann Sloped Time-Decay Stop (+0.12x H4 ATR/H4 bar, uncapped)
//                   [OFF] Original Fixed +4.0R TP with BE @ +2.0R
//   S4 (NDX100) : NY Clock Flow (11/14 NY)   | Fixed +2.5R TP
//   S5 (XAUUSD) : NY Clock Flow (11/14 NY)   | BE + 2.5x H1 ATR Trail @ +1.5R
// =============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using cAlgo.API;
using cAlgo.API.Internals;

namespace cAlgo.Robots
{
    [Robot(TimeZone = TimeZones.UTC, AccessRights = AccessRights.None)]
    public class BullWave5_cBot_v2 : Robot
    {
        // =====================================================================
        // 1. PARAMETERS
        // =====================================================================
        [Parameter("Nasdaq 100 Ticker", Group = "1. FundingPips cTrader Symbols", DefaultValue = "NDX100")]
        public string NasSymbolName { get; set; }

        [Parameter("Gold Ticker", Group = "1. FundingPips cTrader Symbols", DefaultValue = "XAUUSD")]
        public string XauSymbolName { get; set; }

        [Parameter("WTI Crude Oil Ticker", Group = "1. FundingPips cTrader Symbols", DefaultValue = "USOIL")]
        public string WtiSymbolName { get; set; }

        [Parameter("Risk Per Trade (%)", Group = "2. Risk & Sizing", DefaultValue = 0.50, MinValue = 0.10, MaxValue = 2.00, Step = 0.05)]
        public double RiskPercent { get; set; }

        [Parameter("Base Account Balance (0 = Live Balance)", Group = "2. Risk & Sizing", DefaultValue = 10000.0, MinValue = 0.0, Step = 1000.0)]
        public double BaseAccountBalance { get; set; }

        [Parameter("Same-Asset Overlap Trim (1.0 = Off, 0.5 = Half)", Group = "2. Risk & Sizing", DefaultValue = 1.0, MinValue = 0.25, MaxValue = 1.0, Step = 0.25)]
        public double SameAssetTrim { get; set; }

        [Parameter("S3 XAUUSD: Use Gann Sloped Time-Decay Stop", Group = "3. Gann Sloped S3 Upgrade", DefaultValue = true)]
        public bool UseGannSlopedS3 { get; set; }

        [Parameter("S3 Gann: Use Exact G2 1.8x ATR Stop (False = Orig Clip Stop)", Group = "3. Gann Sloped S3 Upgrade", DefaultValue = true)]
        public bool S3GannUseFixed18AtrStop { get; set; }

        [Parameter("S3 Gann: Slope Per Completed H4 Bar (x H4 ATR)", Group = "3. Gann Sloped S3 Upgrade", DefaultValue = 0.12, MinValue = 0.04, MaxValue = 0.30, Step = 0.01)]
        public double S3GannSlopeAtrMult { get; set; }

        [Parameter("Daily Realized Loss Stop (in R, 0 = Off)", Group = "4. Prop-Firm Safeguards", DefaultValue = 3.0, MinValue = 0.0, MaxValue = 10.0, Step = 0.5)]
        public double DailyStopR { get; set; }

        [Parameter("Daily Equity Circuit Breaker (%, 0 = Off)", Group = "4. Prop-Firm Safeguards", DefaultValue = 3.8, MinValue = 0.0, MaxValue = 4.9, Step = 0.1)]
        public double DailyEquityGuardPct { get; set; }

        [Parameter("Min Free Margin Ratio (%)", Group = "4. Prop-Firm Safeguards", DefaultValue = 15.0, MinValue = 5.0, MaxValue = 80.0, Step = 5.0)]
        public double MinFreeMarginPct { get; set; }

        [Parameter("Friday Gap Guard on S4 NDX100 (Default Off)", Group = "4. Prop-Firm Safeguards", DefaultValue = false)]
        public bool EnableFridayGuardS4 { get; set; }

        [Parameter("Use SMA ATR(14) (Matches Audited Python Lab)", Group = "5. Strategy Engines", DefaultValue = true)]
        public bool UseSmaAtr { get; set; }

        [Parameter("Enable S1 — NDX100 Donchian 3R", Group = "5. Strategy Engines", DefaultValue = true)]
        public bool EnableS1 { get; set; }

        [Parameter("Enable S2 — USOIL Pullback 4R", Group = "5. Strategy Engines", DefaultValue = true)]
        public bool EnableS2 { get; set; }

        [Parameter("Enable S3 — XAUUSD Donchian (Gann / Orig)", Group = "5. Strategy Engines", DefaultValue = true)]
        public bool EnableS3 { get; set; }

        [Parameter("Enable S4 — NDX100 NY Clock 2.5R", Group = "5. Strategy Engines", DefaultValue = true)]
        public bool EnableS4 { get; set; }

        [Parameter("Enable S5 — XAUUSD NY Clock Trail", Group = "5. Strategy Engines", DefaultValue = true)]
        public bool EnableS5 { get; set; }

        // =====================================================================
        // 2. INTERNAL STATE
        // =====================================================================
        private const string LabelPrefix = "BW5_";
        private const string LblS1 = "BW5_S1";
        private const string LblS2 = "BW5_S2";
        private const string LblS3 = "BW5_S3";
        private const string LblS4 = "BW5_S4";
        private const string LblS5 = "BW5_S5";

        private class MarketFeed
        {
            public string Key;
            public string SymbolName;
            public Symbol Sym;
            public Bars H1;
            public Bars H4;
            public Bars D1;
            public DateTime LastH1OpenUtc = DateTime.MinValue;
            public DateTime LastH4CompletedUtc = DateTime.MinValue;
            public string LastClockWindowKey = "";
        }

        private readonly Dictionary<string, MarketFeed> _feeds = new Dictionary<string, MarketFeed>();
        private TimeZoneInfo _nyTz;
        private DateTime _currentUtcDate = DateTime.MinValue;
        private double _dayStartHighWater = 0.0;

        // =====================================================================
        // 3. LIFECYCLE (START / TIMER / STOP)
        // =====================================================================
        protected override void OnStart()
        {
            _nyTz = ResolveNewYorkTimeZone();
            string s3ModeDesc = UseGannSlopedS3
                ? string.Format(CultureInfo.InvariantCulture, "GANN SLOPE (+{0:F2} ATR/H4, {1})", S3GannSlopeAtrMult, S3GannUseFixed18AtrStop ? "G2 1.8ATR" : "OrigClip")
                : "ORIG 4R-BE@2R";

            Print("BullWave 5 v2 starting | TZ: {0} | Risk: {1:F2}% | S3: {2} | DailyStopR: {3:F1}R | EqGuard: {4:F1}%",
                  _nyTz.Id, RiskPercent, s3ModeDesc, DailyStopR, DailyEquityGuardPct);

            InitFeed("NAS", NasSymbolName);
            InitFeed("XAU", XauSymbolName);
            InitFeed("WTI", WtiSymbolName);

            ResetDailyAnchorIfNeeded();

            // 15-second heartbeat handles all 3 symbols cleanly on both Desktop & cTrader Cloud
            Timer.Start(15);
            Print("BullWave 5 v2 initialized across {0} markets. Waiting for next completed bar.", _feeds.Count);
        }

        protected override void OnTimer()
        {
            ResetDailyAnchorIfNeeded();

            foreach (var feed in _feeds.Values)
            {
                if (feed.H1 == null || feed.H4 == null || feed.D1 == null)
                    continue;
                if (feed.H1.Count < 40 || feed.H4.Count < 80 || feed.D1.Count < 80)
                    continue;

                DateTime latestH1Open = feed.H1.OpenTimes.Last(0);
                if (latestH1Open > feed.LastH1OpenUtc)
                {
                    feed.LastH1OpenUtc = latestH1Open;
                    ProcessNewH1Bar(feed);
                }
            }
        }

        protected override void OnStop()
        {
            Print("BullWave 5 v2 stopped cleanly. Open positions remain protected by server-side SL/TP.");
        }

        // =====================================================================
        // 4. FEED INITIALIZATION & TIMEZONE RESOLVER
        // =====================================================================
        private void InitFeed(string key, string symbolName)
        {
            Symbol sym = Symbols.GetSymbol(symbolName);
            if (sym == null)
            {
                Print("ERROR: Symbol '{0}' not found on this broker! Check exact cTrader ticker name.", symbolName);
                return;
            }

            Bars h1 = MarketData.GetBars(TimeFrame.Hour, symbolName);
            Bars h4 = MarketData.GetBars(TimeFrame.Hour4, symbolName);
            Bars d1 = MarketData.GetBars(TimeFrame.Daily, symbolName);

            EnsureMinimumBars(h1, 100);
            EnsureMinimumBars(h4, 150);
            EnsureMinimumBars(d1, 150);

            var feed = new MarketFeed
            {
                Key = key,
                SymbolName = symbolName,
                Sym = sym,
                H1 = h1,
                H4 = h4,
                D1 = d1,
                // Anchor to current forming bar so bot NEVER fires stale signals immediately on startup/restart
                LastH1OpenUtc = h1.Count > 0 ? h1.OpenTimes.Last(0) : DateTime.MinValue,
                LastH4CompletedUtc = h4.Count > 1 ? h4.OpenTimes.Last(1) : DateTime.MinValue
            };

            _feeds[key] = feed;
            Print("Loaded {0} ({1}) | H1:{2} H4:{3} D1:{4} | PipSize:{5} PipVal:{6:F6}",
                  key, symbolName, h1.Count, h4.Count, d1.Count, sym.PipSize, sym.PipValue);
        }

        private void EnsureMinimumBars(Bars bars, int minCount)
        {
            int attempts = 0;
            while (bars.Count < minCount && attempts < 10)
            {
                int loaded = bars.LoadMoreHistory();
                if (loaded <= 0) break;
                attempts++;
            }
        }

        private TimeZoneInfo ResolveNewYorkTimeZone()
        {
            string[] ids = { "America/New_York", "Eastern Standard Time" };
            foreach (string id in ids)
            {
                try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
                catch { }
            }
            Print("WARNING: NY TimeZone not found; defaulting to UTC-5 fixed offset.");
            return TimeZoneInfo.CreateCustomTimeZone("NY_Fallback", TimeSpan.FromHours(-5), "NY", "NY");
        }

        private DateTime ToNewYork(DateTime utcTime)
        {
            DateTime utc = DateTime.SpecifyKind(utcTime, DateTimeKind.Utc);
            return TimeZoneInfo.ConvertTimeFromUtc(utc, _nyTz);
        }

        // =====================================================================
        // 5. CORE H1 / H4 EVENT DISPATCHER (STRICTLY CAUSAL)
        // =====================================================================
        private void ProcessNewH1Bar(MarketFeed feed)
        {
            DateTime latestCompletedH4 = feed.H4.OpenTimes.Last(1);
            bool isNewH4 = latestCompletedH4 > feed.LastH4CompletedUtc;
            if (isNewH4)
                feed.LastH4CompletedUtc = latestCompletedH4;

            // Step A: Manage active dynamic stops (S3 Gann Slope OR BE@2R, S5 ATR Trail, Optional S4 Fri Guard)
            ManageActivePositions(feed, isNewH4);

            // Step B: If a new H4 candle just completed -> evaluate Swing sleeves (S1 / S2 / S3)
            if (isNewH4)
            {
                if (feed.Key == "NAS" && EnableS1)
                    EvaluateDonchianTail(feed, LblS1, 3.0, false, false);
                else if (feed.Key == "WTI" && EnableS2)
                    EvaluateTrendPullback(feed, LblS2, 4.0);
                else if (feed.Key == "XAU" && EnableS3)
                    EvaluateDonchianTail(feed, LblS3, UseGannSlopedS3 ? (double?)null : 4.0, UseGannSlopedS3, S3GannUseFixed18AtrStop);
            }

            // Step C: Evaluate NY Session Clock Flow sleeves (S4 NDX100 / S5 XAUUSD)
            if (feed.Key == "NAS" && EnableS4)
                EvaluateClockFlow(feed, LblS4, 2.5, LblS1);
            else if (feed.Key == "XAU" && EnableS5)
                EvaluateClockFlow(feed, LblS5, null, LblS3);
        }

        // =====================================================================
        // 6. DYNAMIC STOP MANAGEMENT (100% RESTART-SAFE FOR cTRADER CLOUD)
        // =====================================================================
        private void ManageActivePositions(MarketFeed feed, bool isNewH4)
        {
            if (feed.Key == "XAU")
            {
                // --- S3 (XAUUSD): Auto-detects per-position whether it was opened in Gann Slope or Orig BE@2R mode ---
                foreach (var pos in Positions.FindAll(LblS3, feed.SymbolName, TradeType.Buy))
                {
                    double initRisk = ParseTagFromComment(pos.Comment, "R=");
                    if (initRisk <= 0 && pos.StopLoss.HasValue && pos.EntryPrice > pos.StopLoss.Value)
                        initRisk = pos.EntryPrice - pos.StopLoss.Value;
                    if (initRisk <= 0) continue;

                    double slopePx = ParseTagFromComment(pos.Comment, "S=");
                    double currentSl = pos.StopLoss ?? 0.0;

                    if (slopePx > 0)
                    {
                        // GANN SLOPED TIME-DECAY MODE: ratchet SL up by slopePx on every completed H4 bar
                        if (!isNewH4) continue;

                        int completedH4Bars = CountCompletedH4BarsSinceEntry(feed.H4, pos.EntryTime);
                        if (completedH4Bars <= 0) continue;

                        double initSl = pos.EntryPrice - initRisk;
                        double slopedTarget = initSl + completedH4Bars * slopePx;
                        double newSl = RoundPrice(feed.Sym, Math.Max(currentSl, slopedTarget));

                        if (newSl >= feed.Sym.Bid - feed.Sym.TickSize)
                        {
                            Print("[{0}] GANN TIME-DECAY STOP CROSSED (H4Bars:{1} TargetSL:{2:F2} >= Bid:{3:F2}) — closing at market.",
                                  LblS3, completedH4Bars, newSl, feed.Sym.Bid);
                            ClosePosition(pos);
                        }
                        else if (newSl > currentSl + feed.Sym.TickSize)
                        {
                            var res = ModifyPosition(pos, newSl, pos.TakeProfit);
                            if (res.IsSuccessful)
                                Print("[{0}] GANN SLOPE STEP #{1} | Slope:+{2:F2}/H4 -> New SL:{3}",
                                      LblS3, completedH4Bars, slopePx, newSl);
                        }
                    }
                    else
                    {
                        // ORIGINAL S3 MODE: Move SL to Breakeven on next H1 bar after reaching +2.0R
                        if (currentSl >= pos.EntryPrice) continue;

                        double peakHigh = GetCompletedH1PeakSince(feed.H1, pos.EntryTime);
                        if (peakHigh >= pos.EntryPrice + 2.0 * initRisk)
                        {
                            double newSl = RoundPrice(feed.Sym, pos.EntryPrice);
                            if (newSl > currentSl && newSl < feed.Sym.Bid)
                            {
                                var res = ModifyPosition(pos, newSl, pos.TakeProfit);
                                if (res.IsSuccessful)
                                    Print("[{0}] BE ACTIVATED @ +2.0R | SL moved to {1}", LblS3, newSl);
                            }
                        }
                    }
                }

                // --- S5 (XAUUSD): Activate BE + 2.5x H1 ATR Chandelier Trail after reaching +1.5R ---
                foreach (var pos in Positions.FindAll(LblS5, feed.SymbolName, TradeType.Buy))
                {
                    double initRisk = ParseTagFromComment(pos.Comment, "R=");
                    if (initRisk <= 0 && pos.StopLoss.HasValue && pos.EntryPrice > pos.StopLoss.Value)
                        initRisk = pos.EntryPrice - pos.StopLoss.Value;
                    if (initRisk <= 0) continue;

                    double peakHigh = GetCompletedH1PeakSince(feed.H1, pos.EntryTime);
                    if (peakHigh >= pos.EntryPrice + 1.5 * initRisk)
                    {
                        double h1Atr = CalcAtr(feed.H1, 14, 1, UseSmaAtr);
                        if (double.IsNaN(h1Atr) || h1Atr <= 0) continue;

                        double currentSl = pos.StopLoss ?? 0.0;
                        double trailCandidate = Math.Max(pos.EntryPrice, peakHigh - 2.5 * h1Atr);
                        double newSl = RoundPrice(feed.Sym, Math.Max(currentSl, trailCandidate));

                        if (newSl > currentSl + feed.Sym.TickSize && newSl < feed.Sym.Bid)
                        {
                            var res = ModifyPosition(pos, newSl, pos.TakeProfit);
                            if (res.IsSuccessful)
                                Print("[{0}] TRAIL UPDATE | Peak:{1:F2} ATR:{2:F2} -> New SL:{3}", LblS5, peakHigh, h1Atr, newSl);
                        }
                    }
                }
            }

            // Optional Friday Gap Guard for S4 (Default OFF per backtest)
            if (EnableFridayGuardS4 && feed.Key == "NAS")
            {
                DateTime nowNy = ToNewYork(Server.TimeInUtc);
                if (nowNy.DayOfWeek == DayOfWeek.Friday && nowNy.Hour >= 16)
                {
                    foreach (var pos in Positions.FindAll(LblS4, feed.SymbolName, TradeType.Buy))
                    {
                        Print("[{0}] Friday Gap Guard triggered ({1:HH:mm} NY) — closing open position.", LblS4, nowNy);
                        ClosePosition(pos);
                    }
                }
            }
        }

        private int CountCompletedH4BarsSinceEntry(Bars h4, DateTime entryTimeUtc)
        {
            // Find the H4 bar index that contained entryTimeUtc (immune to weekend clock gaps & restarts)
            int entryIdx = -1;
            for (int i = h4.Count - 1; i >= 0; i--)
            {
                if (h4.OpenTimes[i] <= entryTimeUtc)
                {
                    entryIdx = i;
                    break;
                }
            }
            if (entryIdx < 0) return 0;

            // Index Count-1 is the currently forming H4 bar; completed bars end at Count-2
            int completed = (h4.Count - 2) - entryIdx + 1;
            return Math.Max(0, completed);
        }

        private double GetCompletedH1PeakSince(Bars h1, DateTime entryTimeUtc)
        {
            DateTime entryHourFloor = new DateTime(
                entryTimeUtc.Year, entryTimeUtc.Month, entryTimeUtc.Day,
                entryTimeUtc.Hour, 0, 0, DateTimeKind.Utc);

            double peak = double.MinValue;
            for (int i = h1.Count - 2; i >= 0; i--)
            {
                if (h1.OpenTimes[i] < entryHourFloor)
                    break;
                if (h1.HighPrices[i] > peak)
                    peak = h1.HighPrices[i];
            }
            return peak;
        }

        // =====================================================================
        // 7. ENGINE 1: DONCHIAN TAIL BREAKOUT (S1 NDX100 | S3 XAUUSD GANN/ORIG)
        // =====================================================================
        private void EvaluateDonchianTail(MarketFeed feed, string label, double? tpMultipleR, bool useGannSlope, bool useFixed18AtrStop)
        {
            if (HasOpenPosition(label, feed.SymbolName)) return;
            if (!CanTakeNewTrade(label)) return;

            double h4Close = feed.H4.ClosePrices.Last(1);
            double h4High20Prior = CalcHighestHigh(feed.H4, 20, 2); // 20 bars strictly prior to Last(1)
            double h4Low10Prior  = CalcLowestLow(feed.H4, 10, 2);   // 10 bars strictly prior to Last(1)
            double h4Atr14       = CalcAtr(feed.H4, 14, 1, UseSmaAtr);

            double d1Close = feed.D1.ClosePrices.Last(1);
            double d1Ema50 = CalcEma(feed.D1, 50, 1);

            if (double.IsNaN(h4Atr14) || double.IsNaN(d1Ema50) || h4Atr14 <= 0) return;

            if (h4Close > h4High20Prior && d1Close > d1Ema50)
            {
                double ep = feed.Sym.Ask;
                double dist;
                if (useGannSlope && useFixed18AtrStop)
                {
                    // Exact G2 specification (1.8x H4 ATR stop, +0.12x H4 ATR/bar slope)
                    dist = 1.8 * h4Atr14;
                }
                else
                {
                    double anchor = Math.Max(h4Low10Prior, h4Close - 2.2 * h4Atr14);
                    dist = Clamp(ep - anchor, 0.8 * h4Atr14, 2.8 * h4Atr14);
                }

                double slopePx = useGannSlope ? (S3GannSlopeAtrMult * h4Atr14) : 0.0;
                if (dist > 0)
                    PlaceLongTrade(feed, label, dist, tpMultipleR, 1.0, slopePx);
            }
        }

        // =====================================================================
        // 8. ENGINE 2: TREND PULLBACK REJECTION (S2 USOIL 4R)
        // =====================================================================
        private void EvaluateTrendPullback(MarketFeed feed, string label, double tpMultipleR)
        {
            if (HasOpenPosition(label, feed.SymbolName)) return;
            if (!CanTakeNewTrade(label)) return;

            double d1Close = feed.D1.ClosePrices.Last(1);
            double d1Ema20 = CalcEma(feed.D1, 20, 1);
            double d1Ema50 = CalcEma(feed.D1, 50, 1);
            bool d1Bull = (d1Close > d1Ema50) && (d1Ema20 > d1Ema50);
            if (!d1Bull) return;

            double h4Open  = feed.H4.OpenPrices.Last(1);
            double h4High  = feed.H4.HighPrices.Last(1);
            double h4Low   = feed.H4.LowPrices.Last(1);
            double h4Close = feed.H4.ClosePrices.Last(1);
            double h4Ema20 = CalcEma(feed.H4, 20, 1);
            double h4Ema50 = CalcEma(feed.H4, 50, 1);
            double h4Atr14 = CalcAtr(feed.H4, 14, 1, UseSmaAtr);

            double rng = h4High - h4Low;
            if (double.IsNaN(h4Atr14) || h4Atr14 <= 0 || rng <= 0) return;

            bool dipOk = (h4Low <= h4Ema20 + 0.20 * h4Atr14) && (h4Low >= h4Ema50 - 0.50 * h4Atr14);
            bool closeOk = (h4Close > h4Ema20) && (h4Close > h4Open) && ((h4Close - h4Low) / rng >= 0.55);

            if (dipOk && closeOk)
            {
                double ep = feed.Sym.Ask;
                double sl = Math.Min(h4Low, h4Ema20) - 0.30 * h4Atr14;
                double dist = ep - sl;
                if (dist >= 0.35 * h4Atr14 && dist <= 2.8 * h4Atr14)
                    PlaceLongTrade(feed, label, dist, tpMultipleR, 1.0, 0.0);
            }
        }

        // =====================================================================
        // 9. ENGINE 3: NY SESSION CLOCK FLOW (S4 NDX100 2.5R | S5 XAUUSD TRAIL)
        // =====================================================================
        private void EvaluateClockFlow(MarketFeed feed, string label, double? tpMultipleR, string pairedSwingLabel)
        {
            // Check if the JUST-COMPLETED H1 bar opened at 10:00 or 13:00 NY (closes at 11:00 or 14:00 NY)
            DateTime prevH1Ny = ToNewYork(feed.H1.OpenTimes.Last(1));
            if (prevH1Ny.Hour != 10 && prevH1Ny.Hour != 13)
                return;

            string winKey = prevH1Ny.ToString("yyyyMMdd_HH", CultureInfo.InvariantCulture);
            if (feed.LastClockWindowKey == winKey)
                return;
            feed.LastClockWindowKey = winKey;

            if (HasOpenPosition(label, feed.SymbolName)) return;
            if (!CanTakeNewTrade(label)) return;

            double impulse = feed.H1.ClosePrices.Last(1) - feed.H1.OpenPrices.Last(3);
            double h1Atr14 = CalcAtr(feed.H1, 14, 1, UseSmaAtr);
            double h4Atr14 = CalcAtr(feed.H4, 14, 1, UseSmaAtr);

            double d1Close = feed.D1.ClosePrices.Last(1);
            double d1Ema20 = CalcEma(feed.D1, 20, 1);
            double d1Ema50 = CalcEma(feed.D1, 50, 1);
            bool d1Bull = (d1Close > d1Ema50) && (d1Ema20 > d1Ema50);

            double h4Close = feed.H4.ClosePrices.Last(1);
            double h4Ema20 = CalcEma(feed.H4, 20, 1);
            double h4Ema50 = CalcEma(feed.H4, 50, 1);
            bool h4Bull = (h4Close > h4Ema50) && (h4Ema20 > h4Ema50);

            if (double.IsNaN(h1Atr14) || double.IsNaN(h4Atr14) || h4Atr14 <= 0) return;

            if (impulse >= 0.22 * h4Atr14 && (d1Bull || h4Bull))
            {
                double dist = Math.Max(0.80 * h1Atr14, 0.85 * h4Atr14);
                if (dist <= 0) return;

                double riskMult = (SameAssetTrim < 1.0 && HasOpenPosition(pairedSwingLabel, feed.SymbolName))
                                  ? SameAssetTrim : 1.0;

                PlaceLongTrade(feed, label, dist, tpMultipleR, riskMult, 0.0);
            }
        }

        // =====================================================================
        // 10. RISK GUARD, SIZING & EXECUTION
        // =====================================================================
        private void ResetDailyAnchorIfNeeded()
        {
            DateTime utcToday = Server.TimeInUtc.Date;
            if (utcToday != _currentUtcDate)
            {
                _currentUtcDate = utcToday;
                _dayStartHighWater = Math.Max(Account.Balance, Account.Equity);
                Print("UTC Day Rollover ({0:yyyy-MM-dd}) | Daily Ref High-Water: ${1:F2}", _currentUtcDate, _dayStartHighWater);
            }
        }

        private double GetBaseBalance()
        {
            return BaseAccountBalance > 0 ? BaseAccountBalance : Account.Balance;
        }

        private bool CanTakeNewTrade(string label)
        {
            double baseBal = GetBaseBalance();
            double oneRUsd = baseBal * (RiskPercent / 100.0);

            // 1. Realized Daily Loss Circuit Breaker (-3.0R default)
            if (DailyStopR > 0)
            {
                double realizedToday = 0.0;
                DateTime utcToday = Server.TimeInUtc.Date;
                foreach (var h in History)
                {
                    if (h.ClosingTime.Date == utcToday && h.Label != null && h.Label.StartsWith(LabelPrefix))
                        realizedToday += h.NetProfit;
                }

                if (realizedToday <= -DailyStopR * oneRUsd)
                {
                    Print("[{0}] SKIPPED — Daily realized loss circuit breaker hit (${1:F2} <= -${2:F2}).",
                          label, realizedToday, DailyStopR * oneRUsd);
                    return false;
                }
            }

            // 2. Live Equity Daily Drawdown Guard (protects FundingPips 5% daily limit)
            if (DailyEquityGuardPct > 0 && _dayStartHighWater > 0)
            {
                double maxDropUsd = _dayStartHighWater * (DailyEquityGuardPct / 100.0);
                if (Account.Equity <= _dayStartHighWater - maxDropUsd)
                {
                    Print("[{0}] SKIPPED — Daily equity guard triggered (Eq:${1:F2} vs Ref:${2:F2}).",
                          label, Account.Equity, _dayStartHighWater);
                    return false;
                }
            }

            // 3. Free Margin Safety Check (crucial with 1:5 Swing leverage)
            if (Account.Equity > 0)
            {
                double freeMarginPct = (Account.FreeMargin / Account.Equity) * 100.0;
                if (freeMarginPct < MinFreeMarginPct)
                {
                    Print("[{0}] SKIPPED — Free margin {1:F1}% below safety floor ({2:F1}%).",
                          label, freeMarginPct, MinFreeMarginPct);
                    return false;
                }
            }

            return true;
        }

        private bool HasOpenPosition(string label, string symbolName)
        {
            return Positions.FindAll(label, symbolName).Length > 0;
        }

        private void PlaceLongTrade(MarketFeed feed, string label, double stopDistPrice, double? tpMultipleR, double riskMult, double gannSlopePx)
        {
            Symbol sym = feed.Sym;
            double slPips = stopDistPrice / sym.PipSize;
            if (slPips <= 0 || sym.PipValue <= 0)
            {
                Print("[{0}] Invalid SL pips ({1:F2}) or PipValue ({2:F6}). Trade skipped.", label, slPips, sym.PipValue);
                return;
            }

            double riskUsd = GetBaseBalance() * (RiskPercent / 100.0) * riskMult;
            double rawVol = riskUsd / (slPips * sym.PipValue);
            double vol = sym.NormalizeVolumeInUnits(rawVol, RoundingMode.Down);

            if (vol < sym.VolumeInUnitsMin)
            {
                Print("[{0}] Calculated volume ({1}) below broker min ({2}) for Risk ${3:F2}. Skipped.",
                      label, rawVol, sym.VolumeInUnitsMin, riskUsd);
                return;
            }
            if (vol > sym.VolumeInUnitsMax)
                vol = sym.VolumeInUnitsMax;

            double? tpPips = tpMultipleR.HasValue ? Math.Round(slPips * tpMultipleR.Value, 1) : (double?)null;
            double slPipsRounded = Math.Round(slPips, 1);

            // Compact restart-safe metadata tag in Comment (<= 24 chars):
            //   Standard: "R=25.4300"
            //   Gann S3 : "R=25.4300|S=1.6950"
            string comment = gannSlopePx > 0
                ? string.Format(CultureInfo.InvariantCulture, "R={0:F4}|S={1:F4}", stopDistPrice, gannSlopePx)
                : string.Format(CultureInfo.InvariantCulture, "R={0:F4}", stopDistPrice);

            var result = ExecuteMarketOrder(TradeType.Buy, feed.SymbolName, vol, label, slPipsRounded, tpPips, comment);
            if (result.IsSuccessful)
            {
                var p = result.Position;
                Print("[{0}] BUY FILLED {1} | Vol:{2} | EP:{3} | SL:{4} | TP:{5} | Risk:${6:F2} | Tag:{7}",
                      label, feed.SymbolName, vol, p.EntryPrice, p.StopLoss, p.TakeProfit, riskUsd, comment);
            }
            else
            {
                Print("[{0}] ORDER FAILED on {1} | Error: {2} (No retry spam).", label, feed.SymbolName, result.Error);
            }
        }

        // =====================================================================
        // 11. PURE C# CAUSAL MATH HELPERS (ZERO INDICATOR DRIFT)
        // =====================================================================
        private double CalcEma(Bars bars, int period, int shiftFromEnd)
        {
            int targetIdx = bars.Count - 1 - shiftFromEnd;
            if (targetIdx < period) return double.NaN;

            int startIdx = Math.Max(0, targetIdx - 300);
            double alpha = 2.0 / (period + 1.0);
            double ema = bars.ClosePrices[startIdx];
            for (int i = startIdx + 1; i <= targetIdx; i++)
                ema = alpha * bars.ClosePrices[i] + (1.0 - alpha) * ema;
            return ema;
        }

        private double CalcAtr(Bars bars, int period, int shiftFromEnd, bool smaMode)
        {
            int targetIdx = bars.Count - 1 - shiftFromEnd;
            if (targetIdx < period + 1) return double.NaN;

            if (smaMode)
            {
                double sum = 0.0;
                for (int i = targetIdx - period + 1; i <= targetIdx; i++)
                    sum += TrueRange(bars, i);
                return sum / period;
            }
            else
            {
                int startIdx = Math.Max(1, targetIdx - 200);
                double atr = TrueRange(bars, startIdx);
                for (int i = startIdx + 1; i <= targetIdx; i++)
                    atr = ((atr * (period - 1)) + TrueRange(bars, i)) / period;
                return atr;
            }
        }

        private double TrueRange(Bars bars, int i)
        {
            double hl = bars.HighPrices[i] - bars.LowPrices[i];
            double hc = Math.Abs(bars.HighPrices[i] - bars.ClosePrices[i - 1]);
            double lc = Math.Abs(bars.LowPrices[i] - bars.ClosePrices[i - 1]);
            return Math.Max(hl, Math.Max(hc, lc));
        }

        private double CalcHighestHigh(Bars bars, int lookback, int startShiftFromEnd)
        {
            int endIdx = bars.Count - 1 - startShiftFromEnd;
            int startIdx = endIdx - lookback + 1;
            if (startIdx < 0) return double.NaN;

            double hi = double.MinValue;
            for (int i = startIdx; i <= endIdx; i++)
                if (bars.HighPrices[i] > hi) hi = bars.HighPrices[i];
            return hi;
        }

        private double CalcLowestLow(Bars bars, int lookback, int startShiftFromEnd)
        {
            int endIdx = bars.Count - 1 - startShiftFromEnd;
            int startIdx = endIdx - lookback + 1;
            if (startIdx < 0) return double.NaN;

            double lo = double.MaxValue;
            for (int i = startIdx; i <= endIdx; i++)
                if (bars.LowPrices[i] < lo) lo = bars.LowPrices[i];
            return lo;
        }

        private double ParseTagFromComment(string comment, string prefix)
        {
            if (string.IsNullOrEmpty(comment)) return 0.0;
            string[] parts = comment.Split('|');
            foreach (string part in parts)
            {
                if (part.StartsWith(prefix, StringComparison.Ordinal))
                {
                    double val;
                    if (double.TryParse(part.Substring(prefix.Length), NumberStyles.Float, CultureInfo.InvariantCulture, out val) && val > 0)
                        return val;
                }
            }
            return 0.0;
        }

        private double RoundPrice(Symbol sym, double price)
        {
            double ticks = Math.Round(price / sym.TickSize);
            return Math.Round(ticks * sym.TickSize, sym.Digits);
        }

        private double Clamp(double val, double min, double max)
        {
            return Math.Max(min, Math.Min(max, val));
        }
    }
}
