using MFAAvalonia.Configuration;
using MFAAvalonia.Helper;
using MFAAvalonia.Helper.ValueType;
using MFAAvalonia.ViewModels.Other;
using MFAAvalonia.ViewModels.Pages;
using MFAAvalonia.ViewModels.UsersControls.Settings;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace MFAAvalonia.Extensions.MaaFW;

/// <summary>
/// 任务加载器
/// </summary>
public class TaskLoader(MaaInterface? maaInterface, TaskQueueViewModel taskQueueViewModel)
{
    public const string NEW_SEPARATOR = "<|||>";
    public const string OLD_SEPARATOR = ":";


    /// <summary>
    /// 加载任务列表
    /// </summary>
    private static readonly string ClientLaunchId = Guid.NewGuid().ToString("N");
    private bool _initialLoadAttempted;

    public void UpdateInterface(MaaInterface? value) => maaInterface = value;

    public bool LoadTasks(
        List<MaaInterface.MaaInterfaceTask> tasks,
        ObservableCollection<DragItemViewModel> tasksSource,
        ref bool firstTask,
        IList<DragItemViewModel>? oldDrags = null)
    {
        var allowRemoval = !_initialLoadAttempted;
        _initialLoadAttempted = true;
        var config = taskQueueViewModel.Processor.InstanceConfiguration;
        using var publication = taskQueueViewModel.SuppressTaskStateSaving();
        var failureKey = LangKeys.TaskConfigurationReadFailed;
        try
        {
            if (!config.TryReadTaskState(out var saved, out var readError))
                throw new InvalidOperationException(readError);
            failureKey = LangKeys.TaskConfigurationDefinitionsNotLoaded;
            if (maaInterface?.Task == null)
                throw new InvalidOperationException("资源任务定义未完整加载，已保留原任务配置。");
            if (oldDrags != null)
                saved.Tasks = oldDrags.Where(item => !item.IsResourceOptionItem && item.InterfaceItem != null)
                    .Select(item => item.InterfaceItem!.Clone()).ToList();

            failureKey = LangKeys.TaskConfigurationDefinitionsInvalid;
            var result = TaskQueueReconciler.Reconcile(saved, maaInterface, ClientLaunchId,
                allowRemoval, AddTaskDialogViewModel.SpecialActionNames);
            failureKey = LangKeys.TaskConfigurationSaveFailed;
            if (!config.TryCommitTaskState(result.State, out var saveError))
            {
                failureKey = TaskConfigurationFeedback.GetSaveFailureKey(config);
                throw new InvalidOperationException(saveError);
            }
            failureKey = LangKeys.TaskConfigurationSyncFailed;
            taskQueueViewModel.IsTaskConfigurationValid = true;
            if (result.FollowingDefaultCount > 0)
                LoggerHelper.Info($"选项值等于当前资源默认，已改为跟随默认：{result.FollowingDefaultCount} 项");
            if (saved.SkippedNullTasks > 0)
                LoggerHelper.Warning($"任务配置中有 {saved.SkippedNullTasks} 个空任务项（旧版本切换实例时误写），已忽略并清除");

            if (firstTask)
            {
                DispatcherHelper.RunOnMainThread(() => taskQueueViewModel.UpdateResourcesForController(
                    config.GetValue(ConfigurationKeys.Resource, string.Empty)));
                firstTask = false;
            }
            var previousRows = (oldDrags ?? taskQueueViewModel.TaskItemViewModels)
                .Where(item => !item.IsResourceOptionItem)
                .GroupBy(item => (item.InterfaceItem?.Name,
                    item.InterfaceItem?.Entry != null && AddTaskDialogViewModel.SpecialActionNames.Contains(item.InterfaceItem.Entry)))
                .ToDictionary(group => group.Key, group => new Queue<DragItemViewModel>(group));
            var drags = result.State.Tasks.Select(task =>
            {
                var item = new DragItemViewModel(task) { OwnerViewModel = taskQueueViewModel };
                var isSpecial = task.Entry != null && AddTaskDialogViewModel.SpecialActionNames.Contains(task.Entry);
                if (previousRows.TryGetValue((task.Name, isSpecial), out var previous) && previous.Count > 0)
                    item.CopyRuntimeStateFrom(previous.Dequeue());
                item.IsDefinitionAvailable = isSpecial || !result.MissingNames.Contains(task.Name ?? string.Empty);
                item.UnavailableReasonKey = item.IsDefinitionAvailable ? null : result.CircuitBroken
                    ? LangKeys.TaskCleanupPaused
                    : LangKeys.TaskMissingFromResource;
                if (isSpecial) task.Description = AddTaskDialogViewModel.GetSpecialTaskDescription(task.Entry!);
                return item;
            }).ToList();
            UpdateViewModels(drags, tasks, tasksSource);
            if (result.CircuitBroken)
                ToastHelper.Warn(LangKeys.TaskConfigurationTitle.ToLocalization(), LangKeys.TaskCleanupPaused.ToLocalization());
            foreach (var group in result.RemovedNames.GroupBy(name => name))
                LoggerHelper.Info($"自动移除仍缺失的资源任务：{group.Key}，数量={group.Count()}");
            return true;
        }
        catch (Exception ex)
        {
            taskQueueViewModel.IsTaskConfigurationValid = false;
            LoggerHelper.Error("任务配置同步失败，未初始化或覆盖原任务队列。", ex);
            ToastHelper.Warn(LangKeys.TaskConfigurationTitle.ToLocalization(), failureKey.ToLocalization());
            return false;
        }
    }

    internal static HashSet<string> GetNestedOptionNames(MaaInterface? catalogue, IEnumerable<string> names) =>
        names.SelectMany(name =>
            catalogue?.Option?.GetValueOrDefault(name)?.Cases?.SelectMany(item => item.Option ?? []) ?? [])
            .ToHashSet(StringComparer.Ordinal);

