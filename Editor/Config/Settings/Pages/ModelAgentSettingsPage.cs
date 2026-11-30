using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AgentCore.Editor.Config.Settings;
using AgentCore.Editor.LLM;
using AgentCore.Editor.L10n;
using AgentCore.Editor.Utils;
using UnityEditor;
using UnityEngine;

namespace AgentCore.Editor.Config.Settings.Pages
{
    /// <summary>
    /// Model &amp; Agent settings page (v1.13.0).
    /// <para>
    /// 单一真源 = Provider Profile。此页提供 profile 的完整管理界面：
    /// 顶部展示当前 active，中部是可折叠的 profile 列表（编辑/切换/复制/删除），
    /// 底部有 "Add Profile" 按钮。首次进入无 profile 时自动创建一个指向本地
    /// GLM 的 Default profile 并异步 fetch 其模型列表。
    /// </para>
    /// <para>
    /// 结构性操作（Add / Delete / Duplicate / SetActive）通过 PendingOps 延迟到
    /// OnGUI 循环结束后统一 apply，避免 IMGUI foreach 中改集合导致的 layout mismatch。
    /// </para>
    /// </summary>
    public sealed class ModelAgentSettingsPage : IAgentCoreSettingsPage
    {
        // ── EditorPrefs / State keys ──
        private const string ApiKeyDisplayKeyPrefix = "model-agent.apiKeyDisplay."; // + profileId
        private const string AvailableModelsKeyPrefix = "model-agent.availableModels."; // + profileId
        private const string FetchStatusKeyPrefix = "model-agent.fetchStatus."; // + profileId
        private const string FetchRunningKeyPrefix = "model-agent.fetchRunning."; // + profileId
        private const string TestStatusKeyPrefix = "model-agent.testStatus."; // + profileId
        private const string TestRunningKeyPrefix = "model-agent.testRunning."; // + profileId
        private const string FoldoutOpenKeyPrefix = "model-agent.foldout."; // + profileId, EditorPrefs bool
        private const string AdvancedFoldoutKeyPrefix = "model-agent.advancedFoldout."; // + profileId, EditorPrefs bool

        // v1.14.2: Default profile 硬编码值（名称/endpoint/apiKey）已下沉至
        // AgentCoreProviderProfiles.EnsureDefaultProfileIfEmpty（数据层单一入口）。
        // 此处不再重复定义，避免两份硬编码值漂移。

        private readonly ModelSettingsService _service = new ModelSettingsService();

        // 结构性操作延迟队列
        private readonly List<Action> _pendingOps = new List<Action>();

        // 记录哪些 profile 已经触发过一次首次 auto-fetch，避免每帧重复触发
        private readonly HashSet<string> _autoFetchTriggered = new HashSet<string>();

        // ── Vision Model 卡片状态（独立单一配置，不参与 profile context 机制）──
        private readonly List<string> _visionModels = new List<string>();
        private bool _visionFetchRunning;
        private string _visionFetchStatus;
        private bool _visionTestRunning;
        private string _visionTestStatus;
        private bool _visionApiKeyDirty;
        private string _visionApiKeyInput;

        // ── IAgentCoreSettingsPage ──

        public string Id => "model-agent";
        public string Title => Loc.Tr("settings.model.title", "Model & Agent");
        public string Description => Loc.Tr("settings.model.description", "Manage LLM Provider Profiles and agent runtime behavior.");
        public int Order => 200;

        public void OnActivate(AgentCoreSettingsContext context)
        {
            EnsureDefaultProfileIfEmpty(context);
        }

        public void OnDeactivate(AgentCoreSettingsContext context) { }

        public void Draw(AgentCoreSettingsContext context)
        {
            var store = AgentCoreProviderProfiles.instance;

            // 每帧检查：如果列表被外部清空（例如用户手动删了 asset），重新自动建
            EnsureDefaultProfileIfEmpty(context);

            DrawActiveProfileCard(context, store);
            EditorGUILayout.Space(8);
            DrawProfileList(context, store);
            EditorGUILayout.Space(6);
            DrawAddProfileButton(context, store);

            EditorGUILayout.Space(12);
            DrawSelfChallengeCard(context);

            EditorGUILayout.Space(12);
            DrawVisionModelCard(context);

            // ── 应用延迟操作 ──
            if (_pendingOps.Count > 0)
            {
                foreach (var op in _pendingOps)
                {
                    try { op?.Invoke(); }
                    catch (Exception ex) { AgentCoreLog.Warning($"[AgentCore] Pending settings op failed: {ex.Message}"); }
                }
                _pendingOps.Clear();
                GUIUtility.ExitGUI(); // 让 IMGUI 用干净的下一帧渲染
            }
        }

        // ── 首次自动建 Default profile ──

        private void EnsureDefaultProfileIfEmpty(AgentCoreSettingsContext context)
        {
            var store = AgentCoreProviderProfiles.instance;
            bool created = store.EnsureDefaultProfileIfEmpty();
            if (!created)
                return;

            var active = store.GetActive();
            if (active == null)
                return;

            // 触发一次异步 fetch 挑第一个模型（UI 层职责，数据层不做网络调用）
            _ = TryAutoSelectFirstModelAsync(active.id, context);
        }

        private async Task TryAutoSelectFirstModelAsync(string profileId, AgentCoreSettingsContext context)
        {
            if (_autoFetchTriggered.Contains(profileId))
                return;
            _autoFetchTriggered.Add(profileId);

            var store = AgentCoreProviderProfiles.instance;
            var p = store.FindById(profileId);
            if (p == null) return;

            try
            {
                var models = await _service.FetchModelsAsync(p, SecureKeyStorage.GetProfileApiKey(profileId));
                if (models != null && models.Count > 0)
                {
                    AsyncHelper.RunOnMainThread(() =>
                    {
                        // 只在当前 modelName 仍为空时才自动填，避免覆盖用户手动改动
                        var current = store.FindById(profileId);
                        if (current != null && string.IsNullOrEmpty(current.modelName))
                        {
                            store.UpdateProfile(profileId, x => x.modelName = models[0]);
                        }
                        context.State.StringValues[AvailableModelsKeyPrefix + profileId] = string.Join("\n", models);
                        ProviderModelCatalog.Set(profileId, models);
                        context.State.SetStatus(FetchStatusKeyPrefix + profileId,
                            Loc.Tr("settings.model.autoSelected", "[OK] Auto-selected '{0}' from {1} models", models[0], models.Count),
                            SettingsStatusLevel.Success);
                    });
                }
            }
            catch (Exception ex)
            {
                AgentCoreLog.Warning($"[AgentCore] Auto-fetch models for '{profileId}' failed: {ex.Message}");
            }
        }

        // ── 顶部：Active Profile 卡片 ──

