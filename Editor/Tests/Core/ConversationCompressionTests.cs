using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgentCore.Editor.Config;
using AgentCore.Editor.Core.Compression;
using AgentCore.Editor.LLM;
using NUnit.Framework;

namespace AgentCore.Tests.Editor.Core
{
    /// <summary>
    /// v1.24.0 EditMode tests for manual one-click context compaction
    /// (<see cref="ConversationCompressor.CanCompress"/> and <see cref="ConversationCompressor.ForceCompressAsync"/>).
    /// </summary>
    [TestFixture]
    public class ConversationCompressionTests
    {
        private sealed class FakeCompressionLlmClient : ILLMClient
        {
            public string SummaryToReturn { get; set; } = "Concise summary of earlier discussion.";
            public int CallCount { get; private set; }

            public Task<ChatCompletionResponse> ChatCompletionAsync(
                List<ChatMessage> messages,
                List<ToolDefinition> tools = null,
                CancellationToken ct = default,
                int? contentMaxTokens = null,
                string reasoningLevelOverride = null)
            {
                ct.ThrowIfCancellationRequested();
                CallCount++;

                var response = new ChatCompletionResponse
                {
                    Choices = new List<Choice>
                    {
                        new Choice
                        {
                            Message = ChatMessage.Assistant(SummaryToReturn)
                        }
                    }
                };
                return Task.FromResult(response);
            }

            public Task<ChatMessage> ChatCompletionStreamAsync(
                List<ChatMessage> messages,
                Action<StreamChunk> onChunk,
                List<ToolDefinition> tools = null,
                CancellationToken ct = default,
                int? contentMaxTokens = null,
                string reasoningLevelOverride = null)
            {
                throw new NotSupportedException("Streaming is not used by ConversationCompressor.");
            }
        }

        private static List<ChatMessage> BuildConversation(int turns, int bodyRepeat = 12)
        {
            var messages = new List<ChatMessage>
            {
                ChatMessage.System("Primary system prompt for unit testing.")
            };

            var filler = string.Join(" ", Enumerable.Repeat("unity_scene_hierarchy_details", bodyRepeat));
            for (int i = 1; i <= turns; i++)
            {
                messages.Add(ChatMessage.User($"User turn {i}: {filler}"));
                messages.Add(ChatMessage.Assistant($"Assistant reply {i}: {filler}"));
            }

            return messages;
        }

        [Test]
        public void CanCompress_ReturnsFalseWhenTooFewMessages_AndTrueWhenOlderMessagesExist()
        {
            var client = new FakeCompressionLlmClient();
            var metrics = new CompressionMetrics();
            var compressor = new ConversationCompressor(client, client, metrics);

            Assert.IsFalse(compressor.CanCompress(null));
            Assert.IsFalse(compressor.CanCompress(new List<ChatMessage>()));

            // System + 6 turns (12 messages) -> keeping 10 recent leaves only 2 older messages (<= 2 threshold)
            var shortHistory = BuildConversation(turns: 6, bodyRepeat: 2);
            Assert.IsFalse(compressor.CanCompress(shortHistory));

            // System + 8 turns (16 messages) -> keeping 10 recent leaves 6 older messages (> 2 threshold)
            var compressibleHistory = BuildConversation(turns: 8, bodyRepeat: 2);
            Assert.IsTrue(compressor.CanCompress(compressibleHistory));
        }