    internal static bool IsInlineResourceOption(DragItemViewModel row, MaaInterface.MaaInterfaceSelectOption option) =>
        !OperatingSystem.IsAndroid() && row.ResourceItem?.Name == row.OwnerViewModel?.CurrentResource
        && MaaProcessor.Interface?.Option?.TryGetValue(option.Name ?? string.Empty, out var definition) == true
        && definition.IsInput && definition.Inputs?.All(input => input.EditorType == "text"
            || input.IsPassword && input.EditorType == "password") == true;

    /// <summary>
    /// 获取当前控制器的名称
    /// </summary>
    public string? GetCurrentControllerName()
    {
        return GetControllerName(taskQueueViewModel.CurrentController, maaInterface, taskQueueViewModel.GetCurrentControllerName());
    }

    public static string? GetControllerName(MaaControllerTypes currentControllerType, MaaInterface? maaInterface,
        string? controllerName)
    {
        return MaaInterfaceActivationHelper.ResolveControllerName(maaInterface, currentControllerType, controllerName);
    }

    /// <summary>
    /// 根据控制器过滤资源
    /// </summary>
    /// <param name="resources">所有资源列表</param>
    /// <param name="controllerName">当前控制器名称</param>
    /// <returns>过滤后的资源列表</returns>
    public static List<MaaInterface.MaaInterfaceResource> FilterResourcesByController(
        List<MaaInterface.MaaInterfaceResource> resources,
        string? controllerName)
    {
        return resources.Where(r =>
        {
            // 如果资源没有指定 controller，则支持所有控制器
            if (r.Controller == null || r.Controller.Count == 0)
                return true;

            // 如果当前控制器名称为空，则显示所有资源
            if (string.IsNullOrWhiteSpace(controllerName))
                return true;

            // 检查资源是否支持当前控制器
            return r.Controller.Any(c =>
                c.Equals(controllerName, StringComparison.OrdinalIgnoreCase));
        }).ToList();
    }

    /// <summary>
    /// 准备一个已保存或新建的选项：登记密码字段，并按当前定义把等于默认的值改为跟随默认、把合法旧序号补写为名称。
    /// 不写入任何默认值，也不预建子选项；没有用户值的项在读取时由 OptionValues 取当前默认。
    /// </summary>
    /// <returns>改为跟随默认的已存值个数。</returns>
    public static int PrepareOption(MaaInterface? @interface, MaaInterface.MaaInterfaceSelectOption option)
    {
        if (@interface?.Option == null) return 0;
        option.ProtectInputData(@interface.Option);
        return OptionValues.Normalize(@interface.Option, option);
    }

    private void UpdateViewModels(IList<DragItemViewModel> drags, List<MaaInterface.MaaInterfaceTask> tasks, ObservableCollection<DragItemViewModel> tasksSource)
    {
        // 克隆任务对象，避免多实例共享同一个 MaaInterfaceTask 对象
        var newItems = tasks.Select(t => new DragItemViewModel(t.Clone()) { OwnerViewModel = taskQueueViewModel }).ToList();
        foreach (var item in newItems)
        {
            if (item.InterfaceItem?.Option != null && !drags.Any())
                item.InterfaceItem.Option.ForEach(option => PrepareOption(maaInterface, option));
        }

        // 检查当前资源是否有全局选项配置
        var currentResourceName = taskQueueViewModel.CurrentResource;

        // 创建最终的任务列表
        var finalItems = new List<DragItemViewModel>();

        // PI v2.8.0 setting：复用现有 option 渲染器生成独立设置分区。
        foreach (var setting in maaInterface?.Setting ?? [])
        {
            var settingItem = CreateSettingItem(setting, drags);
            if (settingItem != null) finalItems.Add(settingItem);
        }

        if (maaInterface?.GlobalOption is { Count: > 0 } globalOptions)
            finalItems.Add(taskQueueViewModel.CreateScopeItem(new()
            {
                Name = "__GlobalOption__", Option = globalOptions
            }, maaInterface));

        // An explicitly empty queue stays empty; seeding is owned by the reconciler.
        finalItems.AddRange(drags.Where(item => !item.IsResourceOptionItem));

        // UI 线程更新集合，确保 TaskList 刷新
        DispatcherHelper.RunOnMainThread(() =>
        {
            using var publication = taskQueueViewModel.SuppressTaskStateSaving();
            tasksSource.Clear();
            foreach (var item in newItems) tasksSource.Add(item);

            taskQueueViewModel.TaskItemViewModels.Clear();
            foreach (var item in finalItems)
            {
                taskQueueViewModel.TaskItemViewModels.Add(item);
            }

            // 根据当前资源更新任务的可见性
            taskQueueViewModel.UpdateTasksForResource(currentResourceName);
        });
    }

    private DragItemViewModel? CreateSettingItem(MaaInterface.MaaInterfaceSetting setting, IList<DragItemViewModel>? existingDrags)
    {
        if (setting.Option is not { Count: > 0 }) return null;
        var syntheticName = $"__Setting__{setting.Name}";
        var existing = existingDrags?.FirstOrDefault(d => d.IsResourceOptionItem && d.ResourceItem?.Name == syntheticName);
        if (existing != null) return existing;

        var synthetic = new MaaInterface.MaaInterfaceResource
        {
            Name = syntheticName,
            Label = setting.Label ?? setting.Name,
            Description = setting.Description,
            Icon = setting.Icon,
            Option = setting.Option
        };
        synthetic.InitializeDisplayName();
        var item = taskQueueViewModel.CreateScopeItem(synthetic, maaInterface);
        item.EnableSetting = setting.DefaultExpand ?? true;
        return item;
    }
}
