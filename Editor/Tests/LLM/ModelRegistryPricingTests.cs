using AgentCore.Editor.LLM;
using NUnit.Framework;

namespace AgentCore.Tests.Editor.LLM
{
    /// <summary>
    /// <see cref="ModelRegistry"/> 定价：网关前缀与点号版本号规范化、各家族非零价格、Anthropic 价目修正、
    /// 长上下文分档价格（阈值上下）以及新增条目不改变原有 reasoning 档位。
    /// </summary>
    [TestFixture]
    public class ModelRegistryPricingTests
    {
        private const double PerM = 1_000_000.0;

        [SetUp]
        public void SetUp() => ModelRegistry.SetOverridesForTesting(new System.Collections.Generic.List<ModelProfile>());

        [TearDown]
        public void TearDown() => ModelRegistry.SetOverridesForTesting(null);

        private static double Cost(string model, int input = 0, int cacheRead = 0, int cacheWrite = 0, int output = 0, bool ttl1h = false)
        {
            var usage = new LlmUsage { Model = model, InputUncached = input, CacheRead = cacheRead, CacheWrite = cacheWrite, Output = output };
            var cost = ModelRegistry.EstimateCostUsd(usage, ttl1h);
            Assert.IsTrue(cost.HasValue, $"{model} should have pricing");
            return cost.Value;
        }

        [TestCase("anthropic/claude-sonnet-4.5", "claude-sonnet-4-5")]
        [TestCase("openrouter/anthropic/claude-opus-4.7", "claude-opus-4-7")]
        [TestCase("anthropic/claude-haiku-4.5", "claude-haiku-4-5")]
        [TestCase("openai/gpt-5.4", "gpt-5.4")]
        [TestCase("openai/gpt-5-4-mini", "gpt-5.4-mini")]
        [TestCase("openai/gpt-4.1-mini", "gpt-4.1-mini")]
        [TestCase("google/gemini-2.5-pro", "gemini-2.5-pro")]
        [TestCase("google/gemini-2-5-flash-lite", "gemini-2.5-flash-lite")]
        [TestCase("deepseek/deepseek-v4.1-flash", "deepseek-v4.1-flash")]
        [TestCase("moonshotai/kimi-k2.5", "kimi-k2.5")]
        [TestCase("qwen/qwen3-coder-plus", "qwen3-coder-plus")]
        [TestCase("z-ai/glm-4.5-air", "glm-4.5-air")]
        [TestCase("us.anthropic.claude-sonnet-4-5-20250929-v1:0", "claude-sonnet-4-5")]
        public void DottedAndProviderPrefixedNames_ResolveToCanonicalEntry(string model, string expectedPrefix)
        {
            Assert.AreEqual(expectedPrefix, ModelRegistry.Lookup(model).Prefix);
        }

        [Test]
        public void NormalizeForLookup_StripsGatewayAndUnifiesDots_WhileNormalizeKeepsDots()
        {
            Assert.AreEqual("claude-sonnet-4-5", ModelRegistry.NormalizeForLookup("anthropic/claude-sonnet-4.5"));
            Assert.AreEqual("gpt-5-4", ModelRegistry.NormalizeForLookup("OpenAI/GPT-5.4"));
            Assert.AreEqual("gpt-5.4", ModelRegistry.Normalize("openai/gpt-5.4"));
        }

        [Test]
        public void DigitBoundary_PreventsShorterVersionFromSwallowingLongerNumbers()
        {
            Assert.AreNotEqual("gpt-4.1", ModelRegistry.Lookup("gpt-4-1106-preview").Prefix);
            Assert.AreEqual("gpt-4.1", ModelRegistry.Lookup("gpt-4.1-2025-04-14").Prefix);
            Assert.AreEqual("claude-opus-4", ModelRegistry.Lookup("claude-opus-4-20250514").Prefix);
            Assert.AreEqual("claude-opus-4-1", ModelRegistry.Lookup("claude-opus-4-1-20250805").Prefix);
        }

