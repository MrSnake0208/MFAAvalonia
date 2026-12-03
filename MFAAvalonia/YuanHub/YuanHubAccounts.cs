using MFAAvalonia.Configuration;
using MFAAvalonia.Extensions;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace MFAAvalonia.YuanHub;

internal enum YuanHubVerification { Unverified, Valid, Invalid }

internal sealed record YuanHubAccount(
    [property: JsonProperty("account_id")] [param: JsonProperty("account_id")] string Id,
    [property: JsonProperty("name")] string Name,
    [property: JsonProperty("game")] string Game,
    [property: JsonProperty("tail")] string Tail,
    [property: JsonProperty("note")] string Note,
    [property: JsonProperty("verification")] YuanHubVerification Verification,
    [property: JsonProperty("encrypted")] string Encrypted)
{
    internal string Reference => YuanHubAccounts.Prefix + Id;
    internal bool Pending => Id.StartsWith(YuanHubAccounts.PendingPrefix, StringComparison.Ordinal);
    internal string WebsiteLabel => Pending ? "YuanHubPending".ToLocalization() : $"{Name} [{Game}]";
    internal string DisplayName => string.IsNullOrEmpty(Note) ? WebsiteLabel : $"{Note} [{Game}]";
    internal string ChoiceLabel => string.IsNullOrEmpty(Note) || Pending
        ? $"{WebsiteLabel} · {Tail}" : $"{DisplayName} · {Name} · {Tail}";
}

internal sealed record YuanHubCheck(YuanHubVerification Status, string Id = "", string Name = "", string Game = "");

internal static class YuanHubAccounts
{
    internal const string InstanceOption = "连接码";
    internal const string TaskOption = "同步账号";
    internal const string Field = "token";
    internal const string Prefix = "yuanhub:";
    internal const string None = Prefix + "none";
    internal const string Deleted = Prefix + "deleted";
    internal const string PendingPrefix = "pending:";

    private const string EncryptionPrefix = "pi-password:";
    private static readonly Regex AccountId = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z");
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    // Writes run on the UI thread. Workers only read a published snapshot.
    internal sealed record Store(
        [property: JsonProperty("accounts")] Dictionary<string, YuanHubAccount> Accounts,
        [property: JsonProperty("aliases")] Dictionary<string, string> Aliases,
        [property: JsonProperty("legacy_imported")] [param: JsonProperty("legacy_imported")] bool LegacyImported)
    {
        internal Store() : this(new(StringComparer.Ordinal), new(StringComparer.Ordinal), false) { }
        internal Store Copy() => new(new(Accounts, StringComparer.Ordinal), new(Aliases, StringComparer.Ordinal), LegacyImported);
    }

    private static volatile Store _store = new();
    private static string PathOnDisk => Path.Combine(AppPaths.ConfigDirectory, "yuanhub_accounts.json");
    internal static bool Enabled { get; private set; }
    internal static bool RuntimeReady => Enabled && _store.LegacyImported;
    internal static event Action? Changed;
    internal static event Action? SelectionChanged;
    internal static IEnumerable<YuanHubAccount> Items => _store.Accounts.Values;

    internal static bool IsAccountInput(MaaInterface.MaaInterfaceOptionInput input)
        => input.Name == Field && input.YuanHubAccount is "instance" or "task";

    internal static bool IsReference(string? value) =>
        value?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    internal static string Canonical(string? reference) =>
        reference == null ? "" : _store.Aliases.GetValueOrDefault(reference, reference);

    internal static YuanHubAccount? Find(string? reference)
    {
        var store = _store;
        if (!IsReference(reference)) return null;
        var key = store.Aliases.GetValueOrDefault(reference!, reference!);
        return store.Accounts.GetValueOrDefault(key[Prefix.Length..]);
    }

    internal static string Label(string? reference) => Canonical(reference) switch
    {
        "" => "YuanHubUnselected".ToLocalization(),
        None => "YuanHubDoNotSync".ToLocalization(),
        _ => Find(reference)?.ChoiceLabel ?? "YuanHubDeleted".ToLocalization()
    };

    internal static void NotifySelectionChanged() => SelectionChanged?.Invoke();

