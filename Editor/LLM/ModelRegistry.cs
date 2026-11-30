using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AgentCore.Editor.Utils;
using Newtonsoft.Json;

namespace AgentCore.Editor.LLM
{
    /// <summary>
    /// <see cref="ModelProfile.ReasoningProtocol"/> 的规范值：声明该模型期望的 reasoning 协议形态，
    /// 驱动 <see cref="ReasoningParamMapper"/> 选择请求字段（留空 = 按模型前缀/家族自动推断）。
    /// </summary>
    public static class ReasoningProtocols
    {
        /// <summary>OpenAI 原生 <c>reasoning_effort</c>。</summary>
        public const string OpenAIEffort = "openai_effort";

        /// <summary>Anthropic 原生 <c>thinking.budget_tokens</c>。</summary>
        public const string AnthropicThinking = "anthropic_thinking";

        /// <summary>vLLM：<c>chat_template_kwargs.thinking</c> + <c>reasoning.effort</c>。</summary>
        public const string VllmReasoning = "vllm_reasoning";

        /// <summary>OpenRouter / OpenAI 兼容代理：<c>reasoning.effort</c>。</summary>
        public const string OpenRouterReasoning = "openrouter_reasoning";
    }

    /// <summary>模型家族（决定协议细节与缓存策略的大类）。</summary>
    public enum ModelFamily
    {
        Unknown,
        Anthropic,
        OpenAI,
        DeepSeek,
        Gemini,
        Qwen,
        Glm
    }

    /// <summary>
    /// Anthropic 模型的思考（thinking）参数形态。不同代际的模型接受的形态互不兼容，发错直接 400。
    /// </summary>
    public enum ThinkingMode
    {
        /// <summary>不支持思考参数，请求中不得出现 <c>thinking</c>。</summary>
        None,
        /// <summary>旧形态 <c>{type:"enabled", budget_tokens:N}</c>（Haiku 4.5、Sonnet 4.5 及更早）。</summary>
        BudgetTokens,
        /// <summary><c>{type:"adaptive"}</c>，省略 = 不思考，可显式 disabled（Opus 4.6/4.7/4.8、Sonnet 4.6、Sonnet 5）。</summary>
        AdaptiveExplicit,
        /// <summary><c>{type:"adaptive"}</c>，省略 = 默认思考，可显式 disabled（Opus 5、Haiku 5.5）。</summary>
        AdaptiveDefaultOn,
        /// <summary>思考始终开启，disabled/budget 均 400，只能靠 effort 调节（Opus 5.5、Sonnet 5.5、Fable 5.x）。</summary>
        AlwaysOn
    }

    /// <summary>
    /// 单个模型（按名称前缀匹配）的能力与价格档案（v1.17.0）。
    /// <para>
    /// 字段全部可在 <c>UserSettings/AgentCore/ModelRegistry.json</c> 中覆盖/新增——新模型上线不必改代码。
    /// 价格单位为美元 / 百万 token；0 表示未知（成本面板显示 "—"，不猜）。
    /// </para>
    /// </summary>
    [Serializable]
    public sealed class ModelProfile
    {
        /// <summary>模型名前缀（小写，已剥离 <c>anthropic/</c> 之类的网关前缀）。最长前缀优先。</summary>
        [JsonProperty("prefix")] public string Prefix;

        [JsonProperty("family")] public ModelFamily Family;

        /// <summary>上下文窗口（token）。0 = 未知，回落 <c>ContextWindowManager</c> 旧表。</summary>
        [JsonProperty("context_window")] public int ContextWindow;

        /// <summary>单次最大输出（token）。0 = 未知（不做截断）。</summary>
        [JsonProperty("max_output")] public int MaxOutput;

        [JsonProperty("input_price")] public double InputPrice;
        [JsonProperty("output_price")] public double OutputPrice;

        /// <summary>缓存读取价格。0 = 按 <see cref="InputPrice"/> × 0.1 估算。</summary>
        [JsonProperty("cache_read_price")] public double CacheReadPrice;

        /// <summary>缓存写入价格（5 分钟 TTL）。0 = Anthropic 按 1.25×，其他按 1×。</summary>
        [JsonProperty("cache_write_price")] public double CacheWritePrice;

        [JsonProperty("thinking")] public ThinkingMode Thinking = ThinkingMode.None;

        /// <summary>是否接受非默认 temperature（新一代 Claude 发了直接 400）。</summary>
        [JsonProperty("supports_temperature")] public bool SupportsTemperature = true;