        private void DrawActiveProfileCard(AgentCoreSettingsContext context, AgentCoreProviderProfiles store)
        {
            context.Ui.DrawCard(
                Loc.Tr("settings.model.activeProfile", "Active Profile"),
                Loc.Tr("settings.model.activeCardDescription", "The LLM provider currently used by AgentCore."),
                () =>
            {
                var active = store.GetActive();
                if (active == null && (store.Profiles == null || store.Profiles.Count == 0))
                {
                    EditorGUILayout.HelpBox(
                        Loc.Tr("settings.model.noActiveProfile", "No active Provider Profile. AgentCore requests will throw until one is selected."),
                        MessageType.Warning);
                    return;
                }

                // 单一下拉：当前选中项即 active。选择即立即切换（同一 session 内实时生效，无需重启/新建 session）。
                var names = new List<string>();
                var ids = new List<string>();
                int currentIndex = 0;
                for (int i = 0; i < store.Profiles.Count; i++)
                {
                    var pp = store.Profiles[i];
                    if (pp == null) continue;
                    names.Add(string.IsNullOrEmpty(pp.displayName) ? Loc.Tr("settings.model.unnamed", "(unnamed)") : pp.displayName);
                    ids.Add(pp.id);
                    if (active != null && pp.id == active.id) currentIndex = names.Count - 1;
                }

                if (names.Count == 0)
                {
                    EditorGUILayout.HelpBox(
                        Loc.Tr("settings.model.noActiveProfile", "No active Provider Profile. AgentCore requests will throw until one is selected."),
                        MessageType.Warning);
                    return;
                }

                int newIndex = EditorGUILayout.Popup(new GUIContent(Loc.Tr("settings.model.activeProfile", "Active Profile"), Loc.Tr("settings.model.activeHint", "Select the Provider Profile to use. Takes effect immediately.")), currentIndex, names.ToArray());
                if (newIndex != currentIndex && newIndex >= 0 && newIndex < ids.Count)
                {
                    var targetId = ids[newIndex];
                    _pendingOps.Add(() => store.SetActive(targetId));
                }

                // v1.17.0: 辅助任务（对话压缩 / 自动记忆）可指定更便宜的 profile
                var utilNames = new List<string> { Loc.Tr("settings.model.sameAsActive", "(same as active)") };
                utilNames.AddRange(names);
                int utilIndex = Math.Max(0, ids.IndexOf(store.UtilityProfileId) + 1);
                int newUtilIndex = EditorGUILayout.Popup(
                    new GUIContent(Loc.Tr("settings.model.utility", "Utility Profile"), Loc.Tr("settings.model.utilityHint", "Profile used for auxiliary calls (conversation compression, auto-memory). Pick a cheaper/faster model to save cost.")),
                    utilIndex, utilNames.ToArray());
                if (newUtilIndex != utilIndex)
                {
                    var utilId = newUtilIndex == 0 ? "" : ids[newUtilIndex - 1];
                    _pendingOps.Add(() => store.SetUtility(utilId));
                }

                // v1.17.0 / v1.23.0 / v1.24.0: 会话用量 + 多周期持久化用量摘要（含估算 ≈ 提示）+ 仅清零当前会话按钮
                var estimatedTooltip = Loc.Tr(
                    "settings.model.usageEstimatedTooltip",
                    "Contains locally estimated call(s) where the provider omitted usage or the stream was interrupted.");
                var sessionEstimated = UsageLedger.SessionHasEstimatedCalls;
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField(
                    new GUIContent(Loc.Tr("settings.model.usage", "Session Usage"), sessionEstimated ? estimatedTooltip : string.Empty),
                    new GUIContent(FormatSessionUsageDisplay(), sessionEstimated ? estimatedTooltip : string.Empty),
                    EditorStyles.wordWrappedMiniLabel);
                if (GUILayout.Button(
                    new GUIContent(
                        Loc.Tr("settings.model.resetSessionUsage", "Reset Session"),
                        Loc.Tr("settings.model.resetSessionUsageTooltip", "Resets only the current session counters while preserving 1d–90d persistent history.")),
                    EditorStyles.miniButton,
                    GUILayout.Width(104)))
                {
                    AgentCore.Editor.LLM.UsageLedger.ResetSession();
                }
                EditorGUILayout.EndHorizontal();

                var historyEstimated = UsageLedger.GetWindowSummary(UsageWindow.Days90)?.HasEstimatedCalls ?? false;
                EditorGUILayout.LabelField(
                    new GUIContent(Loc.Tr("settings.model.usageHistory", "History (1d / 7d / 30d / 90d)"), historyEstimated ? estimatedTooltip : string.Empty),
                    new GUIContent(FormatMultiWindowUsageSummary(), historyEstimated ? estimatedTooltip : string.Empty),
                    EditorStyles.wordWrappedMiniLabel);
                context.Ui.DrawHelpText(Loc.Tr(
                    "settings.model.usageHistoryHint",
                    "Reset Session clears only current session counters; persistent 90-day history is preserved and can be managed on the Dashboard page."));
            });
        }

        internal static string FormatSessionUsageDisplay()
        {
            var summary = UsageLedger.FormatSessionSummary();
            if (UsageLedger.SessionHasEstimatedCalls && !string.IsNullOrEmpty(summary) && !summary.StartsWith("≈", StringComparison.Ordinal))
                return "≈ " + summary;
            return summary;
        }

        internal static string FormatMultiWindowUsageSummary()
        {
            return string.Join(" · ",
                FormatCompactWindow(Loc.Tr("settings.dashboard.usage.tab1d", "1d"), UsageLedger.GetWindowSummary(UsageWindow.Today)),
                FormatCompactWindow(Loc.Tr("settings.dashboard.usage.tab7d", "7d"), UsageLedger.GetWindowSummary(UsageWindow.Days7)),
                FormatCompactWindow(Loc.Tr("settings.dashboard.usage.tab30d", "30d"), UsageLedger.GetWindowSummary(UsageWindow.Days30)),
                FormatCompactWindow(Loc.Tr("settings.dashboard.usage.tab90d", "90d"), UsageLedger.GetWindowSummary(UsageWindow.Days90)));
        }

        private static string FormatCompactWindow(string label, UsagePeriodSummary summary)
        {
            if (summary == null || summary.CallCount == 0)
                return $"{label}: 0";

            var estPrefix = summary.HasEstimatedCalls ? "≈" : string.Empty;
            var tokens = estPrefix + UsageLedger.FormatTokens(summary.TotalTokens);
            if (summary.CostUsd > 0)
            {
                var cost = summary.CostUsd >= 1.0
                    ? summary.CostUsd.ToString("F2", CultureInfo.InvariantCulture)
                    : summary.CostUsd.ToString("F4", CultureInfo.InvariantCulture);
                var partial = summary.CostPartial ? "+" : string.Empty;
                return $"{label}: {summary.CallCount} ({tokens}, {estPrefix}${cost}{partial})";
            }

            return $"{label}: {summary.CallCount} ({tokens})";
        }

        // ── 中部：Profile 列表 ──

        private void DrawProfileList(AgentCoreSettingsContext context, AgentCoreProviderProfiles store)
        {
            EditorGUILayout.LabelField(Loc.Tr("settings.model.profiles", "Provider Profiles"), EditorStyles.boldLabel);

            // 快照拷贝，避免 foreach 中集合被 pendingOps 改
            var snapshot = new List<ProviderProfile>(store.Profiles);
            foreach (var profile in snapshot)
            {
                if (profile == null) continue;
                DrawProfileFoldout(context, store, profile);
            }
        }

