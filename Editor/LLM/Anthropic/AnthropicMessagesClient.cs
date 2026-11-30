using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AgentCore.Editor.Config;
using AgentCore.Editor.Core;
using AgentCore.Editor.Utils;
using Newtonsoft.Json.Linq;

namespace AgentCore.Editor.LLM.Anthropic
{
    /// <summary>
    /// Anthropic 原生 Messages API 客户端（v1.17.0）。
    /// <para>
    /// 与 <see cref="OpenAICompatibleClient"/> 实现同一 <see cref="ILLMClient"/> 接口，上层（AgentLoop、压缩、
    /// 标题生成）无感知。相比经 OpenAI 兼容网关访问 Claude，原生协议带来：显式 prompt caching 断点
    /// （命中部分按 0.1× 计费）、thinking 块签名回放、精确的缓存命中用量上报。
    /// </para>
    /// <para>
    /// 连接参数全部来自 <see cref="ActiveModelConfig"/>（同样受 <see cref="ActiveModelConfig.UseProfile"/> 作用域影响）。
    /// 400 恢复策略：错误提及 thinking/signature → 去掉 thinking 回放并关闭思考后重试一次；
    /// 否则交给 <see cref="RequestPruningRegistry"/> 学习禁用字段后重试一次。
    /// </para>
    /// </summary>
    public class AnthropicMessagesClient : ILLMClient
    {
        /// <summary>Anthropic API 版本头。</summary>
        public const string ApiVersion = "2023-06-01";

        public async Task<ChatCompletionResponse> ChatCompletionAsync(
            List<ChatMessage> messages,
            List<ToolDefinition> tools = null,
            CancellationToken ct = default,
            int? contentMaxTokens = null,
            string reasoningLevelOverride = null)
        {
            var model = ActiveModelConfig.ModelName;
            var ttl1h = ActiveModelConfig.CacheTtl1h;
            var (response, requestBody) = await SendWithRecoveryAsync(messages, tools, stream: false, contentMaxTokens, reasoningLevelOverride, ct);

            using (response)
            {
                bool responseReceived = true;
                bool usageRecorded = false;
                LlmUsage providerUsage = null;
                string responseModel = model;
                string outputText = null;
                string reasoningText = null;
                string toolCallsText = null;
                string body = null;

                try
                {
                    body = await response.Content.ReadAsStringAsync();
                    JObject json;
                    try { json = JObject.Parse(body); }
                    catch (Exception ex) { throw new InvalidOperationException($"Failed to parse Anthropic response: {ex.Message}\n{body}"); }

                    // 某些网关会以 HTTP 200 返回 type=error 的拒绝体，不计入用量
                    if (string.Equals(json.Value<string>("type"), "error", StringComparison.Ordinal))
                    {
                        responseReceived = false;
                    }

                    var acc = AnthropicStreamAccumulator.FromMessage(json, model);
                    responseModel = !string.IsNullOrEmpty(acc.Model) ? acc.Model : model;
                    providerUsage = acc.Usage;
                    var message = acc.BuildMessage();
                    outputText = message?.Content;
                    reasoningText = message?.ReasoningContent;
                    toolCallsText = FormatToolCallsForEstimation(message?.ToolCalls);

                    var finalUsage = FinalizeAndRecordUsage(
                        responseReceived, ref usageRecorded, providerUsage, responseModel,
                        requestBody, outputText, reasoningText, toolCallsText,
                        "anthropic", ttl1h, hasFinalOutputUsage: true);
                    if (message != null) message.Usage = finalUsage;

                    return new ChatCompletionResponse
                    {
                        Id = json.Value<string>("id"),
                        Object = "chat.completion",
                        Model = responseModel,
                        Choices = new List<Choice>
                        {
                            new() { Index = 0, Message = message, FinishReason = AnthropicMessageMapper.MapStopReason(acc.StopReason) }
                        },
                        Usage = ToLegacyUsage(finalUsage),
                        NormalizedUsage = finalUsage
                    };
                }
                finally
                {
                    if (responseReceived && !usageRecorded)
                    {
                        try
                        {
                            FinalizeAndRecordUsage(
                                responseReceived, ref usageRecorded, providerUsage, responseModel,
                                requestBody, outputText ?? body, reasoningText, toolCallsText,
                                "anthropic", ttl1h, hasFinalOutputUsage: false);
                        }
                        catch (Exception ex)
                        {
                            AgentCoreLog.Warning($"[AgentCore] Failed to record fallback Anthropic usage in finally: {ex.Message}");
                        }
                    }
                }
            }
        }