        /// <summary>是否接受 <c>output_config.effort</c>。</summary>
        [JsonProperty("supports_effort")] public bool SupportsEffort;

        /// <summary>是否接受 <c>xhigh</c> effort 档（Opus 4.7 起）。</summary>
        [JsonProperty("supports_xhigh")] public bool SupportsXHigh;

        /// <summary>
        /// 模型支持的最低主动档（<c>minimal</c>/<c>low</c>/...）；空 = 允许关闭（Off）。
        /// 请求低于此档时向上吸附，不会掉进 Off。
        /// </summary>
        [JsonProperty("min_effort")] public string MinEffort;

        /// <summary>
        /// 模型支持的最高档（<c>low</c>/<c>high</c>/<c>xhigh</c>/<c>max</c>）；空 = 按
        /// <see cref="SupportsXHigh"/> / 家族推断（Unknown 家族乐观放行到 Max）。
        /// </summary>
        [JsonProperty("max_effort")] public string MaxEffort;

        /// <summary>是否支持 <c>minimal</c> 档（null = 未声明，由 <see cref="MinEffort"/> 决定）。</summary>
        [JsonProperty("supports_minimal")] public bool? SupportsMinimal;

        /// <summary>是否支持显式关闭（<c>none</c>/Off）；null = 未声明。</summary>
        [JsonProperty("supports_none")] public bool? SupportsNone;

        /// <summary>
        /// reasoning 协议形态（<see cref="ReasoningProtocols"/> 之一）；空 = 按模型前缀/家族自动推断。
        /// </summary>
        [JsonProperty("reasoning_protocol")] public string ReasoningProtocol;

        /// <summary>
        /// "关闭思考"时使用的形态：<c>disabled</c>（显式 disabled）、<c>omit</c>（省略 thinking 参数）、
        /// <c>between_tools</c>（Sonnet 5.5 专用）、<c>effort_low</c>（无法关闭，只能降到 low）。
        /// </summary>
        [JsonProperty("thinking_off")] public string ThinkingOff = "disabled";

        /// <summary>DeepSeek 思考模式 + 工具调用时需要回传 <c>reasoning_content</c>。</summary>
        [JsonProperty("echo_reasoning_content")] public bool EchoReasoningContent;

        /// <summary>
        /// 支持会话中途增减工具（<c>defer_loading</c> + <c>tool_addition</c>，beta
        /// <c>mid-conversation-tool-changes-2026-07-01</c>）。不支持时工具变化会使整个缓存失效。
        /// </summary>
        [JsonProperty("supports_tool_changes")] public bool SupportsToolChanges;

        /// <summary>
        /// 长上下文分档阈值（总输入 token，含缓存读写）。总输入<b>超过</b>该值时整次调用按长上下文价格计费；0 = 不分档。
        /// </summary>
        [JsonProperty("long_context_threshold")] public int LongContextThreshold;

        /// <summary>长上下文档输入价格（美元 / 百万 token）。</summary>
        [JsonProperty("long_context_input_price")] public double LongContextInputPrice;

        /// <summary>长上下文档输出价格（美元 / 百万 token）。</summary>
        [JsonProperty("long_context_output_price")] public double LongContextOutputPrice;

        /// <summary>长上下文档缓存读取价格；0 = 按长上下文输入价 / 标准输入价的比例缩放标准缓存读价。</summary>
        [JsonProperty("long_context_cache_read_price")] public double LongContextCacheReadPrice;

        /// <summary>估算缓存读价格（未配置时按 0.1× 输入价）。</summary>
        public double EffectiveCacheReadPrice => CacheReadPrice > 0 ? CacheReadPrice : InputPrice * 0.1;

        /// <summary>估算缓存写价格。</summary>
        /// <param name="ttl1h">是否为 1 小时 TTL（Anthropic 写入价 2×）。</param>
        public double EffectiveCacheWritePrice(bool ttl1h)
        {
            if (CacheWritePrice > 0 && !ttl1h) return CacheWritePrice;
            if (Family == ModelFamily.Anthropic) return InputPrice * (ttl1h ? 2.0 : 1.25);
            return InputPrice;
        }

        /// <summary>价格是否已知。</summary>
        public bool HasPricing => InputPrice > 0 || OutputPrice > 0;

        /// <summary>该档案是否声明了有效的长上下文分档价格。</summary>
        public bool HasLongContextPricing =>
            LongContextThreshold > 0 && (LongContextInputPrice > 0 || LongContextOutputPrice > 0);