        private void DrawProfileFoldout(AgentCoreSettingsContext context, AgentCoreProviderProfiles store, ProviderProfile profile)
        {
            var foldoutKey = FoldoutOpenKeyPrefix + profile.id;
            bool isOpen = EditorPrefs.GetBool(foldoutKey, false);
            bool isActive = store.ActiveProfileId == profile.id;

            var headerLabel = string.IsNullOrEmpty(profile.displayName) ? Loc.Tr("settings.model.unnamed", "(unnamed)") : profile.displayName;
            if (isActive) headerLabel += Loc.Tr("settings.model.activeMarker", "   ● Active");

            EditorGUILayout.BeginVertical(GUI.skin.box);
            bool newOpen = EditorGUILayout.Foldout(isOpen, headerLabel, true, EditorStyles.foldoutHeader);
            if (newOpen != isOpen)
                EditorPrefs.SetBool(foldoutKey, newOpen);

            if (newOpen)
            {
                EditorGUI.indentLevel++;
                DrawProfileBody(context, store, profile, isActive);
                EditorGUI.indentLevel--;
            }
            EditorGUILayout.EndVertical();
        }

        private void DrawProfileBody(AgentCoreSettingsContext context, AgentCoreProviderProfiles store, ProviderProfile profile, bool isActive)
        {
            EditorGUILayout.LabelField(" ",
                Loc.Tr("settings.model.localHint", "All connection configs and model selections are stored locally in UserSettings/AgentCore/ProviderProfiles.json and will not modify ProjectSettings."),
                EditorStyles.wordWrappedMiniLabel);

            // --- Display Name ---
            EditorGUI.BeginChangeCheck();
            var newDisplayName = EditorGUILayout.TextField(Loc.Tr("settings.model.displayName", "Display Name"), profile.displayName ?? "");
            if (EditorGUI.EndChangeCheck())
            {
                store.UpdateProfile(profile.id, p => p.displayName = newDisplayName);
            }

            // --- Endpoint ---
            EditorGUI.BeginChangeCheck();
            var newEndpoint = EditorGUILayout.TextField(new GUIContent(Loc.Tr("settings.model.endpoint", "Endpoint"), Loc.Tr("settings.model.endpointHint", "LLM service API base URL")), profile.endpoint ?? "");
            if (EditorGUI.EndChangeCheck())
            {
                store.UpdateProfile(profile.id, p => p.endpoint = newEndpoint);
            }

            var format = DrawStringPopup(
                new GUIContent(Loc.Tr("settings.model.format", "API Format"), Loc.Tr("settings.model.formatHint", "Auto detects unknown gateways on first connection and remembers a successful protocol. Manual selection takes priority. Verification uses a small synthetic request and may incur a small charge.")),
                profile.apiFormat, ApiFormatOptions);
            if (format != null) store.UpdateProfile(profile.id, p => p.apiFormat = format);

            // --- API Key ---
            var apiKeyDisplayKey = ApiKeyDisplayKeyPrefix + profile.id;
            if (!context.State.StringValues.ContainsKey(apiKeyDisplayKey))
            {
                context.State.StringValues[apiKeyDisplayKey] =
                    SecureKeyStorage.HasProfileApiKey(profile.id) ? "••••••••••••" : Loc.Tr("settings.ui.notSet", "(not set)");
            }

            context.Ui.DrawApiKeyRow(
                Loc.Tr("settings.ui.apiKey", "API Key"),
                Loc.Tr("settings.model.apiKeyTooltip", "LLM service API key (stored in EditorPrefs, DPAPI-encrypted on Windows, not committed to git)"),
                context.State.StringValues[apiKeyDisplayKey],
                Loc.Tr("settings.model.setApiKey", "Set API Key"),
                Loc.Tr("settings.model.enterApiKey", "Enter API Key for '{0}':", profile.displayName),
                newKey =>
                {
                    SecureKeyStorage.SetProfileApiKey(profile.id, newKey);
                    store.UpdateProfile(profile.id, p => { p.verifiedConnection = null; p.verifiedCredential = null; p.connectionFailed = false; });
                    context.State.StringValues[apiKeyDisplayKey] =
                        string.IsNullOrEmpty(newKey) ? Loc.Tr("settings.ui.notSet", "(not set)") : "••••••••••••";
                    context.State.ClearStatus(TestStatusKeyPrefix + profile.id);
                },
                () =>
                {
                    SecureKeyStorage.SetProfileApiKey(profile.id, string.Empty);
                    store.UpdateProfile(profile.id, p => { p.verifiedConnection = null; p.verifiedCredential = null; p.connectionFailed = false; });
                    context.State.StringValues[apiKeyDisplayKey] = Loc.Tr("settings.ui.notSet", "(not set)");
                    context.State.ClearStatus(TestStatusKeyPrefix + profile.id);
                });

            // --- Model Selector ---
            DrawModelSelector(context, store, profile);

            // --- Connection actions ---
            EditorGUILayout.Space(4);
            DrawConnectionActions(context, profile);

            // v1.17.0: Connection details and overrides stay out of the default setup flow.
            EditorGUILayout.Space(6);
            var advancedKey = AdvancedFoldoutKeyPrefix + profile.id;
            bool advancedOpen = EditorPrefs.GetBool(advancedKey, false);
            bool newAdvancedOpen = EditorGUILayout.Foldout(advancedOpen,
                Loc.Tr("settings.model.advanced", "Advanced"), true);
            if (newAdvancedOpen != advancedOpen)
                EditorPrefs.SetBool(advancedKey, newAdvancedOpen);
            if (newAdvancedOpen)
            {
                EditorGUI.indentLevel++;
                DrawProtocolSection(store, profile);
                EditorGUILayout.Space(6);
                DrawOverridesSection(store, profile);
                EditorGUI.indentLevel--;
            }

            // --- 底部操作行 ---
            EditorGUILayout.Space(6);
            EditorGUILayout.BeginHorizontal();

            bool prevEnabled = GUI.enabled;
            GUI.enabled = !isActive;
            if (GUILayout.Button(isActive ? Loc.Tr("settings.model.active", "Active") : Loc.Tr("settings.model.activate", "Set as Active"), GUILayout.Width(120)))
            {
                var targetId = profile.id;
                _pendingOps.Add(() => store.SetActive(targetId));
            }
            GUI.enabled = prevEnabled;

            if (GUILayout.Button(Loc.Tr("settings.model.duplicate", "Duplicate"), GUILayout.Width(90)))
            {
                var srcId = profile.id;
                var srcName = profile.displayName;
                _pendingOps.Add(() => DuplicateProfile(store, srcId, srcName));
            }

            GUILayout.FlexibleSpace();

            var origColor = GUI.color;
            GUI.color = new Color(1f, 0.6f, 0.6f);
            if (GUILayout.Button(Loc.Tr("settings.model.delete", "Delete"), GUILayout.Width(80)))
            {
                var pid = profile.id;
                var pname = profile.displayName;
                if (EditorUtility.DisplayDialog(
                    Loc.Tr("settings.model.deleteProfile.title", "Delete Profile"),
                    Loc.Tr("settings.model.deleteProfile.message", "Delete '{0}'? Its stored API key will also be removed.", pname),
                    Loc.Tr("settings.model.delete", "Delete"),
                    Loc.Tr("common.cancel", "Cancel")))
                {
                    _pendingOps.Add(() => store.RemoveProfile(pid));
                }
            }
            GUI.color = origColor;

            EditorGUILayout.EndHorizontal();
        }

        // ── v1.17.0: Protocol Section ──