    internal static void Initialize()
    {
        if (OperatingSystem.IsAndroid() || MaaProcessor.GetInterfaceFilePath() is not { } path) return;
        try
        {
            var catalogue = DesktopConfigMigration.Read(path);
            var definition = catalogue["option"]?[InstanceOption]?["inputs"] as JArray;
            if (definition?.OfType<JObject>().Any(input => (string?)input["yuanhub_account"] == "instance") != true)
                return;
            if (File.Exists(PathOnDisk))
            {
                var store = DesktopConfigMigration.Read(PathOnDisk).ToObject<Store>();
                if (store?.Accounts == null || store.Aliases == null
                    || store.Accounts.Any(pair => pair.Value == null || pair.Key != pair.Value.Id
                        || pair.Value.Name == null || pair.Value.Game == null || pair.Value.Note == null
                        || pair.Value.Tail == null || string.IsNullOrEmpty(pair.Value.Encrypted))
                    || store.Aliases.Any(pair => !IsReference(pair.Key) || !IsReference(pair.Value)))
                    throw new JsonSerializationException("无法识别 YuanHub 账号配置格式");
                _store = store;
            }
            Enabled = true;
            if (!_store.LegacyImported)
            {
                var resources = (catalogue["resource"] as JArray ?? new JArray()).OfType<JObject>()
                    .Where(resource => (resource["option"] as JArray)?.Values<string>().Contains(InstanceOption) == true)
                    .Select(resource => (string?)resource["name"]).OfType<string>().ToArray();
                YuanHubAccountMigration.ImportLegacy(_store.Copy(), resources, Commit);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
        {
            LoggerHelper.Warning($"YuanHub 账号配置未能完成读取或迁移（{ex.GetType().Name}）");
            StartupWarning = true;
        }
    }

    private static bool StartupWarning { get; set; }

    internal static async Task VerifyAtStartupAsync()
    {
        if (StartupWarning) ToastHelper.Warn("YuanHubStorageError".ToLocalization());
        if (!Enabled) return;
        var accounts = Items.OrderBy(account => account.Pending).ToArray();
        var results = await Task.Run(() => Task.WhenAll(accounts.Select(async account =>
            (Account: account, Result: await VerifyAsync(Decrypt(account)).ConfigureAwait(false)))));
        foreach (var (account, result) in results)
            PublishVerification(account, result, rewriteReferences: false);
        if (_store.Aliases.Count > 0)
            YuanHubAccountMigration.RewriteReferences();
        Changed?.Invoke();
    }

    internal static string NormalizeCode(string? token)
    {
        var value = (token ?? "").Trim();
        return value is "{token}" or "{task_token}" || IsReference(value)
            || value.Any(ch => ch < '!' || ch > '~') ? "" : value;
    }

    internal static string Decrypt(YuanHubAccount account)
    {
        var plaintext = SimpleEncryptionHelper.Decrypt(account.Encrypted);
        return plaintext.StartsWith(EncryptionPrefix, StringComparison.Ordinal)
            ? NormalizeCode(plaintext[EncryptionPrefix.Length..]) : "";
    }

    private static string Encrypt(string token)
    {
        var encrypted = SimpleEncryptionHelper.Encrypt(EncryptionPrefix + token);
        if (string.IsNullOrWhiteSpace(encrypted)) throw new CryptographicException();
        return encrypted;
    }

    private static string Tail(string token) => token.Length <= 4 ? "—" : token[^4..];

    private static string PendingId(string value) =>
        PendingPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string StageLegacy(Store next, JToken? value)
    {
        if (value is JObject envelope && envelope["encrypted"]?.Type == JTokenType.String
            && (string?)envelope["encrypted"] is { Length: > 0 } encrypted)
        {
            var protectedAccount = new YuanHubAccount("", "", "", "—", "", YuanHubVerification.Unverified, encrypted);
            var token = Decrypt(protectedAccount);
            if (token.Length > 0) return StageLegacy(next, new JValue(token));
            var id = PendingId(encrypted);
            next.Accounts.TryAdd(id, protectedAccount with { Id = id });
            return Prefix + id;
        }
        if (value?.Type != JTokenType.String) return "";
        var code = (string?)value;
        if (IsReference(code)) return next.Aliases.GetValueOrDefault(code!, code!);
        var plaintext = NormalizeCode(code);
        if (plaintext.Length == 0) return "";
        var pending = PendingId(plaintext);
        var reference = Prefix + pending;
        if (next.Aliases.TryGetValue(reference, out var canonical)) return canonical;
        if (!next.Accounts.ContainsKey(pending))
            next.Accounts.Add(pending, new(pending, "", "", Tail(plaintext), "", YuanHubVerification.Unverified, Encrypt(plaintext)));
        return reference;
    }

    internal static async Task<YuanHubCheck> VerifyAsync(string token)
    {
        if (token.Length == 0) return new(YuanHubVerification.Unverified);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                "https://api-hub.maayuan.com/open-api/inventory/account");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await Client.SendAsync(request).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized) return new(YuanHubVerification.Invalid);
            if (response.IsSuccessStatusCode)
            {
                var result = JObject.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                var status = result["statusCode"] ?? result["status_code"];
                if (status?.Type == JTokenType.Integer && status.ToString() == "401")
                    return new(YuanHubVerification.Invalid);
                if ((status == null || status.Type == JTokenType.Integer && status.ToString() == "200")
                    && result["data"] is JObject account
                    && TryVerifiedIdentity(account, out var verified))
                    return verified;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException
                                       or JsonException or FormatException or InvalidCastException)
        {
            // No server error text or request headers belong in a log.
        }
        return new(YuanHubVerification.Unverified);
    }

