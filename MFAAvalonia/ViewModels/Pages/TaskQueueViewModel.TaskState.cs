using MFAAvalonia.Configuration;
using MFAAvalonia.Extensions;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.Helper.ValueType;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace MFAAvalonia.ViewModels.Pages;

public partial class TaskQueueViewModel
{
    private sealed record TaskStateEditingContext(
        Func<InstanceConfiguration> Configuration,
        Func<MaaInterface?> Interface,
        Func<bool> IsSwitching,
        Action<DragItemViewModel> RefreshSupport,
        Action<string?> ReportError,
        Func<MaaInterface.MaaInterfaceTask, DragItemViewModel> CreateRow,
        Action<DragItemViewModel, MaaInterface.MaaInterfaceTask> UpdateRow,
        Func<IEnumerable<DragItemViewModel>> Templates);

    private TaskStateEditingContext? _taskStateEditingContext;
    private TaskStateEditingContext TaskEditing => _taskStateEditingContext ??= new(
        () => Processor.InstanceConfiguration,
        () => MaaProcessor.Interface,
        () => ConfigurationManager.IsSwitching,
        RefreshTaskSupportForCurrentContext,
        ReportTaskSaveFailure,
        task => new DragItemViewModel(task),
        (item, task) => item.InterfaceItem = task,
        () => Processor.TasksSource);

    private int _taskStateSaveSuppressionDepth;
    public bool IsPublishingTaskState => _taskStateSaveSuppressionDepth > 0;
    public bool IsTaskConfigurationValid { get; set; } = true;

    public IDisposable SuppressTaskStateSaving()
    {
        _taskStateSaveSuppressionDepth++;
        return new TaskStateSaveScope(this);
    }

    private sealed class TaskStateSaveScope(TaskQueueViewModel owner) : IDisposable
    {
        private TaskQueueViewModel? _owner = owner;
        public void Dispose()
        {
            if (_owner == null) return;
            _owner._taskStateSaveSuppressionDepth--;
            _owner = null;
        }
    }

    public bool TryApplyTaskEdit(IEnumerable<DragItemViewModel> candidate,
        string? deletedName = null, bool resetHistory = false, bool setPreset = false,
        string? presetKey = null)
    {
        if (IsPublishingTaskState || TaskEditing.IsSwitching() || !IsTaskConfigurationValid)
            return false;

        var items = candidate.ToList();
        if (!TryCommitTaskItems(items, deletedName, resetHistory, setPreset, presetKey))
            return false;

        using (SuppressTaskStateSaving())
        {
            foreach (var item in items)
            {
                item.OwnerViewModel = this;
                TaskEditing.RefreshSupport(item);
            }
            TaskItemViewModels = new ObservableCollection<DragItemViewModel>(items);
        }
        return true;
    }

    public bool TrySaveTaskItems()
    {
        // 已删除的实例没有可保存的东西。启动时会先删掉构造用的临时实例再切到上次的实例，
        // 切换前的保存落在它身上，不能当成保存失败去提示用户。
        if (IsPublishingTaskState || TaskEditing.IsSwitching() || TaskEditing.Configuration().IsDeleted)
            return true;
        if (!IsTaskConfigurationValid)
            return false;
        return TryCommitTaskItems(TaskItemViewModels.ToList(), restoreOnFailure: true);
    }

    private void ApplyTaskCheckState(bool isChecked)
    {
        var candidate = TaskItemViewModels.Select(item =>
        {
            if (!item.CanToggleCheck) return item;
            var clone = item.Clone();
            clone.OwnerViewModel = null;
            clone.CopyRuntimeStateFrom(item);
            clone.IsChecked = isChecked;
            return clone;
        }).ToList();
        TryApplyTaskEdit(candidate);
    }