        public async Task<ChatMessage> ChatCompletionStreamAsync(
            List<ChatMessage> messages,
            Action<StreamChunk> onChunk,
            List<ToolDefinition> tools = null,
            CancellationToken ct = default,
            int? contentMaxTokens = null,
            string reasoningLevelOverride = null)
        {
            var model = ActiveModelConfig.ModelName;
            var ttl1h = ActiveModelConfig.CacheTtl1h;
            var (response, requestBody) = await SendWithRecoveryAsync(messages, tools, stream: true, contentMaxTokens, reasoningLevelOverride, ct);

            using (response)
            {
                bool responseReceived = true;
                bool usageRecorded = false;
                bool sawMessageDeltaUsage = false;
                var acc = new AnthropicStreamAccumulator(model);
                var contentBuilder = new StringBuilder();
                var reasoningBuilder = new StringBuilder();
                var toolCallsBuilder = new StringBuilder();

                try
                {
                    using var stream = await response.Content.ReadAsStreamAsync();

                    await AnthropicSseReader.ReadAsync(stream, evt =>
                    {
                        if (evt != null
                            && string.Equals(evt.Value<string>("type"), "message_delta", StringComparison.Ordinal)
                            && evt["usage"] is JObject)
                        {
                            sawMessageDeltaUsage = true;
                        }

                        acc.Process(evt, chunk =>
                        {
                            switch (chunk.Type)
                            {
                                case StreamChunkType.ContentToken:
                                    contentBuilder.Append(chunk.Content);
                                    break;
                                case StreamChunkType.ReasoningToken:
                                    reasoningBuilder.Append(chunk.ReasoningContent);
                                    break;
                                case StreamChunkType.ToolCallDelta:
                                    if (!string.IsNullOrEmpty(chunk.ToolCallDelta?.Function?.Name))
                                        toolCallsBuilder.AppendLine(chunk.ToolCallDelta.Function.Name);
                                    if (!string.IsNullOrEmpty(chunk.ToolCallDelta?.Function?.Arguments))
                                        toolCallsBuilder.Append(chunk.ToolCallDelta.Function.Arguments);
                                    break;
                            }
                            onChunk?.Invoke(chunk);
                        });
                    }, ct);

                    ct.ThrowIfCancellationRequested();
                    if (!acc.Completed)
                        throw new EndOfStreamException("Anthropic stream ended without message_stop.");

                    var message = acc.BuildMessage();
                    var finalUsage = FinalizeAndRecordUsage(
                        responseReceived, ref usageRecorded, acc.Usage, acc.Model ?? model,
                        requestBody,
                        contentBuilder.Length > 0 ? contentBuilder.ToString() : message?.Content,
                        reasoningBuilder.Length > 0 ? reasoningBuilder.ToString() : message?.ReasoningContent,
                        toolCallsBuilder.Length > 0 ? toolCallsBuilder.ToString() : FormatToolCallsForEstimation(message?.ToolCalls),
                        "anthropic-stream", ttl1h, hasFinalOutputUsage: sawMessageDeltaUsage);
                    if (message != null) message.Usage = finalUsage;
                    return message;
                }
                finally
                {
                    if (responseReceived && !usageRecorded)
                    {
                        try
                        {
                            FinalizeAndRecordUsage(
                                responseReceived, ref usageRecorded, acc.Usage, acc.Model ?? model,
                                requestBody,
                                contentBuilder.Length > 0 ? contentBuilder.ToString() : null,
                                reasoningBuilder.Length > 0 ? reasoningBuilder.ToString() : null,
                                toolCallsBuilder.Length > 0 ? toolCallsBuilder.ToString() : null,
                                "anthropic-stream", ttl1h, hasFinalOutputUsage: sawMessageDeltaUsage);
                        }
                        catch (Exception ex)
                        {
                            AgentCoreLog.Warning($"[AgentCore] Failed to record fallback Anthropic stream usage in finally: {ex.Message}");
                        }
                    }
                }
            }
        }