        [TestCase("claude-fable-5-2")]
        [TestCase("claude-mythos-5-2")]
        [TestCase("claude-opus-5-5")]
        [TestCase("claude-sonnet-5-5")]
        [TestCase("claude-haiku-5-5")]
        [TestCase("claude-opus-4-1")]
        [TestCase("claude-opus-4")]
        [TestCase("claude-sonnet-4")]
        [TestCase("claude-3-7-sonnet-20250219")]
        [TestCase("claude-3-5-sonnet-20241022")]
        [TestCase("claude-3-5-haiku-20241022")]
        [TestCase("gpt-6.2")]
        [TestCase("gpt-6.2-sol")]
        [TestCase("gpt-6.2-astra")]
        [TestCase("gpt-6.2-mini")]
        [TestCase("gpt-5.4-pro")]
        [TestCase("gpt-5.4-nano")]
        [TestCase("gpt-5.2-codex")]
        [TestCase("gpt-5")]
        [TestCase("gpt-5-codex")]
        [TestCase("gpt-5-mini")]
        [TestCase("gpt-5-nano")]
        [TestCase("gpt-4.1-nano")]
        [TestCase("gpt-4o")]
        [TestCase("gpt-4o-mini")]
        [TestCase("o1")]
        [TestCase("o3")]
        [TestCase("o3-mini")]
        [TestCase("o4-mini")]
        [TestCase("gemini-4-carbon")]
        [TestCase("gemini-4-argon")]
        [TestCase("gemini-4-neon")]
        [TestCase("gemini-4-hydrogen")]
        [TestCase("gemini-3.5-pro")]
        [TestCase("gemini-3.1-pro-preview")]
        [TestCase("gemini-3-pro")]
        [TestCase("gemini-3.5-flash")]
        [TestCase("gemini-3-flash")]
        [TestCase("gemini-2.5-flash")]
        [TestCase("deepseek-v4-pro")]
        [TestCase("deepseek-v4")]
        [TestCase("deepseek-v4-flash")]
        [TestCase("deepseek-reasoner")]
        [TestCase("deepseek-r1")]
        [TestCase("deepseek-chat")]
        [TestCase("deepseek-v3")]
        [TestCase("kimi-k3.1-pro")]
        [TestCase("kimi-k3-pro")]
        [TestCase("kimi-k3")]
        [TestCase("kimi-k2.7")]
        [TestCase("kimi-k2.6")]
        [TestCase("kimi-k2")]
        [TestCase("qwen4-max")]
        [TestCase("qwen3.8-max")]
        [TestCase("qwen3-max")]
        [TestCase("qwen-max")]
        [TestCase("qwen3.8-plus")]
        [TestCase("qwen3.7-plus")]
        [TestCase("qwen3-plus")]
        [TestCase("qwen-plus")]
        [TestCase("qwen3-coder")]
        [TestCase("qwen3.8-flash")]
        [TestCase("qwen3-flash")]
        [TestCase("qwen-turbo")]
        [TestCase("qwen-flash")]
        [TestCase("glm-5.3")]
        [TestCase("glm-5")]
        [TestCase("glm-4.7")]
        [TestCase("glm-4.6")]
        [TestCase("glm-4.5")]
        [TestCase("glm-4-flash")]
        public void MajorModelFamilies_HaveNonZeroPricing(string model)
        {
            var profile = ModelRegistry.Lookup(model);
            Assert.IsTrue(profile.HasPricing, $"{model} resolved to '{profile.Prefix}' without pricing");
            Assert.Greater(profile.InputPrice, 0, model);
            Assert.Greater(profile.OutputPrice, 0, model);
            Assert.Greater(profile.EffectiveCacheReadPrice, 0, model);
            Assert.Less(profile.EffectiveCacheReadPrice, profile.InputPrice, model);
        }

        [Test]
        public void AnthropicPrices_MatchPublishedRates()
        {
            var sonnet55 = ModelRegistry.Lookup("claude-sonnet-5-5");
            Assert.AreEqual(2.0, sonnet55.InputPrice);
            Assert.AreEqual(10.0, sonnet55.OutputPrice);
            Assert.AreEqual(0.10, sonnet55.EffectiveCacheReadPrice, 1e-12);

            var opus55 = ModelRegistry.Lookup("claude-opus-5-5");
            Assert.AreEqual(4.0, opus55.InputPrice);
            Assert.AreEqual(0.20, opus55.EffectiveCacheReadPrice, 1e-12);

            foreach (var id in new[] { "claude-fable-5-2", "claude-mythos-5-2" })
            {
                var p = ModelRegistry.Lookup(id);
                Assert.AreEqual(id, p.Prefix, "5.2 must not fall back to the 5.0 entry");
                Assert.AreEqual(8.0, p.InputPrice, id);
                Assert.AreEqual(40.0, p.OutputPrice, id);
                Assert.AreEqual(0.20, p.EffectiveCacheReadPrice, 1e-12, id);
                Assert.AreEqual(10.0, p.EffectiveCacheWritePrice(false), 1e-12, id);
                Assert.AreEqual(16.0, p.EffectiveCacheWritePrice(true), 1e-12, id);
                Assert.AreEqual(ThinkingMode.AlwaysOn, p.Thinking, id);
            }

            Assert.AreEqual(0.25, ModelRegistry.Lookup("claude-fable-5-1").EffectiveCacheReadPrice, 1e-12);
            Assert.AreEqual(1.0, ModelRegistry.Lookup("claude-fable-5").EffectiveCacheReadPrice, 1e-12);
            Assert.AreEqual(15.0, ModelRegistry.Lookup("claude-opus-4-1").InputPrice);
            Assert.AreEqual(5.0, ModelRegistry.Lookup("claude-opus-4-5").InputPrice);
            Assert.AreEqual(3.0, ModelRegistry.Lookup("claude-sonnet-4-20250514").InputPrice);
            Assert.AreEqual(1.0, ModelRegistry.Lookup("claude-haiku-4-5").InputPrice);
            Assert.AreEqual(0.80, ModelRegistry.Lookup("claude-3-5-haiku-latest").InputPrice, 1e-12);

            // 1M 输出 + 1M 缓存读：Sonnet 5.5 = 10 + 0.10
            Assert.AreEqual(10.10, Cost("claude-sonnet-5-5", cacheRead: 1_000_000, output: 1_000_000), 1e-9);
        }

