using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using AgentCore.Editor.Config;
using AgentCore.Editor.Utils;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using DurableJsonFile = AgentCore.Editor.LLM.DurableJsonFile;
using DurableReadStatus = AgentCore.Editor.LLM.DurableReadStatus;
using UsageHistoryStore = AgentCore.Editor.LLM.UsageHistoryStore;

namespace AgentCore.Editor.Core
{
    /// <summary>单日外部工具调用聚合桶（持久化到 <c>McpActivityHistory.json</c>）。</summary>
    [Serializable]
    internal sealed class McpActivityDayBucket
    {
        [JsonProperty("date")] public string Date;
        [JsonProperty("calls")] public int Calls;
        [JsonProperty("succeeded")] public int Succeeded;
        [JsonProperty("failed")] public int Failed;
        [JsonProperty("durationMs")] public double DurationMs;

        [JsonProperty("tools")]
        public Dictionary<string, int> Tools = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public McpActivityDayBucket Clone() => new McpActivityDayBucket
        {
            Date = Date,
            Calls = Calls,
            Succeeded = Succeeded,
            Failed = Failed,
            DurationMs = DurationMs,
            Tools = new Dictionary<string, int>(Tools ?? new Dictionary<string, int>(), StringComparer.OrdinalIgnoreCase),
        };
    }

    /// <summary>单个工程/工作区的 MCP 活动历史：每日桶 + 已摄取审计日志的水位线（保证幂等回填）。</summary>
    [Serializable]
    internal sealed class McpActivityWorkspaceHistory
    {
        /// <summary>已摄取的审计条目中最晚完成时间（UTC ticks）。</summary>
        [JsonProperty("watermarkUtcTicks")] public long WatermarkUtcTicks;

        /// <summary>完成时间恰为水位线的已摄取条目数（同一 tick 多条时避免漏计或重计）。</summary>
        [JsonProperty("watermarkCount")] public int WatermarkCount;

        [JsonProperty("days")] public List<McpActivityDayBucket> Days = new List<McpActivityDayBucket>();

        public McpActivityWorkspaceHistory Clone() => new McpActivityWorkspaceHistory
        {
            WatermarkUtcTicks = WatermarkUtcTicks,
            WatermarkCount = WatermarkCount,
            Days = (Days ?? new List<McpActivityDayBucket>()).Where(d => d != null).Select(d => d.Clone()).ToList(),
        };
    }

    /// <summary><c>{PreferencesFolder}/AgentCore/McpActivityHistory.json</c> 根结构（schema v1）。</summary>
    [Serializable]
    internal sealed class McpActivityHistoryData
    {
        public const int CurrentVersion = 1;

        [JsonProperty("version")] public int Version = CurrentVersion;
        [JsonProperty("updatedAtUtc")] public string UpdatedAtUtc;

        [JsonProperty("workspaces")]
        public Dictionary<string, McpActivityWorkspaceHistory> Workspaces =
            new Dictionary<string, McpActivityWorkspaceHistory>(StringComparer.Ordinal);

        public McpActivityHistoryData Clone()
        {
            var copy = new McpActivityHistoryData { Version = Version, UpdatedAtUtc = UpdatedAtUtc };
            if (Workspaces != null)
            {
                foreach (var kv in Workspaces)
                {
                    if (kv.Key != null && kv.Value != null)
                        copy.Workspaces[kv.Key] = kv.Value.Clone();
                }
            }
            return copy;
        }

        public McpActivityWorkspaceHistory GetOrCreate(string workspaceKey)
        {
            Workspaces ??= new Dictionary<string, McpActivityWorkspaceHistory>(StringComparer.Ordinal);
            if (!Workspaces.TryGetValue(workspaceKey, out var ws) || ws == null)
            {
                ws = new McpActivityWorkspaceHistory();
                Workspaces[workspaceKey] = ws;
            }
            ws.Days ??= new List<McpActivityDayBucket>();
            return ws;
        }
    }

    /// <summary>外部工具活动（MCP）统计时间窗口。</summary>
    public enum ActivityWindow
    {
        Today = 1,
        Days7 = 7,
        Days30 = 30,
        Days90 = 90,
    }

    /// <summary>指定时间窗口内的外部工具调用聚合统计。</summary>
    public sealed class ActivityWindowStats
    {
        public ActivityWindow Window { get; set; }
        public int TotalCalls { get; set; }
        public int SucceededCalls { get; set; }
        public int FailedCalls { get; set; }
        public double SuccessRate { get; set; }
        public long TotalDurationMs { get; set; }
        public double AverageDurationMs { get; set; }
        public string TopToolName { get; set; } = string.Empty;
        public int TopToolCalls { get; set; }
    }