        /// <summary>
        /// 归一化本次 Anthropic 调用的最终用量：
        /// <list type="bullet">
        ///   <item>未收到任何用量（null 或全零）：基于请求体与已生成输出做全量本地估算（<c>IsEstimated = true</c>）。</item>
        ///   <item>已收到 <c>message_start</c> 真实输入/缓存用量但缺少最终输出用量（如中途取消/断流未收到 <c>message_delta</c>）：
        ///     保留真实输入/缓存计数，仅估算缺失的输出/thinking/tool JSON token 并标记 <c>IsEstimated = true</c>。</item>
        ///   <item>完整返回真实输入与输出：按原值保留（<c>IsEstimated = false</c>）。</item>
        /// </list>
        /// </summary>
        internal static LlmUsage ResolveUsage(
            LlmUsage providerUsage,
            string model,
            string requestBodyJson,
            string outputText,
            string reasoningText = null,
            string toolCallsText = null,
            bool hasFinalOutputUsage = true)
        {
            int estContent = TokenCounter.EstimateTokens(outputText);
            int estReasoning = TokenCounter.EstimateTokens(reasoningText);
            int estTools = TokenCounter.EstimateTokens(toolCallsText);
            int estOutput = estContent + estReasoning + estTools;

            if (providerUsage == null || providerUsage.IsEmpty)
            {
                return new LlmUsage
                {
                    Model = model,
                    InputUncached = TokenCounter.EstimateTokens(requestBodyJson),
                    Output = estOutput,
                    Reasoning = estReasoning,
                    Calls = 1,
                    CacheMetricsKnown = false,
                    IsEstimated = true
                };
            }

            var resolved = providerUsage.Clone();
            if (string.IsNullOrEmpty(resolved.Model)) resolved.Model = model;

            if (resolved.TotalInput == 0)
            {
                int estInput = TokenCounter.EstimateTokens(requestBodyJson);
                if (estInput > 0)
                {
                    resolved.InputUncached = estInput;
                    resolved.IsEstimated = true;
                }
            }

            bool shouldEstimateOutput = estOutput > 0
                && (resolved.Output == 0 || (!hasFinalOutputUsage && estOutput > resolved.Output));
            if (shouldEstimateOutput)
            {
                resolved.Output = estOutput;
                if (resolved.Reasoning == 0 && estReasoning > 0)
                    resolved.Reasoning = estReasoning;
                resolved.IsEstimated = true;
            }

            return resolved;
        }

        /// <summary>
        /// 仅在已收到 HTTP 2xx 响应且尚未记账时解析并记录一次用量；防止连接前失败/4xx/5xx 误记以及重复记账。
        /// </summary>
        internal static LlmUsage FinalizeAndRecordUsage(
            bool responseReceived,
            ref bool usageRecorded,
            LlmUsage providerUsage,
            string model,
            string requestBodyJson,
            string outputText,
            string reasoningText,
            string toolCallsText,
            string source,
            bool ttl1h = false,
            bool hasFinalOutputUsage = true)
        {
            if (!responseReceived || usageRecorded) return null;
            usageRecorded = true;
            var resolved = ResolveUsage(
                providerUsage, model, requestBodyJson, outputText, reasoningText, toolCallsText, hasFinalOutputUsage);
            UsageLedger.Record(resolved, source, ttl1h);
            return resolved;
        }

