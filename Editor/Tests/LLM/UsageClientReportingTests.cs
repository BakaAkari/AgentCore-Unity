using System;
using System.Collections.Generic;
using System.IO;
using AgentCore.Editor.LLM;
using AgentCore.Editor.LLM.Anthropic;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace AgentCore.Tests.Editor.LLM
{
    /// <summary>
    /// OpenAI / Anthropic / Vision 客户端用量上报可靠性与本地估算兜底的单元测试：
    /// 覆盖正常服务端 usage、流中断/取消后部分输出估算且单次记账、缺失 usage 兜底、
    /// 连接前/HTTP 错误不记账以及 Vision OpenAI/Anthropic 分支记账路径。
    /// </summary>
    [TestFixture]
    public class UsageClientReportingTests
    {
        private string _tempDir;
        private string _historyPath;
        private DateTime _now;
        private List<LlmUsage> _recordedEvents;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "AgentCore_UsageClientReportingTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _historyPath = Path.Combine(_tempDir, "UsageHistory.json");
            _now = new DateTime(2026, 11, 30, 14, 0, 0, DateTimeKind.Local);
            _recordedEvents = new List<LlmUsage>();

            UsageLedger.ConfigureForTesting(() => _historyPath, () => _now);
            UsageLedger.OnUsageRecorded += HandleUsageRecorded;
        }

        [TearDown]
        public void TearDown()
        {
            UsageLedger.OnUsageRecorded -= HandleUsageRecorded;
            UsageLedger.ResetTestingOverrides();
            if (!string.IsNullOrEmpty(_tempDir) && Directory.Exists(_tempDir))
            {
                try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore temp cleanup failure */ }
            }
        }

        private void HandleUsageRecorded(LlmUsage usage)
        {
            if (usage != null) _recordedEvents.Add(usage);
        }

        // ==================== OpenAI ====================

        [Test]
        public void OpenAI_ProviderUsagePresent_RecordsExactCounts_NotEstimated_AndNoDoubleRecord()
        {
            var providerUsage = new LlmUsage
            {
                Model = "gpt-5.4",
                InputUncached = 400,
                CacheRead = 1200,
                CacheWrite = 100,
                Output = 250,
                Reasoning = 60,
                CacheMetricsKnown = true
            };

            bool usageRecorded = false;
            var first = OpenAICompatibleClient.FinalizeAndRecordUsage(
                responseReceived: true,
                usageRecorded: ref usageRecorded,
                providerUsage: providerUsage,
                model: "fallback-model",
                requestBodyJson: "{\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]}",
                outputText: "response text",
                reasoningText: null,
                toolCallsText: null,
                source: "openai-stream");

            // 模拟 finally 再次进入：必须幂等，不得重复记账
            var second = OpenAICompatibleClient.FinalizeAndRecordUsage(
                responseReceived: true,
                usageRecorded: ref usageRecorded,
                providerUsage: providerUsage,
                model: "fallback-model",
                requestBodyJson: "{\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]}",
                outputText: "response text",
                reasoningText: null,
                toolCallsText: null,
                source: "openai-stream");

            Assert.IsNotNull(first);
            Assert.IsNull(second, "Second call after usageRecorded=true must be ignored.");
            Assert.IsTrue(usageRecorded);
            Assert.IsFalse(first.IsEstimated);
            Assert.AreEqual("gpt-5.4", first.Model);
            Assert.AreEqual(400, first.InputUncached);
            Assert.AreEqual(1200, first.CacheRead);
            Assert.AreEqual(100, first.CacheWrite);
            Assert.AreEqual(250, first.Output);
            Assert.AreEqual(60, first.Reasoning);

            Assert.AreEqual(1, _recordedEvents.Count);
            Assert.AreEqual(1, UsageLedger.Session.Calls);
            Assert.AreEqual(1700, UsageLedger.Session.TotalInput);
            Assert.AreEqual(250, UsageLedger.Session.Output);
        }

        [Test]
        public void OpenAI_MissingOrZeroUsage_After2xx_FallsBackToLocalEstimation()
        {
            var requestJson = "{\"model\":\"qwen3-coder\",\"messages\":[{\"role\":\"system\",\"content\":\"You are a Unity assistant.\"},{\"role\":\"user\",\"content\":\"Create a player controller script.\"}]}";
            var partialOutput = "Here is a PlayerController implementation using CharacterController.";
            var partialReasoning = "Let me check the required Unity lifecycle methods first.";
            var partialTools = "manage_script\n{\"action\":\"create\",\"path\":\"Assets/Scripts/PlayerController.cs\"}";

            bool usageRecorded = false;
            // 传入全零 usage（如部分网关省略或返回 0）
            var zeroUsage = new LlmUsage { Model = "qwen3-coder" };
            var resolved = OpenAICompatibleClient.FinalizeAndRecordUsage(
                responseReceived: true,
                usageRecorded: ref usageRecorded,
                providerUsage: zeroUsage,
                model: "qwen3-coder",
                requestBodyJson: requestJson,
                outputText: partialOutput,
                reasoningText: partialReasoning,
                toolCallsText: partialTools,
                source: "openai-stream");

            Assert.IsNotNull(resolved);
            Assert.IsTrue(resolved.IsEstimated);
            Assert.AreEqual("qwen3-coder", resolved.Model);
            Assert.Greater(resolved.InputUncached, 0);
            Assert.Greater(resolved.Output, 0);
            Assert.Greater(resolved.Reasoning, 0);
            Assert.GreaterOrEqual(resolved.Output, resolved.Reasoning);
            Assert.AreEqual(1, _recordedEvents.Count);
            Assert.IsTrue(_recordedEvents[0].IsEstimated);
            Assert.AreEqual(1, UsageLedger.Session.Calls);
        }

        [Test]
        public void OpenAI_PreConnectOrHttpError_ResponseNotReceived_RecordsNothing()
        {
            bool usageRecorded = false;
            var result = OpenAICompatibleClient.FinalizeAndRecordUsage(
                responseReceived: false,
                usageRecorded: ref usageRecorded,
                providerUsage: null,
                model: "gpt-5.4",
                requestBodyJson: "{\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]}",
                outputText: "should not be recorded",
                reasoningText: null,
                toolCallsText: null,
                source: "openai");

            Assert.IsNull(result);
            Assert.IsFalse(usageRecorded);
            Assert.AreEqual(0, _recordedEvents.Count);
            Assert.AreEqual(0, UsageLedger.Session.Calls);
        }

        // ==================== Anthropic ====================

        [Test]
        public void Anthropic_ProviderUsageComplete_RecordsExactCounts_NotEstimated()
        {
            var providerUsage = new LlmUsage
            {
                Model = "claude-sonnet-4-6",
                InputUncached = 300,
                CacheRead = 8000,
                CacheWrite = 500,
                Output = 420,
                CacheMetricsKnown = true
            };

            bool usageRecorded = false;
            var resolved = AnthropicMessagesClient.FinalizeAndRecordUsage(
                responseReceived: true,
                usageRecorded: ref usageRecorded,
                providerUsage: providerUsage,
                model: "claude-sonnet-4-6",
                requestBodyJson: "{\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}",
                outputText: "A long response text that must not override exact provider output count.",
                reasoningText: "Some thinking text.",
                toolCallsText: null,
                source: "anthropic-stream",
                ttl1h: false,
                hasFinalOutputUsage: true);

            Assert.IsNotNull(resolved);
            Assert.IsFalse(resolved.IsEstimated);
            Assert.AreEqual(300, resolved.InputUncached);
            Assert.AreEqual(8000, resolved.CacheRead);
            Assert.AreEqual(500, resolved.CacheWrite);
            Assert.AreEqual(420, resolved.Output);
            Assert.AreEqual(1, UsageLedger.Session.Calls);
            Assert.AreEqual(8800, UsageLedger.Session.TotalInput);
            Assert.AreEqual(420, UsageLedger.Session.Output);
        }

        [Test]
        public void Anthropic_AbortedAfterMessageStart_PreservesRealInputAndCache_EstimatesMissingOutputOnce()
        {
            // 模拟 message_start 已写入真实输入/缓存计数，但流在 message_delta 前取消/断流（Output=0）
            var acc = new AnthropicStreamAccumulator("claude-opus-4-6");
            acc.Process(JObject.Parse(@"{
                ""type"": ""message_start"",
                ""message"": {
                    ""model"": ""claude-opus-4-6"",
                    ""usage"": {
                        ""input_tokens"": 512,
                        ""cache_read_input_tokens"": 12000,
                        ""cache_creation_input_tokens"": 256,
                        ""output_tokens"": 0
                    }
                }
            }"), null);

            bool usageRecorded = false;
            var first = AnthropicMessagesClient.FinalizeAndRecordUsage(
                responseReceived: true,
                usageRecorded: ref usageRecorded,
                providerUsage: acc.Usage,
                model: acc.Model,
                requestBodyJson: "{\"messages\":[{\"role\":\"user\",\"content\":\"refactor\"}]}",
                outputText: "Partial streamed answer before cancellation occurred.",
                reasoningText: "Analyzing the codebase dependencies step by step.",
                toolCallsText: "manage_script\n{\"action\":\"read\",\"path\":\"Assets/Foo.cs\"}",
                source: "anthropic-stream",
                ttl1h: false,
                hasFinalOutputUsage: false);

            // 模拟二次调用不得重复记账
            var second = AnthropicMessagesClient.FinalizeAndRecordUsage(
                responseReceived: true,
                usageRecorded: ref usageRecorded,
                providerUsage: acc.Usage,
                model: acc.Model,
                requestBodyJson: "{\"messages\":[]}",
                outputText: "Partial streamed answer",
                reasoningText: null,
                toolCallsText: null,
                source: "anthropic-stream",
                ttl1h: false,
                hasFinalOutputUsage: false);

            Assert.IsNotNull(first);
            Assert.IsNull(second);
            Assert.IsTrue(first.IsEstimated, "Estimated partial output must mark IsEstimated=true.");
            Assert.AreEqual(512, first.InputUncached, "Real input_tokens from message_start must be preserved.");
            Assert.AreEqual(12000, first.CacheRead, "Real cache_read_input_tokens must be preserved.");
            Assert.AreEqual(256, first.CacheWrite, "Real cache_creation_input_tokens must be preserved.");
            Assert.IsTrue(first.CacheMetricsKnown);
            Assert.Greater(first.Output, 0, "Missing output tokens must be locally estimated.");
            Assert.Greater(first.Reasoning, 0, "Partial thinking tokens should be tracked inside estimated output.");
            Assert.AreEqual(1, _recordedEvents.Count);
            Assert.AreEqual(1, UsageLedger.Session.Calls);
        }

        [Test]
        public void Anthropic_NoUsageArrivedAfter2xx_FallsBackToFullLocalEstimation()
        {
            bool usageRecorded = false;
            var resolved = AnthropicMessagesClient.FinalizeAndRecordUsage(
                responseReceived: true,
                usageRecorded: ref usageRecorded,
                providerUsage: null,
                model: "claude-sonnet-4-6",
                requestBodyJson: "{\"system\":\"Unity helper\",\"messages\":[{\"role\":\"user\",\"content\":\"explain prefabs\"}]}",
                outputText: "Prefabs are reusable asset templates in Unity.",
                reasoningText: null,
                toolCallsText: null,
                source: "anthropic-stream",
                ttl1h: false,
                hasFinalOutputUsage: false);

            Assert.IsNotNull(resolved);
            Assert.IsTrue(resolved.IsEstimated);
            Assert.AreEqual("claude-sonnet-4-6", resolved.Model);
            Assert.Greater(resolved.InputUncached, 0);
            Assert.Greater(resolved.Output, 0);
            Assert.AreEqual(1, UsageLedger.Session.Calls);
        }

        [Test]
        public void Anthropic_PreConnectOrHttpError_ResponseNotReceived_RecordsNothing()
        {
            bool usageRecorded = false;
            var resolved = AnthropicMessagesClient.FinalizeAndRecordUsage(
                responseReceived: false,
                usageRecorded: ref usageRecorded,
                providerUsage: null,
                model: "claude-sonnet-4-6",
                requestBodyJson: "{\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}",
                outputText: null,
                reasoningText: null,
                toolCallsText: null,
                source: "anthropic");

            Assert.IsNull(resolved);
            Assert.IsFalse(usageRecorded);
            Assert.AreEqual(0, _recordedEvents.Count);
            Assert.AreEqual(0, UsageLedger.Session.Calls);
        }

        // ==================== Vision ====================

        [Test]
        public void Vision_OpenAI_ProviderUsagePresent_RecordsExactCounts_ViaVisionOpenAI()
        {
            var rawUsage = JObject.Parse(@"{
                ""prompt_tokens"": 1024,
                ""completion_tokens"": 180,
                ""prompt_tokens_details"": { ""cached_tokens"": 256 }
            }");

            var recorded = VisionLLMClient.RecordOpenAIVisionUsage(
                rawUsage,
                model: "gpt-4o",
                prompt: "Describe the Unity SceneView screenshot.",
                outputText: "The scene shows a lit cube on a plane.");

            Assert.IsNotNull(recorded);
            Assert.IsFalse(recorded.IsEstimated);
            Assert.AreEqual("gpt-4o", recorded.Model);
            Assert.AreEqual(768, recorded.InputUncached);
            Assert.AreEqual(256, recorded.CacheRead);
            Assert.AreEqual(1024, recorded.TotalInput);
            Assert.AreEqual(180, recorded.Output);
            Assert.AreEqual(1, _recordedEvents.Count);
            Assert.AreEqual(1, UsageLedger.Session.Calls);
            Assert.AreEqual(1024, UsageLedger.Session.TotalInput);
            Assert.AreEqual(180, UsageLedger.Session.Output);
        }

        [Test]
        public void Vision_OpenAI_MissingUsage_FallsBackToImageAndTextEstimation()
        {
            var recorded = VisionLLMClient.RecordOpenAIVisionUsage(
                usageJson: null,
                model: "qwen2.5-vl-72b",
                prompt: "Check UI alignment and visible errors.",
                outputText: "The top toolbar is aligned cleanly with no overlapping buttons.",
                imageCount: 1);

            Assert.IsNotNull(recorded);
            Assert.IsTrue(recorded.IsEstimated);
            Assert.AreEqual("qwen2.5-vl-72b", recorded.Model);
            Assert.Greater(recorded.InputUncached, VisionLLMClient.EstimatedTokensPerImage);
            Assert.Greater(recorded.Output, 0);
            Assert.AreEqual(1, _recordedEvents.Count);
            Assert.IsTrue(_recordedEvents[0].IsEstimated);
            Assert.AreEqual(1, UsageLedger.Session.Calls);
        }

        [Test]
        public void Vision_Anthropic_MissingUsage_FallsBackToEstimatedUsage()
        {
            var recorded = VisionLLMClient.RecordAnthropicVisionUsage(
                providerUsage: null,
                model: "claude-sonnet-4-6",
                prompt: "Inspect lighting in this game view.",
                outputText: "Warm directional lighting casts soft shadows to the right.",
                imageCount: 1);

            Assert.IsNotNull(recorded);
            Assert.IsTrue(recorded.IsEstimated);
            Assert.AreEqual("claude-sonnet-4-6", recorded.Model);
            Assert.Greater(recorded.InputUncached, VisionLLMClient.EstimatedTokensPerImage);
            Assert.Greater(recorded.Output, 0);
            Assert.AreEqual(1, _recordedEvents.Count);
            Assert.AreEqual(1, UsageLedger.Session.Calls);
        }

        [Test]
        public void Vision_Anthropic_ProviderUsagePresent_PreservesExactCounts()
        {
            var providerUsage = new LlmUsage
            {
                Model = "claude-sonnet-4-6",
                InputUncached = 1500,
                CacheRead = 0,
                Output = 220,
                CacheMetricsKnown = true
            };

            var recorded = VisionLLMClient.RecordAnthropicVisionUsage(
                providerUsage,
                model: "claude-sonnet-4-6",
                prompt: "Inspect lighting.",
                outputText: "Warm lighting.",
                imageCount: 1);

            Assert.IsNotNull(recorded);
            Assert.IsFalse(recorded.IsEstimated);
            Assert.AreEqual(1500, recorded.InputUncached);
            Assert.AreEqual(220, recorded.Output);
            Assert.AreEqual(1, UsageLedger.Session.Calls);
        }
    }
}