        [Test]
        public void SpecificPricingEntries_PreserveFamilyReasoningProtocol()
        {
            Assert.AreEqual("xhigh", ModelRegistry.Lookup("gpt-5.4-mini").MaxEffort);
            Assert.AreEqual(ReasoningProtocols.OpenAIEffort, ModelRegistry.Lookup("gpt-5.2-codex").ReasoningProtocol);
            Assert.AreEqual("high", ModelRegistry.Lookup("gpt-5-mini").MaxEffort);
            Assert.IsTrue(string.IsNullOrEmpty(ModelRegistry.Lookup("gpt-4o").ReasoningProtocol));
            Assert.IsTrue(string.IsNullOrEmpty(ModelRegistry.Lookup("gpt-6.2-sol").ReasoningProtocol));
            Assert.AreEqual("low", ModelRegistry.Lookup("o4-mini").MinEffort);
            Assert.AreEqual("minimal", ModelRegistry.Lookup("gemini-4-neon").MinEffort);
            Assert.IsTrue(ModelRegistry.Lookup("deepseek-v4-flash").EchoReasoningContent);
            Assert.AreEqual(ModelFamily.Qwen, ModelRegistry.GetFamily("qwen3-coder-plus"));
            Assert.AreEqual(ModelFamily.Glm, ModelRegistry.GetFamily("glm-4.5-air"));
            Assert.AreEqual(ModelFamily.Unknown, ModelRegistry.GetFamily("kimi-k3.1-pro"));
            Assert.AreEqual(ThinkingMode.BudgetTokens, ModelRegistry.Lookup("anthropic/claude-sonnet-4.5").Thinking);
            Assert.AreEqual(ThinkingMode.AdaptiveExplicit, ModelRegistry.Lookup("anthropic/claude-opus-4.7").Thinking);
        }

        [Test]
        public void LongContextTier_AppliesOnlyAboveThreshold_ForWholeCall()
        {
            // GPT-5.4：272K 及以下标准价，超过后 $5 / $22.50
            Assert.AreEqual((272_000 * 2.50 + 1_000 * 15) / PerM, Cost("gpt-5.4", input: 272_000, output: 1_000), 1e-9);
            Assert.AreEqual((272_001 * 5.0 + 1_000 * 22.50) / PerM, Cost("openai/gpt-5.4", input: 272_001, output: 1_000), 1e-9);

            // 阈值按总输入（含缓存读）判断；长上下文档缓存读价按输入价比例缩放（0.25 × 2 = 0.50）
            Assert.AreEqual((100_000 * 5.0 + 200_000 * 0.50) / PerM, Cost("gpt-5.4-pro", input: 100_000, cacheRead: 200_000), 1e-9);

            // Gemini Pro / Carbon / Argon：200K
            Assert.AreEqual(200_000 * 1.25 / PerM, Cost("gemini-2.5-pro", input: 200_000), 1e-9);
            Assert.AreEqual((200_001 * 2.50 + 10_000 * 15) / PerM, Cost("google/gemini-2.5-pro", input: 200_001, output: 10_000), 1e-9);
            Assert.AreEqual((250_000 * 4.0 + 1_000 * 18) / PerM, Cost("gemini-3.1-pro", input: 250_000, output: 1_000), 1e-9);
            Assert.AreEqual((250_000 * 6.0 + 1_000 * 27) / PerM, Cost("gemini-4-carbon", input: 250_000, output: 1_000), 1e-9);
            Assert.AreEqual((150_000 * 1.50 + 1_000 * 10) / PerM, Cost("gemini-4-argon", input: 150_000, output: 1_000), 1e-9);
            Assert.AreEqual((250_000 * 3.0 + 1_000 * 15) / PerM, Cost("gemini-4-argon", input: 250_000, output: 1_000), 1e-9);

            // Qwen Plus：256K
            Assert.AreEqual((256_000 * 0.40 + 1_000 * 1.20) / PerM, Cost("qwen-plus", input: 256_000, output: 1_000), 1e-9);
            Assert.AreEqual((256_001 * 0.80 + 1_000 * 2.40) / PerM, Cost("qwen3.8-plus", input: 256_001, output: 1_000), 1e-9);

            // Haiku 5.5：100K
            Assert.AreEqual((100_000 * 0.10 + 1_000 * 0.50) / PerM, Cost("claude-haiku-5-5", input: 100_000, output: 1_000), 1e-9);
            Assert.AreEqual((100_001 * 0.50 + 1_000 * 2.50) / PerM, Cost("claude-haiku-5-5", input: 100_001, output: 1_000), 1e-9);

            // 长上下文档的 Anthropic 缓存写入同样按长上下文输入价 × 1.25
            Assert.AreEqual((150_000 * 6.0 + 100_000 * 7.5) / PerM, Cost("claude-sonnet-4-5", input: 150_000, cacheWrite: 100_000), 1e-9);

            // 未声明分档的模型不受影响
            Assert.IsFalse(ModelRegistry.Lookup("gpt-5.4-mini").HasLongContextPricing);
            Assert.AreEqual(1_000_000 * 0.75 / PerM, Cost("gpt-5.4-mini", input: 1_000_000), 1e-9);
        }

