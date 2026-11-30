using System;
using System.IO;
using AgentCore.Editor.Tools.Native.Scripting;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;

namespace AgentCore.Tests.Editor.Tools
{
    /// <summary>
    /// <see cref="ManageScriptTool"/> <c>action="create"</c> 单元测试：
    /// 覆盖传入自定义 <c>content</c> 原样落盘、缺失/null/全空白 <c>content</c> 回退模板、
    /// 以及目标脚本已存在时报错且不覆盖原内容。
    /// </summary>
    [TestFixture]
    public class ManageScriptCreateTests
    {
        private ManageScriptTool _tool;
        private string _testFolderAssetPath;
        private string _testFolderFullPath;
        private string _testNamespace;

        [SetUp]
        public void SetUp()
        {
            _tool = new ManageScriptTool();
            var suffix = Guid.NewGuid().ToString("N").Substring(0, 12);
            _testFolderAssetPath = $"Assets/__AgentCore_ManageScriptCreateTests_{suffix}";
            _testFolderFullPath = Path.GetFullPath(_testFolderAssetPath);
            _testNamespace = $"AgentCoreTests_{suffix}";
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                if (!string.IsNullOrEmpty(_testFolderAssetPath) && AssetDatabase.IsValidFolder(_testFolderAssetPath))
                {
                    AssetDatabase.DeleteAsset(_testFolderAssetPath);
                }
            }
            catch
            {
                // 回退到文件系统清理
            }

            try
            {
                if (!string.IsNullOrEmpty(_testFolderFullPath) && Directory.Exists(_testFolderFullPath))
                    Directory.Delete(_testFolderFullPath, recursive: true);

                var folderMeta = _testFolderFullPath + ".meta";
                if (File.Exists(folderMeta))
                    File.Delete(folderMeta);
            }
            catch
            {
                // 临时目录清理失败不影响测试断言
            }
        }

        [Test]
        public void Create_WithNonEmptyContent_WritesExactVerbatimContent_AndReportsContentSource()
        {
            var scriptAssetPath = $"{_testFolderAssetPath}/CustomBehavior.cs";
            var scriptFullPath = Path.GetFullPath(scriptAssetPath);
            var verbatimContent = $"// Exact header comment (UTF-8: 中文)\nusing UnityEngine;\n\nnamespace {_testNamespace}\n{{\n    public sealed class CustomBehavior : MonoBehaviour\n    {{\n        public int Value => 42;\n    }}\n}}\n";

            var result = _tool.ExecuteAsync(new JObject
            {
                ["action"] = "create",
                ["path"] = scriptAssetPath,
                ["content"] = verbatimContent
            }).GetAwaiter().GetResult();

            Assert.IsTrue(result.Success, $"Expected success, got error: {result.Error}");
            Assert.IsTrue(result.IsCompileRelated, "Creating a .cs file should mark IsCompileRelated.");
            Assert.IsTrue(File.Exists(scriptFullPath), "Script file should exist on disk.");
            Assert.AreEqual(verbatimContent, File.ReadAllText(scriptFullPath), "Content must be written verbatim without template wrapping.");

            var payload = JObject.Parse(result.Output);
            var data = payload["data"] as JObject;
            Assert.IsNotNull(data);
            Assert.AreEqual("content", data.Value<string>("source"));
            Assert.AreEqual(scriptAssetPath, data.Value<string>("path"));
            Assert.AreEqual(System.Text.Encoding.UTF8.GetByteCount(verbatimContent), data.Value<int>("bytes"));
        }

