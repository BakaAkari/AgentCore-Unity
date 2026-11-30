using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using AgentCore.Editor.Config;
using AgentCore.Editor.Utils;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AgentCore.Editor.LLM
{
    /// <summary>
    /// 持久化用量聚合值：全部 token 与调用次数使用 <see cref="long"/>，避免 90 天累计溢出 <see cref="int"/>。
    /// </summary>
    [Serializable]
    public sealed class UsageAggregate
    {
        [JsonProperty("callCount")]
        public long CallCount;

        /// <summary>总输入 token（含未缓存 + 缓存读取 + 缓存写入）。</summary>
        [JsonProperty("inputTokens")]
        public long InputTokens;

        /// <summary>总输出 token（已包含 reasoning）。</summary>
        [JsonProperty("outputTokens")]
        public long OutputTokens;

        [JsonProperty("cacheReadTokens")]
        public long CacheReadTokens;

        [JsonProperty("cacheCreationTokens")]
        public long CacheCreationTokens;

        [JsonProperty("reasoningTokens")]
        public long ReasoningTokens;

        /// <summary>总 token（<see cref="InputTokens"/> + <see cref="OutputTokens"/>）。</summary>
        [JsonProperty("totalTokens")]
        public long TotalTokens;

        [JsonProperty("costUsd")]
        public double CostUsd;

        [JsonProperty("costPartial")]
        public bool CostPartial;

        /// <summary>
        /// 仅统计服务端上报了缓存指标的调用的总输入 token（未缓存 + 缓存读 + 缓存写），作为命中率分母。
        /// 未上报缓存字段的调用不进入分母，也不会让整个窗口的命中率变成未知。
        /// </summary>
        [JsonProperty("cacheKnownInputTokens")]
        public long CacheKnownInputTokens;

        /// <summary>服务端上报了缓存指标的调用次数。</summary>
        [JsonProperty("cacheKnownCallCount")]
        public long CacheKnownCallCount;

        /// <summary>用量为本地估算（服务端未返回 usage）的调用次数。</summary>
        [JsonProperty("estimatedCallCount")]
        public long EstimatedCallCount;

        [JsonIgnore]
        private bool? _legacyCacheMetricsKnown;

        /// <summary>
        /// 是否存在缓存指标已知的输入（<see cref="CacheKnownInputTokens"/> &gt; 0）。
        /// 仍以 <c>cacheMetricsKnown</c> 写出，便于旧版本读取；读取 schema v1 时用于迁移。
        /// </summary>
        [JsonProperty("cacheMetricsKnown")]
        public bool CacheMetricsKnown
        {
            get => CacheKnownInputTokens > 0;
            private set => _legacyCacheMetricsKnown = value;
        }

        /// <summary>是否含估算用量的调用。</summary>
        [JsonIgnore]
        public bool HasEstimatedCalls => EstimatedCallCount > 0;

        [JsonIgnore]
        public long UncachedInputTokens => Math.Max(0L, InputTokens - CacheReadTokens - CacheCreationTokens);

        /// <summary>缓存命中率 = 缓存读取 / 缓存指标已知调用的总输入（上限 1.0）；无已知分母时为 0。</summary>
        [JsonIgnore]
        public double CacheHitRate => CacheKnownInputTokens > 0
            ? Math.Min(1.0, (double)CacheReadTokens / CacheKnownInputTokens)
            : 0.0;

        public void Add(LlmUsage usage, double? costUsd)
        {
            if (usage == null) return;

            long uncached = Math.Max(0, usage.InputUncached);
            long cacheRead = Math.Max(0, usage.CacheRead);
            long cacheCreation = Math.Max(0, usage.CacheWrite);
            long input = uncached + cacheRead + cacheCreation;
            long output = Math.Max(0, usage.Output);
            long reasoning = Math.Max(0, usage.Reasoning);
            long calls = Math.Max(0, usage.Calls);

            CallCount += calls;
            InputTokens += input;
            OutputTokens += output;
            CacheReadTokens += cacheRead;
            CacheCreationTokens += cacheCreation;
            ReasoningTokens += reasoning;
            TotalTokens += input + output;

            if (usage.CacheMetricsKnown)
            {
                CacheKnownInputTokens += input;
                CacheKnownCallCount += calls;
            }

            if (usage.IsEstimated)
                EstimatedCallCount += calls;

            if (costUsd.HasValue)
                CostUsd += costUsd.Value;
            else
                CostPartial = true;
        }

        public void Add(UsageAggregate other)
        {
            if (other == null) return;
            if (other.CallCount == 0 && other.TotalTokens == 0 && other.CostUsd == 0 && !other.CostPartial)
                return;

            CallCount += other.CallCount;
            InputTokens += other.InputTokens;
            OutputTokens += other.OutputTokens;
            CacheReadTokens += other.CacheReadTokens;
            CacheCreationTokens += other.CacheCreationTokens;
            ReasoningTokens += other.ReasoningTokens;
            TotalTokens += other.TotalTokens;
            CacheKnownInputTokens += other.CacheKnownInputTokens;
            CacheKnownCallCount += other.CacheKnownCallCount;
            EstimatedCallCount += other.EstimatedCallCount;
            CostUsd += other.CostUsd;
            CostPartial |= other.CostPartial;
        }

        public UsageAggregate Clone() => (UsageAggregate)MemberwiseClone();

        // schema v1 只有跨调用 && 的 cacheMetricsKnown：为 true 时意味着全部调用都已知，分母即全部输入。
        [OnDeserialized]
        private void OnDeserialized(StreamingContext context)
        {
            if (_legacyCacheMetricsKnown == true && CacheKnownInputTokens == 0 && CacheKnownCallCount == 0)
            {
                CacheKnownInputTokens = InputTokens;
                CacheKnownCallCount = CallCount;
            }
            _legacyCacheMetricsKnown = null;
        }
    }

    /// <summary>按模型聚合的用量桶。</summary>
    [Serializable]
    public sealed class UsageModelBucket
    {
        [JsonProperty("model")]
        public string Model;

        [JsonProperty("totals")]
        public UsageAggregate Totals = new UsageAggregate();

        public UsageModelBucket Clone() => new UsageModelBucket
        {
            Model = Model,
            Totals = Totals != null ? Totals.Clone() : new UsageAggregate(),
        };
    }

    /// <summary>按本地自然日（<c>yyyy-MM-dd</c>）聚合的每日用量桶（同一台机器所有工程共享）。</summary>
    [Serializable]
    public sealed class UsageDailyBucket
    {
        [JsonProperty("date")]
        public string Date;

        [JsonProperty("totals")]
        public UsageAggregate Totals = new UsageAggregate();

        [JsonProperty("models")]
        public List<UsageModelBucket> Models = new List<UsageModelBucket>();

        public UsageDailyBucket Clone()
        {
            var copy = new UsageDailyBucket
            {
                Date = Date,
                Totals = Totals != null ? Totals.Clone() : new UsageAggregate(),
                Models = new List<UsageModelBucket>(),
            };
            if (Models != null)
            {
                for (var i = 0; i < Models.Count; i++)
                {
                    if (Models[i] != null)
                        copy.Models.Add(Models[i].Clone());
                }
            }
            return copy;
        }
    }

    /// <summary>单次 <see cref="LlmUsage"/> 的持久化快照（用于恢复最近一次调用详情）。</summary>
    [Serializable]
    public sealed class LlmUsageSnapshot
    {
        [JsonProperty("inputUncached")]
        public int InputUncached;

        [JsonProperty("cacheRead")]
        public int CacheRead;

        [JsonProperty("cacheWrite")]
        public int CacheWrite;

        [JsonProperty("output")]
        public int Output;

        [JsonProperty("reasoning")]
        public int Reasoning;

        [JsonProperty("model")]
        public string Model;

        [JsonProperty("calls")]
        public int Calls = 1;

        [JsonProperty("cacheMetricsKnown")]
        public bool CacheMetricsKnown;

        [JsonProperty("isEstimated")]
        public bool IsEstimated;

        public static LlmUsageSnapshot FromLlmUsage(LlmUsage usage)
        {
            if (usage == null) return null;
            return new LlmUsageSnapshot
            {
                InputUncached = usage.InputUncached,
                CacheRead = usage.CacheRead,
                CacheWrite = usage.CacheWrite,
                Output = usage.Output,
                Reasoning = usage.Reasoning,
                Model = usage.Model,
                Calls = usage.Calls,
                CacheMetricsKnown = usage.CacheMetricsKnown,
                IsEstimated = usage.IsEstimated,
            };
        }

        public LlmUsage ToLlmUsage() => new LlmUsage
        {
            InputUncached = InputUncached,
            CacheRead = CacheRead,
            CacheWrite = CacheWrite,
            Output = Output,
            Reasoning = Reasoning,
            Model = Model,
            Calls = Calls,
            CacheMetricsKnown = CacheMetricsKnown,
            IsEstimated = IsEstimated,
        };

        public LlmUsageSnapshot Clone() => (LlmUsageSnapshot)MemberwiseClone();
    }

    /// <summary>单个工程/工作区的当前会话快照（跨 Domain Reload 与 Editor 重启保留）。</summary>
    [Serializable]
    public sealed class UsageSessionSnapshot
    {
        [JsonProperty("sessionId")]
        public string SessionId;

        [JsonProperty("model")]
        public string Model;

        [JsonProperty("totals")]
        public UsageAggregate Totals = new UsageAggregate();

        [JsonProperty("models")]
        public List<UsageModelBucket> Models = new List<UsageModelBucket>();

        [JsonProperty("lastCall")]
        public LlmUsageSnapshot LastCall;

        [JsonProperty("hasLastCall")]
        public bool HasLastCall;

        [JsonProperty("updatedAtUtc")]
        public string UpdatedAtUtc;

        /// <summary>是否含有可迁移/展示的内容（会话 ID 或任一调用）。</summary>
        [JsonIgnore]
        public bool HasContent =>
            !string.IsNullOrEmpty(SessionId) || (Totals != null && Totals.CallCount > 0) || HasLastCall;

        public UsageSessionSnapshot Clone()
        {
            var copy = new UsageSessionSnapshot
            {
                SessionId = SessionId,
                Model = Model,
                Totals = Totals != null ? Totals.Clone() : new UsageAggregate(),
                Models = new List<UsageModelBucket>(),
                LastCall = LastCall?.Clone(),
                HasLastCall = HasLastCall,
                UpdatedAtUtc = UpdatedAtUtc,
            };
            if (Models != null)
            {
                for (var i = 0; i < Models.Count; i++)
                {
                    if (Models[i] != null)
                        copy.Models.Add(Models[i].Clone());
                }
            }
            return copy;
        }
    }

    /// <summary>
    /// <c>{PreferencesFolder}/AgentCore/UsageHistory.json</c> 根结构（schema v2）。
    /// 每日桶为整机共享；当前会话按工程/工作区隔离在 <see cref="SessionsByWorkspace"/>。
    /// </summary>
    [Serializable]
    public sealed class UsageHistoryData
    {
        [JsonProperty("version")]
        public int Version = UsageHistoryStore.CurrentVersion;

        [JsonProperty("updatedAtUtc")]
        public string UpdatedAtUtc;

        /// <summary>schema v1 遗留的单一当前会话：只读迁移到首个加载它的工作区，写回时不再输出。</summary>
        [JsonProperty("currentSession", NullValueHandling = NullValueHandling.Ignore)]
        public UsageSessionSnapshot CurrentSession;

        /// <summary>按规范化工作区路径（见 <see cref="UsageHistoryStore.NormalizeWorkspaceKey"/>）隔离的当前会话。</summary>
        [JsonProperty("sessionsByWorkspace")]
        public Dictionary<string, UsageSessionSnapshot> SessionsByWorkspace =
            new Dictionary<string, UsageSessionSnapshot>(StringComparer.Ordinal);

        [JsonProperty("days")]
        public List<UsageDailyBucket> Days = new List<UsageDailyBucket>();

        public UsageHistoryData Clone()
        {
            var copy = new UsageHistoryData
            {
                Version = Version,
                UpdatedAtUtc = UpdatedAtUtc,
                CurrentSession = CurrentSession?.Clone(),
                SessionsByWorkspace = new Dictionary<string, UsageSessionSnapshot>(StringComparer.Ordinal),
                Days = new List<UsageDailyBucket>(),
            };
            if (SessionsByWorkspace != null)
            {
                foreach (var kv in SessionsByWorkspace)
                {
                    if (kv.Key != null && kv.Value != null)
                        copy.SessionsByWorkspace[kv.Key] = kv.Value.Clone();
                }
            }
            if (Days != null)
            {
                for (var i = 0; i < Days.Count; i++)
                {
                    if (Days[i] != null)
                        copy.Days.Add(Days[i].Clone());
                }
            }
            return copy;
        }
    }

    /// <summary>读取持久化 JSON 文件的结果分类。</summary>
    internal enum DurableReadStatus
    {
        /// <summary>文件不存在或为空。</summary>
        Missing,
        Ok,
        /// <summary>文件 schema 版本高于当前代码：只读降级，禁止覆盖。</summary>
        HigherVersion,
        /// <summary>JSON 无法解析或根结构不合法。</summary>
        Corrupt,
        /// <summary>重试后仍读取失败（瞬时 IO / 权限）：禁止覆盖。</summary>
        IoError,
    }

    /// <summary>
    /// 跨进程文件锁：独占打开旁路 <c>&lt;path&gt;.lock</c>（<see cref="FileShare.None"/>，并在支持时追加字节范围锁，
    /// 让 Mono/Unix 也能跨进程互斥）。锁文件本身保留不删——关闭后再删除会让并发进程各自锁住不同的 inode。
    /// </summary>
    internal sealed class CrossProcessFileLock : IDisposable
    {
        private FileStream _stream;

        private CrossProcessFileLock(FileStream stream)
        {
            _stream = stream;
        }

        /// <summary>在 <paramref name="timeoutMs"/> 内以退避重试获取锁；超时返回 null。</summary>
        public static CrossProcessFileLock TryAcquire(string targetPath, int timeoutMs)
        {
            if (string.IsNullOrEmpty(targetPath))
                return null;

            var lockPath = targetPath + ".lock";
            try
            {
                var dir = Path.GetDirectoryName(lockPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
            }
            catch (Exception)
            {
                return null;
            }

            var sw = Stopwatch.StartNew();
            var delayMs = 5;
            while (true)
            {
                FileStream stream = null;
                try
                {
                    stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    try
                    {
                        stream.Lock(0, 1);
                    }
                    catch (PlatformNotSupportedException)
                    {
                        // FileShare.None 已提供互斥的平台
                    }
                    return new CrossProcessFileLock(stream);
                }
                catch (IOException)
                {
                    stream?.Dispose();
                }
                catch (UnauthorizedAccessException)
                {
                    stream?.Dispose();
                }

                if (sw.ElapsedMilliseconds >= timeoutMs)
                    return null;

                Thread.Sleep(delayMs);
                delayMs = Math.Min(delayMs * 2, 50);
            }
        }

        public void Dispose()
        {
            var stream = _stream;
            _stream = null;
            if (stream == null) return;
            try { stream.Unlock(0, 1); } catch { /* 句柄关闭时系统也会释放 */ }
            try { stream.Dispose(); } catch { /* ignore */ }
        }
    }

    /// <summary>
    /// 持久化 JSON 文件的公共读写原语：带重试的读取、版本/损坏分类、唯一时间戳损坏备份与原子写入。
    /// 调用方负责持有 <see cref="CrossProcessFileLock"/>。
    /// </summary>
    internal static class DurableJsonFile
    {
        private const int MaxIoAttempts = 10;
        private const int RetryDelayMs = 20;

        /// <summary>跨进程锁获取超时（毫秒）；测试可调小。</summary>
        internal const int DefaultLockTimeoutMs = 200;
        internal static int LockTimeoutMs = DefaultLockTimeoutMs;

        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        public static CrossProcessFileLock AcquireLock(string path) =>
            CrossProcessFileLock.TryAcquire(path, Math.Max(0, LockTimeoutMs));

        /// <summary>读取并分类 JSON 根对象；<paramref name="schemaVersion"/> 取 <c>version</c> 或 <c>schemaVersion</c>。</summary>
        public static DurableReadStatus TryRead(string path, int currentVersion, out JObject root, out int schemaVersion, out string error)
        {
            root = null;
            schemaVersion = 0;
            error = null;

            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return DurableReadStatus.Missing;

            string json;
            try
            {
                json = ReadAllTextWithRetry(path);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return File.Exists(path) ? DurableReadStatus.IoError : DurableReadStatus.Missing;
            }

            if (string.IsNullOrWhiteSpace(json))
                return DurableReadStatus.Missing;

            try
            {
                using var sr = new StringReader(json);
                using var jr = new JsonTextReader(sr) { DateParseHandling = DateParseHandling.None };
                var token = JToken.ReadFrom(jr);
                root = token as JObject;
                if (root == null)
                {
                    error = $"root is {token?.Type.ToString() ?? "null"}, expected object";
                    return DurableReadStatus.Corrupt;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return DurableReadStatus.Corrupt;
            }

            var versionToken = root["version"] ?? root["schemaVersion"];
            if (versionToken != null && versionToken.Type == JTokenType.Integer)
            {
                try { schemaVersion = versionToken.Value<int>(); }
                catch { schemaVersion = int.MaxValue; }
            }

            if (schemaVersion > currentVersion)
                return DurableReadStatus.HigherVersion;

            return DurableReadStatus.Ok;
        }

        /// <summary>
        /// 把损坏文件复制到唯一的 <c>&lt;name&gt;.corrupt.&lt;yyyyMMdd-HHmmss-fff&gt;&lt;ext&gt;</c>（同名已存在时追加序号），绝不覆盖已有备份。
        /// </summary>
        public static bool TryBackupCorrupt(string path, out string backupPath)
        {
            backupPath = null;
            try
            {
                if (!File.Exists(path)) return false;
                var dir = Path.GetDirectoryName(path) ?? string.Empty;
                var name = Path.GetFileNameWithoutExtension(path);
                var ext = Path.GetExtension(path);
                if (string.IsNullOrEmpty(ext)) ext = ".json";
                var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);

                for (var n = 0; n < 1000; n++)
                {
                    var suffix = n == 0 ? string.Empty : "-" + n.ToString(CultureInfo.InvariantCulture);
                    var candidate = Path.Combine(dir, $"{name}.corrupt.{stamp}{suffix}{ext}");
                    if (File.Exists(candidate)) continue;
                    try
                    {
                        File.Copy(path, candidate, overwrite: false);
                        backupPath = candidate;
                        return true;
                    }
                    catch (IOException) when (File.Exists(candidate))
                    {
                        // 并发创建了同名备份：换下一个序号
                    }
                }
            }
            catch (Exception ex)
            {
                AgentCoreLog.Warning($"[AgentCore] Failed to back up corrupt file '{path}': {ex.Message}");
            }
            return false;
        }

        /// <summary>临时文件 + Replace/Move 原子写入；失败返回 false 且原文件保持不变。</summary>
        public static bool WriteAtomic(string path, string json, out string error)
        {
            error = null;
            string tempPath = null;
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                var fileName = Path.GetFileName(path);
                tempPath = string.IsNullOrEmpty(dir)
                    ? fileName + "." + Guid.NewGuid().ToString("N") + ".tmp"
                    : Path.Combine(dir, fileName + "." + Guid.NewGuid().ToString("N") + ".tmp");

                File.WriteAllText(tempPath, json, Utf8NoBom);

                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (File.Exists(path))
                        {
                            try
                            {
                                File.Replace(tempPath, path, null);
                            }
                            catch (PlatformNotSupportedException)
                            {
                                File.Copy(tempPath, path, true);
                                File.Delete(tempPath);
                            }
                            catch (IOException) when (!File.Exists(path))
                            {
                                File.Move(tempPath, path);
                            }
                        }
                        else
                        {
                            try
                            {
                                File.Move(tempPath, path);
                            }
                            catch (IOException) when (File.Exists(path))
                            {
                                File.Replace(tempPath, path, null);
                            }
                        }
                        return true;
                    }
                    catch (IOException) when (attempt < MaxIoAttempts - 1)
                    {
                        Thread.Sleep(RetryDelayMs);
                    }
                    catch (UnauthorizedAccessException) when (attempt < MaxIoAttempts - 1)
                    {
                        Thread.Sleep(RetryDelayMs);
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { /* ignore cleanup failure */ }
                }
            }
        }

        private static string ReadAllTextWithRetry(string path)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    return reader.ReadToEnd();
                }
                catch (FileNotFoundException)
                {
                    throw;
                }
                catch (IOException) when (attempt < MaxIoAttempts - 1)
                {
                    Thread.Sleep(RetryDelayMs);
                }
                catch (UnauthorizedAccessException) when (attempt < MaxIoAttempts - 1)
                {
                    Thread.Sleep(RetryDelayMs);
                }
            }
        }
    }

    /// <summary>
    /// 跨工程、按用户持久化的 LLM 用量历史存储：读写 <c>{PreferencesFolder}/AgentCore/UsageHistory.json</c>，
    /// 保留最近 90 个自然日（含今日）。
    /// <para>
    /// 每次写入都在跨进程锁内"重新读取磁盘 → 合并增量 → 只更新本工作区会话 → 裁剪 → 原子写入"，
    /// 多个 Unity Editor 共享同一文件时不会互相覆盖。文件损坏时先做唯一时间戳备份再重建；
    /// 备份失败、读取失败或文件 schema 高于当前版本时进入降级模式（只在内存统计，拒绝覆盖磁盘文件）。
    /// </para>
    /// </summary>
    public static class UsageHistoryStore
    {
        public const int CurrentVersion = 2;
        public const int RetentionDays = 90;

        private static readonly object IoGate = new object();
        private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            DateParseHandling = DateParseHandling.None,
            Formatting = Formatting.Indented,
        };

        private static readonly Lazy<string> DefaultWorkspaceKey =
            new Lazy<string>(() => NormalizeWorkspaceKey(Directory.GetCurrentDirectory()));

        private static bool _degraded;
        private static string _degradedReason;
        private static string _recoveryNotice;
        private static string _lastCorruptBackupPath;

        /// <summary>测试可注入的存储路径提供器；null 表示使用默认 PreferencesFolder 路径。</summary>
        internal static Func<string> FilePathProvider;

        /// <summary>测试可注入的本地时间提供器；null 表示使用 <see cref="DateTime.Now"/>。</summary>
        internal static Func<DateTime> LocalNowProvider;

        /// <summary>测试可注入的工作区键提供器；null 表示使用当前 Unity 工程根目录。</summary>
        internal static Func<string> WorkspaceKeyProvider;

        /// <summary>持久化是否处于降级模式（统计仅保存在内存，磁盘文件不会被覆盖）。</summary>
        public static bool PersistenceDegraded
        {
            get { lock (IoGate) return _degraded; }
        }

        /// <summary>降级原因或最近一次损坏文件恢复提示；无则为 null。</summary>
        public static string PersistenceWarning
        {
            get { lock (IoGate) return _degraded ? _degradedReason : _recoveryNotice; }
        }

        /// <summary>最近一次损坏文件备份路径（无则 null）。</summary>
        internal static string LastCorruptBackupPath
        {
            get { lock (IoGate) return _lastCorruptBackupPath; }
        }

        public static string GetFilePath()
        {
            var provider = FilePathProvider;
            try
            {
                return provider != null ? provider() : PreferencesFolderPathHelper.GetUsageHistoryFilePath();
            }
            catch (Exception ex)
            {
                AgentCoreLog.Warning($"[UsageHistoryStore] Failed to resolve file path: {ex.Message}");
                return null;
            }
        }

        /// <summary>当前工程/工作区的会话隔离键。</summary>
        public static string GetWorkspaceKey()
        {
            var provider = WorkspaceKeyProvider;
            try
            {
                var key = provider != null ? provider() : DefaultWorkspaceKey.Value;
                return string.IsNullOrWhiteSpace(key) ? "default" : key.Trim();
            }
            catch (Exception)
            {
                return "default";
            }
        }

        /// <summary>规范化工作区路径：绝对路径、正斜杠、去尾斜杠；Windows 下统一小写。</summary>
        public static string NormalizeWorkspaceKey(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "default";
            string full;
            try { full = Path.GetFullPath(path.Trim()); }
            catch { full = path.Trim(); }
            full = full.Replace('\\', '/').TrimEnd('/');
            if (Path.DirectorySeparatorChar == '\\')
                full = full.ToLowerInvariant();
            return full.Length == 0 ? "/" : full;
        }

        public static DateTime GetLocalNow()
        {
            var provider = LocalNowProvider;
            return provider != null ? provider() : DateTime.Now;
        }

        public static string FormatLocalDate(DateTime localDate) =>
            localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        public static bool TryParseLocalDate(string dateText, out DateTime date) =>
            DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

        public static UsageHistoryData CreateEmpty() => new UsageHistoryData
        {
            Version = CurrentVersion,
            UpdatedAtUtc = DateTime.UtcNow.ToString("o"),
            CurrentSession = null,
            SessionsByWorkspace = new Dictionary<string, UsageSessionSnapshot>(StringComparer.Ordinal),
            Days = new List<UsageDailyBucket>(),
        };

        /// <summary>
        /// 从磁盘读取用量历史（已裁剪、遗留会话已迁移到当前工作区）；文件缺失、损坏或版本更高时安全返回空结构而不抛异常。
        /// 损坏文件在跨进程锁内备份并重建；版本更高或无法读取时进入降级模式。
        /// </summary>
        public static UsageHistoryData Load()
        {
            lock (IoGate)
            {
                var path = GetFilePath();
                if (string.IsNullOrEmpty(path))
                {
                    SetDegradedLocked("UsageHistory.json path could not be resolved; usage is kept in memory only.");
                    return CreateEmpty();
                }

                using var fileLock = DurableJsonFile.AcquireLock(path);
                var status = ReadLocked(path, recoverCorrupt: fileLock != null, out var data);
                switch (status)
                {
                    case DurableReadStatus.Missing:
                    case DurableReadStatus.Ok:
                        ClearDegradedLocked();
                        break;
                    case DurableReadStatus.Corrupt:
                        if (fileLock == null)
                            SetDegradedLocked($"UsageHistory.json is unreadable and the file lock is busy; it was left untouched. Path: {path}");
                        break;
                }

                MigrateLegacySession(data, GetWorkspaceKey());
                Prune(data, GetLocalNow().Date);
                return data;
            }
        }

        /// <summary>
        /// 以"合并快照"方式保存：在跨进程锁内重新读取磁盘，同日桶取调用次数较多的一方（不重复累计、不丢失他人写入），
        /// <paramref name="data"/> 中的工作区会话覆盖同键会话。失败返回 <c>false</c>，绝不抛出未捕获异常。
        /// 增量写入应使用 <see cref="Mutate"/>。
        /// </summary>
        public static bool Save(UsageHistoryData data)
        {
            if (data == null) return false;
            var snapshot = data.Clone();
            Normalize(snapshot);
            MigrateLegacySession(snapshot, GetWorkspaceKey());

            return Mutate(disk =>
            {
                for (var i = 0; i < snapshot.Days.Count; i++)
                {
                    var day = snapshot.Days[i];
                    var existing = FindDay(disk, day.Date);
                    if (existing == null)
                        disk.Days.Add(day.Clone());
                    else if (day.Totals.CallCount >= existing.Totals.CallCount)
                        disk.Days[disk.Days.IndexOf(existing)] = day.Clone();
                }

                foreach (var kv in snapshot.SessionsByWorkspace)
                    disk.SessionsByWorkspace[kv.Key] = kv.Value.Clone();
            }) != null;
        }

        /// <summary>
        /// 在跨进程锁内执行"读取最新磁盘 → <paramref name="applyDelta"/> → 裁剪 → 原子写入"。
        /// 成功返回写入后数据的副本；锁超时、文件版本更高、无法读取或损坏备份失败时返回 null 并进入降级模式（磁盘文件保持不变）。
        /// </summary>
        internal static UsageHistoryData Mutate(Action<UsageHistoryData> applyDelta)
        {
            lock (IoGate)
            {
                var path = GetFilePath();
                if (string.IsNullOrEmpty(path))
                {
                    SetDegradedLocked("UsageHistory.json path could not be resolved; usage is kept in memory only.");
                    return null;
                }

                using var fileLock = DurableJsonFile.AcquireLock(path);
                if (fileLock == null)
                {
                    SetDegradedLocked($"Timed out waiting for the UsageHistory.json lock (another Unity Editor is writing); new usage is kept in memory and will be merged on the next successful write. Path: {path}");
                    return null;
                }

                var status = ReadLocked(path, recoverCorrupt: true, out var data);
                if (status == DurableReadStatus.HigherVersion || status == DurableReadStatus.IoError || status == DurableReadStatus.Corrupt)
                    return null;

                MigrateLegacySession(data, GetWorkspaceKey());
                try
                {
                    applyDelta?.Invoke(data);
                }
                catch (Exception ex)
                {
                    AgentCoreLog.Warning($"[UsageHistoryStore] Merge failed: {ex.Message}");
                    return null;
                }

                Normalize(data);
                Prune(data, GetLocalNow().Date);
                data.Version = CurrentVersion;
                data.CurrentSession = null;
                data.UpdatedAtUtc = DateTime.UtcNow.ToString("o");

                string json;
                try
                {
                    json = JsonConvert.SerializeObject(data, JsonSettings);
                }
                catch (Exception ex)
                {
                    SetDegradedLocked($"Failed to serialize UsageHistory.json: {ex.Message}");
                    return null;
                }

                if (!DurableJsonFile.WriteAtomic(path, json, out var error))
                {
                    SetDegradedLocked($"Failed to write UsageHistory.json ({error}); usage is kept in memory only. Path: {path}");
                    AgentCoreLog.Warning($"[UsageHistoryStore] Failed to save '{path}': {error}");
                    return null;
                }

                ClearDegradedLocked();
                return data.Clone();
            }
        }

        /// <summary>
        /// 裁剪早于最近 <see cref="RetentionDays"/> 个自然日（含 <paramref name="localToday"/>，
        /// 即保留 <c>[localToday - 89 .. localToday]</c>）的每日桶，并按日期升序排序。
        /// </summary>
        public static void Prune(UsageHistoryData data, DateTime localToday)
        {
            if (data == null) return;
            Normalize(data);

            var cutoff = localToday.Date.AddDays(-(RetentionDays - 1));
            for (var i = data.Days.Count - 1; i >= 0; i--)
            {
                var bucket = data.Days[i];
                if (bucket == null || !TryParseLocalDate(bucket.Date, out var bucketDate) || bucketDate.Date < cutoff)
                {
                    data.Days.RemoveAt(i);
                }
            }

            data.Days.Sort((a, b) => string.CompareOrdinal(a.Date, b.Date));
        }

        /// <summary>把一次调用增量累加到指定日期和模型的桶里。</summary>
        internal static void AccumulateDailyBucket(
            UsageHistoryData data,
            string dateKey,
            string modelKey,
            LlmUsage usage,
            double? costUsd)
        {
            if (data == null || string.IsNullOrEmpty(dateKey) || usage == null)
                return;

            Normalize(data);
            var dayBucket = GetOrCreateDay(data, dateKey);
            dayBucket.Totals.Add(usage, costUsd);
            AccumulateModelBucket(dayBucket.Models, modelKey, usage, costUsd);
        }

        /// <summary>把增量每日桶逐日、逐模型累加进 <paramref name="target"/>（用于合并尚未落盘的增量）。</summary>
        internal static void MergeDays(UsageHistoryData target, IList<UsageDailyBucket> deltaDays)
        {
            if (target == null || deltaDays == null) return;
            Normalize(target);
            for (var i = 0; i < deltaDays.Count; i++)
            {
                var delta = deltaDays[i];
                if (delta == null || string.IsNullOrEmpty(delta.Date)) continue;
                var day = GetOrCreateDay(target, delta.Date);
                day.Totals.Add(delta.Totals);
                if (delta.Models == null) continue;
                for (var j = 0; j < delta.Models.Count; j++)
                {
                    var model = delta.Models[j];
                    if (model?.Totals == null) continue;
                    GetOrCreateModel(day.Models, model.Model).Totals.Add(model.Totals);
                }
            }
        }

        internal static void AccumulateModelBucket(
            List<UsageModelBucket> models,
            string modelKey,
            LlmUsage usage,
            double? costUsd)
        {
            if (models == null || usage == null)
                return;

            GetOrCreateModel(models, modelKey).Totals.Add(usage, costUsd);
        }

        /// <summary>测试钩子：清除降级与恢复提示状态。</summary>
        internal static void ResetTrackingForTesting()
        {
            lock (IoGate)
            {
                _degraded = false;
                _degradedReason = null;
                _recoveryNotice = null;
                _lastCorruptBackupPath = null;
            }
        }

        private static DurableReadStatus ReadLocked(string path, bool recoverCorrupt, out UsageHistoryData data)
        {
            data = CreateEmpty();
            var status = DurableJsonFile.TryRead(path, CurrentVersion, out var root, out var schemaVersion, out var error);
            switch (status)
            {
                case DurableReadStatus.Missing:
                    return status;

                case DurableReadStatus.IoError:
                    SetDegradedLocked($"UsageHistory.json could not be read ({error}); it will not be overwritten and usage is kept in memory only. Path: {path}");
                    return status;

                case DurableReadStatus.HigherVersion:
                    SetDegradedLocked($"UsageHistory.json was written by a newer AgentCore (schema v{schemaVersion} > v{CurrentVersion}); it is read-only for this version and new usage is kept in memory only. Path: {path}");
                    return status;

                case DurableReadStatus.Ok:
                    try
                    {
                        var parsed = root.ToObject<UsageHistoryData>(JsonSerializer.Create(JsonSettings));
                        if (parsed != null)
                        {
                            Normalize(parsed);
                            data = parsed;
                            return DurableReadStatus.Ok;
                        }
                        error = "deserialized to null";
                    }
                    catch (Exception ex)
                    {
                        error = ex.Message;
                    }
                    break;
            }

            // Corrupt（含结构合法但字段类型错误的 JSON）
            if (!recoverCorrupt)
                return DurableReadStatus.Corrupt;

            if (DurableJsonFile.TryBackupCorrupt(path, out var backupPath))
            {
                _lastCorruptBackupPath = backupPath;
                _recoveryNotice = $"UsageHistory.json was corrupt ({error}); it was backed up to '{backupPath}' and history restarted.";
                AgentCoreLog.Warning($"[UsageHistoryStore] {_recoveryNotice}");

                // 立即以空历史替换损坏文件，避免后续每次写入都重复备份。
                var fresh = CreateEmpty();
                if (DurableJsonFile.WriteAtomic(path, JsonConvert.SerializeObject(fresh, JsonSettings), out var writeError))
                    return DurableReadStatus.Missing;

                SetDegradedLocked($"UsageHistory.json was corrupt and backed up to '{backupPath}', but rewriting it failed ({writeError}); usage is kept in memory only.");
                return DurableReadStatus.Corrupt;
            }

            SetDegradedLocked($"UsageHistory.json is corrupt ({error}) and could not be backed up; it will not be overwritten and usage is kept in memory only. Path: {path}");
            return DurableReadStatus.Corrupt;
        }

        private static void SetDegradedLocked(string reason)
        {
            if (!_degraded || !string.Equals(_degradedReason, reason, StringComparison.Ordinal))
                AgentCoreLog.Warning($"[UsageHistoryStore] {reason}");
            _degraded = true;
            _degradedReason = reason;
        }

        private static void ClearDegradedLocked()
        {
            _degraded = false;
            _degradedReason = null;
        }

        private static void MigrateLegacySession(UsageHistoryData data, string workspaceKey)
        {
            if (data == null) return;
            Normalize(data);
            var legacy = data.CurrentSession;
            data.CurrentSession = null;
            if (legacy == null || !legacy.HasContent || string.IsNullOrEmpty(workspaceKey))
                return;
            if (!data.SessionsByWorkspace.ContainsKey(workspaceKey))
                data.SessionsByWorkspace[workspaceKey] = legacy;
        }

        private static UsageDailyBucket FindDay(UsageHistoryData data, string dateKey)
        {
            for (var i = 0; i < data.Days.Count; i++)
            {
                if (data.Days[i] != null && string.Equals(data.Days[i].Date, dateKey, StringComparison.Ordinal))
                    return data.Days[i];
            }
            return null;
        }

        private static UsageDailyBucket GetOrCreateDay(UsageHistoryData data, string dateKey)
        {
            var day = FindDay(data, dateKey);
            if (day != null) return day;
            day = new UsageDailyBucket
            {
                Date = dateKey,
                Totals = new UsageAggregate(),
                Models = new List<UsageModelBucket>(),
            };
            data.Days.Add(day);
            return day;
        }

        private static UsageModelBucket GetOrCreateModel(List<UsageModelBucket> models, string modelKey)
        {
            var normalizedKey = string.IsNullOrWhiteSpace(modelKey) ? "unknown" : modelKey.Trim();
            for (var i = 0; i < models.Count; i++)
            {
                if (models[i] != null && string.Equals(models[i].Model, normalizedKey, StringComparison.OrdinalIgnoreCase))
                {
                    models[i].Totals ??= new UsageAggregate();
                    return models[i];
                }
            }

            var bucket = new UsageModelBucket
            {
                Model = normalizedKey,
                Totals = new UsageAggregate(),
            };
            models.Add(bucket);
            return bucket;
        }

        private static void NormalizeSession(UsageSessionSnapshot session)
        {
            session.Totals ??= new UsageAggregate();
            session.Models ??= new List<UsageModelBucket>();
            for (var i = session.Models.Count - 1; i >= 0; i--)
            {
                if (session.Models[i] == null)
                    session.Models.RemoveAt(i);
                else
                    session.Models[i].Totals ??= new UsageAggregate();
            }
        }

        private static void Normalize(UsageHistoryData data)
        {
            if (data.Version <= 0)
                data.Version = CurrentVersion;

            if (data.CurrentSession != null)
                NormalizeSession(data.CurrentSession);

            data.SessionsByWorkspace ??= new Dictionary<string, UsageSessionSnapshot>(StringComparer.Ordinal);
            List<string> invalidKeys = null;
            foreach (var kv in data.SessionsByWorkspace)
            {
                if (kv.Value == null || string.IsNullOrEmpty(kv.Key))
                    (invalidKeys ??= new List<string>()).Add(kv.Key);
                else
                    NormalizeSession(kv.Value);
            }
            if (invalidKeys != null)
            {
                foreach (var key in invalidKeys)
                {
                    if (key != null) data.SessionsByWorkspace.Remove(key);
                }
            }

            data.Days ??= new List<UsageDailyBucket>();
            for (var i = data.Days.Count - 1; i >= 0; i--)
            {
                var day = data.Days[i];
                if (day == null)
                {
                    data.Days.RemoveAt(i);
                    continue;
                }
                day.Totals ??= new UsageAggregate();
                day.Models ??= new List<UsageModelBucket>();
                for (var j = day.Models.Count - 1; j >= 0; j--)
                {
                    if (day.Models[j] == null)
                        day.Models.RemoveAt(j);
                    else
                        day.Models[j].Totals ??= new UsageAggregate();
                }
            }
        }
    }
}