        /// <summary>给定总输入 token 时是否落入长上下文价格档（严格大于阈值）。</summary>
        public bool UsesLongContextPricing(long totalInputTokens) =>
            HasLongContextPricing && totalInputTokens > LongContextThreshold;

        /// <summary>
        /// 估算一次调用的美元成本；价格未知返回 null。总输入超过 <see cref="LongContextThreshold"/> 时，
        /// 整次调用（输入、缓存读写、输出）切换到长上下文档价格。
        /// </summary>
        public double? EstimateCostUsd(LlmUsage usage, bool ttl1h = false)
        {
            if (usage == null || !HasPricing) return null;
            const double perToken = 1.0 / 1_000_000.0;

            double input = InputPrice;
            double output = OutputPrice;
            double cacheRead = EffectiveCacheReadPrice;
            double cacheWrite = EffectiveCacheWritePrice(ttl1h);

            if (UsesLongContextPricing(usage.TotalInput))
            {
                var longInput = LongContextInputPrice > 0 ? LongContextInputPrice : InputPrice;
                var scale = InputPrice > 0 ? longInput / InputPrice : 1.0;
                input = longInput;
                output = LongContextOutputPrice > 0 ? LongContextOutputPrice : OutputPrice;
                cacheRead = LongContextCacheReadPrice > 0 ? LongContextCacheReadPrice : cacheRead * scale;
                cacheWrite *= scale;
            }

            return (usage.InputUncached * input
                    + usage.CacheRead * cacheRead
                    + usage.CacheWrite * cacheWrite
                    + usage.Output * output) * perToken;
        }

        /// <summary>浅拷贝（从家族模板派生内置定价条目用）。</summary>
        internal ModelProfile CloneProfile() => (ModelProfile)MemberwiseClone();
    }

    /// <summary>
    /// 模型能力/价格注册表（v1.17.0）。
    /// <para>
    /// 取代散落在 <c>ReasoningParamMapper</c> / <c>ContextWindowManager</c> / <c>ModelCapabilityDetector</c>
    /// 中的三张前缀表成为"模型知识"的单一真源（旧表保留为未命中时的兜底，不破坏现有行为）。
    /// 内置条目覆盖 Anthropic 全系（协议细节必须精确，发错 400）；其他家族（OpenAI / Gemini / DeepSeek /
    /// Kimi / Qwen / GLM）内置<b>近似</b>公开价（含长上下文分档），合同价不同可在覆盖文件中改写。
    /// 查找时剥离网关前缀，并把版本号中的 <c>.</c> 视同 <c>-</c>（<c>anthropic/claude-sonnet-4.5</c> 命中 <c>claude-sonnet-4-5</c>）。
    /// </para>
    /// <para>
    /// 覆盖文件：<c>UserSettings/AgentCore/ModelRegistry.json</c>（数组，字段同 <see cref="ModelProfile"/>；
    /// 不存在时只读回退遗留的 <c>ProjectSettings/AgentCoreModelRegistry.json</c>），用户条目优先于内置条目。文件修改后调用 <see cref="Reload"/> 或重启 Editor 生效。
    /// </para>
    /// </summary>
    public static class ModelRegistry
    {
        /// <summary>覆盖文件路径（相对项目根目录，个人本地）。</summary>
        public const string OverrideFilePath = "UserSettings/AgentCore/ModelRegistry.json";

        /// <summary>遗留覆盖文件路径：仅在主路径不存在时只读回退，永不创建或写入。</summary>
        public const string LegacyOverrideFilePath = "ProjectSettings/AgentCoreModelRegistry.json";

        private static List<ModelProfile> _overrides;
        private static readonly object Lock = new();

        private static readonly ModelProfile Unknown = new() { Prefix = "", Family = ModelFamily.Unknown };