    /// <summary>
    /// 外部调用来源（MCP 客户端等）的工具调用记录：Chat 窗口的活动条与“外部活动”窗口据此显示外部 agent 正在做什么、做过什么。
    /// 线程安全；<see cref="Changed"/> 可能在任意线程触发，UI 订阅方需自行切回主线程。
    /// 内存中保留最近 <see cref="Capacity"/> 条，并会在首次访问时自动从 <c>Library/AgentCore/Mcp/audit.1.jsonl</c>
    /// 与 <c>audit.jsonl</c> 水合历史记录（跨 Domain Reload 与 Editor 重启保留）。
    /// <para>
    /// 90 天窗口统计来自 <c>{PreferencesFolder}/AgentCore/McpActivityHistory.json</c> 中按工作区 + 自然日的聚合桶：
    /// 水合与 <see cref="ReloadFromAuditLog"/> 时按水位线把审计日志中尚未摄取的条目幂等累加进去
    /// （跨进程锁 + 读-合并-写 + 原子写入），因此统计不受 <c>Library/</c> 删除或 2×5MB 审计日志轮转影响。
    /// </para>
    /// </summary>
    public static class ExternalToolActivity
    {
        public const int Capacity = 200;
        private const int RetentionDays = 90;
        private const double DeduplicationToleranceSeconds = 2.0;

        public sealed class Record
        {
            public string Id;
            public string Source;
            public string Tool;
            public string Action;
            public string ArgumentsSummary;
            public DateTime StartedAt;
            public DateTime? FinishedAt;

            /// <summary>running / ok / partial / error / cancelled</summary>
            public string Status = "running";
            public string ResultPreview;

            public bool IsRunning => FinishedAt == null;

            public double ElapsedSeconds => ((FinishedAt ?? GetLocalNow()) - StartedAt).TotalSeconds;
        }

        private sealed class ActivityEntry
        {
            public string RecordId;
            public string Source;
            public string Tool;
            public string Action;
            public string ArgumentsSummary;
            public string Status;
            public string ResultPreview;
            public DateTime StartedAt;
            public DateTime FinishedAt;
            public double ElapsedMs;
            public bool FromAuditLog;

            public Record ToRecord() => new Record
            {
                Id = RecordId,
                Source = Source,
                Tool = Tool,
                Action = Action,
                ArgumentsSummary = ArgumentsSummary,
                StartedAt = StartedAt,
                FinishedAt = FinishedAt,
                Status = Status,
                ResultPreview = ResultPreview,
            };
        }

        private static readonly string DefaultMcpDirectory =
            Path.Combine(Path.GetFullPath(Directory.GetCurrentDirectory()), "Library", "AgentCore", "Mcp");

        private static readonly object Gate = new object();
        private static readonly LinkedList<Record> Records = new LinkedList<Record>();
        private static readonly List<ActivityEntry> AuditHistory = new List<ActivityEntry>();
        private static readonly List<ActivityEntry> LiveCompleted = new List<ActivityEntry>();
        private static readonly HashSet<string> LiveCompletedIds = new HashSet<string>(StringComparer.Ordinal);

        public const string HistoryFileName = "McpActivityHistory.json";

        private static readonly JsonSerializerSettings HistoryJsonSettings = new JsonSerializerSettings
        {
            DateParseHandling = DateParseHandling.None,
            Formatting = Formatting.Indented,
        };

        private static bool _hydrated;
        private static bool _statsSuppressed;
        private static bool _isTesting;
        private static Func<string[]> _auditFilesProvider;
        private static Func<DateTime> _localNowProvider;
        private static Func<string> _historyPathProvider;
        private static Func<string> _workspaceKeyProvider;

        // 已知的全部工作区历史（最近一次成功读写磁盘的结果，降级时叠加内存摄取）。
        private static McpActivityHistoryData _historyView = new McpActivityHistoryData();
        // 测试且未注入历史路径时的纯内存后端（跨 Clear/Reload 保留，ConfigureForTesting 时重置）。
        private static McpActivityHistoryData _memoryHistory;
        private static bool _historyDegraded;
        private static string _historyWarning;

        /// <summary>有调用开始、结束、清空或重载（任意线程）。</summary>
        public static event Action Changed;

        /// <summary>90 天活动聚合的持久化文件路径；测试未注入路径时为 null（仅内存）。</summary>
        public static string HistoryFilePath => GetHistoryPath();

        /// <summary>活动历史持久化是否降级（锁超时 / 文件版本更高 / 无法读取或备份），此时统计只在内存中累计，磁盘文件不被覆盖。</summary>
        public static bool PersistenceDegraded
        {
            get { lock (Gate) return _historyDegraded; }
        }

        /// <summary>活动历史降级原因或损坏文件恢复提示；无则为 null。</summary>
        public static string PersistenceWarning
        {
            get { lock (Gate) return _historyWarning; }
        }

