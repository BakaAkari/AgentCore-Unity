using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using AgentCore.Editor.L10n;
using AgentCore.Editor.LLM;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace AgentCore.Editor.UI.Components
{
    /// <summary>
    /// Context usage visualization panel.
    /// Displays token usage, compression statistics, budget allocation, persistent LLM usage across time windows,
    /// reliability indicators (estimated calls &amp; degraded persistence warnings), and one-click context compaction.
    /// </summary>
    /// <remarks>
    /// v1.9.0+: 所有可见文本走 L10n. 订阅 <see cref="LanguageManager.LanguageChanged"/>,
    /// 语言切换时用最近一次的 budget 重绘 (标签 + 数值一起刷新).
    /// v1.23.0+: 支持 Session / 1d / 7d / 30d / 90d 周期切换与折叠状态持久化（EditorPrefs），
    /// 并订阅 <see cref="UsageLedger.OnChanged"/> 在清空历史、重置会话、切换会话与重载后实时刷新。
    /// v1.24.0+: 增加估算用量（≈）标识与持久化降级提示条，以及顶部/内容区一键压缩上下文按钮与结果反馈。
    /// </remarks>
    public class ContextUsagePanel : VisualElement
    {
        #region Constants & EditorPrefs Keys
        internal const string SelectedWindowPrefKey = "AgentCore.ContextUsage.SelectedWindow";
        internal const string CollapsedPrefKey = "AgentCore.ContextUsage.Collapsed";
        internal const float HighUsageCompactWarnThreshold = 0.65f;

        private static readonly UsageWindow[] PeriodWindows =
        {
            UsageWindow.Session,
            UsageWindow.Today,
            UsageWindow.Days7,
            UsageWindow.Days30,
            UsageWindow.Days90,
        };
        #endregion

        #region USS Class Names
        private const string UssClassName = "context-usage-panel";
        private const string HeaderClassName = "context-usage-panel__header";
        private const string ContentClassName = "context-usage-panel__content";
        private const string ProgressBarClassName = "context-usage-panel__progress-bar";
        private const string ProgressFillClassName = "context-usage-panel__progress-fill";
        private const string StatsRowClassName = "context-usage-panel__stats-row";
        private const string StatLabelClassName = "context-usage-panel__stat-label";
        private const string StatValueClassName = "context-usage-panel__stat-value";
        private const string CompressionBadgeClassName = "context-usage-panel__compression-badge";
        private const string CollapsedClassName = "context-usage-panel--collapsed";
        private const string PeriodRowClassName = "context-usage-panel__period-row";
        private const string PeriodButtonsClassName = "context-usage-panel__period-buttons";
        private const string PeriodButtonClassName = "context-usage-panel__period-btn";
        private const string PeriodButtonActiveClassName = "context-usage-panel__period-btn--active";
        private const string PersistenceWarningClassName = "context-usage-panel__persistence-warning";
        private const string CompactHeaderButtonClassName = "context-usage-panel__compact-header-btn";
        private const string CompactRowClassName = "context-usage-panel__compact-row";
        private const string CompactButtonClassName = "context-usage-panel__compact-btn";
        internal const string CompactWarnClassName = "context-usage-panel__compact-btn--warn";
        private const string CompactHintClassName = "context-usage-panel__compact-hint";
        private const string CompactFeedbackClassName = "context-usage-panel__compact-feedback";
        private const string CompactFeedbackErrorClassName = "context-usage-panel__compact-feedback--error";
        #endregion

        #region Events
        /// <summary>Raised when the user clicks either the header or content one-click context compaction button.</summary>
        public event Action CompactRequested;
        #endregion

        #region UI Elements
        private readonly VisualElement _header;
        private readonly Label _headerLabel;
        private readonly Label _toggleIndicator;
        private readonly VisualElement _content;
        private readonly VisualElement _progressBar;
        private readonly VisualElement _progressFill;
        private readonly Label _usageLabel;
        private readonly Label _tokenAllocationLabel; // label 部分 (前缀), 用 Loc 本地化
        private readonly Label _tokenCountLabel;      // value 部分 (数字), 用 Loc format
        private readonly Label _compressionRowLabel;  // label 部分
        private readonly Label _compressionStatsLabel;// value 部分
        private readonly Label _compressionBadgeLabel;
        private readonly VisualElement _compressionBadge;
        private readonly Label _headerUsageLabel;     // v1.17.0: 折叠时也可见的缓存命中 / 费用摘要
        private readonly Button _headerCompactButton; // v1.24.0: 头部右侧一键压缩胶囊
        private readonly Label _periodRowLabel;
        private readonly Dictionary<UsageWindow, Button> _periodButtons = new Dictionary<UsageWindow, Button>();
        private readonly Label _llmUsageRowLabel;
        private readonly Label _llmUsageValueLabel;
        private readonly Label _lastCallRowLabel;
        private readonly Label _lastCallValueLabel;
        private readonly VisualElement _persistenceWarningBanner;
        private readonly Label _persistenceWarningLabel;
        private readonly Button _contentCompactButton;
        private readonly Label _compactHintLabel;
        private readonly Label _compactFeedbackLabel;
        private bool _usageRefreshQueued;
        #endregion

        #region State
        private bool _isCollapsed = true;
        private UsageWindow _selectedWindow = UsageWindow.Session;
        private Core.ContextBudgetInfo _currentBudget;
        private readonly string _selectedWindowPrefKey;
        private readonly string _collapsedPrefKey;
        private bool _canCompact;
        private bool _isCompressing;
        private string _compactDisabledTooltip;
        #endregion

        #region Factory
        /// <summary>
        /// Creates a new ContextUsagePanel instance.
        /// </summary>
        public new class UxmlFactory : UxmlFactory<ContextUsagePanel, UxmlTraits> { }

        public new class UxmlTraits : VisualElement.UxmlTraits { }
        #endregion

        #region Constructor
        public ContextUsagePanel()
            : this(SelectedWindowPrefKey, CollapsedPrefKey)
        {
        }

        internal ContextUsagePanel(string selectedWindowPrefKey, string collapsedPrefKey)
        {
            _selectedWindowPrefKey = string.IsNullOrEmpty(selectedWindowPrefKey)
                ? SelectedWindowPrefKey
                : selectedWindowPrefKey;
            _collapsedPrefKey = string.IsNullOrEmpty(collapsedPrefKey)
                ? CollapsedPrefKey
                : collapsedPrefKey;

            AddToClassList(UssClassName);

            // Header (整个 header 都可点击展开/收起,cursor + hover 由 USS 定义)
            _header = new VisualElement();
            _header.AddToClassList(HeaderClassName);
            _header.RegisterCallback<ClickEvent>(OnHeaderClick);

            _headerLabel = new Label(Loc.Tr("contextUsage.header", "上下文使用情况"));
            _header.Add(_headerLabel);

            _headerUsageLabel = new Label();
            _headerUsageLabel.AddToClassList(StatValueClassName);
            _headerUsageLabel.style.flexGrow = 1;
            _headerUsageLabel.style.unityTextAlign = TextAnchor.MiddleRight;
            _headerUsageLabel.style.marginRight = 6;
            _header.Add(_headerUsageLabel);

            // v1.24.0: 头部右侧一键压缩胶囊（位于 _headerUsageLabel 与 _toggleIndicator 之间）
            _headerCompactButton = new Button(OnCompactButtonClicked);
            _headerCompactButton.name = "context-usage-compact-header-btn";
            _headerCompactButton.AddToClassList(CompactHeaderButtonClassName);
            _headerCompactButton.RegisterCallback<ClickEvent>(evt => evt.StopPropagation());
            _header.Add(_headerCompactButton);

            // 展开/收起指示符 (只是视觉指示,不再是可独立点击的 Button)
            _toggleIndicator = new Label("v");
            _toggleIndicator.AddToClassList("context-usage-panel__toggle-indicator");
            _header.Add(_toggleIndicator);

            Add(_header);

            // Inline compaction feedback banner (sibling of _content so feedback stays visible even when collapsed)
            _compactFeedbackLabel = new Label();
            _compactFeedbackLabel.name = "context-usage-compact-feedback";
            _compactFeedbackLabel.AddToClassList(CompactFeedbackClassName);
            _compactFeedbackLabel.style.display = DisplayStyle.None;
            Add(_compactFeedbackLabel);

            // Content
            _content = new VisualElement();
            _content.AddToClassList(ContentClassName);

            // Progress bar
            _progressBar = new VisualElement();
            _progressBar.AddToClassList(ProgressBarClassName);

            _progressFill = new VisualElement();
            _progressFill.AddToClassList(ProgressFillClassName);
            _progressBar.Add(_progressFill);

            _content.Add(_progressBar);

            // Usage label
            _usageLabel = new Label();
            _usageLabel.AddToClassList(StatLabelClassName);
            _content.Add(_usageLabel);

            // Token count details
            var tokenRow = CreateStatsRow(out _tokenAllocationLabel, out _tokenCountLabel);
            _content.Add(tokenRow);

            // Compression stats
            var compressionRow = CreateStatsRow(out _compressionRowLabel, out _compressionStatsLabel);
            _content.Add(compressionRow);

            // v1.23.0: 周期选择器（Session | 1d | 7d | 30d | 90d）
            var periodRow = new VisualElement();
            periodRow.AddToClassList(PeriodRowClassName);

            _periodRowLabel = new Label();
            _periodRowLabel.AddToClassList(StatLabelClassName);
            periodRow.Add(_periodRowLabel);

            var periodButtonsContainer = new VisualElement();
            periodButtonsContainer.AddToClassList(PeriodButtonsClassName);
            for (var i = 0; i < PeriodWindows.Length; i++)
            {
                var window = PeriodWindows[i];
                var captured = window;
                var button = new Button(() => SetSelectedWindow(captured));
                button.AddToClassList(PeriodButtonClassName);
                button.name = $"context-usage-period-{window}";
                _periodButtons[window] = button;
                periodButtonsContainer.Add(button);
            }
            periodRow.Add(periodButtonsContainer);
            _content.Add(periodRow);

            // v1.17.0 / v1.23.0: LLM 实际用量（会话或持久化多周期统计）
            _content.Add(CreateStatsRow(out _llmUsageRowLabel, out _llmUsageValueLabel));
            _content.Add(CreateStatsRow(out _lastCallRowLabel, out _lastCallValueLabel));

            // v1.24.0: 持久化降级提示条（默认隐藏，仅在 UsageLedger.PersistenceDegraded == true 时显示）
            _persistenceWarningBanner = new VisualElement();
            _persistenceWarningBanner.name = "context-usage-persistence-warning";
            _persistenceWarningBanner.AddToClassList(PersistenceWarningClassName);
            _persistenceWarningLabel = new Label();
            _persistenceWarningBanner.Add(_persistenceWarningLabel);
            _persistenceWarningBanner.style.display = DisplayStyle.None;
            _content.Add(_persistenceWarningBanner);

            // v1.24.0: 一键压缩上下文操作行与内联结果反馈
            var compactRow = new VisualElement();
            compactRow.AddToClassList(CompactRowClassName);

            _contentCompactButton = new Button(OnCompactButtonClicked);
            _contentCompactButton.name = "context-usage-compact-btn";
            _contentCompactButton.AddToClassList(CompactButtonClassName);
            compactRow.Add(_contentCompactButton);

            _compactHintLabel = new Label();
            _compactHintLabel.name = "context-usage-compact-hint";
            _compactHintLabel.AddToClassList(CompactHintClassName);
            compactRow.Add(_compactHintLabel);

            _content.Add(compactRow);


            // Compression badge
            _compressionBadge = new VisualElement();
            _compressionBadge.AddToClassList(CompressionBadgeClassName);
            _compressionBadgeLabel = new Label();
            _compressionBadge.Add(_compressionBadgeLabel);
            _compressionBadge.style.display = DisplayStyle.None;
            _content.Add(_compressionBadge);

            Add(_content);

            // Restore persisted state (default collapsed = true, window = Session)
            _selectedWindow = LoadSelectedWindow(_selectedWindowPrefKey);
            UpdatePeriodButtonLabels();
            UpdatePeriodButtonSelection();

            // Initialize with empty data & default disabled compact state until ChatWindow wires AgentLoop
            UpdateDisplay(new Core.ContextBudgetInfo());
            SetCompactState(canCompact: false, isCompressing: false);
            RenderUsage();

            SetCollapsed(LoadCollapsedState(_collapsedPrefKey), persist: false);

            // v1.9.0+: 订阅语言事件, 切语言时用最近 budget 重绘
            // v1.23.0+: 订阅 UsageLedger.OnChanged，重置会话/清空历史/绑定会话/重载磁盘均即时刷新
            RegisterCallback<AttachToPanelEvent>(_ =>
            {
                LanguageManager.LanguageChanged += OnLanguageChanged;
                UsageLedger.OnUsageRecorded += OnUsageRecorded;
                UsageLedger.OnChanged += OnUsageChanged;
                RenderUsage();
            });
            RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                LanguageManager.LanguageChanged -= OnLanguageChanged;
                UsageLedger.OnUsageRecorded -= OnUsageRecorded;
                UsageLedger.OnChanged -= OnUsageChanged;
            });
        }
        #endregion

        #region Properties & Test Accessors
        /// <summary>Gets the currently selected usage period window.</summary>
        public UsageWindow SelectedWindow => _selectedWindow;

        /// <summary>Gets whether the panel is currently collapsed.</summary>
        public bool IsCollapsed => _isCollapsed;

        internal string HeaderUsageText => _headerUsageLabel.text;
        internal string HeaderUsageTooltip => _headerUsageLabel.tooltip;
        internal string LlmUsageRowLabelText => _llmUsageRowLabel.text;
        internal string LlmUsageValueText => _llmUsageValueLabel.text;
        internal string LlmUsageTooltip => _llmUsageValueLabel.tooltip;
        internal string SecondaryRowLabelText => _lastCallRowLabel.text;
        internal string SecondaryValueText => _lastCallValueLabel.text;
        internal Button HeaderCompactButton => _headerCompactButton;
        internal Button ContentCompactButton => _contentCompactButton;
        internal VisualElement PersistenceWarningBanner => _persistenceWarningBanner;
        internal Label PersistenceWarningLabel => _persistenceWarningLabel;
        internal Label CompactFeedbackLabel => _compactFeedbackLabel;
        internal bool IsCompressingState => _isCompressing;
        internal bool CanCompactState => _canCompact;
        #endregion

        #region Persistence Helpers
        internal static bool IsValidUsageWindow(int rawValue)
        {
            return rawValue == (int)UsageWindow.Session
                || rawValue == (int)UsageWindow.Today
                || rawValue == (int)UsageWindow.Days7
                || rawValue == (int)UsageWindow.Days30
                || rawValue == (int)UsageWindow.Days90;
        }

        internal static UsageWindow LoadSelectedWindow(string prefKey = SelectedWindowPrefKey)
        {
            var key = string.IsNullOrEmpty(prefKey) ? SelectedWindowPrefKey : prefKey;
            var raw = EditorPrefs.GetInt(key, (int)UsageWindow.Session);
            return IsValidUsageWindow(raw) ? (UsageWindow)raw : UsageWindow.Session;
        }

        internal static void SaveSelectedWindow(UsageWindow window, string prefKey = SelectedWindowPrefKey)
        {
            var key = string.IsNullOrEmpty(prefKey) ? SelectedWindowPrefKey : prefKey;
            var normalized = IsValidUsageWindow((int)window) ? window : UsageWindow.Session;
            EditorPrefs.SetInt(key, (int)normalized);
        }

        internal static bool LoadCollapsedState(string prefKey = CollapsedPrefKey)
        {
            var key = string.IsNullOrEmpty(prefKey) ? CollapsedPrefKey : prefKey;
            return EditorPrefs.GetBool(key, true);
        }

        internal static void SaveCollapsedState(bool collapsed, string prefKey = CollapsedPrefKey)
        {
            var key = string.IsNullOrEmpty(prefKey) ? CollapsedPrefKey : prefKey;
            EditorPrefs.SetBool(key, collapsed);
        }
        #endregion

        #region Public Methods
        /// <summary>
        /// Updates the panel with new budget information without clobbering active compressing state.
        /// </summary>
        public void UpdateDisplay(Core.ContextBudgetInfo budget)
        {
            _currentBudget = budget;
            RenderCurrent();
            UpdateCompactControls();
        }

        /// <summary>
        /// Updates the enabled/busy state and tooltips of the one-click context compaction controls.
        /// </summary>
        public void SetCompactState(bool canCompact, bool isCompressing, string disabledTooltip = null)
        {
            _canCompact = canCompact;
            _isCompressing = isCompressing;
            _compactDisabledTooltip = disabledTooltip;
            UpdateCompactControls();
        }

        /// <summary>
        /// Displays (or clears when null/empty) the inline compaction feedback banner inside the panel content.
        /// </summary>
        public void ShowCompactFeedback(string message, bool isError = false)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                _compactFeedbackLabel.text = string.Empty;
                _compactFeedbackLabel.RemoveFromClassList(CompactFeedbackErrorClassName);
                _compactFeedbackLabel.style.display = DisplayStyle.None;
                return;
            }

            _compactFeedbackLabel.text = message;
            if (isError)
            {
                _compactFeedbackLabel.AddToClassList(CompactFeedbackErrorClassName);
            }
            else
            {
                _compactFeedbackLabel.RemoveFromClassList(CompactFeedbackErrorClassName);
            }
            _compactFeedbackLabel.style.display = DisplayStyle.Flex;
        }

        /// <summary>
        /// Refreshes all localized labels while preserving active compact/compressing state.
        /// </summary>
        public void RefreshL10n()
        {
            _headerLabel.text = Loc.Tr("contextUsage.header", "上下文使用情况");
            UpdatePeriodButtonLabels();
            RenderCurrent();
            RenderUsage();
            UpdateCompactControls();
        }

        /// <summary>
        /// Collapses or expands the panel and persists the state.
        /// </summary>
        public void SetCollapsed(bool collapsed)
        {
            SetCollapsed(collapsed, persist: true);
        }

        internal void SetCollapsed(bool collapsed, bool persist)
        {
            _isCollapsed = collapsed;
            if (persist)
            {
                SaveCollapsedState(collapsed, _collapsedPrefKey);
            }

            if (_isCollapsed)
            {
                AddToClassList(CollapsedClassName);
                _toggleIndicator.text = ">";
                _content.style.display = DisplayStyle.None;
            }
            else
            {
                RemoveFromClassList(CollapsedClassName);
                _toggleIndicator.text = "v";
                _content.style.display = DisplayStyle.Flex;
            }
        }

        /// <summary>
        /// Selects a usage period window and refreshes the usage display.
        /// </summary>
        public void SetSelectedWindow(UsageWindow window)
        {
            SetSelectedWindow(window, persist: true);
        }

        internal void SetSelectedWindow(UsageWindow window, bool persist)
        {
            var normalized = IsValidUsageWindow((int)window) ? window : UsageWindow.Session;
            _selectedWindow = normalized;
            if (persist)
            {
                SaveSelectedWindow(normalized, _selectedWindowPrefKey);
            }

            UpdatePeriodButtonSelection();
            RenderUsage();
        }

        /// <summary>Forces an immediate synchronous refresh of usage labels and warning banner (useful in tests).</summary>
        internal void RefreshUsageNow()
        {
            RenderUsage();
        }

        /// <summary>
        /// EditMode test helper that mirrors UI Toolkit header/compact-button click routing without requiring an EditorWindow GUI panel.
        /// Returns <c>true</c> if the header toggled collapse, or <c>false</c> if the click belonged to the compact button.
        /// </summary>
        internal bool DispatchHeaderClickForTest(VisualElement target)
        {
            if (IsFromHeaderCompactButton(target))
            {
                if (_headerCompactButton.enabledSelf)
                {
                    OnCompactButtonClicked();
                }
                return false;
            }

            ToggleCollapse();
            return true;
        }
        #endregion

        #region Private Methods

        private void OnHeaderClick(ClickEvent evt)
        {
            if (IsFromHeaderCompactButton(evt?.target as VisualElement))
                return;

            ToggleCollapse();
        }

        private bool IsFromHeaderCompactButton(VisualElement target)
        {
            if (target == null || _headerCompactButton == null)
                return false;

            return target == _headerCompactButton || _headerCompactButton.Contains(target);
        }

        private void OnCompactButtonClicked()
        {
            if (_isCompressing || !_canCompact)
                return;

            CompactRequested?.Invoke();
        }

        private void OnLanguageChanged(string _) => RefreshL10n();

        /// <summary>
        /// v1.17.0: UsageLedger 事件可能来自后台线程（HTTP 回调），合并后切回主线程刷新。
        /// </summary>
        private void OnUsageRecorded(LlmUsage _) => QueueUsageRefresh();

        private void OnUsageChanged() => QueueUsageRefresh();

        private void QueueUsageRefresh()
        {
            if (_usageRefreshQueued) return;
            _usageRefreshQueued = true;
            EditorApplication.delayCall += () =>
            {
                _usageRefreshQueued = false;
                RenderUsage();
            };
        }

        private void UpdateCompactControls()
        {
            var highUsage = Mathf.Clamp01(_currentBudget.UsagePercentage) >= HighUsageCompactWarnThreshold;
            var interactive = _canCompact && !_isCompressing;

            _headerCompactButton.SetEnabled(interactive);
            _contentCompactButton.SetEnabled(interactive);

            if (_isCompressing)
            {
                _headerCompactButton.text = Loc.Tr("contextUsage.compact.compressingShort", "压缩中...");
                _contentCompactButton.text = Loc.Tr("contextUsage.compact.compressing", "正在压缩上下文...");
                _headerCompactButton.RemoveFromClassList(CompactWarnClassName);
                _contentCompactButton.RemoveFromClassList(CompactWarnClassName);
            }
            else if (highUsage)
            {
                _headerCompactButton.text = Loc.Tr("contextUsage.compact.headerWarn", "建议压缩");
                _contentCompactButton.text = Loc.Tr("contextUsage.compact.button", "立即压缩上下文");
                _headerCompactButton.AddToClassList(CompactWarnClassName);
                _contentCompactButton.AddToClassList(CompactWarnClassName);
            }
            else
            {
                _headerCompactButton.text = Loc.Tr("contextUsage.compact.header", "压缩");
                _contentCompactButton.text = Loc.Tr("contextUsage.compact.button", "立即压缩上下文");
                _headerCompactButton.RemoveFromClassList(CompactWarnClassName);
                _contentCompactButton.RemoveFromClassList(CompactWarnClassName);
            }

            string tooltip;
            if (_isCompressing)
            {
                tooltip = Loc.Tr("contextUsage.compact.compressing", "正在压缩上下文...");
            }
            else if (!_canCompact)
            {
                tooltip = !string.IsNullOrWhiteSpace(_compactDisabledTooltip)
                    ? _compactDisabledTooltip
                    : Loc.Tr("contextUsage.compact.disabledNotEnough", "当前历史消息较少，暂无需压缩。");
            }
            else if (highUsage)
            {
                tooltip = Loc.Tr("contextUsage.compact.tooltipWarn", "上下文占用较高，建议立即压缩较早对话。");
            }
            else
            {
                tooltip = Loc.Tr("contextUsage.compact.tooltipReady", "立即将较早对话总结，释放上下文额度。");
            }

            _headerCompactButton.tooltip = tooltip;
            _contentCompactButton.tooltip = tooltip;
            _compactHintLabel.text = Loc.Tr(
                "contextUsage.compact.hint",
                "将较早对话总结以释放上下文空间（也可输入 /compact）。");
        }

        private void UpdatePeriodButtonLabels()
        {
            _periodRowLabel.text = Loc.Tr("contextUsage.period.label", "统计周期");
            foreach (var kvp in _periodButtons)
            {
                kvp.Value.text = GetWindowShortLabel(kvp.Key);
            }
        }

        private void UpdatePeriodButtonSelection()
        {
            foreach (var kvp in _periodButtons)
            {
                if (kvp.Key == _selectedWindow)
                {
                    kvp.Value.AddToClassList(PeriodButtonActiveClassName);
                }
                else
                {
                    kvp.Value.RemoveFromClassList(PeriodButtonActiveClassName);
                }
            }
        }

        internal static string GetWindowShortLabel(UsageWindow window)
        {
            switch (window)
            {
                case UsageWindow.Today:
                    return Loc.Tr("contextUsage.period.1d", "今日");
                case UsageWindow.Days7:
                    return Loc.Tr("contextUsage.period.7d", "7天");
                case UsageWindow.Days30:
                    return Loc.Tr("contextUsage.period.30d", "30天");
                case UsageWindow.Days90:
                    return Loc.Tr("contextUsage.period.90d", "90天");
                default:
                    return Loc.Tr("contextUsage.period.session", "本次会话");
            }
        }

        private static string FormatCostUsd(double costUsd, bool partial)
        {
            if (costUsd > 0)
            {
                var formatted = costUsd >= 1.0
                    ? costUsd.ToString("F2", CultureInfo.InvariantCulture)
                    : costUsd.ToString("F4", CultureInfo.InvariantCulture);
                return $"≈${formatted}{(partial ? "+" : string.Empty)}";
            }

            return partial
                ? Loc.Tr("contextUsage.cost.notAvailable", "未知")
                : "$0";
        }

        private static string FormatEstimatedTooltip(long estimatedCallCount)
        {
            var count = Math.Max(1L, estimatedCallCount);
            return Loc.Tr(
                "contextUsage.estimated.tooltip",
                "包含 {0} 次本地估算调用（服务端未返回用量或流式响应中断）。",
                count);
        }

        /// <summary>v1.17.0 / v1.23.0 / v1.24.0: 按当前选中周期渲染 LLM 用量与持久化降级提示。</summary>
        private void RenderUsage()
        {
            if (_selectedWindow == UsageWindow.Session)
            {
                RenderSessionUsage();
            }
            else
            {
                RenderPeriodUsage(_selectedWindow);
            }

            RenderPersistenceWarning();
        }

        private void RenderPersistenceWarning()
        {
            if (UsageLedger.PersistenceDegraded)
            {
                var detail = UsageLedger.PersistenceWarning ?? string.Empty;
                _persistenceWarningLabel.text = Loc.Tr(
                    "contextUsage.persistenceDegraded.banner",
                    "用量存储降级：统计暂存内存中，待磁盘恢复可写后自动合并。");
                _persistenceWarningBanner.tooltip = detail;
                _persistenceWarningLabel.tooltip = detail;
                _persistenceWarningBanner.style.display = DisplayStyle.Flex;
            }
            else
            {
                _persistenceWarningBanner.tooltip = string.Empty;
                _persistenceWarningLabel.tooltip = string.Empty;
                _persistenceWarningBanner.style.display = DisplayStyle.None;
            }
        }

        private void RenderSessionUsage()
        {
            var session = UsageLedger.Session;
            var last = UsageLedger.Last;
            double cost = UsageLedger.SessionCostUsd;
            bool partial = UsageLedger.SessionCostPartial;
            bool hasEstimated = UsageLedger.SessionHasEstimatedCalls;
            long estimatedCount = UsageLedger.SessionEstimatedCallCount;

            _llmUsageRowLabel.text = Loc.Tr("contextUsage.llmUsage.label", "LLM 用量");
            _lastCallRowLabel.text = Loc.Tr("contextUsage.lastCall.label", "上次调用");

            if (session == null || session.Calls == 0)
            {
                _llmUsageValueLabel.text = Loc.Tr("contextUsage.llmUsage.none", "暂无调用");
                _llmUsageValueLabel.tooltip = string.Empty;
                _lastCallValueLabel.text = "-";
                _lastCallValueLabel.tooltip = string.Empty;
                _headerUsageLabel.text = string.Empty;
                _headerUsageLabel.tooltip = string.Empty;
                return;
            }

            var sessionSummary = UsageLedger.GetWindowSummary(UsageWindow.Session);
            string costText = FormatCostUsd(cost, partial);
            string cacheStatus = sessionSummary.CacheMetricsKnown
                ? $"{sessionSummary.CacheHitRate * 100.0:F0}%"
                : Loc.Tr("contextUsage.cache.unknown", "未知");
            string usageText = Loc.Tr(
                "contextUsage.llmUsage.cacheStatusValue",
                "{0} 次 | 输入 {1}（缓存命中 {2}）| 输出 {3} | 费用 {4}",
                session.Calls,
                UsageLedger.FormatTokens(session.TotalInput),
                cacheStatus,
                UsageLedger.FormatTokens(session.Output),
                costText);

            if (session.Reasoning > 0)
            {
                usageText += " | " + Loc.Tr(
                    "contextUsage.reasoning.inline",
                    "推理 {0}",
                    UsageLedger.FormatTokens(session.Reasoning));
            }

            string estimatedPrefix = hasEstimated ? "≈ " : string.Empty;
            string estimatedTooltip = hasEstimated ? FormatEstimatedTooltip(estimatedCount) : string.Empty;

            _llmUsageValueLabel.text = estimatedPrefix + usageText;
            _llmUsageValueLabel.tooltip = estimatedTooltip;

            string lastCallText = Loc.Tr("contextUsage.cache.notReported", "缓存未知（服务未上报）");
            if (last != null && !last.IsEmpty && last.CacheMetricsKnown)
            {
                lastCallText = Loc.Tr(
                    "contextUsage.lastCall.value",
                    "读缓存 {0} | 写缓存 {1} | 未缓存 {2} | 输出 {3}",
                    UsageLedger.FormatTokens(last.CacheRead),
                    UsageLedger.FormatTokens(last.CacheWrite),
                    UsageLedger.FormatTokens(last.InputUncached),
                    UsageLedger.FormatTokens(last.Output));
            }

            if (last != null && last.IsEstimated)
            {
                _lastCallValueLabel.text = "≈ " + lastCallText;
                _lastCallValueLabel.tooltip = Loc.Tr(
                    "contextUsage.estimated.lastCallTooltip",
                    "上次调用的 token 为本地估算（服务端未返回用量或流式响应中断）。");
            }
            else
            {
                _lastCallValueLabel.text = lastCallText;
                _lastCallValueLabel.tooltip = string.Empty;
            }

            var headerText = Loc.Tr(
                "contextUsage.cache.header",
                "缓存 {0} · {1}",
                cacheStatus,
                costText);
            _headerUsageLabel.text = estimatedPrefix + headerText;
            _headerUsageLabel.tooltip = estimatedTooltip;
        }

        private void RenderPeriodUsage(UsageWindow window)
        {
            var windowLabel = GetWindowShortLabel(window);
            var summary = UsageLedger.GetWindowSummary(window);

            _llmUsageRowLabel.text = Loc.Tr("contextUsage.periodUsage.label", "LLM 用量（{0}）", windowLabel);
            _lastCallRowLabel.text = Loc.Tr("contextUsage.topModels.label", "常用模型");

            if (summary == null || summary.CallCount == 0)
            {
                _llmUsageValueLabel.text = Loc.Tr("contextUsage.llmUsage.none", "暂无调用");
                _llmUsageValueLabel.tooltip = string.Empty;
                _lastCallValueLabel.text = "-";
                _lastCallValueLabel.tooltip = string.Empty;
                _headerUsageLabel.text = Loc.Tr(
                    "contextUsage.period.headerEmpty",
                    "{0} · 暂无调用",
                    windowLabel);
                _headerUsageLabel.tooltip = string.Empty;
                return;
            }

            var cacheText = summary.CacheMetricsKnown && (summary.CacheKnownInputTokens > 0 || summary.InputTokens > 0)
                ? string.Format(CultureInfo.InvariantCulture, "{0:F1}%", summary.CacheHitRate * 100.0)
                : Loc.Tr("contextUsage.cache.unknown", "未知");
            var costText = FormatCostUsd(summary.CostUsd, summary.CostPartial);

            var sb = new StringBuilder();
            if (summary.HasEstimatedCalls)
            {
                sb.Append("≈ ");
            }

            if (summary.WindowDays > 1)
            {
                sb.Append(Loc.Tr(
                    "contextUsage.periodUsage.multiDayValue",
                    "{0} 次（{1} 天活跃）| 总计 {2} | 输入 {3}（读缓存 {4}, 命中 {5}）| 输出 {6}",
                    summary.CallCount,
                    summary.ActiveDays,
                    UsageLedger.FormatTokens(summary.TotalTokens),
                    UsageLedger.FormatTokens(summary.InputTokens),
                    UsageLedger.FormatTokens(summary.CacheReadTokens),
                    cacheText,
                    UsageLedger.FormatTokens(summary.OutputTokens)));
            }
            else
            {
                sb.Append(Loc.Tr(
                    "contextUsage.periodUsage.singleDayValue",
                    "{0} 次 | 总计 {1} | 输入 {2}（读缓存 {3}, 命中 {4}）| 输出 {5}",
                    summary.CallCount,
                    UsageLedger.FormatTokens(summary.TotalTokens),
                    UsageLedger.FormatTokens(summary.InputTokens),
                    UsageLedger.FormatTokens(summary.CacheReadTokens),
                    cacheText,
                    UsageLedger.FormatTokens(summary.OutputTokens)));
            }

            if (summary.ReasoningTokens > 0)
            {
                sb.Append(" | ");
                sb.Append(Loc.Tr(
                    "contextUsage.reasoning.inline",
                    "推理 {0}",
                    UsageLedger.FormatTokens(summary.ReasoningTokens)));
            }

            sb.Append(" | ");
            sb.Append(Loc.Tr("contextUsage.cost.inline", "费用 {0}", costText));

            var estimatedTooltip = summary.HasEstimatedCalls
                ? FormatEstimatedTooltip(summary.EstimatedCallCount)
                : string.Empty;

            _llmUsageValueLabel.text = sb.ToString();
            _llmUsageValueLabel.tooltip = estimatedTooltip;

            _lastCallValueLabel.text = FormatTopModels(summary.Models, maxCount: 3);
            _lastCallValueLabel.tooltip = estimatedTooltip;

            var headerText = Loc.Tr(
                "contextUsage.period.header",
                "{0} · {1}",
                windowLabel,
                UsageLedger.FormatWindowSummary(window));
            _headerUsageLabel.text = summary.HasEstimatedCalls ? "≈ " + headerText : headerText;
            _headerUsageLabel.tooltip = estimatedTooltip;
        }

        private static string FormatTopModels(IReadOnlyList<UsageModelBreakdown> models, int maxCount)
        {
            if (models == null || models.Count == 0)
                return "-";

            var count = Math.Min(models.Count, maxCount);
            var parts = new List<string>(count);
            for (var i = 0; i < count; i++)
            {
                var m = models[i];
                if (m == null) continue;
                var estPrefix = m.HasEstimatedCalls ? "≈" : string.Empty;
                var costPart = m.CostUsd > 0 ? $" · {FormatCostUsd(m.CostUsd, m.CostPartial)}" : string.Empty;
                parts.Add($"{m.Model} ({m.CallCount} · {estPrefix}{UsageLedger.FormatTokens(m.TotalTokens)}{costPart})");
            }

            return parts.Count > 0 ? string.Join(", ", parts) : "-";
        }

        /// <summary>
        /// v1.9.0+: 抽出的实际渲染方法, 用 _currentBudget 重绘所有本地化文本 + 数值.
        /// UpdateDisplay 和 OnLanguageChanged 共用.
        /// </summary>
        private void RenderCurrent()
        {
            // ContextBudgetInfo 是 struct (value type), 未初始化时字段全 0, 直接用即可
            var budget = _currentBudget;

            // Update progress bar
            var percentage = Mathf.Clamp01(budget.UsagePercentage);
            _progressFill.style.width = Length.Percent(percentage * 100f);

            // Color coding based on usage
            // v1.7.x: 统一引用 AgentCoreColors 单一真源，消除此前硬编码 Color(0.2,0.8,0.3) 等
            // 与 USS/ToolCallCard 语义色不一致的问题（同一"成功绿"曾有三个不同值）。
            if (percentage < 0.5f)
            {
                _progressFill.style.backgroundColor = AgentCore.Editor.UI.AgentCoreColors.Success; // 绿
            }
            else if (percentage < 0.7f)
            {
                _progressFill.style.backgroundColor = AgentCore.Editor.UI.AgentCoreColors.Warning; // 黄
            }
            else if (percentage < 0.9f)
            {
                _progressFill.style.backgroundColor = AgentCore.Editor.UI.AgentCoreColors.Orange; // 橙
            }
            else
            {
                _progressFill.style.backgroundColor = AgentCore.Editor.UI.AgentCoreColors.Danger; // 红
            }

            // Usage label — 数值使用 CultureInfo.Invariant, 模板本身可本地化
            _usageLabel.text = Loc.Tr(
                "contextUsage.usage",
                "{0}% ({1} / {2} tokens)",
                $"{percentage * 100f:F1}",
                $"{budget.CurrentTokens:N0}",
                $"{budget.AvailableTokens:N0}");

            // Token allocation
            _tokenAllocationLabel.text = Loc.Tr("contextUsage.tokenAllocation.label", "Token 分配");
            _tokenCountLabel.text = Loc.Tr(
                "contextUsage.tokenAllocation.value",
                "最大: {0} | 预留: {1} | 可用: {2}",
                $"{budget.MaxTokens:N0}",
                $"{budget.ReservedTokens:N0}",
                $"{budget.AvailableTokens:N0}");

            // Compression stats
            _compressionRowLabel.text = Loc.Tr("contextUsage.compression.label", "压缩统计");
            if (budget.ToolResultCompressions > 0 || budget.ConversationCompressions > 0)
            {
                var ratio = budget.CompressionRatio > 0 ? $"{budget.CompressionRatio * 100f:F1}%" : "0%";
                _compressionStatsLabel.text = Loc.Tr(
                    "contextUsage.compression.value",
                    "工具: {0} | 对话: {1} | 节省: {2} tokens | 压缩率: {3}",
                    budget.ToolResultCompressions,
                    budget.ConversationCompressions,
                    $"{budget.TokensSaved:N0}",
                    ratio);
            }
            else
            {
                _compressionStatsLabel.text = Loc.Tr("contextUsage.compression.none", "暂无压缩");
            }

            // Compression badge
            _compressionBadgeLabel.text = Loc.Tr("contextUsage.compression.active", "压缩已激活");
            _compressionBadge.style.display = budget.IsCompressionActive ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private void ToggleCollapse()
        {
            SetCollapsed(!_isCollapsed);
        }

        /// <summary>
        /// v1.9.0+: 拆分 label / value 两个 Label 引用返回, 便于后续单独刷新本地化.
        /// </summary>
        private VisualElement CreateStatsRow(out Label labelRef, out Label valueRef)
        {
            var row = new VisualElement();
            row.AddToClassList(StatsRowClassName);

            labelRef = new Label();
            labelRef.AddToClassList(StatLabelClassName);
            row.Add(labelRef);

            valueRef = new Label();
            valueRef.AddToClassList(StatValueClassName);
            row.Add(valueRef);

            return row;
        }
        #endregion
    }
}