        // 家族协议/档位模板：定价条目从模板派生，新增的更长前缀不会改变原先命中时的 reasoning 行为。
        private static readonly ModelProfile GptPlainTemplate = new() { Family = ModelFamily.OpenAI };
        private static readonly ModelProfile GptXHighTemplate = new() { Family = ModelFamily.OpenAI, MinEffort = "minimal", MaxEffort = "xhigh", SupportsMinimal = true, SupportsNone = false, ReasoningProtocol = ReasoningProtocols.OpenAIEffort };
        private static readonly ModelProfile Gpt5Template = new() { Family = ModelFamily.OpenAI, MinEffort = "minimal", MaxEffort = "high", SupportsMinimal = true, SupportsNone = false, ReasoningProtocol = ReasoningProtocols.OpenAIEffort };
        private static readonly ModelProfile OSeriesTemplate = new() { Family = ModelFamily.OpenAI, MinEffort = "low", MaxEffort = "high", SupportsMinimal = false, SupportsNone = false, ReasoningProtocol = ReasoningProtocols.OpenAIEffort };
        private static readonly ModelProfile GeminiTemplate = new() { Family = ModelFamily.Gemini, MinEffort = "minimal", MaxEffort = "high", SupportsMinimal = true };
        private static readonly ModelProfile DeepSeekTemplate = new() { Family = ModelFamily.DeepSeek, EchoReasoningContent = true, MinEffort = "low", MaxEffort = "high", SupportsMinimal = false };
        private static readonly ModelProfile QwenTemplate = new() { Family = ModelFamily.Qwen, MinEffort = "low", MaxEffort = "high", SupportsMinimal = false };
        private static readonly ModelProfile GlmTemplate = new() { Family = ModelFamily.Glm, MinEffort = "low", MaxEffort = "high", SupportsMinimal = false };
        // Kimi 没有专属协议差异：保持 Unknown 家族，reasoning 行为与未登记时一致，只补价格。
        private static readonly ModelProfile KimiTemplate = new() { Family = ModelFamily.Unknown };