        public static Record Begin(string source, string tool, string action, string argumentsSummary)
        {
            var now = GetLocalNow();
            var record = new Record
            {
                Id = Guid.NewGuid().ToString("N"),
                Source = string.IsNullOrEmpty(source) ? "external client" : source,
                Tool = tool,
                Action = action,
                ArgumentsSummary = argumentsSummary,
                StartedAt = now,
            };
            lock (Gate)
            {
                EnsureHydratedLocked();
                Records.AddFirst(record);
                while (Records.Count > Capacity)
                    Records.RemoveLast();
            }
            Raise();
            return record;
        }

        public static void End(Record record, string status, string resultPreview)
        {
            if (record == null)
                return;

            var now = GetLocalNow();
            lock (Gate)
            {
                record.Status = string.IsNullOrEmpty(status) ? "ok" : status;
                record.ResultPreview = resultPreview;
                record.FinishedAt = now;

                var id = record.Id ?? Guid.NewGuid().ToString("N");
                if (LiveCompletedIds.Add(id))
                {
                    var elapsedMs = Math.Max(0.0, (now - record.StartedAt).TotalMilliseconds);
                    LiveCompleted.Add(new ActivityEntry
                    {
                        RecordId = id,
                        Source = string.IsNullOrEmpty(record.Source) ? "external client" : record.Source,
                        Tool = record.Tool,
                        Action = record.Action,
                        ArgumentsSummary = record.ArgumentsSummary,
                        Status = record.Status,
                        ResultPreview = record.ResultPreview,
                        StartedAt = record.StartedAt,
                        FinishedAt = now,
                        ElapsedMs = elapsedMs,
                        FromAuditLog = false,
                    });
                    PruneLiveCompletedLocked(now.Date);
                }
            }
            Raise();
        }

        /// <summary>最近的记录（新的在前）。</summary>
        public static IReadOnlyList<Record> Snapshot()
        {
            lock (Gate)
            {
                EnsureHydratedLocked();
                return Records.ToList();
            }
        }

        public static IReadOnlyList<Record> Running()
        {
            lock (Gate)
            {
                EnsureHydratedLocked();
                return Records.Where(r => r.IsRunning).ToList();
            }
        }

        /// <summary>
        /// 清空内存中的活动列表与缓存统计，但<strong>不删除</strong>磁盘上的 <c>audit.jsonl</c> 与 <c>McpActivityHistory.json</c>。
        /// 在当前 AppDomain 内保持清空状态（不会再次自动水合），除非显式调用 <see cref="ReloadFromAuditLog"/>。
        /// </summary>
        public static void Clear()
        {
            lock (Gate)
            {
                _hydrated = true;
                _statsSuppressed = true;
                Records.Clear();
                AuditHistory.Clear();
                LiveCompleted.Clear();
                LiveCompletedIds.Clear();
            }
            Raise();
        }

        /// <summary>
        /// 强制从审计日志文件（<c>audit.1.jsonl</c> + <c>audit.jsonl</c>）重新加载最近记录，
        /// 把新条目幂等摄取进持久化 90 天历史，并重新读取历史统计。
        /// </summary>
        public static void ReloadFromAuditLog()
        {
            lock (Gate)
            {
                var parsedAll = LoadFromAuditFilesLocked(preserveRunningRecords: true);
                SyncHistoryLocked(parsedAll);
                _statsSuppressed = false;
                _hydrated = true;
            }
            Raise();
        }