        private static readonly string[] ApiFormatOptions = { ApiFormats.Auto, ApiFormats.OpenAI, ApiFormats.Anthropic };
        private static readonly string[] DialectOptions =
        {
            OpenAIDialects.Auto, OpenAIDialects.Generic, OpenAIDialects.OpenAI, OpenAIDialects.DeepSeek,
            OpenAIDialects.OpenRouter, OpenAIDialects.LiteLLM, OpenAIDialects.Vllm
        };
        private static readonly string[] AuthSchemeOptions = { AuthSchemes.Auto, AuthSchemes.Bearer, AuthSchemes.XApiKey };
        private static readonly string[] CacheTtlOptions = { "5m", "1h" };

        private void DrawProtocolSection(AgentCoreProviderProfiles store, ProviderProfile profile)
        {
            var pid = profile.id;

            var resolvedFormat = ActiveModelConfig.ResolveApiFormat(profile);
            if (resolvedFormat == ApiFormats.Anthropic)
            {
                var ttl = DrawStringPopup(
                    new GUIContent(Loc.Tr("settings.model.cacheTtl", "Cache TTL"), Loc.Tr("settings.model.cacheTtlHint", "Prompt cache lifetime. 1h costs 2x on cache writes (vs 1.25x) but survives long pauses between turns.")),
                    string.IsNullOrEmpty(profile.cacheTtl) ? "5m" : profile.cacheTtl, CacheTtlOptions);
                if (ttl != null) store.UpdateProfile(pid, p => p.cacheTtl = ttl);
            }
            else
            {
                var dialect = DrawStringPopup(
                    new GUIContent(Loc.Tr("settings.model.dialect", "Dialect"), Loc.Tr("settings.model.dialectHint", "Handles provider-specific compatibility. Use automatic detection unless your gateway requires a specific mode.")),
                    profile.dialect, DialectOptions);
                if (dialect != null) store.UpdateProfile(pid, p => p.dialect = dialect);

                var resolvedDialect = ActiveModelConfig.ResolveDialect(profile);
                if (ModelRegistry.GetFamily(profile.modelName) == ModelFamily.Anthropic
                    && resolvedDialect != OpenAIDialects.OpenRouter && resolvedDialect != OpenAIDialects.LiteLLM)
                {
                    EditorGUILayout.HelpBox(
                        Loc.Tr("settings.model.cacheWarning", "Cache behavior on this gateway is not confirmed. Use reported cache usage rather than the protocol alone to determine cache hits."),
                        MessageType.Warning);
                }
            }

            var auth = DrawStringPopup(
                new GUIContent(Loc.Tr("settings.model.auth", "Auth Header"), Loc.Tr("settings.model.authHint", "Auto remembers authentication verified by a successful connection. Override only for a specific gateway requirement.")),
                profile.authScheme, AuthSchemeOptions);
            if (auth != null) store.UpdateProfile(pid, p => p.authScheme = auth);

            DrawFallbackList(store, profile);
        }

        /// <summary>绘制字符串下拉；值改变时返回新值，否则返回 null。未知值显示为第一个选项。</summary>
        private static string DrawStringPopup(GUIContent label, string current, string[] options)
        {
            int idx = Math.Max(0, Array.IndexOf(options, string.IsNullOrEmpty(current) ? options[0] : current));
            var labels = options.Select(option => option == "auto" ? Loc.Tr("settings.model.auto", "Auto")
                : option == "generic" ? Loc.Tr("settings.model.generic", "Generic")
                : option == "5m" ? Loc.Tr("settings.model.fiveMinutes", "5 minutes")
                : option == "1h" ? Loc.Tr("settings.model.oneHour", "1 hour") : option).ToArray();
            int newIdx = EditorGUILayout.Popup(label, idx, labels);
            return newIdx != idx ? options[newIdx] : null;
        }

        private void DrawFallbackList(AgentCoreProviderProfiles store, ProviderProfile profile)
        {
            var pid = profile.id;
            var current = profile.fallbackProfileIds ?? new List<string>();

            string NameOf(string id) => store.Profiles.FirstOrDefault(p => p?.id == id)?.displayName ?? Loc.Tr("settings.model.missing", "(missing)");

            EditorGUILayout.LabelField(
                new GUIContent(Loc.Tr("settings.model.fallback", "Fallback Profiles"), Loc.Tr("settings.model.fallbackHint", "Tried in order when this profile still fails after retries (rate limit, overload, server error).")),
                new GUIContent(current.Count == 0 ? Loc.Tr("settings.model.none", "(none)") : string.Join(" -> ", current.Select(NameOf))));

            EditorGUI.indentLevel++;
            for (int i = 0; i < current.Count; i++)
            {
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField($"{i + 1}. {NameOf(current[i])}");
                int removeAt = i;
                if (GUILayout.Button(Loc.Tr("settings.model.remove", "Remove"), GUILayout.Width(70)))
                    _pendingOps.Add(() => store.UpdateProfile(pid, p => p.fallbackProfileIds?.RemoveAt(removeAt)));
                EditorGUILayout.EndHorizontal();
            }

            var candidates = store.Profiles.Where(p => p != null && p.id != pid && !current.Contains(p.id)).ToList();
            if (candidates.Count > 0)
            {
                var labels = new List<string> { Loc.Tr("settings.model.addFallback", "Add fallback...") };
                labels.AddRange(candidates.Select(p => string.IsNullOrEmpty(p.displayName) ? Loc.Tr("settings.model.unnamed", "(unnamed)") : p.displayName));
                int pick = EditorGUILayout.Popup(" ", 0, labels.ToArray());
                if (pick > 0)
                {
                    var addId = candidates[pick - 1].id;
                    _pendingOps.Add(() => store.UpdateProfile(pid, p => (p.fallbackProfileIds ??= new List<string>()).Add(addId)));
                }
            }
            EditorGUI.indentLevel--;
        }

        // ── Overrides Section ──

        /// <summary>
        /// Profile 级 Reasoning Effort 存储值（<c>""</c> = 跟随全局默认；其余与
        /// <see cref="ReasoningParamMapper.ToEffortString"/> 保持同一 7 档规范小写名）。
        /// </summary>
        internal static readonly string[] ProfileEffortValues =
        {
            "", "off", "minimal", "low", "medium", "high", "xhigh", "max"
        };

        /// <summary>Profile 级 Reasoning Effort 下拉的本地化展示标签，与 <see cref="ProfileEffortValues"/> 一一对应。</summary>
        internal static string[] GetProfileEffortLabels() => new[]
        {
            Loc.Tr("settings.model.reasoningEffort.auto", "Auto (Global Default)"),
            Loc.Tr("settings.model.reasoningEffort.off", "Off"),
            Loc.Tr("settings.model.reasoningEffort.minimal", "Minimal"),
            Loc.Tr("settings.model.reasoningEffort.low", "Low"),
            Loc.Tr("settings.model.reasoningEffort.medium", "Medium"),
            Loc.Tr("settings.model.reasoningEffort.high", "High"),
            Loc.Tr("settings.model.reasoningEffort.xhigh", "XHigh"),
            Loc.Tr("settings.model.reasoningEffort.max", "Max")
        };