        /// <summary>
        /// 内置条目（美元 / 百万 token）。Anthropic：官方价目（2026-11）；其它家族：近似公开价（2026-11），仅供成本估算。
        /// </summary>
        private static readonly List<ModelProfile> BuiltIns = new()
        {
            // ── Anthropic: 思考始终开启的一代（disabled / budget_tokens / temperature 均 400）──
            Claude("claude-fable-5-2", 8, 40, 0.20, ThinkingMode.AlwaysOn, "effort_low", temp: false, xhigh: true, toolChanges: true),
            Claude("claude-fable-5-1", 10, 50, 0.25, ThinkingMode.AlwaysOn, "effort_low", temp: false, xhigh: true, toolChanges: true),
            Claude("claude-fable-5", 10, 50, 1.0, ThinkingMode.AlwaysOn, "effort_low", temp: false, xhigh: true, toolChanges: true),
            Claude("claude-mythos-5-2", 8, 40, 0.20, ThinkingMode.AlwaysOn, "effort_low", temp: false, xhigh: true, toolChanges: true),
            Claude("claude-mythos-5-1", 10, 50, 0.25, ThinkingMode.AlwaysOn, "effort_low", temp: false, xhigh: true, toolChanges: true),
            Claude("claude-mythos-5", 10, 50, 1.0, ThinkingMode.AlwaysOn, "effort_low", temp: false, xhigh: true, toolChanges: true),
            Claude("claude-opus-5-5", 4, 20, 0.20, ThinkingMode.AlwaysOn, "effort_low", temp: false, xhigh: true, toolChanges: true),
            Claude("claude-sonnet-5-5", 2, 10, 0.10, ThinkingMode.AlwaysOn, "between_tools", temp: false, xhigh: true, toolChanges: true),
            // ── Anthropic: adaptive，默认开启但可关闭 ──
            Claude("claude-opus-5", 5, 25, 0, ThinkingMode.AdaptiveDefaultOn, "disabled", temp: false, xhigh: true, toolChanges: true),
            LongContext(Claude("claude-haiku-5-5", 0.10, 0.50, 0, ThinkingMode.AdaptiveDefaultOn, "disabled", temp: false, xhigh: true), 100_000, 0.50, 2.50),
            // ── Anthropic: adaptive，省略即不思考 ──
            Claude("claude-opus-4-8", 5, 25, 0, ThinkingMode.AdaptiveExplicit, "omit", temp: false, xhigh: true, toolChanges: true),
            Claude("claude-opus-4-7", 5, 25, 0, ThinkingMode.AdaptiveExplicit, "omit", temp: false, xhigh: true),
            Claude("claude-sonnet-5", 2, 10, 0, ThinkingMode.AdaptiveExplicit, "omit", temp: false, xhigh: true),
            Claude("claude-opus-4-6", 5, 25, 0, ThinkingMode.AdaptiveExplicit, "omit", temp: true, xhigh: false),
            Claude("claude-sonnet-4-6", 3, 15, 0, ThinkingMode.AdaptiveExplicit, "omit", temp: true, xhigh: false),
            // ── Anthropic: budget_tokens 旧形态 ──
            Claude("claude-opus-4-5", 5, 25, 0, ThinkingMode.BudgetTokens, "omit", temp: true, xhigh: false, effort: true, ctx: 200_000, maxOut: 64_000),
            LongContext(Claude("claude-sonnet-4-5", 3, 15, 0, ThinkingMode.BudgetTokens, "omit", temp: true, xhigh: false, effort: false, ctx: 200_000, maxOut: 64_000), 200_000, 6, 22.50),
            Claude("claude-haiku-4-5", 1, 5, 0, ThinkingMode.BudgetTokens, "omit", temp: true, xhigh: false, effort: false, ctx: 200_000, maxOut: 64_000),
            LongContext(Claude("claude-sonnet-4", 3, 15, 0, ThinkingMode.BudgetTokens, "omit", temp: true, xhigh: false, effort: false, ctx: 200_000, maxOut: 64_000), 200_000, 6, 22.50),
            Claude("claude-opus-4-1", 15, 75, 0, ThinkingMode.BudgetTokens, "omit", temp: true, xhigh: false, effort: false, ctx: 200_000, maxOut: 32_000),
            Claude("claude-opus-4", 15, 75, 0, ThinkingMode.BudgetTokens, "omit", temp: true, xhigh: false, effort: false, ctx: 200_000, maxOut: 32_000),
            Claude("claude-3-7", 3, 15, 0, ThinkingMode.BudgetTokens, "omit", temp: true, xhigh: false, effort: false, ctx: 200_000, maxOut: 64_000),
            Claude("claude-3-5-sonnet", 3, 15, 0, ThinkingMode.None, "omit", temp: true, xhigh: false, effort: false, ctx: 200_000, maxOut: 8_192),
            Claude("claude-3-5-haiku", 0.80, 4, 0, ThinkingMode.None, "omit", temp: true, xhigh: false, effort: false, ctx: 200_000, maxOut: 8_192),
            Claude("claude-", 0, 0, 0, ThinkingMode.None, "omit", temp: true, xhigh: false, effort: false, ctx: 200_000, maxOut: 8_192),

            // ── OpenAI（近似公开价；窗口留空回落旧表）──
            Priced(GptPlainTemplate, "gpt-6.2", 3, 18, 0.30),
            Priced(GptPlainTemplate, "gpt-6.2-sol", 3, 18, 0.30),
            Priced(GptPlainTemplate, "gpt-6.2-astra", 0.50, 3, 0.05),
            Priced(GptPlainTemplate, "gpt-6.2-mini", 0.50, 3, 0.05),
            Priced(GptXHighTemplate, "gpt-5.4", 2.50, 15, 0.25, longThreshold: 272_000, longInput: 5, longOutput: 22.50),
            Priced(GptXHighTemplate, "gpt-5.4-pro", 2.50, 15, 0.25, longThreshold: 272_000, longInput: 5, longOutput: 22.50),
            Priced(GptXHighTemplate, "gpt-5.4-mini", 0.75, 4.50, 0.075),
            Priced(GptXHighTemplate, "gpt-5.4-nano", 0.20, 1.25, 0.02),
            Priced(GptXHighTemplate, "gpt-5.3", 1.75, 14, 0.175),
            Priced(GptXHighTemplate, "gpt-5.2", 1.75, 14, 0.175),
            Priced(GptXHighTemplate, "gpt-5.2-codex", 1.75, 14, 0.175),
            Priced(GptXHighTemplate, "gpt-5.1", 1.25, 10, 0.125),
            Priced(Gpt5Template, "gpt-5", 1.25, 10, 0.125),
            Priced(Gpt5Template, "gpt-5-codex", 1.25, 10, 0.125),
            Priced(Gpt5Template, "gpt-5-mini", 0.25, 2, 0.025),
            Priced(Gpt5Template, "gpt-5-nano", 0.05, 0.40, 0.005),
            // 非 reasoning 的 gpt 系列：不声明协议，保持旧兜底（reasoning.effort 由网关决定）
            Priced(GptPlainTemplate, "gpt-4.1", 2, 8, 0.50),
            Priced(GptPlainTemplate, "gpt-4.1-mini", 0.40, 1.60, 0.10),
            Priced(GptPlainTemplate, "gpt-4.1-nano", 0.10, 0.40, 0.025),
            Priced(GptPlainTemplate, "gpt-4o", 2.50, 10, 1.25),
            Priced(GptPlainTemplate, "gpt-4o-mini", 0.15, 0.60, 0.075),
            new() { Prefix = "gpt-", Family = ModelFamily.OpenAI },
            Priced(OSeriesTemplate, "o1", 15, 60, 7.50),
            Priced(OSeriesTemplate, "o1-mini", 1.10, 4.40, 0.55),
            Priced(OSeriesTemplate, "o3", 2, 8, 0.50),
            Priced(OSeriesTemplate, "o3-mini", 1.10, 4.40, 0.275),
            Priced(OSeriesTemplate, "o4", 0, 0, 0),
            Priced(OSeriesTemplate, "o4-mini", 1.10, 4.40, 0.275),

            // ── Google Gemini（近似公开价）──
            Priced(GeminiTemplate, "gemini", 0, 0, 0),
            Priced(GeminiTemplate, "gemini-4-carbon", 3, 18, 0.30, longThreshold: 200_000, longInput: 6, longOutput: 27),
            Priced(GeminiTemplate, "gemini-4-argon", 1.50, 10, 0.15, longThreshold: 200_000, longInput: 3, longOutput: 15),
            Priced(GeminiTemplate, "gemini-4-neon", 0.50, 3, 0.05),
            Priced(GeminiTemplate, "gemini-4-hydrogen", 0.15, 0.80, 0.015),
            Priced(GeminiTemplate, "gemini-3.5-pro", 2, 12, 0.20, longThreshold: 200_000, longInput: 4, longOutput: 18),
            Priced(GeminiTemplate, "gemini-3.1-pro", 2, 12, 0.20, longThreshold: 200_000, longInput: 4, longOutput: 18),
            Priced(GeminiTemplate, "gemini-3-pro", 2, 12, 0.20, longThreshold: 200_000, longInput: 4, longOutput: 18),
            Priced(GeminiTemplate, "gemini-3.5-flash", 0.30, 2.50, 0.03),
            Priced(GeminiTemplate, "gemini-3-flash", 0.30, 2.50, 0.03),
            Priced(GeminiTemplate, "gemini-2.5-pro", 1.25, 10, 0.125, longThreshold: 200_000, longInput: 2.50, longOutput: 15),
            Priced(GeminiTemplate, "gemini-2.5-flash", 0.30, 2.50, 0.03),
            Priced(GeminiTemplate, "gemini-2.5-flash-lite", 0.10, 0.40, 0.01),

            // ── DeepSeek（近似公开价）──
            Priced(DeepSeekTemplate, "deepseek", 0, 0, 0),
            Priced(DeepSeekTemplate, "deepseek-v4", 0.55, 2.19, 0.07),
            Priced(DeepSeekTemplate, "deepseek-v4-pro", 0.55, 2.19, 0.07),
            Priced(DeepSeekTemplate, "deepseek-v4-flash", 0.14, 0.55, 0.02),
            Priced(DeepSeekTemplate, "deepseek-v4.1-flash", 0.14, 0.55, 0.02),
            Priced(DeepSeekTemplate, "deepseek-flash", 0.29, 1.14, 0.006),
            Priced(DeepSeekTemplate, "deepseek-reasoner", 0.55, 2.19, 0.14),
            Priced(DeepSeekTemplate, "deepseek-r1", 0.55, 2.19, 0.14),
            Priced(DeepSeekTemplate, "deepseek-chat", 0.28, 0.42, 0.028),
            Priced(DeepSeekTemplate, "deepseek-v3", 0.28, 0.42, 0.028),

            // ── Moonshot Kimi（近似公开价）──
            Priced(KimiTemplate, "kimi-k3.1-pro", 1, 4, 0.15),
            Priced(KimiTemplate, "kimi-k3-pro", 1, 4, 0.15),
            Priced(KimiTemplate, "kimi-k3", 0.60, 2.50, 0.10),
            Priced(KimiTemplate, "kimi-k2.7", 0.60, 2.50, 0.10),
            Priced(KimiTemplate, "kimi-k2.6", 0.60, 2.50, 0.10),
            Priced(KimiTemplate, "kimi-k2.5", 0.60, 2.50, 0.10),
            Priced(KimiTemplate, "kimi-k2", 0.60, 2.50, 0.10),

            // ── Alibaba Qwen（近似公开价）──
            Priced(QwenTemplate, "qwen", 0, 0, 0),
            Priced(QwenTemplate, "qwen4-max", 1.20, 6, 0.12),
            Priced(QwenTemplate, "qwen3.8-max", 1.20, 6, 0.12),
            Priced(QwenTemplate, "qwen3-max", 1.20, 6, 0.12),
            Priced(QwenTemplate, "qwen-max", 1.20, 6, 0.12),
            Priced(QwenTemplate, "qwen3.8-plus", 0.40, 1.20, 0.04, longThreshold: 256_000, longInput: 0.80, longOutput: 2.40),
            Priced(QwenTemplate, "qwen3.7-plus", 0.40, 1.20, 0.04, longThreshold: 256_000, longInput: 0.80, longOutput: 2.40),
            Priced(QwenTemplate, "qwen3-plus", 0.40, 1.20, 0.04, longThreshold: 256_000, longInput: 0.80, longOutput: 2.40),
            Priced(QwenTemplate, "qwen-plus", 0.40, 1.20, 0.04, longThreshold: 256_000, longInput: 0.80, longOutput: 2.40),
            Priced(QwenTemplate, "qwen3-coder", 0.50, 2, 0.05),
            Priced(QwenTemplate, "qwen3-coder-plus", 0.50, 2, 0.05),
            Priced(QwenTemplate, "qwen3.8-flash", 0.05, 0.40, 0.005),
            Priced(QwenTemplate, "qwen3-flash", 0.05, 0.40, 0.005),
            Priced(QwenTemplate, "qwen-turbo", 0.05, 0.40, 0.005),
            Priced(QwenTemplate, "qwen-flash", 0.05, 0.40, 0.005),

            // ── Zhipu GLM（近似公开价）──
            Priced(GlmTemplate, "glm", 0, 0, 0),
            Priced(GlmTemplate, "glm-5.3-flashx", 0.37, 1.25, 0.075),
            Priced(GlmTemplate, "glm-5.3-flash", 0.15, 0.50, 0.03),
            Priced(GlmTemplate, "glm-5.3", 1, 3.20, 0.20),
            Priced(GlmTemplate, "glm-5", 1, 3.20, 0.20),
            Priced(GlmTemplate, "glm-4.7", 0.60, 2.20, 0.11),
            Priced(GlmTemplate, "glm-4.6", 0.60, 2.20, 0.11),
            Priced(GlmTemplate, "glm-4.5", 0.60, 2.20, 0.11),
            Priced(GlmTemplate, "glm-4.5-air", 0.20, 1.10, 0.03),
            Priced(GlmTemplate, "glm-4-flash", 0.20, 1.10, 0.03),
        };