        [Test]
        public void ForceCompressAsync_CompressesBelowAutomaticThreshold_PreservesRecentMessages_AndUpdatesMetrics()
        {
            var client = new FakeCompressionLlmClient
            {
                SummaryToReturn = "Summary of turns 1-3: inspected scene and scripts."
            };
            var metrics = new CompressionMetrics();
            var compressor = new ConversationCompressor(client, client, metrics);

            // 8 turns = 1 system + 16 conversation messages -> oldest 6 messages eligible, 10 most recent preserved
            var messages = BuildConversation(turns: 8, bodyRepeat: 20);
            var preservedRecent = messages.Skip(messages.Count - 10).Select(m => m.Content).ToList();
            int originalCount = messages.Count;

            // Automatic threshold (70%) must NOT trigger on a huge context window (e.g. 200K)
            bool autoCompressed = compressor.CompressIfNeededAsync(messages, maxContextTokens: 200_000, CancellationToken.None)
                .GetAwaiter().GetResult();
            Assert.IsFalse(autoCompressed, "Automatic compression should not trigger below 70% threshold.");
            Assert.AreEqual(0, client.CallCount);
            Assert.AreEqual(originalCount, messages.Count);

            // Manual ForceCompressAsync MUST compress even far below 70%
            var result = compressor.ForceCompressAsync(messages, CancellationToken.None).GetAwaiter().GetResult();

            Assert.IsNotNull(result);
            Assert.IsTrue(result.Compressed);
            Assert.AreEqual(ConversationCompressionStatus.Compressed, result.Status);
            Assert.AreEqual(6, result.RemovedMessageCount);
            Assert.Greater(result.OriginalTokens, result.SummaryTokens);
            Assert.Greater(result.TokensSaved, 0);
            Assert.Less(result.NewTotalTokens, result.PreviousTotalTokens);
            Assert.AreEqual(1, client.CallCount);

            // Structure: [0] original system prompt, [1] [conversation summary], [2..11] 10 preserved recent messages
            Assert.AreEqual(12, messages.Count);
            Assert.AreEqual("system", messages[0].Role);
            Assert.AreEqual("Primary system prompt for unit testing.", messages[0].Content);
            Assert.AreEqual("system", messages[1].Role);
            StringAssert.StartsWith("[conversation summary]", messages[1].Content);
            StringAssert.Contains("Summary of turns 1-3", messages[1].Content);

            var actualRecent = messages.Skip(2).Select(m => m.Content).ToList();
            CollectionAssert.AreEqual(preservedRecent, actualRecent);

            // Metrics updated
            Assert.AreEqual(1, metrics.ConversationCompressionCount);
            Assert.AreEqual(1, metrics.ConversationCompressionSuccessCount);
            Assert.AreEqual(6, metrics.ConversationMessagesCompressed);
            Assert.Greater(metrics.ConversationTokensSaved, 0);
        }

        [Test]
        public void ForceCompressAsync_TooFewMessages_ReturnsNotEnoughMessagesWithoutCallingLlm()
        {
            var client = new FakeCompressionLlmClient();
            var metrics = new CompressionMetrics();
            var compressor = new ConversationCompressor(client, client, metrics);

            var shortHistory = BuildConversation(turns: 5, bodyRepeat: 4);
            int originalCount = shortHistory.Count;

            var result = compressor.ForceCompressAsync(shortHistory, CancellationToken.None).GetAwaiter().GetResult();

            Assert.IsNotNull(result);
            Assert.IsFalse(result.Compressed);
            Assert.AreEqual(ConversationCompressionStatus.NotEnoughMessages, result.Status);
            Assert.AreEqual(0, result.RemovedMessageCount);
            Assert.AreEqual(0, client.CallCount);
            Assert.AreEqual(originalCount, shortHistory.Count);
            Assert.AreEqual(0, metrics.ConversationCompressionCount);
        }

        [Test]
        public void ForceCompressAsync_WorksEvenWhenAutomaticCompressionDisabled()
        {
            var settings = AgentCoreSettings.instance;
            bool originalEnabled = settings.compressionEnabled;

            try
            {
                settings.compressionEnabled = false;

                var client = new FakeCompressionLlmClient { SummaryToReturn = "Manual summary." };
                var metrics = new CompressionMetrics();
                var compressor = new ConversationCompressor(client, client, metrics);
                var messages = BuildConversation(turns: 8, bodyRepeat: 12);

                // Automatic path respects compressionEnabled == false
                bool autoCompressed = compressor.CompressIfNeededAsync(messages, maxContextTokens: 100, CancellationToken.None)
                    .GetAwaiter().GetResult();
                Assert.IsFalse(autoCompressed);
                Assert.AreEqual(0, client.CallCount);

                // Explicit manual ForceCompressAsync still compresses
                var result = compressor.ForceCompressAsync(messages, CancellationToken.None).GetAwaiter().GetResult();
                Assert.IsTrue(result.Compressed);
                Assert.AreEqual(1, client.CallCount);
            }
            finally
            {
                settings.compressionEnabled = originalEnabled;
            }
        }