        /// <summary>
        /// 按日历窗口汇总外部工具调用统计（<c>Today</c> = 今日，<c>Days7</c> = 近 7 日，
        /// <c>Days30</c> = 近 30 日，<c>Days90</c> = 近 90 日）：持久化的每日聚合桶（当前工作区）
        /// 加上尚未出现在审计日志中的内存新完成记录（与审计条目一对一去重）。
        /// </summary>
        public static ActivityWindowStats GetWindowStats(ActivityWindow window)
        {
            var stats = new ActivityWindowStats
            {
                Window = window,
                TopToolName = string.Empty,
            };

            List<ActivityEntry> liveOnly;
            List<McpActivityDayBucket> days;
            DateTime today;
            lock (Gate)
            {
                EnsureHydratedLocked();
                today = GetLocalNow().Date;
                liveOnly = GetUnmatchedLiveEntriesLocked(AuditHistory);
                days = _statsSuppressed
                    ? new List<McpActivityDayBucket>()
                    : GetWorkspaceDaysLocked().Select(d => d.Clone()).ToList();
            }

            var windowDays = Math.Max(1, (int)window);
            var startDate = today.AddDays(-(windowDays - 1));

            double totalDurationMs = 0.0;
            var toolCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var toolDisplayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            void CountTool(string tool, int count)
            {
                if (string.IsNullOrWhiteSpace(tool) || count <= 0) return;
                var key = tool.Trim();
                if (!toolDisplayNames.ContainsKey(key))
                    toolDisplayNames[key] = key;
                toolCounts[key] = toolCounts.TryGetValue(key, out var existing) ? existing + count : count;
            }

            for (var i = 0; i < days.Count; i++)
            {
                var day = days[i];
                if (!TryParseDate(day.Date, out var dayDate) || dayDate < startDate || dayDate > today)
                    continue;

                stats.TotalCalls += Math.Max(0, day.Calls);
                stats.SucceededCalls += Math.Max(0, day.Succeeded);
                stats.FailedCalls += Math.Max(0, day.Failed);
                totalDurationMs += Math.Max(0.0, day.DurationMs);
                if (day.Tools != null)
                {
                    foreach (var kv in day.Tools)
                        CountTool(kv.Key, kv.Value);
                }
            }

            for (var i = 0; i < liveOnly.Count; i++)
            {
                var entry = liveOnly[i];
                var entryDate = entry.FinishedAt.Date;
                if (entryDate < startDate || entryDate > today)
                    continue;

                stats.TotalCalls++;
                if (IsSuccessStatus(entry.Status))
                    stats.SucceededCalls++;
                else
                    stats.FailedCalls++;

                totalDurationMs += Math.Max(0.0, entry.ElapsedMs);
                CountTool(entry.Tool, 1);
            }

            if (stats.TotalCalls > 0)
            {
                stats.SuccessRate = (double)stats.SucceededCalls / stats.TotalCalls;
                stats.TotalDurationMs = (long)Math.Round(totalDurationMs);
                stats.AverageDurationMs = totalDurationMs / stats.TotalCalls;
            }

            string topKey = null;
            var topCount = 0;
            foreach (var kvp in toolCounts)
            {
                if (kvp.Value > topCount ||
                    (kvp.Value == topCount && topKey != null &&
                     string.Compare(kvp.Key, topKey, StringComparison.OrdinalIgnoreCase) < 0))
                {
                    topKey = kvp.Key;
                    topCount = kvp.Value;
                }
            }

            if (topKey != null)
            {
                stats.TopToolName = toolDisplayNames[topKey];
                stats.TopToolCalls = topCount;
            }

            return stats;
        }

        /// <summary>
        /// 测试隔离钩子：注入临时审计文件列表、可控时钟、可选的历史文件路径与工作区键，重置水合状态。
        /// 未注入 <paramref name="historyPathProvider"/> 时历史只保存在内存中——绝不触碰真实
        /// <c>Library/AgentCore/Mcp/audit.jsonl</c> 或 <c>{PreferencesFolder}/AgentCore/McpActivityHistory.json</c>。
        /// </summary>
        internal static void ConfigureForTesting(
            Func<string[]> auditFilesProvider,
            Func<DateTime> localNowProvider,
            Func<string> historyPathProvider = null,
            Func<string> workspaceKeyProvider = null)
        {
            lock (Gate)
            {
                _isTesting = true;
                _auditFilesProvider = auditFilesProvider;
                _localNowProvider = localNowProvider;
                _historyPathProvider = historyPathProvider;
                _workspaceKeyProvider = workspaceKeyProvider;
                ResetStateLocked();
            }
        }

        /// <summary>测试清理钩子：还原默认审计文件路径、历史路径与系统时钟，清空测试态内存缓存。</summary>
        internal static void ResetTestingOverrides()
        {
            lock (Gate)
            {
                _isTesting = false;
                _auditFilesProvider = null;
                _localNowProvider = null;
                _historyPathProvider = null;
                _workspaceKeyProvider = null;
                ResetStateLocked();
            }
        }

        private static void ResetStateLocked()
        {
            Records.Clear();
            AuditHistory.Clear();
            LiveCompleted.Clear();
            LiveCompletedIds.Clear();
            _historyView = new McpActivityHistoryData();
            _memoryHistory = null;
            _historyDegraded = false;
            _historyWarning = null;
            _statsSuppressed = false;
            _hydrated = false;
        }