        [Test]
        public void Create_WithMissingContent_UsesTemplate_AndReportsTemplateSource()
        {
            var scriptAssetPath = $"{_testFolderAssetPath}/BoilerplateScript.cs";
            var scriptFullPath = Path.GetFullPath(scriptAssetPath);

            var result = _tool.ExecuteAsync(new JObject
            {
                ["action"] = "create",
                ["path"] = scriptAssetPath,
                ["template"] = "plain",
                ["namespace"] = _testNamespace
            }).GetAwaiter().GetResult();

            Assert.IsTrue(result.Success, $"Expected success, got error: {result.Error}");
            Assert.IsTrue(File.Exists(scriptFullPath));

            var written = File.ReadAllText(scriptFullPath);
            StringAssert.Contains("public class BoilerplateScript", written);

            var data = JObject.Parse(result.Output)["data"] as JObject;
            Assert.IsNotNull(data);
            Assert.AreEqual("template", data.Value<string>("source"));
            Assert.AreEqual("plain", data.Value<string>("template"));
        }

        [Test]
        public void Create_WithNullContent_UsesTemplate_AndReportsTemplateSource()
        {
            var scriptAssetPath = $"{_testFolderAssetPath}/NullContentScript.cs";
            var scriptFullPath = Path.GetFullPath(scriptAssetPath);

            var result = _tool.ExecuteAsync(new JObject
            {
                ["action"] = "create",
                ["path"] = scriptAssetPath,
                ["content"] = JValue.CreateNull(),
                ["namespace"] = _testNamespace
            }).GetAwaiter().GetResult();

            Assert.IsTrue(result.Success, $"Expected success, got error: {result.Error}");
            Assert.IsTrue(File.Exists(scriptFullPath));

            var written = File.ReadAllText(scriptFullPath);
            StringAssert.Contains("public class NullContentScript : MonoBehaviour", written);

            var data = JObject.Parse(result.Output)["data"] as JObject;
            Assert.IsNotNull(data);
            Assert.AreEqual("template", data.Value<string>("source"));
            Assert.AreEqual("monobehaviour", data.Value<string>("template"));
        }

        [Test]
        public void Create_WithWhitespaceOnlyContent_UsesTemplate_AndReportsTemplateSource()
        {
            var scriptAssetPath = $"{_testFolderAssetPath}/WhitespaceContentScript.cs";
            var scriptFullPath = Path.GetFullPath(scriptAssetPath);

            var result = _tool.ExecuteAsync(new JObject
            {
                ["action"] = "create",
                ["path"] = scriptAssetPath,
                ["content"] = "   \t\r\n  ",
                ["template"] = "scriptableobject",
                ["namespace"] = _testNamespace
            }).GetAwaiter().GetResult();

            Assert.IsTrue(result.Success, $"Expected success, got error: {result.Error}");
            Assert.IsTrue(File.Exists(scriptFullPath));

            var written = File.ReadAllText(scriptFullPath);
            StringAssert.Contains("public class WhitespaceContentScript : ScriptableObject", written);

            var data = JObject.Parse(result.Output)["data"] as JObject;
            Assert.IsNotNull(data);
            Assert.AreEqual("template", data.Value<string>("source"));
            Assert.AreEqual("scriptableobject", data.Value<string>("template"));
        }

        [Test]
        public void Create_OnExistingFile_ReturnsError_AndDoesNotOverwrite()
        {
            var scriptAssetPath = $"{_testFolderAssetPath}/ExistingScript.cs";
            var scriptFullPath = Path.GetFullPath(scriptAssetPath);
            var originalContent = $"namespace {_testNamespace} {{ public class ExistingScript {{ public const int Sentinel = 123; }} }}\n";

            Directory.CreateDirectory(_testFolderFullPath);
            File.WriteAllText(scriptFullPath, originalContent);

            var result = _tool.ExecuteAsync(new JObject
            {
                ["action"] = "create",
                ["path"] = scriptAssetPath,
                ["content"] = $"namespace {_testNamespace} {{ public class ExistingScript {{ public const int Sentinel = 999; }} }}\n"
            }).GetAwaiter().GetResult();

            Assert.IsFalse(result.Success, "create must fail when target script already exists.");
            StringAssert.Contains("already exists", result.Error);
            Assert.AreEqual(originalContent, File.ReadAllText(scriptFullPath), "Existing file content must not be overwritten.");
        }
    }
}
