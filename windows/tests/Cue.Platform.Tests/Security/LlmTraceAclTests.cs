// Plan 025 security review: the trace files the app really writes (logger plus the hook App.xaml.cs installs) are
// readable by the current user only.

using System.Security.AccessControl;
using System.Security.Principal;
using Cue.Core.Logging;
using Cue.Platform.Windows.Security;

namespace Cue.Platform.Tests.Security;

public sealed class LlmTraceAclTests : IDisposable
{
    private readonly string _logs = Directory.CreateTempSubdirectory("cue-trace-acl-").FullName;

    public void Dispose() => Directory.Delete(_logs, recursive: true);

    [Fact]
    public void EveryLlmTraceFileIsOwnerOnly()
    {
        var logger = new CueLogger(_logs) { CreateOwnerOnlyFile = OwnerOnlyFile.Create };
        logger.SetLLMTraceEnabled(true);
        logger.StartSessionTrace("call", "claude");
        logger.RecordLLMExchange(
            role: "fast_coach", backend: "claude", model: "m", systemPrompt: "system", prompt: "private words",
            response: "reply", durationMs: 1);
        logger.EndSessionTrace();
        logger.Flush();

        var traces = Directory.GetFiles(_logs, "*llm*.jsonl", SearchOption.AllDirectories);
        Assert.Equal(2, traces.Length); // the session file and the latest mirror
        using var identity = WindowsIdentity.GetCurrent();
        foreach (var trace in traces)
        {
            Assert.Contains("private words", File.ReadAllText(trace), StringComparison.Ordinal);
            var security = new FileInfo(trace).GetAccessControl();
            var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            var rule = Assert.IsType<FileSystemAccessRule>(Assert.Single(rules.Cast<AuthorizationRule>()));
            Assert.Equal(identity.User, rule.IdentityReference);
            Assert.True(security.AreAccessRulesProtected);
        }
    }
}
