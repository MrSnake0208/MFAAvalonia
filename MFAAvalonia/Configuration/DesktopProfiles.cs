using MFAAvalonia.Extensions;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.ViewModels.Other;
using MFAAvalonia.ViewModels.Pages;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace MFAAvalonia.Configuration;

internal static class DesktopProfiles
{
    private static string PathFor(string instanceId) =>
        Path.Combine(AppPaths.ConfigDirectory, "profiles", instanceId + ".json");

    internal static string Current(InstanceConfiguration config) =>
        config.TryGetLocalValue<string>(ConfigurationKeys.DesktopProfileName, out var name)
            && !string.IsNullOrWhiteSpace(name) ? name : "Default";

    internal static IReadOnlyList<string> Names(string instanceId, InstanceConfiguration config) =>
        DesktopConfigMigration.Read(PathFor(instanceId)).Properties().Select(p => p.Name)
            .Append(Current(config)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    internal static bool SaveAs(TaskQueueViewModel vm, string name)
    {
        var processor = vm.Processor;
        if (!processor.TryBeginProfileChange())
        {
            ToastHelper.Warn("请先结束运行或录制，再另存配置");
            return false;
        }
        try
        {
            var config = processor.InstanceConfiguration;
            var path = PathFor(processor.InstanceId);
            var profiles = DesktopConfigMigration.Read(path);
            if (IsDefault(name) || string.Equals(Current(config), name, StringComparison.OrdinalIgnoreCase)
                || profiles.Property(name, StringComparison.OrdinalIgnoreCase) != null)
            {
                ToastHelper.Warn(LangKeys.ConfigNameAlreadyExists.ToLocalizationFormatted(false, name));
                return false;
            }

            if (!vm.TrySaveTaskItems()) return false;
            var copy = config.CaptureProfile();
            var preferences = ConfigurationManager.ReadProfilePreferences(config);
            foreach (var (key, value) in preferences.Config.Where(pair => ConfigurationKeys.IsDesktopProfilePreference(pair.Key)))
                if (!copy.ContainsKey(key)) copy[key] = JToken.FromObject(value);
            copy[ConfigurationKeys.DesktopProfileName] = name;
            profiles[name] = copy;
            DesktopConfigMigration.Write(path, profiles);
            vm.NotifyDesktopProfileChanged();
            return true;
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"另存配置失败：instance={processor.InstanceId}, {ex.GetType().Name}");
            ToastHelper.Warn("未能另存配置，请检查配置目录");
            return false;
        }
        finally { processor.EndProfileChange(); }
    }

    internal static bool CanDelete(string name, InstanceConfiguration config) =>
        !IsDefault(name) && !string.Equals(Current(config), name, StringComparison.OrdinalIgnoreCase);