        [Test]
        public void SourceApiModels_ResolveWithAccurateNonZeroPricing()
        {
            // SourceAPI available model list: claude-opus-5-5 / 5.5, claude-sonnet-5-5, claude-sonnet-5, claude-haiku-5-5, deepseek-flash, glm-5.3-flash
            var opusDash = ModelRegistry.Lookup("claude-opus-5-5");
            var opusDot = ModelRegistry.Lookup("claude-opus-5.5");
            Assert.AreEqual(4.0, opusDash.InputPrice, 1e-9);
            Assert.AreEqual(20.0, opusDash.OutputPrice, 1e-9);
            Assert.AreEqual(opusDash.InputPrice, opusDot.InputPrice, 1e-9);
            Assert.AreEqual(opusDash.OutputPrice, opusDot.OutputPrice, 1e-9);

            var sonnet55 = ModelRegistry.Lookup("claude-sonnet-5-5");
            Assert.AreEqual(2.0, sonnet55.InputPrice, 1e-9);
            Assert.AreEqual(10.0, sonnet55.OutputPrice, 1e-9);
            Assert.AreEqual(0.10, sonnet55.CacheReadPrice, 1e-9);

            var haiku55 = ModelRegistry.Lookup("claude-haiku-5-5");
            Assert.AreEqual(0.10, haiku55.InputPrice, 1e-9);
            Assert.AreEqual(0.50, haiku55.OutputPrice, 1e-9);

            var dsFlash = ModelRegistry.Lookup("deepseek-flash");
            Assert.AreEqual(0.29, dsFlash.InputPrice, 1e-9);
            Assert.AreEqual(1.14, dsFlash.OutputPrice, 1e-9);
            Assert.AreEqual(0.006, dsFlash.CacheReadPrice, 1e-9);

            var glmFlash = ModelRegistry.Lookup("glm-5.3-flash");
            Assert.AreEqual(0.15, glmFlash.InputPrice, 1e-9);
            Assert.AreEqual(0.50, glmFlash.OutputPrice, 1e-9);
            Assert.AreEqual(0.03, glmFlash.CacheReadPrice, 1e-9);

            var glm53 = ModelRegistry.Lookup("glm-5.3");
            Assert.AreEqual(1.0, glm53.InputPrice, 1e-9);
        }

        [Test]
        public void UserOverride_CanDeclareLongContextTier()
        {
            ModelRegistry.SetOverridesForTesting(new System.Collections.Generic.List<ModelProfile>
            {
                new ModelProfile
                {
                    Prefix = "my-model", Family = ModelFamily.Unknown, InputPrice = 1, OutputPrice = 2,
                    LongContextThreshold = 10, LongContextInputPrice = 3, LongContextOutputPrice = 4,
                },
            });

            Assert.AreEqual((10 * 1.0 + 1 * 2.0) / PerM, Cost("my-model", input: 10, output: 1), 1e-12);
            Assert.AreEqual((11 * 3.0 + 1 * 4.0) / PerM, Cost("my-model-v2", input: 11, output: 1), 1e-12);
        }
    }
}
