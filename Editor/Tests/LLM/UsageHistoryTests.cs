using System;
using System.IO;
using System.Linq;
using AgentCore.Editor.LLM;
using NUnit.Framework;

namespace AgentCore.Tests.Editor.LLM
{
    /// <summary>
    /// 持久化 LLM 用量存储（<see cref="UsageHistoryStore"/>）与账本（<see cref="UsageLedger"/>）的单元测试：
    /// 覆盖跨重载恢复、1d/7d/30d/90d 滚动窗口、90 天裁剪、按模型拆解、long 防溢出、
    /// ResetSession 与 ClearHistory 隔离、损坏 JSON 容错以及 BindSession 语义。
    /// </summary>
    [TestFixture]
    public class UsageHistoryTests
    {
        private string _tempDir;
        private string _historyPath;
        private DateTime _now;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "AgentCore_UsageHistoryTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _historyPath = Path.Combine(_tempDir, "UsageHistory.json");
            _now = new DateTime(2026, 11, 24, 14, 30, 0, DateTimeKind.Local);

            UsageLedger.ConfigureForTesting(() => _historyPath, () => _now);
        }

        [TearDown]
        public void TearDown()
        {
            UsageLedger.ResetTestingOverrides();
            if (!string.IsNullOrEmpty(_tempDir) && Directory.Exists(_tempDir))
            {
                try { Directory.Delete(_tempDir, true); } catch { /* ignore temp cleanup failure */ }
            }
        }

        private static LlmUsage MakeUsage(
            string model,
            int inputUncached,
            int cacheRead = 0,
            int cacheWrite = 0,
            int output = 0,
            int reasoning = 0,
            bool cacheKnown = true)
        {
            return new LlmUsage
            {
                Model = model,
                InputUncached = inputUncached,
                CacheRead = cacheRead,
                CacheWrite = cacheWrite,
                Output = output,
                Reasoning = reasoning,
                Calls = 1,
                CacheMetricsKnown = cacheKnown,
            };
        }

        [Test]
        public void Record_PersistsToDisk_AndSurvivesSimulatedDomainReload()
        {
            var changedCount = 0;
            var recordedCount = 0;
            void OnChanged() => changedCount++;
            void OnRecorded(LlmUsage _) => recordedCount++;

            UsageLedger.OnChanged += OnChanged;
            UsageLedger.OnUsageRecorded += OnRecorded;
            try
            {
                var first = MakeUsage("claude-sonnet-4-6", inputUncached: 1000, cacheRead: 4000, cacheWrite: 500, output: 300, reasoning: 100);
                var second = MakeUsage("claude-sonnet-4-6", inputUncached: 2000, cacheRead: 6000, cacheWrite: 0, output: 700, reasoning: 200);

                UsageLedger.Record(first, "test");
                UsageLedger.Record(second, "test");

                Assert.IsTrue(File.Exists(_historyPath), "UsageHistory.json should be persisted on Record");
                Assert.AreEqual(_historyPath, UsageLedger.HistoryFilePath);
                Assert.AreEqual(2, changedCount);
                Assert.AreEqual(2, recordedCount);

                var costBeforeReload = UsageLedger.SessionCostUsd;
                Assert.Greater(costBeforeReload, 0.0);
                Assert.IsFalse(UsageLedger.SessionCostPartial);

                // 模拟 Domain Reload / Editor 重启：从磁盘重新加载
                UsageLedger.ReloadFromDisk();

                var restoredSession = UsageLedger.Session;
                Assert.AreEqual(2, restoredSession.Calls);
                Assert.AreEqual(3000, restoredSession.InputUncached);
                Assert.AreEqual(10000, restoredSession.CacheRead);
                Assert.AreEqual(500, restoredSession.CacheWrite);
                Assert.AreEqual(13500, restoredSession.TotalInput);
                Assert.AreEqual(1000, restoredSession.Output);
                Assert.AreEqual(300, restoredSession.Reasoning);
                Assert.IsTrue(restoredSession.CacheMetricsKnown);
                Assert.AreEqual(costBeforeReload, UsageLedger.SessionCostUsd, 1e-9);
                Assert.IsFalse(UsageLedger.SessionCostPartial);

                var restoredLast = UsageLedger.Last;
                Assert.IsNotNull(restoredLast);
                Assert.AreEqual("claude-sonnet-4-6", restoredLast.Model);
                Assert.AreEqual(2000, restoredLast.InputUncached);
                Assert.AreEqual(6000, restoredLast.CacheRead);
                Assert.AreEqual(700, restoredLast.Output);

                var sessionSummary = UsageLedger.GetWindowSummary(UsageWindow.Session);
                Assert.AreEqual(2L, sessionSummary.CallCount);
                Assert.AreEqual(13500L, sessionSummary.InputTokens);
                Assert.AreEqual(1000L, sessionSummary.OutputTokens);
                Assert.AreEqual(14500L, sessionSummary.TotalTokens);
                Assert.AreEqual(1, sessionSummary.Models.Count);
                Assert.AreEqual("claude-sonnet-4-6", sessionSummary.Models[0].Model);
            }
            finally
            {
                UsageLedger.OnChanged -= OnChanged;
                UsageLedger.OnUsageRecorded -= OnRecorded;
            }
        }