    internal static bool TryVerifiedIdentity(JObject account, out YuanHubCheck result)
    {
        result = new(YuanHubVerification.Unverified);
        if (account["id"]?.Type != JTokenType.String || (string?)account["id"] is not { } id || !AccountId.IsMatch(id)
            || account["name"]?.Type != JTokenType.String || (string?)account["name"] is not { Length: > 0 } name
            || account["game"]?.Type != JTokenType.String || (string?)account["game"] is not ("代号鸢" or "如鸢"))
            return false;
        result = new(YuanHubVerification.Valid, id, name, (string)account["game"]!);
        return true;
    }

    internal static string SaveVerified(YuanHubCheck check, string token, string note)
    {
        var next = _store.Copy();
        var first = next.Accounts.Count == 0;
        YuanHubAccount? pending = null;
        if (next.Accounts.Values.Any(account => account.Pending))
            next.Accounts.Remove(PendingId(token), out pending);
        if (pending != null) next.Aliases[pending.Reference] = Prefix + check.Id;
        var saved = next.Accounts.GetValueOrDefault(check.Id);
        var account = new YuanHubAccount(check.Id, check.Name, check.Game, Tail(token), saved?.Note ?? pending?.Note ?? note,
            YuanHubVerification.Valid, Encrypt(token));
        next.Accounts[account.Id] = account;
        Commit(next);
        if (pending != null) YuanHubAccountMigration.RewriteReferences();
        if (first) YuanHubAccountMigration.FillUnselected(account.Reference);
        Changed?.Invoke();
        return account.Reference;
    }

    internal static void SaveNote(string reference, string note)
    {
        if (Find(reference) is not { } account || account.Note == note) return;
        var next = _store.Copy();
        next.Accounts[account.Id] = account with { Note = note };
        Commit(next);
        Changed?.Invoke();
    }

    internal static bool Delete(string reference)
    {
        YuanHubAccount account;
        lock (YuanHubRuntime.CredentialGate)
        {
            if (Find(reference) is not { } found) return true;
            account = found;
            if (MaaProcessor.Processors.Any(processor => processor.IsTaskRunActive
                && processor.YuanHub.IsUsing(account.Reference)))
                return false;
            var next = _store.Copy();
            next.Accounts.Remove(account.Id);
            foreach (var alias in next.Aliases.Where(pair => pair.Value == account.Reference).Select(pair => pair.Key).ToList())
                next.Aliases[alias] = Deleted;
            Commit(next);
        }
        YuanHubAccountMigration.RewriteReferences(account.Reference);
        Changed?.Invoke();
        return true;
    }

    internal static void PublishVerification(YuanHubAccount checkedAccount, YuanHubCheck check, bool rewriteReferences = true)
    {
        if (Find(checkedAccount.Reference) is not { } current || current.Id != checkedAccount.Id
            || current.Encrypted != checkedAccount.Encrypted)
            return;
        var next = _store.Copy();
        if (check.Status == YuanHubVerification.Valid && current.Pending)
        {
            var existing = next.Accounts.GetValueOrDefault(check.Id);
            var token = Decrypt(current);
            if (token.Length == 0) return;
            var selected = existing?.Verification == YuanHubVerification.Valid ? existing : current;
            next.Accounts.Remove(current.Id);
            next.Aliases[current.Reference] = Prefix + check.Id;
            next.Accounts[check.Id] = selected with
            {
                Id = check.Id, Name = check.Name, Game = check.Game, Verification = YuanHubVerification.Valid,
                Tail = selected == current ? Tail(token) : selected.Tail, Note = existing?.Note ?? current.Note
            };
        }
        else
        {
            if (check.Status == YuanHubVerification.Valid && check.Id != current.Id)
                check = new(YuanHubVerification.Unverified);
            var updated = check.Status == YuanHubVerification.Valid
                ? current with { Name = check.Name, Game = check.Game, Verification = check.Status }
                : current with { Verification = check.Status };
            if (updated == current) return;
            next.Accounts[current.Id] = updated;
        }

        try
        {
            Commit(next);
            if (rewriteReferences)
            {
                if (current.Pending && check.Status == YuanHubVerification.Valid)
                    YuanHubAccountMigration.RewriteReferences();
                Changed?.Invoke();
            }
        }
        catch (IOException)
        {
            ToastHelper.Warn("YuanHubStorageError".ToLocalization());
        }
    }

    private static void Commit(Store next)
    {
        DesktopConfigMigration.Write(PathOnDisk, JObject.FromObject(next));
        _store = next;
    }
}