        /// <summary>
        /// 把 profile 存储的 effort 字符串映射到 <see cref="ProfileEffortValues"/> 索引。
        /// 支持大小写与别名（如 <c>"ultra"</c> → <c>"max"</c>）；空或未知值回退到 0（Auto）。
        /// </summary>
        internal static int ResolveProfileEffortIndex(string rawValue)
        {
            if (string.IsNullOrWhiteSpace(rawValue)) return 0;
            var level = ReasoningParamMapper.ParseLevel(rawValue);
            if (level == ReasoningParamMapper.ReasoningLevel.Auto) return 0;
            int idx = Array.IndexOf(ProfileEffortValues, ReasoningParamMapper.ToEffortString(level));
            return idx < 0 ? 0 : idx;
        }

        /// <summary>
        /// 当 profile 已填模型且所选 effort 会在发请求时被 <see cref="ReasoningParamMapper.ResolveEffectivePlan"/>
        /// 吸附/夹断时，返回一条提示文本；无需提示时返回 null。
        /// </summary>
        internal static string GetProfileEffortClampHint(
            string endpoint,
            string modelName,
            string effortVal,
            bool enableReasoningOutput,
            string dialect = null)
        {
            if (string.IsNullOrWhiteSpace(modelName) || string.IsNullOrWhiteSpace(effortVal))
                return null;

            var plan = ReasoningParamMapper.ResolveEffectivePlan(
                ReasoningParamMapper.ReasoningLevel.Auto,
                effortVal,
                enableReasoningOutput,
                endpoint,
                modelName,
                null,
                dialect);

            if (!plan.WasClamped) return null;

            return Loc.Tr(
                "settings.model.reasoningEffort.clampedHint",
                "Current model '{0}' does not support '{1}'; requests will automatically adapt to '{2}'.",
                modelName,
                ReasoningParamMapper.ToEffortString(plan.RequestedLevel),
                ReasoningParamMapper.ToEffortString(plan.EffectiveLevel));
        }

        private void DrawOverridesSection(AgentCoreProviderProfiles store, ProviderProfile profile)
        {
            EditorGUI.indentLevel++;

            // Temperature
            EditorGUI.BeginChangeCheck();
            var overrideTemp = EditorGUILayout.Toggle(
                new GUIContent(
                    Loc.Tr("settings.model.overrideTemperature", "Override Temperature"),
                    Loc.Tr("settings.model.overrideTemperatureTooltip", "If off, uses global default from AgentCoreSettings.")),
                profile.overrideTemperature);
            float tempVal = profile.temperature;
            if (overrideTemp)
            {
                tempVal = EditorGUILayout.Slider(Loc.Tr("settings.model.temperature", "Temperature"), tempVal, 0f, 2f);
            }
            if (EditorGUI.EndChangeCheck())
            {
                store.UpdateProfile(profile.id, p =>
                {
                    p.overrideTemperature = overrideTemp;
                    if (overrideTemp) p.temperature = tempVal;
                });
            }

            // MaxTokens
            EditorGUI.BeginChangeCheck();
            var overrideMax = EditorGUILayout.Toggle(Loc.Tr("settings.model.overrideMaxTokens", "Override MaxTokens"), profile.overrideMaxTokens);
            int maxVal = profile.maxTokens;
            if (overrideMax)
            {
                maxVal = EditorGUILayout.IntField(Loc.Tr("settings.model.maxTokens", "Max Tokens"), maxVal);
            }
            if (EditorGUI.EndChangeCheck())
            {
                store.UpdateProfile(profile.id, p =>
                {
                    p.overrideMaxTokens = overrideMax;
                    if (overrideMax) p.maxTokens = maxVal;
                });
            }

            // Reasoning
            EditorGUI.BeginChangeCheck();
            var overrideReason = EditorGUILayout.Toggle(Loc.Tr("settings.model.overrideReasoning", "Override Reasoning"), profile.overrideReasoning);
            string effortVal = profile.reasoningEffort ?? "";
            int reasonMaxVal = profile.reasoningMaxTokens;
            bool enableReasoningOut = profile.enableReasoningOutput;
            if (overrideReason)
            {
                int currentEffortIdx = ResolveProfileEffortIndex(effortVal);
                int newEffortIdx = EditorGUILayout.Popup(
                    Loc.Tr("settings.model.reasoningEffort", "Reasoning Effort"),
                    currentEffortIdx,
                    GetProfileEffortLabels());
                if (newEffortIdx != currentEffortIdx)
                {
                    effortVal = ProfileEffortValues[newEffortIdx];
                }

                string effectiveModel = store.GetEffectiveModelName(profile);
                string clampHint = GetProfileEffortClampHint(
                    profile.endpoint,
                    effectiveModel,
                    effortVal,
                    enableReasoningOut,
                    ActiveModelConfig.ResolveDialect(profile));
                if (!string.IsNullOrEmpty(clampHint))
                {
                    EditorGUILayout.HelpBox(clampHint, MessageType.Info);
                }

                reasonMaxVal = EditorGUILayout.IntField(Loc.Tr("settings.model.reasoningMaxTokens", "Reasoning MaxTokens"), reasonMaxVal);
                enableReasoningOut = EditorGUILayout.Toggle(Loc.Tr("settings.model.enableReasoningOutput", "Enable Reasoning Output"), enableReasoningOut);
            }
            if (EditorGUI.EndChangeCheck())
            {
                store.UpdateProfile(profile.id, p =>
                {
                    p.overrideReasoning = overrideReason;
                    if (overrideReason)
                    {
                        p.reasoningEffort = effortVal;
                        p.reasoningMaxTokens = reasonMaxVal;
                        p.enableReasoningOutput = enableReasoningOut;
                    }
                });
            }

            // ExtraRequestBody
            EditorGUI.BeginChangeCheck();
            EditorGUILayout.LabelField(new GUIContent(
                Loc.Tr("settings.model.extraRequestBody", "Extra Request Body (JSON)"),
                Loc.Tr("settings.model.extraRequestBodyTooltip", "Empty = fallthrough to global default. Non-empty = merged into request body.")));
            var newExtra = EditorGUILayout.TextArea(profile.extraRequestBody ?? "", GUILayout.MinHeight(40));
            if (EditorGUI.EndChangeCheck())
            {
                store.UpdateProfile(profile.id, p => p.extraRequestBody = newExtra);
            }

            EditorGUI.indentLevel--;
        }

        // ── Model Selector（per-profile 缓存）──

        /// <summary>
        /// 模型选择经 <see cref="AgentCoreProviderProfiles.SetUserModel"/> 保存到本地文件，与 chat 面板的模型下拉同语义。
        /// 只在用户实际改动时写入：服务端列表里没有当前模型时把它列在首位，而不是自动改成列表第一项。
        /// </summary>
        private void DrawModelSelector(AgentCoreSettingsContext context, AgentCoreProviderProfiles store, ProviderProfile profile)
        {
            var models = GetAvailableModels(context, profile.id);
            var effective = store.GetEffectiveModelName(profile) ?? "";

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.PrefixLabel(new GUIContent(Loc.Tr("settings.model.model", "Model"), Loc.Tr("settings.model.modelHint", "LLM model name (click Refresh to fetch from server)")));

            if (models.Count > 0)
            {
                var options = new List<string>(models);
                if (!options.Contains(effective))
                    options.Insert(0, effective);
                var currentIndex = Math.Max(0, options.IndexOf(effective));
                var labels = options.Select(m => string.IsNullOrEmpty(m) ? Loc.Tr("settings.model.notSelected", "(none selected)") : m).ToArray();

                var newIndex = EditorGUILayout.Popup(currentIndex, labels);
                if (newIndex != currentIndex)
                {
                    var pickedModel = options[newIndex];
                    store.SetUserModel(profile.id, pickedModel);
                }
            }
            else
            {
                EditorGUI.BeginChangeCheck();
                var newModel = EditorGUILayout.DelayedTextField(effective);
                if (EditorGUI.EndChangeCheck())
                {
                    store.SetUserModel(profile.id, newModel);
                }
            }

            var fetchRunningKey = FetchRunningKeyPrefix + profile.id;
            GUI.enabled = !IsRunning(context, fetchRunningKey);
            if (GUILayout.Button(IsRunning(context, fetchRunningKey) ? "..." : Loc.Tr("settings.model.refresh", "Refresh"), GUILayout.Width(72)))
            {
                FetchModels(context, profile);
            }
            GUI.enabled = true;

            EditorGUILayout.EndHorizontal();

        }