        private static string GetHistoryPath()
        {
            if (_isTesting)
            {
                var provider = _historyPathProvider;
                try { return provider?.Invoke(); }
                catch { return null; }
            }

            try
            {
                var dir = PreferencesFolderPathHelper.GetAgentCoreDirectory();
                return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, HistoryFileName);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string GetWorkspaceKey()
        {
            var provider = _workspaceKeyProvider;
            try
            {
                var key = provider != null ? provider() : UsageHistoryStore.NormalizeWorkspaceKey(Directory.GetCurrentDirectory());
                return string.IsNullOrWhiteSpace(key) ? "default" : key.Trim();
            }
            catch (Exception)
            {
                return "default";
            }
        }

        private static DateTime GetLocalNow()
        {
            var provider = _localNowProvider;
            return provider != null ? provider() : DateTime.Now;
        }

        private static string[] GetAuditFiles()
        {
            var provider = _auditFilesProvider;
            if (provider != null)
                return provider() ?? Array.Empty<string>();

            return new[]
            {
                Path.Combine(DefaultMcpDirectory, "audit.1.jsonl"),
                Path.Combine(DefaultMcpDirectory, "audit.jsonl"),
            };
        }

        private static void EnsureHydratedLocked()
        {
            if (_hydrated)
                return;

            var parsedAll = LoadFromAuditFilesLocked(preserveRunningRecords: true);
            SyncHistoryLocked(parsedAll);
            _hydrated = true;
        }

        private static List<ActivityEntry> LoadFromAuditFilesLocked(bool preserveRunningRecords)
        {
            var running = preserveRunningRecords
                ? Records.Where(r => r != null && r.IsRunning).ToList()
                : new List<Record>();

            var parsedAll = ReadAllAuditEntries();
            var cutoffDate = GetLocalNow().Date.AddDays(-(RetentionDays - 1));

            AuditHistory.Clear();
            for (var i = 0; i < parsedAll.Count; i++)
            {
                if (parsedAll[i].FinishedAt.Date >= cutoffDate)
                    AuditHistory.Add(parsedAll[i]);
            }

            // 合并未出现在审计文件中的 live 完成记录，去重后按最新在前重建内存 Snapshot（最多 Capacity 条）
            var unmatchedLive = GetUnmatchedLiveEntriesLocked(parsedAll);

            var completedForSnapshot = new List<ActivityEntry>(parsedAll.Count + unmatchedLive.Count);
            completedForSnapshot.AddRange(parsedAll);
            completedForSnapshot.AddRange(unmatchedLive);

            // parsedAll 原序为从旧到新；为了在时间相同时保持文件靠后的条目排在更前面，带原始序号倒序排序
            var orderedCompleted = completedForSnapshot
                .Select((entry, index) => new { entry, index })
                .OrderByDescending(x => x.entry.FinishedAt)
                .ThenByDescending(x => x.index)
                .Take(Math.Max(0, Capacity - running.Count))
                .Select(x => x.entry.ToRecord())
                .ToList();

            Records.Clear();
            for (var i = 0; i < running.Count && Records.Count < Capacity; i++)
                Records.AddLast(running[i]);
            for (var i = 0; i < orderedCompleted.Count && Records.Count < Capacity; i++)
                Records.AddLast(orderedCompleted[i]);

            return parsedAll;
        }

        // ── 持久化 90 天聚合（McpActivityHistory.json）──

        private static List<McpActivityDayBucket> GetWorkspaceDaysLocked()
        {
            var key = GetWorkspaceKey();
            return _historyView?.Workspaces != null
                   && _historyView.Workspaces.TryGetValue(key, out var ws)
                   && ws?.Days != null
                ? ws.Days
                : new List<McpActivityDayBucket>();
        }

        /// <summary>
        /// 把审计条目中水位线之后的部分摄取进历史：有路径时在跨进程锁内读-合并-写；
        /// 锁超时 / 文件版本更高 / 不可读时降级为只在内存视图中摄取（水位线同样生效，不会重复计数）。
        /// </summary>
        private static void SyncHistoryLocked(List<ActivityEntry> auditEntries)
        {
            var workspaceKey = GetWorkspaceKey();
            var today = GetLocalNow().Date;
            var path = GetHistoryPath();

            if (string.IsNullOrEmpty(path))
            {
                _memoryHistory ??= new McpActivityHistoryData();
                IngestAuditEntries(_memoryHistory, workspaceKey, auditEntries, today);
                PruneHistory(_memoryHistory, today);
                _historyView = _memoryHistory.Clone();
                _historyDegraded = false;
                if (!_isTesting)
                    _historyWarning = "McpActivityHistory.json path could not be resolved; MCP activity statistics are kept in memory only.";
                return;
            }

            var merged = MutateHistoryFileLocked(path, disk =>
            {
                var changed = IngestAuditEntries(disk, workspaceKey, auditEntries, today);
                return PruneHistory(disk, today) || changed;
            });

            if (merged != null)
            {
                _historyView = merged;
                return;
            }

            IngestAuditEntries(_historyView, workspaceKey, auditEntries, today);
            PruneHistory(_historyView, today);
        }

        private static McpActivityHistoryData MutateHistoryFileLocked(string path, Func<McpActivityHistoryData, bool> apply)
        {
            using var fileLock = DurableJsonFile.AcquireLock(path);
            if (fileLock == null)
            {
                SetHistoryDegradedLocked($"Timed out waiting for the McpActivityHistory.json lock; MCP activity statistics are kept in memory for now. Path: {path}");
                return null;
            }

            var forceWrite = false;
            var data = new McpActivityHistoryData();
            var status = DurableJsonFile.TryRead(path, McpActivityHistoryData.CurrentVersion, out var root, out var schemaVersion, out var error);
            switch (status)
            {
                case DurableReadStatus.HigherVersion:
                    SetHistoryDegradedLocked($"McpActivityHistory.json was written by a newer AgentCore (schema v{schemaVersion} > v{McpActivityHistoryData.CurrentVersion}); it is read-only for this version. Path: {path}");
                    return null;

                case DurableReadStatus.IoError:
                    SetHistoryDegradedLocked($"McpActivityHistory.json could not be read ({error}); it will not be overwritten. Path: {path}");
                    return null;

                case DurableReadStatus.Ok:
                    try
                    {
                        data = root.ToObject<McpActivityHistoryData>(JsonSerializer.Create(HistoryJsonSettings));
                        if (data == null)
                        {
                            status = DurableReadStatus.Corrupt;
                            error = "deserialized to null";
                        }
                    }
                    catch (Exception ex)
                    {
                        status = DurableReadStatus.Corrupt;
                        error = ex.Message;
                    }
                    break;
            }

            if (status == DurableReadStatus.Corrupt)
            {
                if (!DurableJsonFile.TryBackupCorrupt(path, out var backupPath))
                {
                    SetHistoryDegradedLocked($"McpActivityHistory.json is corrupt ({error}) and could not be backed up; it will not be overwritten. Path: {path}");
                    return null;
                }

                AgentCoreLog.Warning($"[ExternalToolActivity] McpActivityHistory.json was corrupt ({error}); backed up to '{backupPath}' and rebuilt from the audit log.");
                _historyWarning = $"McpActivityHistory.json was corrupt; it was backed up to '{backupPath}' and rebuilt from the audit log.";
                data = new McpActivityHistoryData();
                forceWrite = true;
            }

            NormalizeHistory(data);
            bool changed;
            try
            {
                changed = apply(data);
            }
            catch (Exception ex)
            {
                AgentCoreLog.Warning($"[ExternalToolActivity] Activity history merge failed: {ex.Message}");
                return null;
            }

            if (changed || forceWrite)
            {
                data.Version = McpActivityHistoryData.CurrentVersion;
                data.UpdatedAtUtc = DateTime.UtcNow.ToString("o");
                if (!DurableJsonFile.WriteAtomic(path, JsonConvert.SerializeObject(data, HistoryJsonSettings), out var writeError))
                {
                    SetHistoryDegradedLocked($"Failed to write McpActivityHistory.json ({writeError}); MCP activity statistics are kept in memory for now. Path: {path}");
                    return null;
                }
            }

            if (_historyDegraded)
            {
                _historyDegraded = false;
                _historyWarning = null;
            }
            return data.Clone();
        }

        private static void SetHistoryDegradedLocked(string reason)
        {
            if (!_historyDegraded || !string.Equals(_historyWarning, reason, StringComparison.Ordinal))
                AgentCoreLog.Warning($"[ExternalToolActivity] {reason}");
            _historyDegraded = true;
            _historyWarning = reason;
        }

        /// <summary>按完成时间（UTC）排序后只累加水位线之后的条目；返回历史是否变化。</summary>
        private static bool IngestAuditEntries(McpActivityHistoryData data, string workspaceKey, List<ActivityEntry> entries, DateTime localToday)
        {
            if (data == null || entries == null || entries.Count == 0)
                return false;

            NormalizeHistory(data);
            var ws = data.GetOrCreate(workspaceKey);
            var cutoff = localToday.Date.AddDays(-(RetentionDays - 1));
            var watermark = ws.WatermarkUtcTicks;
            var skipAtWatermark = ws.WatermarkCount;
            var changed = false;

            var maxTicks = long.MinValue;
            var countAtMax = 0;

            foreach (var entry in entries.OrderBy(e => ToUtcTicks(e.FinishedAt)))
            {
                var ticks = ToUtcTicks(entry.FinishedAt);
                if (ticks > maxTicks)
                {
                    maxTicks = ticks;
                    countAtMax = 1;
                }
                else if (ticks == maxTicks)
                {
                    countAtMax++;
                }

                if (ticks < watermark)
                    continue;
                if (ticks == watermark && skipAtWatermark > 0)
                {
                    skipAtWatermark--;
                    continue;
                }

                if (entry.FinishedAt.Date < cutoff)
                    continue;

                AddToDay(ws, entry);
                changed = true;
            }

            if (maxTicks > watermark)
            {
                ws.WatermarkUtcTicks = maxTicks;
                ws.WatermarkCount = countAtMax;
                changed = true;
            }
            else if (maxTicks == watermark && countAtMax > ws.WatermarkCount)
            {
                ws.WatermarkCount = countAtMax;
                changed = true;
            }

            return changed;
        }

        private static void AddToDay(McpActivityWorkspaceHistory ws, ActivityEntry entry)
        {
            var dateKey = entry.FinishedAt.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var day = ws.Days.FirstOrDefault(d => string.Equals(d.Date, dateKey, StringComparison.Ordinal));
            if (day == null)
            {
                day = new McpActivityDayBucket { Date = dateKey };
                ws.Days.Add(day);
            }

            day.Calls++;
            if (IsSuccessStatus(entry.Status))
                day.Succeeded++;
            else
                day.Failed++;
            day.DurationMs += Math.Max(0.0, entry.ElapsedMs);

            if (!string.IsNullOrWhiteSpace(entry.Tool))
            {
                day.Tools ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var key = entry.Tool.Trim();
                day.Tools[key] = day.Tools.TryGetValue(key, out var count) ? count + 1 : 1;
            }
        }

        /// <summary>裁剪 90 天以外的每日桶，并移除已无数据且水位线早于保留期的工作区；返回是否变化。</summary>
        private static bool PruneHistory(McpActivityHistoryData data, DateTime localToday)
        {
            if (data == null) return false;
            NormalizeHistory(data);
            var cutoff = localToday.Date.AddDays(-(RetentionDays - 1));
            var cutoffTicks = ToUtcTicks(cutoff);
            var changed = false;
            List<string> staleWorkspaces = null;

            foreach (var kv in data.Workspaces)
            {
                var ws = kv.Value;
                var removed = ws.Days.RemoveAll(d => !TryParseDate(d.Date, out var date) || date < cutoff);
                if (removed > 0) changed = true;
                ws.Days.Sort((a, b) => string.CompareOrdinal(a.Date, b.Date));
                if (ws.Days.Count == 0 && ws.WatermarkUtcTicks < cutoffTicks)
                    (staleWorkspaces ??= new List<string>()).Add(kv.Key);
            }

            if (staleWorkspaces != null)
            {
                foreach (var key in staleWorkspaces)
                    data.Workspaces.Remove(key);
                changed = true;
            }

            return changed;
        }

        private static void NormalizeHistory(McpActivityHistoryData data)
        {
            if (data.Version <= 0) data.Version = McpActivityHistoryData.CurrentVersion;
            data.Workspaces ??= new Dictionary<string, McpActivityWorkspaceHistory>(StringComparer.Ordinal);
            List<string> invalid = null;
            foreach (var kv in data.Workspaces)
            {
                if (string.IsNullOrEmpty(kv.Key) || kv.Value == null)
                {
                    (invalid ??= new List<string>()).Add(kv.Key);
                    continue;
                }
                kv.Value.Days ??= new List<McpActivityDayBucket>();
                kv.Value.Days.RemoveAll(d => d == null);
                foreach (var day in kv.Value.Days)
                    day.Tools ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            }
            if (invalid != null)
            {
                foreach (var key in invalid)
                {
                    if (key != null) data.Workspaces.Remove(key);
                }
            }
        }

        private static long ToUtcTicks(DateTime time) =>
            (time.Kind == DateTimeKind.Utc ? time : time.ToUniversalTime()).Ticks;

        private static bool TryParseDate(string text, out DateTime date) =>
            DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

        private static List<ActivityEntry> ReadAllAuditEntries()
        {
            var result = new List<ActivityEntry>();
            string[] files;
            try
            {
                files = GetAuditFiles();
            }
            catch
            {
                return result;
            }

            if (files == null || files.Length == 0)
                return result;

            var seq = 0;
            for (var f = 0; f < files.Length; f++)
            {
                var path = files[f];
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                    continue;

                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (string.IsNullOrWhiteSpace(line))
                            continue;

                        if (TryParseAuditLine(line, seq, out var entry))
                        {
                            result.Add(entry);
                            seq++;
                        }
                    }
                }
                catch
                {
                    // 读取单个审计文件失败时跳过，不影响其余文件或调用流程
                }
            }