    internal static void Delete(TaskQueueViewModel vm, string name)
    {
        var processor = vm.Processor;
        if (!CanDelete(name, processor.InstanceConfiguration)) return;
        if (!processor.TryBeginProfileChange())
        {
            ToastHelper.Warn("请先结束运行或录制，再删除配置");
            return;
        }

        try
        {
            if (TimerModel.Instance.ReferencesProfile(processor.InstanceId, name))
            {
                ToastHelper.Warn("该配置仍被定时规则引用，请先修改或删除相关规则");
                return;
            }

            var path = PathFor(processor.InstanceId);
            var profiles = DesktopConfigMigration.Read(path);
            if (profiles.Property(name, StringComparison.OrdinalIgnoreCase) is not { } profile) return;
            profile.Remove();
            DesktopConfigMigration.Write(path, profiles);
            vm.NotifyDesktopProfileChanged();
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"删除配置失败：instance={processor.InstanceId}, {ex.GetType().Name}");
            ToastHelper.Warn("未能删除配置，请检查配置目录");
        }
        finally { processor.EndProfileChange(); }
    }

    private static bool IsDefault(string name) => string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase);

    internal static async Task<bool> TrySwitchAsync(TaskQueueViewModel vm, string name)
    {
        var processor = vm.Processor;
        var config = processor.InstanceConfiguration;
        var current = Current(config);
        if (current.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
        if (!processor.TryBeginProfileChange())
        {
            ToastHelper.Warn("请先结束运行或录制，再切换配置");
            return false;
        }

        var switched = false;
        try
        {
            var path = PathFor(processor.InstanceId);
            var profiles = DesktopConfigMigration.Read(path);
            var key = profiles.Property(name, StringComparison.OrdinalIgnoreCase)?.Name;
            if (key == null || profiles[key] is not JObject target)
            {
                ToastHelper.Warn($"找不到配置「{name}」，未切换或启动任务");
                return false;
            }

            if (!vm.TrySaveTaskItems()) return false;
            var previous = config.CaptureProfile();
            var currentKey = profiles.Property(current, StringComparison.OrdinalIgnoreCase)?.Name ?? current;
            profiles[currentKey] = previous.DeepClone();
            DesktopConfigMigration.Write(path, profiles);
            await processor.ResetProfileConnectionAsync();

            var next = (JObject)target.DeepClone();
            next[ConfigurationKeys.DesktopProfileName] = key;
            CopyInstanceName(previous, next);
            config.ReplaceProfile(next);
            try
            {
                vm.ReloadDesktopProfile();
                switched = true;
                return true;
            }
            catch
            {
                config.ReplaceProfile(previous);
                vm.ReloadDesktopProfile();
                throw;
            }
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"配置切换失败：instance={processor.InstanceId}, profile={name}, {ex.GetType().Name}");
            ToastHelper.Warn($"无法切换到配置「{name}」");
            return false;
        }
        finally
        {
            processor.EndProfileChange();
            vm.NotifyDesktopProfileChanged(profileReplaced: switched, refreshNames: false);
        }
    }

    internal static JObject Export(TaskQueueViewModel vm)
    {
        if (!vm.TrySaveTaskItems()) throw new IOException("实例任务未保存");
        var processor = vm.Processor;
        return new JObject
        {
            ["version"] = 2,
            ["sourceInstanceId"] = processor.InstanceId,
            ["sourceInstanceName"] = MaaProcessorManager.Instance.GetInstanceName(processor.InstanceId),
            ["sourceConfig"] = Current(processor.InstanceConfiguration),
            ["data"] = processor.InstanceConfiguration.CaptureProfile(),
            ["profiles"] = DesktopConfigMigration.Read(PathFor(processor.InstanceId)),
            ["timers"] = new JArray(TimerModel.Instance.Timers.Where(timer => timer.TimerConfig == processor.InstanceId)
                .Select(timer => timer.ToBackup()))
        };
    }

    internal static async Task ImportAsync(TaskQueueViewModel vm, JObject backup)
    {
        var version = backup["version"]?.Value<int>() ?? 1;
        var data = backup["data"] as JObject;
        if (data == null && backup.Properties().Any(p => DesktopConfigMigration.CanonicalKey(p.Name) == ConfigurationKeys.TaskItems))
        {
            data = (JObject)backup.DeepClone();
            data.Remove("version");
            data.Remove("sourceConfig");
            data.Remove("sourceInstanceId");
        }
        if (version is not (1 or 2) || data == null)
            throw new IOException("无法识别实例备份格式");
        var processor = vm.Processor;
        var config = processor.InstanceConfiguration;
        if (!processor.TryBeginProfileChange()) throw new IOException("实例正被占用");

        var path = PathFor(processor.InstanceId);
        try
        {
            var previous = config.CaptureProfile();
            var next = new JObject();
            foreach (var property in data.Properties())
                next[DesktopConfigMigration.CanonicalKey(property.Name)] = property.Value.DeepClone();
            var name = DesktopConfigMigration.Value(backup, "sourceConfig") ?? "Default";
            next[ConfigurationKeys.DesktopProfileName] = name;
            CopyInstanceName(previous, next);
            var oldSnapshots = DesktopConfigMigration.Read(path);
            var nextSnapshots = version == 2 && backup["profiles"] is JObject snapshots
                ? (JObject)snapshots.DeepClone()
                : (JObject)oldSnapshots.DeepClone();
            // Keep the v1 target available even when it is the first named profile on this instance.
            var oldId = DesktopConfigMigration.Value(backup, "sourceInstanceId");
            var oldName = DesktopConfigMigration.Value(backup, "sourceInstanceName");
            RebindSelfSwitch(next, oldId, oldName, processor.InstanceId);
            foreach (var snapshot in nextSnapshots.Properties().Select(p => p.Value).OfType<JObject>())
                RebindSelfSwitch(snapshot, oldId, oldName, processor.InstanceId);
            nextSnapshots.Property(name, StringComparison.OrdinalIgnoreCase)?.Remove();
            nextSnapshots[name] = next.DeepClone();
            await processor.ResetProfileConnectionAsync();
            config.ReplaceProfile(next);
            try
            {
                DesktopConfigMigration.Write(path, nextSnapshots);
                vm.ReloadDesktopProfile();
                TimerModel.Instance.RestoreFromBackup(processor.InstanceId, name,
                    version == 1 ? next : null, backup["timers"] as JArray);
            }
            catch
            {
                config.ReplaceProfile(previous);
                DesktopConfigMigration.Write(path, oldSnapshots);
                vm.ReloadDesktopProfile();
                throw;
            }
        }
        finally
        {
            processor.EndProfileChange();
            vm.NotifyDesktopProfileChanged(profileReplaced: true);
        }
    }

    internal static bool ConsumeShutdownOnce(MaaProcessor owner, string profile)
    {
        var config = owner.InstanceConfiguration;
        if (string.Equals(Current(config), profile, StringComparison.OrdinalIgnoreCase))
        {
            if (config.GetValue(ConfigurationKeys.AfterTask, "None") != "ShutDownOnce") return false;
            if (!config.IsDeleted) config.SetValue(ConfigurationKeys.AfterTask, "None");
            return true;
        }
        var path = PathFor(owner.InstanceId);
        var snapshots = DesktopConfigMigration.Read(path);
        if (snapshots.GetValue(profile, StringComparison.OrdinalIgnoreCase) is JObject saved
            && DesktopConfigMigration.Value(saved, ConfigurationKeys.AfterTask) == "ShutDownOnce")
        {
            saved[ConfigurationKeys.AfterTask] = "None";
            DesktopConfigMigration.Write(path, snapshots);
        }
        return false;
    }

    private static void RebindSelfSwitch(JObject data, string? sourceId, string? sourceName, string targetId)
    {
        if (data[ConfigurationKeys.TaskItems] is not JArray tasks) return;
        const string entry = "SwitchInstanceAction";
        foreach (var task in tasks.OfType<JObject>().Where(task => (string?)task["entry"] == entry))
        {
            if (task["pipeline_override"]?[entry]?["custom_action_param"] is not JObject param) continue;
            var configured = (string?)param["target_instance"];
            if (!string.IsNullOrEmpty(configured) &&
                (string.Equals(configured, sourceId, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(configured, sourceName, StringComparison.OrdinalIgnoreCase)))
                param["target_instance"] = targetId;
        }
    }

    private static void CopyInstanceName(JObject current, JObject next)
    {
        next.Remove(ConfigurationKeys.InstanceName);
        if (current[ConfigurationKeys.InstanceName] is { } name)
            next[ConfigurationKeys.InstanceName] = name.DeepClone();
    }
}
