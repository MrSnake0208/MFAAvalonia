using MFAAvalonia.Helper;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace MFAAvalonia.Configuration;

/// <summary>Converts the fork's per-profile scoped configuration before the upstream configuration loader runs.</summary>
public static class DesktopConfigMigration
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly Dictionary<string, string> KnownKeys = typeof(ConfigurationKeys)
        .GetFields().Where(field => field.IsLiteral && field.FieldType == typeof(string))
        .Select(field => (string)field.GetRawConstantValue()!).Distinct(Names)
        .ToDictionary(key => key, Names);

    private static string Journal => Path.Combine(AppPaths.ConfigDirectory, ".maayuan-desktop-upgrade");
    internal static bool IsComplete => File.Exists(Path.Combine(Journal, "complete"));

    // A complete journal (or an already-new installation) still needs its live files checked.
    public static string? ApplyFromExternalUpdater()
    {
        Directory.CreateDirectory(AppPaths.InstancesDirectory);
        try { Run(); }
        catch (IOException ex) { return ex.Message; } // Run emits only redacted diagnostics.

        try
        {
            ReadForMigration(AppPaths.GlobalConfigPath);
            ReadForMigration(Path.Combine(AppPaths.ConfigDirectory, "config.json"));
            foreach (var path in Directory.EnumerateFiles(AppPaths.InstancesDirectory, "*.json"))
                ValidateTaskState(path);
            var profiles = Path.Combine(AppPaths.ConfigDirectory, "profiles");
            if (Directory.Exists(profiles))
            {
                foreach (var path in Directory.EnumerateFiles(profiles, "*.json"))
                    foreach (var profile in ReadForMigration(path).Properties())
                    {
                        if (profile.Value is not JObject snapshot)
                            throw new MigrationDiagnostic($"命名配置必须是 JSON 对象：{path}");
                        ValidateTaskState(path, snapshot);
                    }
            }
            return null;
        }
        catch (MigrationDiagnostic ex) { return ex.Message; }
    }

    internal static void Run()
    {
        if (OperatingSystem.IsAndroid() || IsComplete) return;
        var preparing = Journal + ".preparing";
        var operation = $"准备升级文件：{preparing}";
        try
        {
            // Only the renamed journal is authoritative. An interrupted preparation never changed live files.
            if (Directory.Exists(preparing)) Directory.Delete(preparing, recursive: true);
            if (!Directory.Exists(Journal))
            {
                if (!Prepare(preparing)) return;
                operation = $"保存升级记录：{Journal}";
                Directory.Move(preparing, Journal);
            }

            operation = $"读取升级记录：{Journal}";
            foreach (var staged in Directory.EnumerateFiles(Path.Combine(Journal, "new"), "*.json", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(Path.Combine(Journal, "new"), staged);
                var destination = Destination(relative);
                operation = $"写入升级后的配置：{destination}";
                Write(destination, ReadForMigration(staged));
            }
            // Retire legacy profiles only after every replacement and backup is on disk.
            operation = $"完成升级记录：{Journal}";
            foreach (var original in Directory.EnumerateFiles(Path.Combine(Journal, "original"), "mfa_*.json"))
                File.Delete(Path.Combine(AppPaths.ConfigDirectory, Path.GetFileName(original)));
            File.WriteAllText(Path.Combine(Journal, "complete"), "1");
            LoggerHelper.Info($"MaaYuan 配置升级完成。升级前副本：{Path.Combine(Journal, "original")}");
        }
        catch (Exception ex)
        {
            // No normal startup will consume a partially committed configuration; restart resumes this journal.
            var detail = ex is MigrationDiagnostic ? ex.Message : $"{operation}（{ex.GetType().Name}）";
            var preparedOriginals = Path.Combine(preparing, "original");
            var location = Directory.Exists(Journal) ? $"备份与恢复记录：{Journal}"
                : Directory.Exists(preparedOriginals) ? $"已保留的原件：{preparedOriginals}"
                : $"源配置目录：{AppPaths.ConfigDirectory}";
            throw new IOException($"MaaYuan 配置升级未完成。{detail}。{location}。处理该问题后请重新打开 MaaYuan。");
        }
    }

    // These messages contain only the operation, error type and path, never configuration values.
    private sealed class MigrationDiagnostic(string message) : IOException(message) { }

    private static JObject ReadForMigration(string path)
    {
        try { return Read(path); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new MigrationDiagnostic($"配置读取失败（{ex.GetType().Name}）：{path}");
        }
    }

    private static bool Prepare(string preparing)
    {
        var appSettings = ReadForMigration(AppPaths.GlobalConfigPath);
        var defaultPath = Path.Combine(AppPaths.ConfigDirectory, "config.json");
        var namedPaths = Directory.EnumerateFiles(AppPaths.ConfigDirectory, "mfa_*.json").ToList();
        var legacy = new Dictionary<string, JObject>(Names) { ["Default"] = ReadForMigration(defaultPath) };
        foreach (var path in namedPaths)
        {
            var name = Path.GetFileNameWithoutExtension(path)[4..];
            if (!legacy.TryAdd(name, ReadForMigration(path)))
                throw new MigrationDiagnostic($"配置名称重复：{path}");
        }
        if (namedPaths.Count == 0 && legacy["Default"].Property(ConfigurationKeys.CurrentTasks, StringComparison.OrdinalIgnoreCase) == null
            && !appSettings.Properties().Any(p => TrySplitScoped(p.Name, out _, out var suffix) && Names.Equals(suffix, "Config"))
            && !legacy.Values.Any(config => config.Properties().Any(p =>
                TrySplitScoped(p.Name, out _, out _) || p.Name.StartsWith("Timer.Timer", StringComparison.OrdinalIgnoreCase))))
            return false;

        var order = Csv(Value(appSettings, ConfigurationKeys.InstanceOrder))
            .Concat(Csv(Value(appSettings, ConfigurationKeys.InstanceList)))
            .Concat(Csv(Value(appSettings, ConfigurationKeys.LastActiveInstance))).Distinct(Names).ToList();
        if (order.Count == 0)
            order.AddRange(legacy.Values.SelectMany(config => config.Properties()
                    .Select(p => TrySplitScoped(p.Name, out var id, out _) ? id : null)
                    .OfType<string>()).Distinct(Names));
        var actualFiles = Directory.EnumerateFiles(AppPaths.InstancesDirectory, "*.json")
            .Select(path => Path.GetFileNameWithoutExtension(path)!)
            .ToDictionary(id => id, Names);
        order = order.Select(id => actualFiles.GetValueOrDefault(id) ?? id).Distinct(Names).ToList();
        if (order.Count == 0) order.AddRange(actualFiles.Values);
        if (order.Count == 0) order.Add("default");

        var defaultOwner = order.FirstOrDefault(id => Names.Equals(id, "default")) ?? order[0];
        var globalProfile = Value(appSettings, ConfigurationKeys.DefaultConfig);
        if (globalProfile == null || !legacy.ContainsKey(globalProfile)) globalProfile = "Default";

        var bindings = order.ToDictionary(id => id, id =>
        {
            var name = Value(appSettings, $"Instance.{id}.Config") ?? globalProfile;
            return legacy.Keys.FirstOrDefault(key => Names.Equals(key, name)) ?? globalProfile;
        }, Names);
        var candidates = new Dictionary<string, JObject>(StringComparer.Ordinal)
        {
            ["config.json"] = new JObject(),
            ["appsettings.json"] = appSettings
        };
        var timerIndex = Value(appSettings, "Timer.Count") is { } count && int.TryParse(count, out var existingCount)
            ? Math.Max(0, existingCount)
            : appSettings.Properties().Any(p => p.Name.StartsWith("Timer.Timer", StringComparison.OrdinalIgnoreCase)) ? 8 : 0;

        foreach (var (name, config) in legacy)
        {
            // Keep only actual process-wide settings in the root config.
            if (Names.Equals(name, "Default") || Names.Equals(name, globalProfile))
            {
                foreach (var p in config.Properties())
                {
                    var key = CanonicalKey(p.Name);
                    if (!TrySplitScoped(key, out _, out _) && !ConfigurationKeys.IsInstanceScoped(key)
                        && !ConfigurationKeys.IsDesktopProfilePreference(key) && !IsLegacyTimerKey(key))
                        candidates["config.json"][key] = p.Value.DeepClone();
                }
            }
        }

        var ownersByProfile = legacy.ToDictionary(pair => pair.Key, pair => order.Where(id =>
            Names.Equals(bindings[id], pair.Key) || HasScope(pair.Value, id)).ToList(), Names);
        // A legacy unscoped named file may only be referenced as a timer target. Attribute its
        // queue and connection only when the old rules point to it from one instance.
        var targetsByProfile = legacy.Keys.ToDictionary(name => name, _ => new HashSet<string>(Names), Names);
        foreach (var (name, legacyConfig) in legacy)
        {
            var owners = ownersByProfile[name];
            foreach (var id in order)
            {
                var data = Extract(legacyConfig, id, OwnsPlain(owners, id));
                if (!BoolValue(data, ConfigurationKeys.CustomConfig)) continue;
                for (var i = 1; i <= 8; i++)
                    if (Value(data, $"Timer.Timer{i}.Config") is { } target
                        && targetsByProfile.TryGetValue(target, out var referencing))
                        referencing.Add(id);
            }
        }

        bool OwnsPlain(IReadOnlyList<string> owners, string id) =>
            owners.Count == 1 && Names.Equals(owners[0], id)
            || owners.Count > 1 && Names.Equals(defaultOwner, id) && owners.Contains(id, Names)
            || owners.Count == 0 && Names.Equals(id, defaultOwner);

        foreach (var id in order)
        {
            EnsureFileId(id);
            var activeProfile = bindings[id];
            var snapshots = new JObject();
            var instanceRelative = Path.Combine("instances", id + ".json");
            var current = ReadForMigration(Destination(instanceRelative));
            var snapshotRelative = Path.Combine("profiles", id + ".json");

            foreach (var (name, legacyConfig) in legacy)
            {
                var owners = ownersByProfile[name];
                var targets = targetsByProfile[name];
                var usePlain = owners.Count == 0 && targets.Count == 1
                    ? targets.Contains(id) : OwnsPlain(owners, id);
                // Old names were available in every instance. Only the owning instance gets unscoped tasks/devices.
                snapshots[name] = Extract(legacyConfig, id, usePlain);
            }
            foreach (var (name, data) in snapshots)
            {
                if (data is not JObject profile) continue;
                AppendLegacyTimers(appSettings, id, name, profile, ref timerIndex);
                foreach (var p in profile.Properties().Where(p => IsLegacyTimerKey(p.Name)).ToList()) p.Remove();
            }

            var instance = current.HasValues ? current : (JObject)snapshots[activeProfile]!.DeepClone();
            instance[ConfigurationKeys.DesktopProfileName] ??= activeProfile;
            if (current.HasValues && Value(instance, ConfigurationKeys.DesktopProfileName) is { } instanceProfile
                && snapshots.GetValue(instanceProfile, StringComparison.OrdinalIgnoreCase) is JObject legacyProfile)
                MergeMissingPreferences(instance, legacyProfile);
            instance[ConfigurationKeys.InstanceName] ??= Value(appSettings, $"Instance.{id}.Name") ?? id;
            candidates[instanceRelative] = instance;
            var existingSnapshots = ReadForMigration(Destination(snapshotRelative));
            foreach (var p in existingSnapshots.Properties())
            {
                var prior = snapshots.Property(p.Name, StringComparison.OrdinalIgnoreCase);
                var existing = p.Value.DeepClone();
                if (existing is JObject profile && prior?.Value is JObject legacyProfileData)
                    MergeMissingPreferences(profile, legacyProfileData);
                prior?.Remove();
                snapshots[p.Name] = existing;
            }
            candidates[snapshotRelative] = snapshots;
        }
        if (timerIndex > 0) SetCanonical("Timer.Count", timerIndex.ToString(CultureInfo.InvariantCulture));
        SetCanonical(ConfigurationKeys.DefaultConfig, "Default");
        SetCanonical(ConfigurationKeys.InstanceList, string.Join(',', order));
        SetCanonical(ConfigurationKeys.InstanceOrder, string.Join(',', order));
        if (Value(appSettings, ConfigurationKeys.LastActiveInstance) is { } lastActive)
            SetCanonical(ConfigurationKeys.LastActiveInstance, order.FirstOrDefault(id => Names.Equals(id, lastActive)) ?? order[0]);

        void SetCanonical(string key, string value)
        {
            foreach (var property in appSettings.Properties().Where(p => Names.Equals(p.Name, key)).ToList())
                property.Remove();
            appSettings[key] = value;
        }

        foreach (var (relative, json) in candidates)
        {
            var original = Destination(relative);
            if (File.Exists(original))
                CopyOriginal(original, Path.Combine(preparing, "original", relative));
            Write(Path.Combine(preparing, "new", relative), json);
        }
        foreach (var path in namedPaths)
            CopyOriginal(path, Path.Combine(preparing, "original", Path.GetFileName(path)));
        foreach (var id in order)
            ValidateTaskState(Path.Combine(preparing, "new", "instances", id + ".json"));
        return true;
    }

    private static void ValidateTaskState(string file, JObject? snapshot = null)
    {
        var isolated = new InstanceConfiguration(Path.GetFileNameWithoutExtension(file), file,
            new MFAConfiguration("Migration", "config", new()), snapshot);
        if (!isolated.TryReadTaskState(out _, out var error))
            throw new MigrationDiagnostic(error ?? $"实例任务配置无法校验：{file}");
    }

    internal static int AppendLegacyTimers(JObject appSettings, string id, string source, JObject profile, ref int next)
    {
        var count = 0;
        for (var i = 1; i <= 8; i++)
        {
            var key = $"Timer.Timer{i}";
            if (!new[] { "", "Time", ".Config", ".Schedule" }.Any(suffix => Value(profile, key + suffix) != null))
                continue;
            var dest = $"Timer.Timer{++next}";
            appSettings[dest] = BoolValue(profile, key).ToString();
            appSettings[dest + "Time"] = Value(profile, key + "Time") ?? $"{(i - 1) * 3}:00";
            appSettings[dest + ".Schedule"] = Value(profile, key + ".Schedule") ?? "";
            appSettings[dest + ".Config"] = id;
            appSettings[dest + ".SourceProfile"] = source;
            appSettings[dest + ".TargetProfile"] = BoolValue(profile, ConfigurationKeys.CustomConfig)
                ? Value(profile, key + ".Config") ?? source : "";
            appSettings[dest + ".ForceStart"] = BoolValue(profile, ConfigurationKeys.ForceScheduledStart).ToString();
            count++;
        }
        return count;
    }

    private static bool HasScope(JObject profile, string id) => profile.Properties().Any(p =>
        TrySplitScoped(p.Name, out var owner, out _) && Names.Equals(owner, id));

    private static JObject Extract(JObject config, string id, bool usePlain)
    {
        var data = new JObject();
        foreach (var p in config.Properties())
        {
            var key = CanonicalKey(p.Name);
            if (TrySplitScoped(key, out _, out _)) continue;
            if (ConfigurationKeys.IsDesktopProfilePreference(key) || usePlain && IsLegacyTimerKey(key)
                || ConfigurationKeys.IsInstanceScoped(key)
                && (usePlain || !ConfigurationKeys.IsInstanceIdentity(key)))
                data[key] = p.Value.DeepClone();
        }
        foreach (var p in config.Properties().OrderBy(p => p.Name.StartsWith("Instance.", StringComparison.Ordinal)))
        {
            if (TrySplitScoped(p.Name, out var owner, out var suffix) && Names.Equals(owner, id))
                data[Names.Equals(suffix, "Name") ? ConfigurationKeys.InstanceName : CanonicalKey(suffix)] = p.Value.DeepClone();
        }
        // The old loader saved catalogue history independently of the queue. Only this legacy
        // shape implies an absent queue; known tasks stay removed and future tasks can be added.
        if (!data.ContainsKey(ConfigurationKeys.TaskItems) && data.ContainsKey(ConfigurationKeys.CurrentTasks)
            && !data.ContainsKey(ConfigurationKeys.DeletedTaskNames) && !data.ContainsKey(ConfigurationKeys.MissingTaskSessions)
            && !data.ContainsKey(ConfigurationKeys.KeepEmptyTaskQueue))
        {
            data[ConfigurationKeys.TaskItems] = new JArray();
            data[ConfigurationKeys.KeepEmptyTaskQueue] = false;
        }
        return data;
    }

    private static void MergeMissingPreferences(JObject destination, JObject source)
    {
        foreach (var p in source.Properties().Where(p => ConfigurationKeys.IsDesktopProfilePreference(p.Name)))
            if (destination.Property(p.Name, StringComparison.OrdinalIgnoreCase) == null)
                destination[p.Name] = p.Value.DeepClone();
    }

    internal static string CanonicalKey(string key)
    {
        if (Names.Equals(key, "Debug")) return "Debug";
        if (Names.Equals(key, BackgroundDefaults.MigrationKey)) return BackgroundDefaults.MigrationKey;
        if (Names.Equals(key, BackgroundDefaults.HistoryKey)) return BackgroundDefaults.HistoryKey;
        if (KnownKeys.TryGetValue(key, out var canonical)) return canonical;
        foreach (var prefix in new[] { ConfigurationKeys.TaskQueueDashboardLayout, ConfigurationKeys.DashboardCardGridLayout,
                     ConfigurationKeys.DashboardCardGridResourceLayoutHash })
            if (key.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase))
                return prefix + key[prefix.Length..];
        return key;
    }

    internal static bool IsLegacyTimerKey(string key) => key.StartsWith("Timer.Timer", StringComparison.OrdinalIgnoreCase)
        || Names.Equals(key, ConfigurationKeys.CustomConfig) || Names.Equals(key, ConfigurationKeys.ForceScheduledStart);

    private static bool TrySplitScoped(string key, out string id, out string suffix)
    {
        id = suffix = "";
        if (!key.StartsWith("Instance.", StringComparison.OrdinalIgnoreCase)) return false;
        var split = key.IndexOf('.', "Instance.".Length);
        if (split <= "Instance.".Length) return false;
        id = key["Instance.".Length..split];
        suffix = key[(split + 1)..];
        return true;
    }

    private static void EnsureFileId(string id)
    {
        if (id is "." or ".." || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.Contains('\\'))
            throw new MigrationDiagnostic("旧配置的实例 ID 不能作为文件名");
    }

    private static string Destination(string relative) =>
        relative == "appsettings.json" ? AppPaths.GlobalConfigPath : Path.Combine(AppPaths.ConfigDirectory, relative);

    private static IEnumerable<string> Csv(string? value) =>
        (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal static string? Value(JObject data, string key)
    {
        var value = data.GetValue(key, StringComparison.OrdinalIgnoreCase);
        return value is JValue { Type: not JTokenType.Null } ? value.ToString() : null;
    }

    private static bool BoolValue(JObject data, string key) => bool.TryParse(Value(data, key), out var enabled) && enabled;

    internal static JObject Parse(string json) =>
        JsonConvert.DeserializeObject<JObject>(json, new JsonSerializerSettings
        {
            DateParseHandling = DateParseHandling.None,
            CheckAdditionalContent = true
        }) ?? throw new JsonSerializationException("需要 JSON 对象");

    internal static JObject Read(string path) => File.Exists(path) ? Parse(File.ReadAllText(path)) : new JObject();

    internal static void Write(string path, JObject json)
    {
        var values = json.Properties().ToDictionary(p => p.Name, p => (object)p.Value);
        if (!TaskConfigurationWriter.TryWrite(path, values, false, out var error))
            throw new IOException(error);
    }

    private static void CopyOriginal(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Copy(from, to);
    }
}