            return result;
        }

        private static bool TryParseAuditLine(string line, int sequence, out ActivityEntry entry)
        {
            entry = null;
            JObject obj;
            try
            {
                using var sr = new StringReader(line);
                using var jr = new JsonTextReader(sr) { DateParseHandling = DateParseHandling.None };
                obj = JObject.Load(jr);
            }
            catch
            {
                return false;
            }

            var timeToken = obj["time"];
            if (timeToken == null || timeToken.Type == JTokenType.Null)
                return false;

            if (!TryParseTimestamp(timeToken, out var finishedAt))
                return false;

            var tool = ReadString(obj, "tool");
            if (string.IsNullOrWhiteSpace(tool))
                return false;

            var source = ReadString(obj, "client");
            if (string.IsNullOrEmpty(source))
                source = ReadString(obj, "source");
            if (string.IsNullOrEmpty(source))
                source = "external client";

            var action = ReadString(obj, "action");
            var arguments = ReadString(obj, "arguments");
            var status = ReadString(obj, "status");
            if (string.IsNullOrEmpty(status))
                status = "ok";

            var elapsedMs = ReadDouble(obj, "elapsedMs");
            if (elapsedMs < 0 || double.IsNaN(elapsedMs) || double.IsInfinity(elapsedMs))
                elapsedMs = 0;

            var error = ReadString(obj, "error");
            if (error == null)
                error = ReadString(obj, "resultPreview");

            var startedAt = elapsedMs > 0 ? finishedAt.AddMilliseconds(-elapsedMs) : finishedAt;

            entry = new ActivityEntry
            {
                RecordId = $"audit-{finishedAt.Ticks}-{sequence}",
                Source = source,
                Tool = tool,
                Action = action,
                ArgumentsSummary = arguments,
                Status = status,
                ResultPreview = error,
                StartedAt = startedAt,
                FinishedAt = finishedAt,
                ElapsedMs = elapsedMs,
                FromAuditLog = true,
            };
            return true;
        }