    private bool TryCommitTaskItems(List<DragItemViewModel> items, string? deletedName = null,
        bool resetHistory = false, bool setPreset = false, string? presetKey = null,
        bool restoreOnFailure = false, MaaInterface.MaaInterfaceSelectOption? linkedInput = null)
    {
        var configuration = TaskEditing.Configuration();
        if (!configuration.TryReadTaskState(out var saved, out var error))
        {
            IsTaskConfigurationValid = false;
            TaskEditing.ReportError(error);
            return false;
        }

        try
        {
            var next = TaskQueueEditPlanner.Build(saved,
                items.Where(item => !item.IsResourceOptionItem && item.InterfaceItem != null)
                    .Select(item => item.InterfaceItem!), deletedName, resetHistory, setPreset, presetKey);
            CaptureOptionState(next, items);
            if (linkedInput != null) LinkResourceInput(next, linkedInput);
            NormalizeOptionState(next, TaskEditing.Interface());
            if (configuration.TryCommitTaskState(next, out error))
                return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        if (restoreOnFailure) RestoreTaskState(saved);
        TaskEditing.ReportError(error);
        return false;
    }

    private static (string Key, string? Bucket) ScopeStorage(string? name)
    {
        const string controllerPrefix = "__ControllerOption__";
        if (name == "__GlobalOption__") return (ConfigurationKeys.GlobalOptionItems, null);
        return name?.StartsWith(controllerPrefix, StringComparison.Ordinal) == true
            ? (ConfigurationKeys.ControllerOptionItems, name[controllerPrefix.Length..])
            : (ConfigurationKeys.ResourceOptionItems, name ?? string.Empty);
    }

    internal DragItemViewModel CreateScopeItem(MaaInterface.MaaInterfaceResource scope, MaaInterface? catalogue)
    {
        var (key, bucket) = ScopeStorage(scope.Name);
        var configuration = TaskEditing.Configuration();
        var saved = bucket == null
            ? configuration.GetValue(key, new List<MaaInterface.MaaInterfaceSelectOption>())
            : configuration.GetValue(key, new Dictionary<string, List<MaaInterface.MaaInterfaceSelectOption>>())
                .GetValueOrDefault(bucket);
        IEnumerable<string> names = scope.Option!;
        // PI setting rows keep their declared options for pre-task lookup; the panel hides nested entries.
        if (scope.Name?.StartsWith("__Setting__", StringComparison.Ordinal) != true)
        {
            var children = TaskLoader.GetNestedOptionNames(catalogue, names);
            names = names.Distinct(StringComparer.Ordinal).Where(name => !children.Contains(name));
        }
        scope.SelectOptions = names.Select(name =>
        {
            var option = saved?.FirstOrDefault(selection => selection.Name == name)?.CloneSelection()
                ?? new MaaInterface.MaaInterfaceSelectOption { Name = name };
            TaskLoader.PrepareOption(catalogue, option);
            return option;
        }).ToList();
        return new DragItemViewModel(scope) { OwnerViewModel = this, IsVisible = true };
    }

    private static void CaptureOptionState(TaskQueueState state, IEnumerable<DragItemViewModel> items)
    {
        foreach (var item in items.Where(item => item.IsResourceOptionItem && item.ResourceItem?.SelectOptions != null))
        {
            var resource = item.ResourceItem!;
            var selections = resource.SelectOptions!.Select(option => option.CloneSelection()).ToList();
            var (key, bucket) = ScopeStorage(resource.Name);
            if (bucket == null)
            {
                state.ExtraValues[key] = selections;
                continue;
            }
            if (!state.ExtraValues.TryGetValue(key, out var value)
                || value is not Dictionary<string, List<MaaInterface.MaaInterfaceSelectOption>> buckets)
            {
                buckets = new(StringComparer.Ordinal);
                state.ExtraValues[key] = buckets;
            }
            buckets[bucket] = selections;
        }
    }

    /// <summary>
    /// 写盘前把快照里等于当前默认的值改为跟随默认。快照已与界面对象分离，这里不改动界面持有的选项。
    /// 定义未加载时原样保存。
    /// </summary>
    private static void NormalizeOptionState(TaskQueueState state, MaaInterface? catalogue)
    {
        if (catalogue?.Option == null) return;
        foreach (var option in state.Tasks.SelectMany(task => task.Option ?? []))
            OptionValues.Normalize(catalogue.Option, option);
        foreach (var value in state.ExtraValues.Values)
        {
            if (value is IEnumerable<MaaInterface.MaaInterfaceSelectOption> options)
                foreach (var option in options) OptionValues.Normalize(catalogue.Option, option);
            else if (value is IDictionary<string, List<MaaInterface.MaaInterfaceSelectOption>> buckets)
                foreach (var option in buckets.Values.SelectMany(items => items))
                    OptionValues.Normalize(catalogue.Option, option);
        }
    }

    private void RestoreTaskState(TaskQueueState saved)
    {
        using var publication = SuppressTaskStateSaving();
        var current = TaskItemViewModels.Where(item => !item.IsResourceOptionItem).ToList();
        var restored = TaskItemViewModels.Where(item => item.IsResourceOptionItem).ToList();
        foreach (var item in restored) RestoreOptionState(saved, item, TaskEditing.Interface());
        for (var index = 0; index < saved.Tasks.Count; index++)
        {
            var task = saved.Tasks[index].Clone();
            var item = index < current.Count && current[index].InterfaceItem?.Name == task.Name
                ? current[index] : TaskEditing.CreateRow(task);
            TaskEditing.UpdateRow(item, task);
            item.OwnerViewModel = this;
            restored.Add(item);
        }
        TaskItemViewModels = new ObservableCollection<DragItemViewModel>(restored);
        OnPropertyChanged(nameof(CurrentResourceOptionRow));
    }

    private static void RestoreOptionState(TaskQueueState saved, DragItemViewModel item, MaaInterface? catalogue)
    {
        var resource = item.ResourceItem;
        if (resource == null) return;
        var (key, bucket) = ScopeStorage(resource.Name);
        var value = saved.ExtraValues.GetValueOrDefault(key);
        var selections = bucket == null ? value as List<MaaInterface.MaaInterfaceSelectOption>
            : (value as Dictionary<string, List<MaaInterface.MaaInterfaceSelectOption>>)?.GetValueOrDefault(bucket);
        var names = resource.Option ?? resource.SelectOptions?.Where(option => option.Name != null)
            .Select(option => option.Name!).ToList();
        resource.SelectOptions = selections?.Select(option => option.CloneSelection()).ToList()
            ?? names?.Select(name => new MaaInterface.MaaInterfaceSelectOption { Name = name }).ToList();
        foreach (var option in resource.SelectOptions ?? [])
            TaskLoader.PrepareOption(catalogue, option);
    }

    internal void SaveInlineResourceInput(DragItemViewModel row, MaaInterface.MaaInterfaceSelectOption option)
    {
        if (!ReferenceEquals(CurrentResourceOptionRow, row) || IsPublishingTaskState || !Idle) return;
        TryCommitTaskItems(TaskItemViewModels.ToList(), restoreOnFailure: true, linkedInput: option);
    }

    private void LinkResourceInput(TaskQueueState state, MaaInterface.MaaInterfaceSelectOption input)
    {
        if (MaaProcessor.Interface == null
            || state.ExtraValues.GetValueOrDefault(ConfigurationKeys.ResourceOptionItems)
                is not Dictionary<string, List<MaaInterface.MaaInterfaceSelectOption>> buckets) return;

        // The same inline input belongs to this instance across resource languages.
        foreach (var definition in MaaProcessor.Interface.Resources.Values)
        {
            if (definition.Name is not { } name || name == CurrentResource
                || definition.Option?.Contains(input.Name ?? string.Empty) != true) continue;
            if (!buckets.TryGetValue(name, out var options)) buckets[name] = options = [];
            var match = options.FirstOrDefault(option => option.Name == input.Name);
            if (match == null)
            {
                match = new MaaInterface.MaaInterfaceSelectOption { Name = input.Name };
                options.Add(match);
            }
            match.CopyInputDataFrom(input);
            TaskLoader.PrepareOption(MaaProcessor.Interface, match);
        }
    }

    private void ReportTaskSaveFailure(string? error)
    {
        LoggerHelper.Warning($"任务配置保存失败：{error}");
        ToastHelper.Warn(LangKeys.TaskConfigurationTitle.ToLocalization(),
            TaskConfigurationFeedback.GetSaveFailureKey(TaskEditing.Configuration()).ToLocalization());
    }
}
