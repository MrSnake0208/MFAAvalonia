using Avalonia.Threading;
using MFAAvalonia.Extensions.MaaFW;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MFAAvalonia.YuanHub;

internal sealed class YuanHubTaskSelection
{
    internal string Instance { get; set; } = "";
    internal string Task { get; set; } = "";
    internal string Effective => Task.Length == 0 ? Instance : Task;
}

internal sealed class YuanHubRuntime
{
    internal const string AgentPipeVariable = "MFA_YUANHUB_STDIN";
    private const string AuthNode = "在线上传认证";
    private const string PrivateLog = "mfa:yuanhub:private:";
    private const string VerificationMessage = "mfa:yuanhub:verification:";
    private sealed record Attempt(string Id, YuanHubAccount Account);
    internal static readonly object CredentialGate = new();
    private volatile Attempt? _attempt;

    internal bool IsUsing(string reference) => _attempt is { } attempt
        && YuanHubAccounts.Canonical(attempt.Account.Reference) == reference;

    internal async Task<string> AttachAsync(string? pipeline, YuanHubTaskSelection selection,
        Process? process, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString("N");
        string reference;
        YuanHubAccount? account;
        lock (CredentialGate)
        {
            reference = YuanHubAccounts.Canonical(selection.Effective);
            account = YuanHubAccounts.RuntimeReady ? YuanHubAccounts.Find(reference) : null;
            _attempt = account != null && process != null ? new(id, account) : null;
        }
        var token = account == null ? "" : YuanHubAccounts.Decrypt(account);
        var attach = new JObject
        {
            ["yuanhub_run"] = id,
            ["yuanhub_state"] = reference switch
            {
                _ when !YuanHubAccounts.RuntimeReady => "unavailable",
                "" or YuanHubAccounts.None => "unselected",
                _ when account == null => "deleted",
                _ => "unavailable"
            },
            ["yuanhub_task_override"] = selection.Task.Length > 0
        };
        if (account != null && token.Length > 0 && process != null)
        {
            var message = new JObject
            {
                ["id"] = id,
                ["token"] = token,
                ["note"] = account.Note,
                ["account_id"] = account.Pending ? "" : account.Id
            };
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                // MaaFW logs the full pipeline_override. Only a correlation ID crosses that boundary.
                var input = process.StandardInput;
                await input.WriteLineAsync(message.ToString(Formatting.None).AsMemory(), deadline.Token);
                await input.FlushAsync(deadline.Token);
                attach["yuanhub_state"] = "selected";
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
            {
                _attempt = null;
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        else _attempt = null;
        var overrides = pipeline != null && JToken.Parse(pipeline) is JArray pieces ? pieces : new JArray();
        overrides.Add(new JObject { [AuthNode] = new JObject { ["attach"] = attach } });
        return overrides.ToString(Formatting.None);
    }

    internal bool HandleAgentLine(string line, MaaProcessor processor)
    {
        if (line.StartsWith(PrivateLog, StringComparison.Ordinal))
        {
            processor.AddPrivateLog(line[PrivateLog.Length..]);
            return true;
        }
        if (!line.StartsWith(VerificationMessage, StringComparison.Ordinal)) return false;
        if (_attempt is not { } attempt) return true;
        try
        {
            var value = JObject.Parse(line[VerificationMessage.Length..]);
            if ((string?)value["run"] != attempt.Id) return true;
            var check = (string?)value["status"] switch
            {
                "valid" when YuanHubAccounts.TryVerifiedIdentity(value, out var identity) => identity,
                "invalid" => new YuanHubCheck(YuanHubVerification.Invalid),
                _ => new YuanHubCheck(YuanHubVerification.Unverified)
            };
            Dispatcher.UIThread.Post(() => YuanHubAccounts.PublishVerification(attempt.Account, check));
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { }
        return true;
    }
}