        // ── Connection Actions ──

        private void DrawConnectionActions(AgentCoreSettingsContext context, ProviderProfile profile)
        {
            var testRunningKey = TestRunningKeyPrefix + profile.id;
            EditorGUILayout.BeginHorizontal();
            GUI.enabled = !IsRunning(context, testRunningKey);
            if (GUILayout.Button(IsRunning(context, testRunningKey) ? Loc.Tr("settings.model.testing", "Testing...") : Loc.Tr("settings.model.test", "Test Connection"), GUILayout.Width(140)))
            {
                TestConnection(context, profile);
            }
            GUI.enabled = true;

            // 刷新 + 测试状态统一显示在 Test Connection 按钮右侧（与 vision 卡片同款：内联、不换行、不占上下布局）
            context.Ui.DrawStatusLabel(
                context.State.GetStatusMessage(FetchStatusKeyPrefix + profile.id),
                context.State.GetStatusLevel(FetchStatusKeyPrefix + profile.id),
                miniLabel: true);
            context.Ui.DrawStatusLabel(
                LocalizeConnectionStatus(context.State.GetStatusMessage(TestStatusKeyPrefix + profile.id)),
                context.State.GetStatusLevel(TestStatusKeyPrefix + profile.id),
                miniLabel: true);
            GUILayout.FlexibleSpace();
            EditorGUILayout.EndHorizontal();
        }

        private static string LocalizeConnectionStatus(string message)
        {
            if (string.IsNullOrEmpty(message)) return message;
            bool failed = message.StartsWith("[FAIL] ", StringComparison.Ordinal);
            var detail = failed ? message.Substring(7) : message;
            string key = detail switch
            {
                "No model profile configured." => "settings.model.connection.noProfile",
                "Select a model before verifying the connection." => "settings.model.connection.selectModel",
                "Enter a valid HTTP(S) endpoint." => "settings.model.connection.invalidUrl",
                "Connection not verified. Check the endpoint, model and API key, or select API Format manually." => "settings.model.connection.unverified",
                "Testing..." => "settings.model.testing",
                _ => detail
            };
            var text = Loc.Tr(key, detail);
            var match = System.Text.RegularExpressions.Regex.Match(detail,
                @"^Connection not verified: service returned HTTP (\d{3})\. Retry later\.$");
            if (match.Success)
                text = Loc.Tr("settings.model.connection.serviceError", "Service returned HTTP {0}. Connection not verified; retry later.", match.Groups[1].Value);
            return failed ? Loc.Tr("settings.model.connection.failed", "Connection failed: {0}", text) : text;
        }

        // ── 底部：Add Profile ──

        private void DrawAddProfileButton(AgentCoreSettingsContext context, AgentCoreProviderProfiles store)
        {
            if (GUILayout.Button(Loc.Tr("settings.model.addProfile", "+ Add Profile"), GUILayout.Height(24)))
            {
                var name = EditorInputDialog.Show(
                    Loc.Tr("settings.model.addProfile.title", "Add Profile"),
                    Loc.Tr("settings.model.addProfile.prompt", "New profile display name:"),
                    Loc.Tr("settings.model.addProfile.default", "New Profile"));
                if (!string.IsNullOrWhiteSpace(name))
                {
                    _pendingOps.Add(() =>
                    {
                        var p = ProviderProfile.Create(name);
                        store.AddProfile(p);
                        // 新建 profile 默认打开其 foldout, 方便用户立即编辑
                        EditorPrefs.SetBool(FoldoutOpenKeyPrefix + p.id, true);
                    });
                }
            }
        }

        // ── Self-Challenge 卡片（v1.5.0+ 保留）──

        private void DrawSelfChallengeCard(AgentCoreSettingsContext context)
        {
            var settings = context.Settings;
            context.Ui.DrawCard(
                Loc.Tr("settings.model.selfChallenge.title", "Self-Challenge"),
                Loc.Tr(
                    "settings.model.selfChallenge.description",
                    "Have the agent challenge its own understanding before responding and self-review before output. Slightly increases latency and token usage but reduces misunderstanding and hallucination. Enabled by default."),
                () =>
                {
                    EditorGUI.BeginChangeCheck();

                    settings.selfChallengeEnabled = EditorGUILayout.Toggle(
                        new GUIContent(
                            Loc.Tr("settings.model.selfChallenge.enable", "Enable Self-Challenge"),
                            Loc.Tr("settings.model.selfChallenge.enableTooltip", "When enabled, the agent challenges its understanding of your request before acting and self-reviews before output.")),
                        settings.selfChallengeEnabled);

                    bool prevEnabled = GUI.enabled;
                    GUI.enabled = settings.selfChallengeEnabled;
                    settings.selfChallengeEscapeEnabled = EditorGUILayout.Toggle(
                        new GUIContent(
                            Loc.Tr("settings.model.selfChallenge.skipAdvanced", "Skip for Advanced Models"),
                            Loc.Tr("settings.model.selfChallenge.skipAdvancedTooltip", "Advanced models with native reasoning (e.g. Claude Opus, o-series, GPT-5) skip Self-Challenge to avoid duplicate thinking cost.")),
                        settings.selfChallengeEscapeEnabled);
                    GUI.enabled = prevEnabled;

                    if (EditorGUI.EndChangeCheck())
                    {
                        settings.SaveSettings();
                    }
                });
        }

        // ── 结构性操作实现 ──

        private void DuplicateProfile(AgentCoreProviderProfiles store, string sourceId, string sourceName)
        {
            var src = store.FindById(sourceId);
            if (src == null) return;

            var copy = ProviderProfile.Create($"{sourceName} (copy)");
            copy.apiFormat = src.apiFormat;
            copy.dialect = src.dialect;
            copy.cacheTtl = src.cacheTtl;
            copy.authScheme = src.authScheme;
            copy.fallbackProfileIds = src.fallbackProfileIds == null ? new List<string>() : new List<string>(src.fallbackProfileIds);
            copy.endpoint = src.endpoint;
            copy.modelName = store.GetEffectiveModelName(src) ?? "";
            copy.overrideTemperature = src.overrideTemperature;
            copy.temperature = src.temperature;
            copy.overrideMaxTokens = src.overrideMaxTokens;
            copy.maxTokens = src.maxTokens;
            copy.overrideReasoning = src.overrideReasoning;
            copy.reasoningEffort = src.reasoningEffort;
            copy.reasoningMaxTokens = src.reasoningMaxTokens;
            copy.enableReasoningOutput = src.enableReasoningOutput;
            copy.extraRequestBody = src.extraRequestBody;

            store.AddProfile(copy);
            // 一并复制 apiKey，让副本可直接使用
            var srcKey = SecureKeyStorage.GetProfileApiKey(sourceId);
            if (!string.IsNullOrEmpty(srcKey))
                SecureKeyStorage.SetProfileApiKey(copy.id, srcKey);
            EditorPrefs.SetBool(FoldoutOpenKeyPrefix + copy.id, true);
        }

