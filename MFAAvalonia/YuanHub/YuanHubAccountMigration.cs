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
using System.Security.Cryptography;

namespace MFAAvalonia.YuanHub;

internal static class YuanHubAccountMigration
{
    private const string LegacySwitch = "本任务使用其他连接码";
    private const string LegacyTaskCode = "本任务连接码";
    private const string LegacyDailyCode = "据点日常-连接码";
    private static string ProfilesDirectory => Path.Combine(AppPaths.ConfigDirectory, "profiles");

    internal static bool IsAccountOption(string? name) =>
        name is YuanHubAccounts.InstanceOption or YuanHubAccounts.TaskOption or LegacyTaskCode or LegacyDailyCode;

    internal static void ImportLegacy(YuanHubAccounts.Store next, string[] resources, Action<YuanHubAccounts.Store> commit)
    {
        var updates = new List<(string Path, JObject Data)>();
        var pastCount = next.Accounts.Count;
        var failed = false;
        foreach (var file in ConfigFiles())
        {
            failed |= !TryUpdate(() =>
            {
                var data = DesktopConfigMigration.Read(file);
                if (ConvertLegacyOptions(data, next) | MapReferences(data, YuanHubAccounts.Canonical)
                    | LinkLegacyResourceBuckets(data, resources))
                    updates.Add((file, data));
            }, warn: false);
        }

        var rememberedPath = Path.Combine(AppPaths.InstallRoot, "config", "yuanhub_connection.json");
        var hasRemembered = File.Exists(rememberedPath);
        if (hasRemembered)
            failed |= !TryUpdate(() =>
                YuanHubAccounts.StageLegacy(next, DesktopConfigMigration.Read(rememberedPath)["token"]), warn: false);

        // A reference must never reach disk before its encrypted credential.
        if (next.Accounts.Count != pastCount) commit(next);
        foreach (var (file, data) in updates)
            failed |= !TryUpdate(() => DesktopConfigMigration.Write(file, data), warn: false);
        if (failed) throw new IOException("YuanHub 账号迁移未完成");
        if (hasRemembered) File.Delete(rememberedPath);
        commit(next with { LegacyImported = true });
    }

    internal static bool ConvertLegacyOptions(JObject root, YuanHubAccounts.Store next)
    {
        var changed = false;
        foreach (var option in root.Descendants().OfType<JObject>()
                     .Where(option => Name(option) == LegacySwitch && option.Parent is JArray).ToList())
        {
            // The legacy case order was No, Yes. An explicit name was authoritative over the index.
            var selected = option["selected_case"];
            var enabled = selected is { Type: not JTokenType.Null }
                ? selected.Type == JTokenType.String && (string?)selected == "Yes"
                : option["index"]?.Type == JTokenType.Integer && (long?)option["index"] == 1;
            var siblings = (JArray)option.Parent!;
            var legacyCode = (option["sub_options"] as JArray)?.OfType<JObject>()
                .FirstOrDefault(child => Name(child) == LegacyTaskCode)
                ?? siblings.OfType<JObject>().FirstOrDefault(child => Name(child) == LegacyTaskCode);
            var reference = enabled
                ? YuanHubAccounts.StageLegacy(next, (legacyCode?["data"] as JObject)?[YuanHubAccounts.Field]) : "";
            if (reference.Length > 0 && !siblings.OfType<JObject>().Any(child => Name(child) == YuanHubAccounts.TaskOption))
                option.Replace(Selection(YuanHubAccounts.TaskOption, reference));
            else
                option.Remove();
            changed = true;
        }

        foreach (var option in root.Descendants().OfType<JObject>().ToList())
        {
            var name = Name(option);
            if ((name is LegacyTaskCode or LegacyDailyCode) && option.Parent is JArray)
            {
                option.Remove();
                changed = true;
            }
            else if (name == YuanHubAccounts.InstanceOption && option["data"] is JObject data
                     && data.Property(YuanHubAccounts.Field) is { } field
                     && !(field.Value.Type == JTokenType.String && YuanHubAccounts.IsReference((string?)field.Value)))
            {
                var reference = YuanHubAccounts.StageLegacy(next, field.Value);
                if (reference.Length > 0) field.Value = reference;
                else field.Remove();
                if (!data.HasValues) option.Remove("data");
                changed = true;
            }
        }
        return changed;
    }

    internal static bool HasInstanceReference(JObject profile) =>
        profile[ConfigurationKeys.ResourceOptionItems] is JObject resources && ResourceReferences(resources).Any();