        [Test]
        public void RollingWindows_1d_7d_30d_90d_And90DayPruning_FollowExactInclusiveBoundaries()
        {
            var baseToday = _now;
            // 从最旧到最新按真实时间顺序记录，覆盖各窗口边界与 90 天裁剪边界
            var offsets = new[] { -100, -90, -89, -30, -29, -7, -6, -3, 0 };
            foreach (var offset in offsets)
            {
                _now = baseToday.AddDays(offset);
                UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 100, output: 50), "test");
            }

            _now = baseToday;
            UsageLedger.ReloadFromDisk();

            // Today: [0] => 1 day, 1 call, 150 tokens
            var today = UsageLedger.GetWindowSummary(UsageWindow.Today);
            Assert.AreEqual(UsageWindow.Today, today.Window);
            Assert.AreEqual(1, today.WindowDays);
            Assert.AreEqual(1, today.ActiveDays);
            Assert.AreEqual(1L, today.CallCount);
            Assert.AreEqual(150L, today.TotalTokens);

            // Days7: [-6 .. 0] => {0, -3, -6} = 3 days
            var days7 = UsageLedger.GetWindowSummary(UsageWindow.Days7);
            Assert.AreEqual(7, days7.WindowDays);
            Assert.AreEqual(3, days7.ActiveDays);
            Assert.AreEqual(3L, days7.CallCount);
            Assert.AreEqual(450L, days7.TotalTokens);

            // Days30: [-29 .. 0] => {0, -3, -6, -7, -29} = 5 days
            var days30 = UsageLedger.GetWindowSummary(UsageWindow.Days30);
            Assert.AreEqual(30, days30.WindowDays);
            Assert.AreEqual(5, days30.ActiveDays);
            Assert.AreEqual(5L, days30.CallCount);
            Assert.AreEqual(750L, days30.TotalTokens);

            // Days90: [-89 .. 0] => {0, -3, -6, -7, -29, -30, -89} = 7 days (-90 与 -100 已被裁剪)
            var days90 = UsageLedger.GetWindowSummary(UsageWindow.Days90);
            Assert.AreEqual(90, days90.WindowDays);
            Assert.AreEqual(7, days90.ActiveDays);
            Assert.AreEqual(7L, days90.CallCount);
            Assert.AreEqual(1050L, days90.TotalTokens);

            // 验证磁盘上已裁剪掉 -90 和 -100 的桶，并保留 -89
            var raw = UsageHistoryStore.Load();
            Assert.AreEqual(7, raw.Days.Count);
            Assert.AreEqual(UsageHistoryStore.FormatLocalDate(baseToday.AddDays(-89)), raw.Days.First().Date);
            Assert.AreEqual(UsageHistoryStore.FormatLocalDate(baseToday), raw.Days.Last().Date);
        }

        [Test]
        public void ModelBreakdown_AggregatesAcrossDays_AndSortsByTotalTokensDescThenCostDesc()
        {
            var baseToday = _now;

            _now = baseToday.AddDays(-2);
            // 高 token、低价模型（haiku）：total = 5000
            UsageLedger.Record(MakeUsage("claude-haiku-4-5", inputUncached: 4000, output: 1000));
            // 同为 total = 2000，但 opus 单价更高
            UsageLedger.Record(MakeUsage("claude-opus-4-6", inputUncached: 1500, output: 500));

            _now = baseToday;
            // 同为 total = 2000，sonnet 单价低于 opus
            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 1500, output: 500));
            // haiku 今日再追加 1000 tokens -> 合计 6000
            UsageLedger.Record(MakeUsage("claude-haiku-4-5", inputUncached: 800, output: 200));

            var summary = UsageLedger.GetWindowSummary(UsageWindow.Days7);
            Assert.AreEqual(3, summary.Models.Count);

            // 1. haiku (6000 tokens)
            Assert.AreEqual("claude-haiku-4-5", summary.Models[0].Model);
            Assert.AreEqual(2L, summary.Models[0].CallCount);
            Assert.AreEqual(6000L, summary.Models[0].TotalTokens);

            // 2. opus (2000 tokens, higher cost than sonnet)
            Assert.AreEqual("claude-opus-4-6", summary.Models[1].Model);
            Assert.AreEqual(2000L, summary.Models[1].TotalTokens);

            // 3. sonnet (2000 tokens, lower cost than opus)
            Assert.AreEqual("claude-sonnet-4-6", summary.Models[2].Model);
            Assert.AreEqual(2000L, summary.Models[2].TotalTokens);
            Assert.Greater(summary.Models[1].CostUsd, summary.Models[2].CostUsd);
        }

        [Test]
        public void LongTokenAccumulation_ExceedsIntMaxValue_WithoutOverflow()
        {
            // 单次调用 total = 1,500,000,000；连续 3 次 = 4,500,000,000 (> int.MaxValue = 2,147,483,647)
            for (var i = 0; i < 3; i++)
            {
                UsageLedger.Record(MakeUsage(
                    "claude-sonnet-4-6",
                    inputUncached: 600_000_000,
                    cacheRead: 500_000_000,
                    cacheWrite: 0,
                    output: 400_000_000));
            }

            UsageLedger.ReloadFromDisk();

            var today = UsageLedger.GetWindowSummary(UsageWindow.Today);
            Assert.AreEqual(3L, today.CallCount);
            Assert.AreEqual(3_300_000_000L, today.InputTokens);
            Assert.AreEqual(1_500_000_000L, today.CacheReadTokens);
            Assert.AreEqual(1_200_000_000L, today.OutputTokens);
            Assert.AreEqual(4_500_000_000L, today.TotalTokens);

            var session = UsageLedger.GetWindowSummary(UsageWindow.Session);
            Assert.AreEqual(4_500_000_000L, session.TotalTokens);
            Assert.Greater(UsageLedger.Session.Calls, 0);
            Assert.Greater(UsageLedger.Session.Output, 0);
        }

        [Test]
        public void ResetSession_ClearsOnlySessionCounters_PreservesHistoricalBuckets()
        {
            var baseToday = _now;

            _now = baseToday.AddDays(-2);
            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 1000, output: 200));

            _now = baseToday;
            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 2000, output: 400));

            UsageLedger.ResetSession();

            Assert.AreEqual(0, UsageLedger.Session.Calls);
            Assert.IsNull(UsageLedger.Last);
            Assert.AreEqual(0.0, UsageLedger.SessionCostUsd, 1e-9);
            Assert.AreEqual(0L, UsageLedger.GetWindowSummary(UsageWindow.Session).CallCount);

            // 历史桶必须完好保留，且跨 Reload 依然存在
            UsageLedger.ReloadFromDisk();
            Assert.AreEqual(0L, UsageLedger.GetWindowSummary(UsageWindow.Session).CallCount);
            Assert.AreEqual(1L, UsageLedger.GetWindowSummary(UsageWindow.Today).CallCount);
            Assert.AreEqual(2400L, UsageLedger.GetWindowSummary(UsageWindow.Today).TotalTokens);
            Assert.AreEqual(2L, UsageLedger.GetWindowSummary(UsageWindow.Days7).CallCount);
            Assert.AreEqual(3600L, UsageLedger.GetWindowSummary(UsageWindow.Days7).TotalTokens);
        }

        [Test]
        public void ClearHistory_ClearsSessionAndAllDailyBuckets_AndPersists()
        {
            var baseToday = _now;

            _now = baseToday.AddDays(-5);
            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 500, output: 100));
            _now = baseToday;
            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 800, output: 200));

            UsageLedger.ClearHistory();

            Assert.AreEqual(0L, UsageLedger.GetWindowSummary(UsageWindow.Session).CallCount);
            Assert.AreEqual(0L, UsageLedger.GetWindowSummary(UsageWindow.Today).CallCount);
            Assert.AreEqual(0L, UsageLedger.GetWindowSummary(UsageWindow.Days90).CallCount);

            UsageLedger.ReloadFromDisk();
            Assert.AreEqual(0L, UsageLedger.GetWindowSummary(UsageWindow.Session).CallCount);
            Assert.AreEqual(0L, UsageLedger.GetWindowSummary(UsageWindow.Days90).CallCount);
        }

        [Test]
        public void CorruptedJsonFile_RecoversGracefullyWithoutThrowing()
        {
            const string garbage = "{ this is not valid json !!!";
            File.WriteAllText(_historyPath, garbage);

            Assert.DoesNotThrow(() => UsageLedger.ReloadFromDisk());
            Assert.AreEqual(0, UsageLedger.Session.Calls);
            Assert.AreEqual(0L, UsageLedger.GetWindowSummary(UsageWindow.Days90).CallCount);

            var backups = CorruptBackups();
            Assert.AreEqual(1, backups.Length, "Corrupted file should be backed up to a unique timestamped path");
            Assert.AreEqual(garbage, File.ReadAllText(backups[0]));
            Assert.IsFalse(UsageLedger.PersistenceDegraded, "A successful backup allows a clean restart");
            StringAssert.Contains("corrupt", UsageLedger.PersistenceWarning);

            // 恢复后可正常继续记录并持久化
            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 300, output: 100));
            UsageLedger.ReloadFromDisk();
            Assert.AreEqual(1L, UsageLedger.GetWindowSummary(UsageWindow.Today).CallCount);
            Assert.AreEqual(400L, UsageLedger.GetWindowSummary(UsageWindow.Today).TotalTokens);
            Assert.AreEqual(1, CorruptBackups().Length, "Recovered file must not be backed up again on later writes");
        }

        [Test]
        public void CorruptedJsonFile_RepeatedCorruption_NeverOverwritesExistingBackups()
        {
            File.WriteAllText(_historyPath, "first-corruption");
            UsageLedger.ReloadFromDisk();
            File.WriteAllText(_historyPath, "[\"second-corruption\"]");
            UsageLedger.ReloadFromDisk();

            var contents = CorruptBackups().Select(File.ReadAllText).OrderBy(s => s, StringComparer.Ordinal).ToArray();
            CollectionAssert.AreEqual(new[] { "[\"second-corruption\"]", "first-corruption" }, contents);
        }

        [Test]
        public void HigherSchemaVersionFile_IsReadOnly_StatsStayInMemory()
        {
            const string newer = "{\"version\": 99, \"futureField\": {\"x\": 1}, \"days\": []}";
            File.WriteAllText(_historyPath, newer);

            UsageLedger.ReloadFromDisk();
            Assert.IsTrue(UsageLedger.PersistenceDegraded);
            StringAssert.Contains("newer", UsageLedger.PersistenceWarning);

            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 1000, output: 100));
            UsageLedger.BindSession("s-1");
            UsageLedger.ResetSession();
            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 500, output: 50));

            Assert.AreEqual(newer, File.ReadAllText(_historyPath), "A newer-schema file must never be overwritten");
            Assert.AreEqual(0, CorruptBackups().Length, "A newer-schema file is not corrupt and must not be backed up");
            Assert.AreEqual(1, UsageLedger.Session.Calls);
            Assert.AreEqual(2L, UsageLedger.GetWindowSummary(UsageWindow.Today).CallCount);
        }

        [Test]
        public void LockTimeout_DegradesToMemory_ThenFlushesPendingOnceLockIsFree()
        {
            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 100, output: 10));
            var before = File.ReadAllText(_historyPath);

            DurableJsonFile.LockTimeoutMs = 50;
            using (new FileStream(_historyPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 200, output: 20));

                Assert.IsTrue(UsageLedger.PersistenceDegraded);
                Assert.IsFalse(string.IsNullOrEmpty(UsageLedger.PersistenceWarning));
                Assert.AreEqual(before, File.ReadAllText(_historyPath), "Locked file must not be touched");
                Assert.AreEqual(2, UsageLedger.Session.Calls);
                Assert.AreEqual(2L, UsageLedger.GetWindowSummary(UsageWindow.Today).CallCount);
            }

            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 300, output: 30));
            Assert.IsFalse(UsageLedger.PersistenceDegraded);
            Assert.IsNull(UsageLedger.PersistenceWarning);

            UsageLedger.ReloadFromDisk();
            Assert.AreEqual(3L, UsageLedger.GetWindowSummary(UsageWindow.Today).CallCount);
            Assert.AreEqual(660L, UsageLedger.GetWindowSummary(UsageWindow.Today).TotalTokens);
            Assert.AreEqual(3, UsageLedger.Session.Calls);
        }

        [Test]
        public void EveryWrite_MergesConcurrentEditorWrites_WithoutLossOrDoubleCount()
        {
            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 1000, output: 100));

            // 另一个 Unity Editor 进程在本进程不知情时写入同一文件
            var today = UsageHistoryStore.FormatLocalDate(_now);
            UsageHistoryStore.Mutate(disk =>
                UsageHistoryStore.AccumulateDailyBucket(disk, today, "gpt-5.4", MakeUsage("gpt-5.4", inputUncached: 2000, output: 200), 0.01));

            // 旧实现中 ResetSession / BindSession 会整体覆盖文件，丢失另一进程的调用
            UsageLedger.ResetSession();
            UsageLedger.BindSession("session-after-merge", resetIfChanged: true);
            Assert.AreEqual(2L, UsageLedger.GetWindowSummary(UsageWindow.Today).CallCount);

            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 500, output: 50));
            Assert.AreEqual(3L, UsageLedger.GetWindowSummary(UsageWindow.Today).CallCount);

            var raw = UsageHistoryStore.Load();
            var day = raw.Days.Single(d => d.Date == today);
            Assert.AreEqual(3L, day.Totals.CallCount);
            Assert.AreEqual(3850L, day.Totals.TotalTokens);
            Assert.AreEqual(2, day.Models.Count);

            // Save 使用合并快照：陈旧快照不会抹掉更新的磁盘计数
            var stale = UsageHistoryStore.CreateEmpty();
            Assert.IsTrue(UsageHistoryStore.Save(stale));
            Assert.AreEqual(3L, UsageHistoryStore.Load().Days.Single(d => d.Date == today).Totals.CallCount);
        }

        [Test]
        public void SessionsAreIsolatedPerWorkspace_WhileDailyBucketsAggregateMachineWide()
        {
            var workspace = "e:/projects/alpha";
            UsageLedger.ConfigureForTesting(() => _historyPath, () => _now, () => workspace);

            UsageLedger.BindSession("alpha-session");
            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 1000, output: 100));
            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 1000, output: 100));

            // 切到共享同一 UsageHistory.json 的 Project B
            workspace = "e:/projects/beta";
            UsageLedger.ReloadFromDisk();
            Assert.IsNull(UsageLedger.CurrentSessionId);
            Assert.AreEqual(0L, UsageLedger.GetWindowSummary(UsageWindow.Session).CallCount);
            Assert.AreEqual(2L, UsageLedger.GetWindowSummary(UsageWindow.Today).CallCount);

            UsageLedger.BindSession("beta-session", resetIfChanged: true);
            UsageLedger.Record(MakeUsage("gpt-5.4", inputUncached: 500, output: 50));
            UsageLedger.ResetSession();

            // 回到 Project A：B 的 Reset/Bind 不得清零或污染 A 的会话
            workspace = "e:/projects/alpha";
            UsageLedger.ReloadFromDisk();
            Assert.AreEqual("alpha-session", UsageLedger.CurrentSessionId);
            Assert.AreEqual(2L, UsageLedger.GetWindowSummary(UsageWindow.Session).CallCount);
            Assert.AreEqual(2200L, UsageLedger.GetWindowSummary(UsageWindow.Session).TotalTokens);
            Assert.AreEqual(3L, UsageLedger.GetWindowSummary(UsageWindow.Today).CallCount);

            workspace = "e:/projects/beta";
            UsageLedger.ReloadFromDisk();
            Assert.AreEqual("beta-session", UsageLedger.CurrentSessionId);
            Assert.AreEqual(0L, UsageLedger.GetWindowSummary(UsageWindow.Session).CallCount);
        }

        [Test]
        public void LegacyV1File_MigratesCurrentSessionAndCacheKnownDenominator()
        {
            var today = UsageHistoryStore.FormatLocalDate(_now);
            var v1 = "{\"version\":1,\"currentSession\":{\"sessionId\":\"legacy-session\",\"model\":\"claude-sonnet-4-6\"," +
                     "\"totals\":{\"callCount\":2,\"inputTokens\":4000,\"outputTokens\":100,\"cacheReadTokens\":3000,\"totalTokens\":4100,\"cacheMetricsKnown\":true},\"models\":[]}," +
                     "\"days\":[{\"date\":\"" + today + "\",\"totals\":{\"callCount\":2,\"inputTokens\":4000,\"outputTokens\":100,\"cacheReadTokens\":3000,\"totalTokens\":4100,\"cacheMetricsKnown\":true},\"models\":[]}]}";
            File.WriteAllText(_historyPath, v1);

            UsageLedger.ReloadFromDisk();
            Assert.AreEqual("legacy-session", UsageLedger.CurrentSessionId);
            Assert.AreEqual(2, UsageLedger.Session.Calls);

            var todaySummary = UsageLedger.GetWindowSummary(UsageWindow.Today);
            Assert.IsTrue(todaySummary.CacheMetricsKnown);
            Assert.AreEqual(4000L, todaySummary.CacheKnownInputTokens);
            Assert.AreEqual(0.75, todaySummary.CacheHitRate, 1e-9);

            // 第一次写入后升级为 v2：遗留 currentSession 移入当前工作区
            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 100, output: 10));
            var json = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(_historyPath));
            Assert.AreEqual(UsageHistoryStore.CurrentVersion, (int)json["version"]);
            Assert.IsNull(json["currentSession"]);
            Assert.AreEqual("legacy-session", (string)json["sessionsByWorkspace"][UsageLedger.WorkspaceKey]["sessionId"]);
        }

        [Test]
        public void CacheHitRate_UsesOnlyCacheKnownCallsAsDenominator()
        {
            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 1000, cacheRead: 3000, output: 10, cacheKnown: true));
            UsageLedger.Record(MakeUsage("my-local-llama", inputUncached: 10_000, output: 10, cacheKnown: false));

            foreach (var window in new[] { UsageWindow.Session, UsageWindow.Today, UsageWindow.Days90 })
            {
                var summary = UsageLedger.GetWindowSummary(window);
                Assert.IsTrue(summary.CacheMetricsKnown, window.ToString());
                Assert.AreEqual(4000L, summary.CacheKnownInputTokens, window.ToString());
                Assert.AreEqual(14_000L, summary.InputTokens, window.ToString());
                Assert.AreEqual(0.75, summary.CacheHitRate, 1e-9, window.ToString());
            }

            StringAssert.Contains("75.0%", UsageLedger.FormatWindowSummary(UsageWindow.Days90));

            var llama = UsageLedger.GetWindowSummary(UsageWindow.Today).Models.Single(m => m.Model == "my-local-llama");
            Assert.IsFalse(llama.CacheMetricsKnown);
            Assert.AreEqual(0.0, llama.CacheHitRate);

            UsageLedger.ReloadFromDisk();
            Assert.AreEqual(0.75, UsageLedger.GetWindowSummary(UsageWindow.Days90).CacheHitRate, 1e-9);
            Assert.IsTrue(UsageLedger.Session.CacheMetricsKnown);
        }

        [Test]
        public void EstimatedUsage_IsTrackedPerWindowSessionAndModel_AndSurvivesReload()
        {
            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 1000, output: 100));
            Assert.IsFalse(UsageLedger.SessionHasEstimatedCalls);
            Assert.IsFalse(UsageLedger.GetWindowSummary(UsageWindow.Today).HasEstimatedCalls);

            var estimated = MakeUsage("claude-sonnet-4-6", inputUncached: 800, output: 80, cacheKnown: false);
            estimated.IsEstimated = true;
            UsageLedger.Record(estimated);

            UsageLedger.ReloadFromDisk();
            Assert.IsTrue(UsageLedger.SessionHasEstimatedCalls);
            Assert.AreEqual(1L, UsageLedger.SessionEstimatedCallCount);
            Assert.IsTrue(UsageLedger.Session.IsEstimated);
            Assert.IsTrue(UsageLedger.Last.IsEstimated);

            var today = UsageLedger.GetWindowSummary(UsageWindow.Today);
            Assert.AreEqual(1L, today.EstimatedCallCount);
            Assert.IsTrue(today.HasEstimatedCalls);
            Assert.AreEqual(1L, today.Models.Single().EstimatedCallCount);
            Assert.AreEqual(1L, UsageLedger.GetWindowSummary(UsageWindow.Session).EstimatedCallCount);

            UsageLedger.ResetSession();
            Assert.IsFalse(UsageLedger.SessionHasEstimatedCalls);
            Assert.IsTrue(UsageLedger.GetWindowSummary(UsageWindow.Days7).HasEstimatedCalls);
        }

        [Test]
        public void VisionSources_SkipGatewayDiscovery_OtherSourcesObserve()
        {
            Assert.IsFalse(UsageLedger.ShouldObserveGateway("vision"));
            Assert.IsFalse(UsageLedger.ShouldObserveGateway("vision-openai"));
            Assert.IsFalse(UsageLedger.ShouldObserveGateway("Vision-Anthropic"));
            Assert.IsTrue(UsageLedger.ShouldObserveGateway("openai-stream"));
            Assert.IsTrue(UsageLedger.ShouldObserveGateway("anthropic"));
            Assert.IsTrue(UsageLedger.ShouldObserveGateway(null));
        }

        private string[] CorruptBackups() =>
            Directory.GetFiles(_tempDir, "UsageHistory.corrupt.*.json");

        [Test]
        public void BindSession_PreservesOnSameId_AndResetsOnlyWhenRequestedOnChange()
        {
            UsageLedger.BindSession("session-alpha");
            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 1000, output: 200));
            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 500, output: 100));

            // 模拟 Domain Reload / Editor 重启后再次绑定同一会话 ID：不得清零
            UsageLedger.ReloadFromDisk();
            UsageLedger.BindSession("session-alpha", resetIfChanged: true);
            Assert.AreEqual("session-alpha", UsageLedger.CurrentSessionId);
            Assert.AreEqual(2L, UsageLedger.GetWindowSummary(UsageWindow.Session).CallCount);
            Assert.AreEqual(1800L, UsageLedger.GetWindowSummary(UsageWindow.Session).TotalTokens);

            // 切换到新会话但 resetIfChanged=false（默认）：更新 ID 且保留计数
            UsageLedger.BindSession("session-beta");
            Assert.AreEqual("session-beta", UsageLedger.CurrentSessionId);
            Assert.AreEqual(2L, UsageLedger.GetWindowSummary(UsageWindow.Session).CallCount);

            // 切换到新会话且 resetIfChanged=true：重置会话计数，但保留每日历史
            UsageLedger.BindSession("session-gamma", resetIfChanged: true);
            Assert.AreEqual("session-gamma", UsageLedger.CurrentSessionId);
            Assert.AreEqual(0L, UsageLedger.GetWindowSummary(UsageWindow.Session).CallCount);
            Assert.AreEqual(2L, UsageLedger.GetWindowSummary(UsageWindow.Today).CallCount);
        }

        [Test]
        public void FormatWindowSummary_FormatsEmptyAndNonEmptyWindows()
        {
            var emptyText = UsageLedger.FormatWindowSummary(UsageWindow.Today);
            Assert.IsNotEmpty(emptyText);

            UsageLedger.Record(MakeUsage("claude-sonnet-4-6", inputUncached: 1000, cacheRead: 3000, output: 500));
            var nonEmptyText = UsageLedger.FormatWindowSummary(UsageWindow.Today);
            Assert.AreNotEqual(emptyText, nonEmptyText);
            StringAssert.Contains("4.0K", nonEmptyText);
            StringAssert.Contains("75.0%", nonEmptyText);
        }
    }
}