        private static string FormatToolCallsForEstimation(List<ToolCall> toolCalls)
        {
            if (toolCalls == null || toolCalls.Count == 0) return null;
            var sb = new StringBuilder();
            foreach (var tc in toolCalls)
            {
                if (tc?.Function == null) continue;
                if (!string.IsNullOrEmpty(tc.Function.Name)) sb.AppendLine(tc.Function.Name);
                if (!string.IsNullOrEmpty(tc.Function.Arguments)) sb.AppendLine(tc.Function.Arguments);
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }

        /// <summary>
        /// 发送请求；对 400 做一次性恢复重试。返回成功响应与实际发送的请求 JSON（调用方 Dispose），失败抛 <see cref="LlmHttpException"/>。
        /// </summary>
        private static async Task<(HttpResponseMessage Response, string RequestBody)> SendWithRecoveryAsync(
            List<ChatMessage> messages, List<ToolDefinition> tools, bool stream,
            int? contentMaxTokens, string reasoningLevelOverride, CancellationToken ct)
        {
            var endpoint = ActiveModelConfig.Endpoint;
            var model = ActiveModelConfig.ModelName;
            var url = BuildMessagesUrl(endpoint);
            OpenAICompatibleClient.SanitizeMessageToolCalls(messages);

            var options = BuildOptions(stream, contentMaxTokens, reasoningLevelOverride);
            var toolChangesKey = endpoint + "|" + model;
            if (options.ToolChanges && ToolChangesRejected.ContainsKey(toolChangesKey)) options.ToolChanges = false;
            var headers = BuildRequestHeaders(options, tools);
            var json = BuildJson(options, messages, tools);
            AgentCoreLog.Debug($"[AgentCore] Anthropic request: {url} model={model} messages={messages?.Count ?? 0} stream={stream}");

            var sentBody = RequestPruningRegistry.ApplyPruning(endpoint, model, json);
            var response = await OpenAIChatTransporter.SendJsonAsync(url, headers, sentBody, stream, ct);
            if (response.IsSuccessStatusCode) return (response, sentBody);

            var errorBody = await response.Content.ReadAsStringAsync();
            int status = (int)response.StatusCode;
            // 带状态码与 Retry-After，供 FallbackRouter 退避；须在 Dispose 前读取响应头
            var failure = LlmHttpException.FromResponse(response, errorBody);
            response.Dispose();

            if (status == 400)
            {
                string retryJson = null;
                if (AnthropicMessageMapper.UsesToolChanges(options, tools) && IsToolChangeError(errorBody))
                {
                    // 网关 / 平台不支持会话中途工具变更：本会话内记住，退回"只发送已启用工具"
                    AgentCoreLog.Info("[AgentCore] Anthropic 400 on mid-conversation tool changes; retrying with enabled tools only.");
                    ToolChangesRejected[toolChangesKey] = true;
                    options.ToolChanges = false;
                    headers = BuildRequestHeaders(options, tools);
                    retryJson = BuildJson(options, messages, tools);
                }
                else
                {
                    // v1.22.0: 先尝试学习 reasoning 档位（如 "Invalid value: 'xhigh'"）；
                    // 学到后按新约束重建请求再重试一次。
                    var reasoning = RequestPruningRegistry.LearnReasoningFromErrorResponse(
                        endpoint, model, ResolveAttemptedEffort(options), errorBody);
                    if (reasoning.Learned)
                    {
                        AgentCoreLog.Info($"[AgentCore] Anthropic request auto-retry after learning reasoning constraint (next={reasoning.NextSuggestedEffort ?? "?"}).");
                        retryJson = BuildJson(options, messages, tools);
                    }
                    else if (IsThinkingRelatedError(errorBody))
                    {
                        AgentCoreLog.Info("[AgentCore] Anthropic 400 on thinking replay; retrying once without thinking blocks.");
                        options.DropReasoning = true;
                        options.Level = ReasoningParamMapper.ReasoningLevel.Off;
                        retryJson = BuildJson(options, messages, tools);
                    }
                    else
                    {
                        var learned = RequestPruningRegistry.LearnFromErrorResponse(endpoint, model, errorBody);
                        if (learned.Count > 0)
                        {
                            AgentCoreLog.Info($"[AgentCore] Anthropic request auto-retry after learning banned field(s): [{string.Join(", ", learned)}]");
                            retryJson = json;
                        }
                    }
                }

                if (retryJson != null)
                {
                    var retrySentBody = RequestPruningRegistry.ApplyPruning(endpoint, model, retryJson);
                    response = await OpenAIChatTransporter.SendJsonAsync(url, headers, retrySentBody, stream, ct);
                    if (response.IsSuccessStatusCode) return (response, retrySentBody);
                    errorBody = await response.Content.ReadAsStringAsync();
                    failure = LlmHttpException.FromResponse(response, errorBody);
                    response.Dispose();
                }
            }

            throw failure;
        }

        private static AnthropicRequestOptions BuildOptions(bool stream, int? contentMaxTokens, string reasoningLevelOverride)
        {
            var model = ActiveModelConfig.ModelName;
            var profile = ModelRegistry.Lookup(model);
            return new AnthropicRequestOptions
            {
                Model = model,
                Stream = stream,
                ContentMaxTokens = contentMaxTokens ?? ActiveModelConfig.MaxTokens,
                Level = ReasoningParamMapper.ParseLevel(reasoningLevelOverride),
                DefaultReasoningEnabled = ActiveModelConfig.EnableReasoningOutput,
                DefaultEffort = ActiveModelConfig.ReasoningEffort,
                DefaultBudgetTokens = ActiveModelConfig.ReasoningMaxTokens,
                Temperature = ActiveModelConfig.Temperature,
                CacheTtl1h = ActiveModelConfig.CacheTtl1h,
                Profile = profile,
                Endpoint = ActiveModelConfig.Endpoint,
                Dialect = ActiveModelConfig.Dialect,
                ToolChanges = profile.SupportsToolChanges
            };
        }

        /// <summary>本次请求实际发送的 effort 规范名（Auto / Off 时 null）。</summary>
        private static string ResolveAttemptedEffort(AnthropicRequestOptions options)
        {
            var plan = ReasoningParamMapper.ResolveEffectivePlan(
                options.Level, options.DefaultEffort, options.DefaultReasoningEnabled,
                options.Endpoint, options.Model, options.Profile, options.Dialect);
            if (plan.RequestedLevel == ReasoningParamMapper.ReasoningLevel.Auto
                || plan.EffectiveLevel == ReasoningParamMapper.ReasoningLevel.Off)
                return null;
            return ReasoningParamMapper.ToEffortString(plan.EffectiveLevel);
        }

        private static string BuildJson(AnthropicRequestOptions options, List<ChatMessage> messages, List<ToolDefinition> tools)
        {
            var body = AnthropicMessageMapper.BuildRequest(options, messages, tools);
            var extra = ActiveModelConfig.ExtraRequestBody;
            if (!string.IsNullOrWhiteSpace(extra)) RequestEnrichment.MergeExtraBody(body, extra);
            RequestEnrichment.RemoveNullProperties(body);
            return body.ToString(Newtonsoft.Json.Formatting.None);
        }

        /// <summary>
        /// base URL → messages 端点：<c>https://api.anthropic.com</c> 与 <c>https://api.anthropic.com/v1</c> 都映射到
        /// <c>https://api.anthropic.com/v1/messages</c>；已是完整 <c>/messages</c> 地址则原样使用。
        /// </summary>
        public static string BuildMessagesUrl(string endpoint)
        {
            var e = (endpoint ?? string.Empty).Trim().TrimEnd('/');
            if (e.EndsWith("/messages", StringComparison.OrdinalIgnoreCase)) return e;
            if (e.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return e + "/messages";
            return e + "/v1/messages";
        }

        /// <summary>拒绝会话中途工具变更的 endpoint|model（进程内记忆，域重载后重新探测）。</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> ToolChangesRejected = new();

        private static Dictionary<string, string> BuildRequestHeaders(AnthropicRequestOptions options, List<ToolDefinition> tools)
        {
            var headers = BuildHeaders(ActiveModelConfig.ApiKey, ActiveModelConfig.AuthScheme);
            if (AnthropicMessageMapper.UsesToolChanges(options, tools)) headers["anthropic-beta"] = ToolChanges.AnthropicBeta;
            return headers;
        }

        /// <summary>400 是否由会话中途工具变更（defer_loading / tool_addition / 中途 system 消息）引起。</summary>
        internal static bool IsToolChangeError(string errorBody)
        {
            if (string.IsNullOrEmpty(errorBody)) return false;
            var s = errorBody.ToLowerInvariant();
            return s.Contains("defer_loading") || s.Contains("tool_addition") || s.Contains("tool_reference")
                   || s.Contains("anthropic-beta") || s.Contains("role 'system'") || s.Contains("mid-conversation");
        }

        internal static Dictionary<string, string> BuildHeaders(string apiKey, string authScheme)
        {
            var headers = OpenAIChatTransporter.BuildAuthHeaders(apiKey, authScheme != AuthSchemes.Bearer);
            headers["anthropic-version"] = ApiVersion;
            return headers;
        }

        /// <summary>400 是否由 thinking 块回放引起（签名失效 / 历史被编辑 / 思考配置与历史不一致）。</summary>
        internal static bool IsThinkingRelatedError(string errorBody)
        {
            if (string.IsNullOrEmpty(errorBody)) return false;
            var s = errorBody.ToLowerInvariant();
            return s.Contains("thinking") || s.Contains("signature");
        }

        private static Usage ToLegacyUsage(LlmUsage u)
        {
            if (u == null) return null;
            return new Usage { PromptTokens = u.TotalInput, CompletionTokens = u.Output, TotalTokens = u.TotalInput + u.Output };
        }
    }

    /// <summary>
    /// Anthropic SSE 读取器：解析 <c>data:</c> 行为 JSON 事件（事件类型取自 data 内 <c>type</c> 字段，
    /// 不依赖 <c>event:</c> 行）。复用 <see cref="StreamIdleWatchdog"/> 空闲看门狗与 <see cref="StreamingResponseParser"/> 的主线程让步预算。
    /// </summary>
    internal static class AnthropicSseReader
    {
        private const long YieldBudgetMs = 200;

        public static async Task ReadAsync(Stream stream, Action<JObject> onEvent, CancellationToken ct)
        {
            using var reader = new StreamReader(stream);
            using var watchdog = new StreamIdleWatchdog(stream, ct);
            var yieldTimer = System.Diagnostics.Stopwatch.StartNew();

            while (!ct.IsCancellationRequested)
            {
                string line;
                try
                {
                    line = await watchdog.ReadLineAsync(reader);
                }
                catch (Exception ex) when (ct.IsCancellationRequested && !(ex is OperationCanceledException))
                {
                    throw new OperationCanceledException(ct);
                }

                if (line == null)
                    throw new EndOfStreamException("Anthropic stream ended without message_stop.");
                if (!line.StartsWith("data:")) continue;

                var data = line.Substring(5).TrimStart();
                if (data.Length == 0 || data == "[DONE]") continue;

                JObject evt;
                try { evt = JObject.Parse(data); }
                catch (Exception ex)
                {
                    AgentCoreLog.Warning($"[AgentCore] Anthropic SSE parse error: {ex.Message}\nData: {data}");
                    continue;
                }

                onEvent(evt);
                if (evt.Value<string>("type") == "message_stop") return;

                if (yieldTimer.ElapsedMilliseconds >= YieldBudgetMs)
                {
                    await Task.Yield();
                    yieldTimer.Restart();
                }
            }
            ct.ThrowIfCancellationRequested();
        }
    }
}