    private static bool LinkLegacyResourceBuckets(JObject root, string[] resourceNames)
    {
        var changed = false;
        foreach (var property in root.Descendants().OfType<JProperty>().Where(property =>
                     property.Name.Equals(ConfigurationKeys.ResourceOptionItems, StringComparison.OrdinalIgnoreCase)
                     || property.Name.EndsWith("." + ConfigurationKeys.ResourceOptionItems, StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            if (property.Value is not JObject resources) continue;
            // There is no safe shared default when an old profile saved conflicting codes.
            if (ResourceReferences(resources).Distinct(StringComparer.Ordinal).Take(2).ToArray() is [var reference])
                changed |= SetMissingResourceReferences(resources, resourceNames, reference);
        }
        return changed;
    }

    internal static void ApplyNewInstanceDefault(MaaProcessor processor)
    {
        if (!YuanHubAccounts.Enabled || YuanHubAccounts.Items.Take(2).ToArray() is not [var account]) return;
        TryUpdate(() => UpdateActiveProfile(processor, data => FillResources(data, account.Reference), reference => reference,
            fill: account.Reference));
    }

    internal static void FillUnselected(string reference) =>
        UpdateProfiles(data => FillResources(data, reference), value => value, reference);

    internal static void RewriteReferences(string? deleted = null)
    {
        string Map(string reference)
        {
            var canonical = YuanHubAccounts.Canonical(reference);
            return canonical == deleted ? YuanHubAccounts.Deleted : canonical;
        }
        UpdateProfiles(data => MapReferences(data, Map), Map);
    }

    private static void UpdateProfiles(Func<JObject, bool> update, Func<string, string> map, string? fill = null)
    {
        var manager = MaaProcessorManager.Instance;
        var failed = false;
        var instances = manager.GetAllInstanceIdsAndNames().Select(instance => instance.Id)
            .Concat(Files(AppPaths.InstancesDirectory).Select(Path.GetFileNameWithoutExtension).OfType<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var id in instances)
        {
            failed |= !TryUpdate(() =>
            {
                if (manager.TryGetInstance(id, out var processor))
                    UpdateActiveProfile(processor, update, map, fill);
                else
                    UpdateFile(Path.Combine(AppPaths.InstancesDirectory, id + ".json"), update);
            }, warn: false);
        }
        foreach (var path in Files(ProfilesDirectory))
            failed |= !TryUpdate(() => UpdateFile(path, data =>
                data.Properties().Select(property => property.Value).OfType<JObject>().Count(profile => update(profile)) > 0), warn: false);

        // An old configuration may still supply fallback values to an instance.
        if (fill == null)
            foreach (var config in ConfigurationManager.Configs.Where(config => config.IsLoadedSuccessfully))
                failed |= !TryUpdate(() =>
                {
                    var data = JObject.FromObject(config.Config);
                    if (!update(data)) return;
                    DesktopConfigMigration.Write(Path.Combine(AppPaths.ConfigDirectory, config.FileName + ".json"), data);
                    config.SetConfig(data.ToObject<Dictionary<string, object>>()!);
                }, warn: false);
        if (failed) ToastHelper.Warn("YuanHubStorageError".ToLocalization());
    }

    internal static IReadOnlyList<string> References(string reference)
    {
        var uses = new List<string>();
        var manager = MaaProcessorManager.Instance;
        foreach (var (id, name) in manager.GetAllInstanceIdsAndNames())
        {
            var active = DesktopConfigMigration.Read(Path.Combine(AppPaths.InstancesDirectory, id + ".json"));
            var activeProfile = (string?)active[ConfigurationKeys.DesktopProfileName] ?? "Default";
            AddReferences(active, name);
            foreach (var profile in DesktopConfigMigration.Read(Path.Combine(ProfilesDirectory, id + ".json")).Properties())
                if (profile.Value is JObject snapshot && !profile.Name.Equals(activeProfile, StringComparison.OrdinalIgnoreCase))
                    AddReferences(snapshot, $"{name} / {profile.Name}");
        }
        return uses;

        void AddReferences(JObject data, string location)
        {
            bool Contains(JToken? options, string name) => options is JContainer container
                && container.Descendants().OfType<JObject>().Any(option =>
                    Name(option) == name && ReadReference(option) is { } selected
                    && YuanHubAccounts.Canonical(selected) == reference);

            if (Contains(data[ConfigurationKeys.ResourceOptionItems], YuanHubAccounts.InstanceOption))
                uses.Add(location);
            if (data[ConfigurationKeys.TaskItems] is not JArray tasks) return;
            foreach (var task in tasks.OfType<JObject>())
                if (Contains(task["option"], YuanHubAccounts.TaskOption))
                    uses.Add($"{location} · {(string?)task["display_name_override"] ?? (string?)task["name"]}");
        }
    }

    private static void UpdateActiveProfile(MaaProcessor processor, Func<JObject, bool> update,
        Func<string, string> map, string? fill)
    {
        var configuration = processor.InstanceConfiguration;
        var data = configuration.CaptureProfile();
        if (update(data)) configuration.ReplaceProfile(data);
        if (processor.ViewModel is not { } vm) return;

        foreach (var row in vm.TaskItemViewModels)
        {
            var options = row.IsResourceOptionItem ? row.ResourceItem?.SelectOptions : row.InterfaceItem?.Option;
            UpdateLiveReferences(options, map);
        }

        if (fill != null && vm.CurrentResourceOptionRow?.ResourceItem?.SelectOptions
                ?.FirstOrDefault(option => option.Name == YuanHubAccounts.InstanceOption) is { } selection
            && string.IsNullOrEmpty(selection.Data?.GetValueOrDefault(YuanHubAccounts.Field))
            && data[ConfigurationKeys.ResourceOptionItems] is JObject resources
            && resources[vm.CurrentResource] is JArray current)
        {
            var value = current.OfType<JObject>().FirstOrDefault(option =>
                Name(option) == YuanHubAccounts.InstanceOption);
            if (value != null && ReadReference(value) is { } reference)
                (selection.Data ??= new())[YuanHubAccounts.Field] = reference;
        }
    }

    private static void UpdateLiveReferences(IEnumerable<MaaInterface.MaaInterfaceSelectOption>? options, Func<string, string> map)
    {
        foreach (var option in options ?? [])
        {
            if (IsAccountOption(option.Name) && option.Data?.GetValueOrDefault(YuanHubAccounts.Field) is { } reference
                && YuanHubAccounts.IsReference(reference))
                option.Data[YuanHubAccounts.Field] = map(reference);
            UpdateLiveReferences(option.SubOptions, map);
        }
    }

    private static bool FillResources(JObject profile, string reference)
    {
        var resourceNames = MaaProcessor.Interface?.Resources.Values
            .Where(resource => resource.Option?.Contains(YuanHubAccounts.InstanceOption) == true)
            .Select(resource => resource.Name).OfType<string>().ToArray() ?? [];
        if (resourceNames.Length == 0) return false;
        var stored = profile[ConfigurationKeys.ResourceOptionItems];
        if (stored != null && stored is not JObject) return false;
        var resources = stored as JObject ?? new JObject();
        if (ResourceReferences(resources).Any() || !SetMissingResourceReferences(resources, resourceNames, reference))
            return false;
        profile[ConfigurationKeys.ResourceOptionItems] = resources;
        return true;
    }

    private static IEnumerable<string> ResourceReferences(JObject resources) => resources.Descendants().OfType<JObject>()
        .Where(option => Name(option) == YuanHubAccounts.InstanceOption).Select(ReadReference)
        .OfType<string>().Where(YuanHubAccounts.IsReference);

    private static bool SetMissingResourceReferences(JObject resources, string[] resourceNames, string reference)
    {
        var changed = false;
        foreach (var name in resourceNames)
        {
            if (resources[name] == null) resources[name] = new JArray();
            if (resources[name] is not JArray bucket) continue;
            var option = bucket.OfType<JObject>().FirstOrDefault(item => Name(item) == YuanHubAccounts.InstanceOption);
            if (option != null && ReadReference(option) is { Length: > 0 }) continue;
            if (option == null) bucket.Add(Selection(YuanHubAccounts.InstanceOption, reference));
            else
            {
                if (option["data"] is not JObject fields) option["data"] = fields = new JObject();
                fields[YuanHubAccounts.Field] = reference;
            }
            changed = true;
        }
        return changed;
    }

    private static bool MapReferences(JObject root, Func<string, string> map)
    {
        var changed = false;
        foreach (var option in root.Descendants().OfType<JObject>())
        {
            if (!IsAccountOption(Name(option)) || ReadReference(option) is not { } reference
                || !YuanHubAccounts.IsReference(reference)) continue;
            var next = map(reference);
            if (next == reference) continue;
            ((JObject)option["data"]!)[YuanHubAccounts.Field] = next;
            changed = true;
        }
        return changed;
    }

    private static string? ReadReference(JObject option) =>
        (option["data"] as JObject)?[YuanHubAccounts.Field] is JValue { Type: JTokenType.String } reference
            ? reference.Value<string>() : null;

    private static string? Name(JObject option) =>
        option["name"]?.Type == JTokenType.String ? (string?)option["name"] : null;

    private static JObject Selection(string name, string reference) =>
        new() { ["name"] = name, ["data"] = new JObject { [YuanHubAccounts.Field] = reference } };

    private static IEnumerable<string> ConfigFiles()
    {
        var live = Files(AppPaths.InstancesDirectory).Concat(Files(ProfilesDirectory))
            .Concat(Files(AppPaths.ConfigDirectory, "config.json")).Concat(Files(AppPaths.ConfigDirectory, "mfa_*.json"));
        // The desktop upgrader can resume by replaying these staged configs.
        var journal = Path.Combine(AppPaths.ConfigDirectory, ".maayuan-desktop-upgrade");
        if (DesktopConfigMigration.IsComplete) return live;
        var staged = Path.Combine(journal, "new");
        return live.Concat(Files(Path.Combine(staged, "instances"))).Concat(Files(Path.Combine(staged, "profiles")))
            .Concat(Files(staged, "config.json"));
    }

    private static IEnumerable<string> Files(string path, string pattern = "*.json") =>
        Directory.Exists(path) ? Directory.EnumerateFiles(path, pattern) : [];

    private static void UpdateFile(string path, Func<JObject, bool> update)
    {
        var data = DesktopConfigMigration.Read(path);
        if (update(data)) DesktopConfigMigration.Write(path, data);
    }

    private static bool TryUpdate(Action action, bool warn = true)
    {
        try { action(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
        {
            LoggerHelper.Warning($"YuanHub 账号引用未能写入（{ex.GetType().Name}）");
            if (warn) ToastHelper.Warn("YuanHubStorageError".ToLocalization());
            return false;
        }
    }
}