        // ── Async Fetch / Test ──

        private void FetchModels(AgentCoreSettingsContext context, ProviderProfile profile)
        {
            var runningKey = FetchRunningKeyPrefix + profile.id;
            var statusKey = FetchStatusKeyPrefix + profile.id;
            SetRunning(context, runningKey, true);
            context.State.SetStatus(statusKey, Loc.Tr("settings.model.fetchingModels", "Fetching models..."), SettingsStatusLevel.Loading);

            var endpoint = profile.endpoint;
            var apiKey = SecureKeyStorage.GetProfileApiKey(profile.id);
            var profileId = profile.id;

            AsyncHelper.RunAsync(async () =>
            {
                try
                {
                    var models = await _service.FetchModelsAsync(profile, apiKey);
                    AsyncHelper.RunOnMainThread(() =>
                    {
                        context.State.StringValues[AvailableModelsKeyPrefix + profileId] =
                            string.Join("\n", models ?? new List<string>());
                        ProviderModelCatalog.Set(profileId, models ?? new List<string>());
                        context.State.SetStatus(
                            statusKey,
                            (models != null && models.Count > 0)
                                ? Loc.Tr("settings.model.foundModels", "[OK] Found {0} models", models.Count)
                                : Loc.Tr("settings.model.noModelsReturned", "[OK] No models returned"),
                            SettingsStatusLevel.Success);
                        SetRunning(context, runningKey, false);
                    });
                }
                catch (Exception ex)
                {
                    AsyncHelper.RunOnMainThread(() =>
                    {
                        context.State.SetStatus(statusKey, $"[FAIL] {ex.Message}", SettingsStatusLevel.Error);
                        SetRunning(context, runningKey, false);
                    });
                }
            });
        }

        private void TestConnection(AgentCoreSettingsContext context, ProviderProfile profile)
        {
            var runningKey = TestRunningKeyPrefix + profile.id;
            var statusKey = TestStatusKeyPrefix + profile.id;
            SetRunning(context, runningKey, true);
            context.State.SetStatus(statusKey, Loc.Tr("settings.model.testing", "Testing..."), SettingsStatusLevel.Loading);

            var endpoint = profile.endpoint;
            var apiKey = SecureKeyStorage.GetProfileApiKey(profile.id);

            AsyncHelper.RunAsync(async () =>
            {
                try
                {
                    var message = await _service.TestConnectionAsync(profile, apiKey);
                    AsyncHelper.RunOnMainThread(() =>
                    {
                        context.State.SetStatus(statusKey, message, SettingsStatusLevel.Success);
                        SetRunning(context, runningKey, false);
                    });
                }
                catch (Exception ex)
                {
                    AsyncHelper.RunOnMainThread(() =>
                    {
                        context.State.SetStatus(statusKey, $"[FAIL] {ex.Message}", SettingsStatusLevel.Error);
                        SetRunning(context, runningKey, false);
                    });
                }
            });
        }

        // ── Helpers ──