        private static ModelProfile Priced(
            ModelProfile template, string prefix, double input, double output, double cacheRead,
            int longThreshold = 0, double longInput = 0, double longOutput = 0)
        {
            var p = template.CloneProfile();
            p.Prefix = prefix;
            p.InputPrice = input;
            p.OutputPrice = output;
            p.CacheReadPrice = cacheRead;
            return longThreshold > 0 ? LongContext(p, longThreshold, longInput, longOutput) : p;
        }

        private static ModelProfile LongContext(ModelProfile profile, int threshold, double longInput, double longOutput)
        {
            profile.LongContextThreshold = threshold;
            profile.LongContextInputPrice = longInput;
            profile.LongContextOutputPrice = longOutput;
            return profile;
        }

        private static ModelProfile Claude(
            string prefix, double input, double output, double cacheRead,
            ThinkingMode thinking, string thinkingOff, bool temp, bool xhigh,
            bool effort = true, int ctx = 1_000_000, int maxOut = 128_000, bool toolChanges = false)
            => new()
            {
                Prefix = prefix,
                Family = ModelFamily.Anthropic,
                ContextWindow = ctx,
                MaxOutput = maxOut,
                InputPrice = input,
                OutputPrice = output,
                CacheReadPrice = cacheRead,
                Thinking = thinking,
                ThinkingOff = thinkingOff,
                SupportsTemperature = temp,
                SupportsEffort = effort,
                SupportsXHigh = xhigh,
                SupportsToolChanges = toolChanges
            };