        private static bool TryParseTimestamp(JToken token, out DateTime localTime)
        {
            localTime = default;
            if (token == null || token.Type == JTokenType.Null)
                return false;

            if (token.Type == JTokenType.Date)
            {
                var rawDate = token.Value<DateTime>();
                localTime = rawDate.Kind == DateTimeKind.Utc ? rawDate.ToLocalTime() : rawDate;
                return true;
            }

            var text = token.Type == JTokenType.String ? token.Value<string>() : token.ToString();
            if (string.IsNullOrWhiteSpace(text))
                return false;

            if (DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind | DateTimeStyles.AllowWhiteSpaces,
                out var dto))
            {
                localTime = dto.LocalDateTime;
                return true;
            }

            if (DateTime.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind | DateTimeStyles.AllowWhiteSpaces,
                out var dt))
            {
                localTime = dt.Kind == DateTimeKind.Utc ? dt.ToLocalTime() : dt;
                return true;
            }

            return false;
        }

        private static string ReadString(JObject obj, string key)
        {
            var token = obj[key];
            if (token == null || token.Type == JTokenType.Null)
                return null;
            return token.Type == JTokenType.String ? token.Value<string>() : token.ToString();
        }

        private static double ReadDouble(JObject obj, string key)
        {
            var token = obj[key];
            if (token == null || token.Type == JTokenType.Null)
                return 0.0;
            try
            {
                return token.Value<double>();
            }
            catch
            {
                return double.TryParse(token.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : 0.0;
            }
        }

        /// <summary>
        /// 返回尚未出现在审计日志中的 live 完成条目：对同一调用（同一 source/tool/action/status 且完成时间在容差内）
        /// 执行一对一去重，避免既走 <see cref="Begin"/>/<see cref="End"/> 又写 <c>McpAuditLog</c> 的调用被双计，
        /// 同时保留短时间内多次合法相同调用的真实次数。
        /// </summary>
        private static List<ActivityEntry> GetUnmatchedLiveEntriesLocked(List<ActivityEntry> auditEntries)
        {
            if (LiveCompleted.Count == 0)
                return new List<ActivityEntry>();

            if (auditEntries == null || auditEntries.Count == 0)
                return new List<ActivityEntry>(LiveCompleted);

            var consumedAudit = new bool[auditEntries.Count];
            var unmatched = new List<ActivityEntry>();

            for (var i = 0; i < LiveCompleted.Count; i++)
            {
                var live = LiveCompleted[i];
                var bestIndex = -1;
                var bestDeltaSeconds = double.MaxValue;

                for (var j = 0; j < auditEntries.Count; j++)
                {
                    if (consumedAudit[j])
                        continue;

                    var audit = auditEntries[j];
                    if (!IsSameCallSignature(live, audit))
                        continue;

                    var delta = Math.Abs((live.FinishedAt - audit.FinishedAt).TotalSeconds);
                    if (delta <= DeduplicationToleranceSeconds && delta < bestDeltaSeconds)
                    {
                        bestDeltaSeconds = delta;
                        bestIndex = j;
                    }
                }

                if (bestIndex >= 0)
                    consumedAudit[bestIndex] = true;
                else
                    unmatched.Add(live);
            }

            return unmatched;
        }

        private static bool IsSameCallSignature(ActivityEntry a, ActivityEntry b)
        {
            return string.Equals(a.Source ?? string.Empty, b.Source ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.Tool ?? string.Empty, b.Tool ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.Action ?? string.Empty, b.Action ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.Status ?? string.Empty, b.Status ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSuccessStatus(string status)
        {
            return string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "partial", StringComparison.OrdinalIgnoreCase);
        }

        private static void PruneLiveCompletedLocked(DateTime localToday)
        {
            var cutoff = localToday.Date.AddDays(-(RetentionDays - 1));
            for (var i = LiveCompleted.Count - 1; i >= 0; i--)
            {
                if (LiveCompleted[i].FinishedAt.Date < cutoff)
                {
                    LiveCompletedIds.Remove(LiveCompleted[i].RecordId);
                    LiveCompleted.RemoveAt(i);
                }
            }
        }

        private static void Raise()
        {
            try
            {
                Changed?.Invoke();
            }
            catch (Exception)
            {
                // 订阅方的异常不影响调用
            }
        }
    }
}