        [Test]
        public void ForceCompressAsync_EmptySummary_LeavesMessagesUnchanged()
        {
            var client = new FakeCompressionLlmClient { SummaryToReturn = "   " };
            var metrics = new CompressionMetrics();
            var compressor = new ConversationCompressor(client, client, metrics);
            var messages = BuildConversation(turns: 8, bodyRepeat: 8);
            var snapshot = messages.Select(m => m.Content).ToList();

            var result = compressor.ForceCompressAsync(messages, CancellationToken.None).GetAwaiter().GetResult();

            Assert.IsFalse(result.Compressed);
            Assert.AreEqual(ConversationCompressionStatus.EmptySummary, result.Status);
            Assert.AreEqual(1, client.CallCount);
            CollectionAssert.AreEqual(snapshot, messages.Select(m => m.Content).ToList());
            Assert.AreEqual(0, metrics.ConversationCompressionSuccessCount);
        }

        [Test]
        public void ForceCompressAsync_DoesNotSplitToolCallPairAtBoundary()
        {
            var client = new FakeCompressionLlmClient { SummaryToReturn = "Summary before tool pair." };
            var metrics = new CompressionMetrics();
            var compressor = new ConversationCompressor(client, client, metrics);

            var messages = new List<ChatMessage>
            {
                ChatMessage.System("System prompt.")
            };

            // 4 older user/assistant messages (indices 1..4)
            for (int i = 1; i <= 2; i++)
            {
                messages.Add(ChatMessage.User($"Older user {i} " + new string('a', 120)));
                messages.Add(ChatMessage.Assistant($"Older assistant {i} " + new string('b', 120)));
            }

            // Place an assistant tool_call + tool result right across the boundary (indices 5 & 6)
            var toolCall = new ToolCall
            {
                Id = "call_boundary_01",
                Type = "function",
                Function = new FunctionCall { Name = "manage_scene", Arguments = "{\"action\":\"get_hierarchy\"}" }
            };
            messages.Add(ChatMessage.Assistant(null, new List<ToolCall> { toolCall }));
            messages.Add(ChatMessage.Tool("call_boundary_01", "{\"ok\":true}"));

            // 9 more recent messages so messages.Count - 10 lands right between index 5 and index 6
            for (int i = 1; i <= 4; i++)
            {
                messages.Add(ChatMessage.User($"Recent user {i}"));
                messages.Add(ChatMessage.Assistant($"Recent assistant {i}"));
            }
            messages.Add(ChatMessage.User("Latest user message"));

            var result = compressor.ForceCompressAsync(messages, CancellationToken.None).GetAwaiter().GetResult();

            Assert.IsTrue(result.Compressed);
            Assert.AreEqual(4, result.RemovedMessageCount, "Compression must stop before the assistant tool_call message.");

            // Verify assistant tool_call and its matching tool result both survived intact and adjacent
            int assistantToolIdx = messages.FindIndex(m => m.Role == "assistant" && m.ToolCalls != null && m.ToolCalls.Count == 1);
            Assert.Greater(assistantToolIdx, 0, "Assistant tool_call message should be preserved.");
            Assert.Less(assistantToolIdx + 1, messages.Count);
            Assert.AreEqual("tool", messages[assistantToolIdx + 1].Role);
            Assert.AreEqual("call_boundary_01", messages[assistantToolIdx + 1].ToolCallId);
        }
    }
}