        private static List<string> GetAvailableModels(AgentCoreSettingsContext context, string profileId)
        {
            var key = AvailableModelsKeyPrefix + profileId;
            if (!context.State.StringValues.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw))
                return new List<string>();
            return new List<string>(raw.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries));
        }

        private static bool IsRunning(AgentCoreSettingsContext context, string key)
            => context.State.RunningTasks.Contains(key);

        private static void SetRunning(AgentCoreSettingsContext context, string key, bool running)
        {
            if (running) context.State.RunningTasks.Add(key);
            else context.State.RunningTasks.Remove(key);
        }

        // ── Vision Model 卡片（v1.15.0：独立单一配置，不可热切换）──

        private void DrawVisionModelCard(AgentCoreSettingsContext context)
        {
            var settings = context.Settings;
            context.Ui.DrawCard(
                Loc.Tr("settings.model.vision.title", "Vision Model"),
                Loc.Tr(
                    "settings.model.vision.description",
                    "Optional vision-capable model (independent of the main model profile). Lets the agent capture Game/Scene View and get a text description to self-correct its visual work. Disabled by default. Not hot-swappable — a single fixed configuration save and apply."),
                () =>
                {
                    EditorGUI.BeginChangeCheck();

                    bool wasEnabled = settings.visionEnabled;
                    settings.visionEnabled = EditorGUILayout.Toggle(
                        new GUIContent(
                            Loc.Tr("settings.model.vision.enable", "Enable Vision Model"),
                            Loc.Tr("settings.model.vision.enableTooltip", "When enabled, vision_analyze tool is available to the agent (capture Game/Scene View → vision model text description).")),
                        settings.visionEnabled);

                    // 启用瞬间 false→true 且 model 仍空 → 自动 fetch baseURL 列表取第一个模型。
                    // （v1.15.2 起不写死模型名，取服务端第一个；见 VisionModelConfig.EnsureDefaultWithAutoModelAsync）
                    if (!wasEnabled && settings.visionEnabled && string.IsNullOrWhiteSpace(settings.visionModel))
                    {
                        AsyncHelper.RunAsync(async () => await VisionModelConfig.EnsureDefaultWithAutoModelAsync());
                    }

                    bool prevEnabled = GUI.enabled;
                    GUI.enabled = prevEnabled && settings.visionEnabled;
                    settings.visionEndpoint = EditorGUILayout.TextField(
                        new GUIContent(
                            Loc.Tr("settings.model.endpoint", "Endpoint"),
                            Loc.Tr("settings.model.vision.endpointTooltip", "Vision model OpenAI-compatible base URL (independent from main model).")),
                        settings.visionEndpoint ?? "");

                    DrawVisionApiKeyField();

                    // Model 选择: 有刷新出的列表 → Popup(选即写回), 否则 → TextField(手输)。与主模型 DrawModelSelector 同款"二选一", 不并列两个控件。
                    EditorGUILayout.BeginHorizontal();
                    EditorGUILayout.PrefixLabel(new GUIContent(
                        Loc.Tr("settings.model.model", "Model"),
                        Loc.Tr("settings.model.vision.modelTooltip", "Vision-capable model name. When a fetched list is available you pick from the dropdown (writes back immediately); otherwise type it manually.")));
                    if (_visionModels.Count > 0)
                    {
                        var currentIdx = _visionModels.FindIndex(m =>
                            string.Equals(m, settings.visionModel?.Trim(), StringComparison.OrdinalIgnoreCase));
                        if (currentIdx < 0) currentIdx = 0;
                        int pickedIdx = EditorGUILayout.Popup(currentIdx, _visionModels.ToArray());
                        if (pickedIdx >= 0 && pickedIdx < _visionModels.Count &&
                            !string.Equals(_visionModels[pickedIdx], settings.visionModel?.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            settings.visionModel = _visionModels[pickedIdx];
                            // 选中即保存（与主模型 DrawModelSelector 的 picked→UpdateProfile 同语义），
                            // 不依赖外层 EndChangeCheck 的隐式触发，确保切换后立刻落盘生效。
                            settings.SaveSettings();
                        }
                    }
                    else
                    {
                        // 手输: 直接赋值, 由卡片外层 EndChangeCheck(见下)统一 SaveSettings。
                        settings.visionModel = EditorGUILayout.TextField(settings.visionModel ?? "");
                    }
                    GUI.enabled = prevEnabled && settings.visionEnabled && !_visionFetchRunning;
                    if (GUILayout.Button(_visionFetchRunning ? "..." : Loc.Tr("settings.model.vision.refreshModels", "Refresh Models"), GUILayout.MinWidth(120)))
                    {
                        TriggerVisionFetchModels(settings);
                    }
                    GUI.enabled = prevEnabled;
                    EditorGUILayout.EndHorizontal();

                    if (EditorGUI.EndChangeCheck())
                    {
                        settings.SaveSettings();
                    }

                    // Test Connection（刷新/测试状态内联显示在本行右侧, 与主模型 Provider Profiles 同款, 不换行不占上下布局）
                    EditorGUILayout.BeginHorizontal();
                    GUI.enabled = prevEnabled && settings.visionEnabled && !_visionTestRunning;
                    if (GUILayout.Button(_visionTestRunning ? Loc.Tr("settings.model.testing", "Testing...") : Loc.Tr("settings.model.test", "Test Connection"), GUILayout.Width(150)))
                    {
                        TriggerVisionTestConnection(settings);
                    }
                    GUI.enabled = prevEnabled;
                    context.Ui.DrawStatusLabel(_visionFetchStatus, VisionStatusLevel(_visionFetchStatus, _visionFetchRunning), miniLabel: true);
                    context.Ui.DrawStatusLabel(_visionTestStatus, VisionStatusLevel(_visionTestStatus, _visionTestRunning), miniLabel: true);
                    GUILayout.FlexibleSpace();
                    EditorGUILayout.EndHorizontal();
                });
        }

        private void DrawVisionApiKeyField()
        {
            // 首次绘制: 若已存 key, 显示掩码占位; 未存则空。
            if (_visionApiKeyInput == null)
            {
                _visionApiKeyInput = SecureKeyStorage.HasVisionApiKey() ? "••••••••" : "";
                _visionApiKeyDirty = false;
            }

            string display = _visionApiKeyInput;
            var newInput = EditorGUILayout.PasswordField(
                new GUIContent(
                    Loc.Tr("settings.ui.apiKey", "API Key"),
                    Loc.Tr("settings.model.vision.apiKeyTooltip", "Vision model API key (optional — some local vision servers are keyless). Stored per-user, never committed.")),
                display);

            if (newInput != display)
            {
                _visionApiKeyInput = newInput;
                _visionApiKeyDirty = true;

                // 用户在掩码上输入新值(或清空): 立即写入 SecureKeyStorage。
                // 占位串(••••••••)保持已存 key 不变; 换成了任意其他新值则覆盖/清除。
                string stored = SecureKeyStorage.GetVisionApiKey();
                if (!string.Equals(newInput, "••••••••", StringComparison.Ordinal) && newInput != stored)
                {
                    if (string.IsNullOrEmpty(newInput))
                    {
                        if (SecureKeyStorage.HasVisionApiKey()) SecureKeyStorage.DeleteVisionApiKey();
                    }
                    else
                    {
                        SecureKeyStorage.SetVisionApiKey(newInput);
                    }
                }
            }
        }

        private void TriggerVisionFetchModels(AgentCoreSettings settings)
        {
            if (string.IsNullOrWhiteSpace(settings.visionEndpoint))
            {
                _visionFetchStatus = Loc.Tr("settings.model.vision.endpointRequiredFetch", "[FAIL] Enter a Vision Endpoint first, then Refresh Models.");
                return;
            }
            var endpoint = settings.visionEndpoint.Trim();
            var apiKey = SecureKeyStorage.GetVisionApiKey();
            _visionFetchRunning = true;
            _visionFetchStatus = Loc.Tr("settings.model.fetchingModels", "Fetching models...");

            AsyncHelper.RunAsync(async () =>
            {
                try
                {
                    var models = await _service.FetchModelsAsync(endpoint, apiKey);
                    AsyncHelper.RunOnMainThread(() =>
                    {
                        _visionModels.Clear();
                        if (models != null) _visionModels.AddRange(models);
                        _visionFetchStatus = (models != null && models.Count > 0)
                            ? Loc.Tr("settings.model.foundModels", "[OK] Found {0} models", models.Count)
                            : Loc.Tr("settings.model.vision.endpointReachableNoModels", "[OK] Endpoint reachable, but returned no models.");
                        _visionFetchRunning = false;
                    });
                }
                catch (Exception ex)
                {
                    AsyncHelper.RunOnMainThread(() =>
                    {
                        _visionFetchStatus = $"[FAIL] {ex.Message}";
                        _visionFetchRunning = false;
                    });
                }
            });
        }

        private void TriggerVisionTestConnection(AgentCoreSettings settings)
        {
            if (string.IsNullOrWhiteSpace(settings.visionEndpoint))
            {
                _visionTestStatus = Loc.Tr("settings.model.vision.endpointRequiredTest", "[FAIL] Enter a Vision Endpoint first, then Test Connection.");
                return;
            }
            var endpoint = settings.visionEndpoint.Trim();
            var apiKey = SecureKeyStorage.GetVisionApiKey();
            _visionTestRunning = true;
            _visionTestStatus = Loc.Tr("settings.model.testing", "Testing...");

            AsyncHelper.RunAsync(async () =>
            {
                try
                {
                    var message = await _service.TestConnectionAsync(endpoint, apiKey);
                    AsyncHelper.RunOnMainThread(() =>
                    {
                        _visionTestStatus = message;
                        _visionTestRunning = false;
                    });
                }
                catch (Exception ex)
                {
                    AsyncHelper.RunOnMainThread(() =>
                    {
                        _visionTestStatus = $"[FAIL] {ex.Message}";
                        _visionTestRunning = false;
                    });
                }
            });
        }

        /// <summary>
        /// 把 vision 刷新/测试的本地状态字符串 + 运行标记映射为 <see cref="SettingsStatusLevel"/>，
        /// 供 <see cref="AgentCoreSettingsUi.DrawStatusLabel"/> 着色。对齐主模型 Provider Profiles 的状态级语义：
        /// 运行中=Loading，[FAIL]=Error，[OK]=Success，空/其他=None。
        /// </summary>
        private static SettingsStatusLevel VisionStatusLevel(string status, bool running)
        {
            if (running)
                return SettingsStatusLevel.Loading;
            if (string.IsNullOrEmpty(status))
                return SettingsStatusLevel.None;
            if (status.StartsWith("[FAIL]", StringComparison.Ordinal) || status.StartsWith("[失败]", StringComparison.Ordinal))
                return SettingsStatusLevel.Error;
            if (status.StartsWith("[OK]", StringComparison.Ordinal) || status.StartsWith("[成功]", StringComparison.Ordinal))
                return SettingsStatusLevel.Success;
            return SettingsStatusLevel.None;
        }
    }
}