        /// <summary>
        /// 规范化模型名：小写、剥离网关前缀（<c>anthropic/claude-x</c> → <c>claude-x</c>，
        /// Bedrock <c>us.anthropic.claude-x</c> → <c>claude-x</c>）。
        /// </summary>
        public static string Normalize(string modelName)
        {
            if (string.IsNullOrWhiteSpace(modelName)) return string.Empty;
            var name = modelName.Trim().ToLowerInvariant();
            int slash = name.LastIndexOf('/');
            if (slash >= 0 && slash < name.Length - 1) name = name.Substring(slash + 1);
            int anthropicDot = name.IndexOf("anthropic.", StringComparison.Ordinal);
            if (anthropicDot >= 0) name = name.Substring(anthropicDot + "anthropic.".Length);
            return name;
        }

        /// <summary>
        /// 查找用规范键：<see cref="Normalize"/> 后把版本号中的 <c>.</c> 统一为 <c>-</c>
        /// （<c>openai/gpt-5.4</c> → <c>gpt-5-4</c>，<c>anthropic/claude-sonnet-4.5</c> → <c>claude-sonnet-4-5</c>）。
        /// 条目前缀与模型名都经此规范化后比较，因此点号与连字符两种写法互相命中。
        /// </summary>
        public static string NormalizeForLookup(string modelName) => Normalize(modelName).Replace('.', '-');

        /// <summary>
        /// 查找模型档案（规范键最长前缀匹配，用户覆盖优先）；未命中返回 <see cref="ModelFamily.Unknown"/> 空档案（非 null）。
        /// </summary>
        public static ModelProfile Lookup(string modelName)
        {
            var name = NormalizeForLookup(modelName);
            if (name.Length == 0) return Unknown;

            var fromOverride = BestMatch(GetOverrides(), name);
            if (fromOverride != null) return fromOverride;
            return BestMatch(BuiltIns, name) ?? Unknown;
        }

        /// <summary>按模型名判断家族。</summary>
        public static ModelFamily GetFamily(string modelName) => Lookup(modelName).Family;

        /// <summary>估算一次调用成本（未知价格返回 null）。</summary>
        public static double? EstimateCostUsd(LlmUsage usage, bool ttl1h = false)
            => usage == null ? null : Lookup(usage.Model).EstimateCostUsd(usage, ttl1h);

        /// <summary>丢弃已加载的覆盖文件缓存，下次 <see cref="Lookup"/> 时重新读取。</summary>
        public static void Reload()
        {
            lock (Lock) _overrides = null;
        }

        /// <summary>测试用：直接注入覆盖条目（null 恢复为从文件读取）。</summary>
        internal static void SetOverridesForTesting(List<ModelProfile> overrides)
        {
            lock (Lock) _overrides = overrides;
        }

        private static ModelProfile BestMatch(List<ModelProfile> entries, string canonicalName)
        {
            if (entries == null) return null;
            ModelProfile best = null;
            var bestLength = -1;
            foreach (var e in entries)
            {
                if (e == null || string.IsNullOrEmpty(e.Prefix)) continue;
                var prefix = NormalizeForLookup(e.Prefix);
                if (!IsPrefixMatch(canonicalName, prefix)) continue;
                if (prefix.Length > bestLength)
                {
                    best = e;
                    bestLength = prefix.Length;
                }
            }
            return best;
        }

        // 以数字结尾的前缀不得吞掉更长的数字：gpt-4.1（gpt-4-1）不命中 gpt-4-1106-preview。
        private static bool IsPrefixMatch(string name, string prefix)
        {
            if (prefix.Length == 0 || !name.StartsWith(prefix, StringComparison.Ordinal)) return false;
            if (name.Length == prefix.Length) return true;
            return !(char.IsDigit(prefix[prefix.Length - 1]) && char.IsDigit(name[prefix.Length]));
        }

        private static List<ModelProfile> GetOverrides()
        {
            lock (Lock)
            {
                if (_overrides != null) return _overrides;
                _overrides = new List<ModelProfile>();
                var path = File.Exists(OverrideFilePath)
                    ? OverrideFilePath
                    : File.Exists(LegacyOverrideFilePath) ? LegacyOverrideFilePath : null;
                if (path == null) return _overrides;
                try
                {
                    var json = File.ReadAllText(path);
                    var parsed = JsonConvert.DeserializeObject<List<ModelProfile>>(json);
                    if (parsed != null) _overrides = parsed.Where(p => p != null && !string.IsNullOrEmpty(p.Prefix)).ToList();
                }
                catch (Exception ex)
                {
                    AgentCoreLog.Warning($"[AgentCore] Failed to load {path}: {ex.Message}");
                }
                return _overrides;
            }
        }
    }
}
