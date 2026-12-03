using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MFAAvalonia.Configuration;
using MFAAvalonia.Extensions;
using System.Collections.Generic;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.Helper.ValueType;
using MFAAvalonia.ViewModels.Pages;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace MFAAvalonia.ViewModels.Other;

/// <summary>
/// 全局定时器模型，所有多开实例共享同一个定时器。
/// 切换配置实际效果为切换多开实例，选用配置实际效果为选用多开实例。
/// </summary>
public partial class TimerModel : ViewModelBase
{
    private static readonly Lazy<TimerModel> LazyInstance = new(() => new TimerModel());
    public static TimerModel Instance => LazyInstance.Value;

    private readonly DispatcherTimer _dispatcherTimer;

    public ObservableCollection<TimerProperties> Timers { get; } = new();

    [ObservableProperty] private bool _customConfig;
    [ObservableProperty] private bool _forceScheduledStart;

    /// <summary>
    /// 实例列表，供 UI ComboBox 绑定（UI 上仍显示为"配置"）
    /// </summary>
    public ObservableCollection<InstanceEntry> InstanceList { get; } = new();

    partial void OnCustomConfigChanged(bool value)
    {
        GlobalConfiguration.SetValue(ConfigurationKeys.CustomConfig, value.ToString());
        foreach (var timer in Timers) timer.RefreshOrdinaryInstanceSelector();
    }

    partial void OnForceScheduledStartChanged(bool value)
    {
        GlobalConfiguration.SetValue(ConfigurationKeys.ForceScheduledStart, value.ToString());
    }

    private TimerModel()
    {
        CustomConfig = GlobalConfiguration.GetValue(ConfigurationKeys.CustomConfig, bool.FalseString) == bool.TrueString;
        ForceScheduledStart = GlobalConfiguration.GetValue(ConfigurationKeys.ForceScheduledStart, bool.FalseString) == bool.TrueString;

        var count = GlobalConfiguration.GetTimerCount(8);
        for (var i = 0; i < count; i++)
        {
            Timers.Add(new TimerProperties(i, this));
        }

        _dispatcherTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(1)
        };
        _dispatcherTimer.Tick += CheckTimerElapsed;
        _dispatcherTimer.Start();
        PlatformTimerScheduler.RequestReschedule();
    }

    public bool ShowProfileTimerCommand => !OperatingSystem.IsAndroid();

    [RelayCommand]
    public void AddTimer()
    {
        var owner = InstanceList.Count > 0 ? MaaProcessorManager.Instance.Current.InstanceId : null;
        AppendTimer(new TimerProperties(Timers.Count, this, isNew: true, owner: owner));
    }

    [RelayCommand]
    private void AddProfileTimer()
    {
        if (!ShowProfileTimerCommand) return;
        var owner = MaaProcessorManager.Instance.Current;
        AppendTimer(new TimerProperties(Timers.Count, this, isNew: true, owner: owner.InstanceId,
            source: DesktopProfiles.Current(owner.InstanceConfiguration)));
    }

    private void AppendTimer(TimerProperties timer)
    {
        var settings = timer.GetSettingValues(timer.TimerId);
        settings["Timer.Count"] = (Timers.Count + 1).ToString();
        if (!TrySaveTimerValues(settings))
        {
            timer.Unsubscribe();
            return;
        }
        Timers.Add(timer);
        PlatformTimerScheduler.RequestReschedule();
    }

    private static bool TrySaveTimerValues(Dictionary<string, string> values, IEnumerable<string>? remove = null)
    {
        if (GlobalConfiguration.TrySetTimerValues(values, remove)) return true;
        ToastHelper.Warn("未能保存定时设置，请检查配置目录");
        return false;
    }

    internal bool ReferencesProfile(string instanceId, string name) =>
        Timers.Any(timer => timer.IsProfileRule && string.Equals(timer.TimerConfig, instanceId, StringComparison.OrdinalIgnoreCase)
            && (string.Equals(timer.SourceProfile, name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(timer.TargetProfile, name, StringComparison.OrdinalIgnoreCase)));

    internal static void RefreshProfileChoices(string instanceId)
    {
        if (!LazyInstance.IsValueCreated) return;
        foreach (var timer in Instance.Timers.Where(timer => timer.IsProfileRule && timer.TimerConfig == instanceId))
            timer.RefreshProfileChoices();
    }

    public void RemoveTimer(TimerProperties timer)
    {
        var index = Timers.IndexOf(timer);
        if (index < 0) return;

        var last = Timers.Count - 1;
        var settings = new Dictionary<string, string> { ["Timer.Count"] = last.ToString() };
        for (var i = index; i < last; i++)
            foreach (var (key, value) in Timers[i + 1].GetSettingValues(i))
                settings[key] = value;
        if (!TrySaveTimerValues(settings, TimerProperties.BackupSuffixes.Select(suffix => $"Timer.Timer{last + 1}{suffix}")))
            return;

        Timers.RemoveAt(index);
        timer.Unsubscribe();
        for (var i = index; i < Timers.Count; i++) Timers[i].Renumber(i);
        PlatformTimerScheduler.RequestReschedule();
    }

    /// <summary>
    /// 刷新实例列表（当多开实例增删时调用）
    /// 包含所有实例（含尚未懒加载的），供定时器 ComboBox 使用
    /// </summary>
    public void RefreshInstanceList()
    {
        var manager = MaaProcessorManager.Instance;
        var allInstances = manager.GetAllInstanceIdsAndNames();

        var currentIds = InstanceList.Select(e => e.InstanceId).ToHashSet();
        var newIds = allInstances.Select(x => x.Id).ToHashSet();

        // 移除已不存在的
        var toRemove = InstanceList.Where(e => !newIds.Contains(e.InstanceId)).ToList();
        foreach (var item in toRemove)
            InstanceList.Remove(item);

        // 添加新的
        foreach (var (id, name) in allInstances)
        {
            if (!currentIds.Contains(id))
            {
                InstanceList.Add(new InstanceEntry(id, name));
            }
        }

        // 更新名称
        foreach (var entry in InstanceList)
        {
            var match = allInstances.FirstOrDefault(x => x.Id == entry.InstanceId);
            if (match.Id != null)
                entry.Name = match.Name;
        }

        // 为未选择实例的定时器设置默认值（当前激活实例）
        if (InstanceList.Count > 0)
        {
            var currentInstanceId = manager.Current.InstanceId;
            foreach (var timer in Timers)
            {
                if (!timer.IsProfileRule && (string.IsNullOrEmpty(timer.TimerConfig)
                    || InstanceList.All(e => e.InstanceId != timer.TimerConfig)))
                {
                    timer.TimerConfig = currentInstanceId;
                }
            }
        }
    }

    /// <summary>
    /// 检查当天是否有定时任务需要触发
    /// </summary>
    public bool HasScheduledTasksToday()
    {
        var now = DateTime.Now;
        return Timers.Any(t => t.IsOn && t.ScheduleConfig.ShouldTrigger(now));
    }

    private void CheckTimerElapsed(object? sender, EventArgs e)
    {
        var currentTime = DateTime.Now;
        var preparationTime = currentTime.Date.AddHours(currentTime.Hour).AddMinutes(currentTime.Minute + 2);
        foreach (var timer in Timers)
        {
            if (!timer.IsOn)
                continue;

            if (timer.IsProfileRule && timer.TimerAction == TimerActionType.StartTask
                && !string.IsNullOrWhiteSpace(timer.TargetProfile)
                && preparationTime.TimeOfDay == timer.Time && timer.ScheduleConfig.ShouldTrigger(preparationTime)
                && timer.PreparingFor != preparationTime)
            {
                timer.PreparingFor = preparationTime;
                timer.PreparationRevision = timer.Revision;
                timer.Preparation = PrepareProfileAsync(timer);
            }

            if (!timer.ScheduleConfig.ShouldTrigger(currentTime)) continue;
            var scheduledTime = currentTime.Date.Add(timer.Time);

            // 到达定时时间：执行任务
            if (currentTime.Hour == scheduledTime.Hour && currentTime.Minute == scheduledTime.Minute)
                TriggerTimer(timer, scheduledTime);
        }
    }

    /// <summary>
    /// Delivers an AlarmManager trigger. The planned time is used for validation and
    /// de-duplication so a delayed alarm still runs once without racing the minute timer.
    /// </summary>
    public void TriggerFromPlatform(int timerId, long scheduledAtUnixMilliseconds)
    {
        DispatcherHelper.RunOnMainThread(() =>
        {
            var timer = Timers.FirstOrDefault(candidate => candidate.TimerId == timerId);
            if (timer == null || !timer.IsOn)
                return;

            var scheduledTime = DateTimeOffset.FromUnixTimeMilliseconds(scheduledAtUnixMilliseconds)
                .LocalDateTime;
            if (scheduledTime.Hour != timer.Time.Hours
                || scheduledTime.Minute != timer.Time.Minutes
                || !timer.ScheduleConfig.ShouldTrigger(scheduledTime))
                return;

            TriggerTimer(timer, scheduledTime);
        });
    }

    private void TriggerTimer(TimerProperties timer, DateTime scheduledTime)
    {
        if (timer.LastTriggered.HasValue
            && timer.LastTriggered.Value.Year == scheduledTime.Year
            && timer.LastTriggered.Value.DayOfYear == scheduledTime.DayOfYear
            && timer.LastTriggered.Value.Hour == scheduledTime.Hour
            && timer.LastTriggered.Value.Minute == scheduledTime.Minute)
            return;

        timer.LastTriggered = scheduledTime;
        ExecuteTimerTask(timer, scheduledTime);
    }

    /// <summary>
    /// 执行定时任务：
    /// - 如果启用了全局启动设置，先启动所有模拟器，再依次执行所有实例任务
    /// - 否则按原有逻辑执行单个实例
    /// </summary>
    private async void ExecuteTimerTask(TimerProperties timer, DateTime scheduledTime)
    {
        if (timer.IsProfileRule)
        {
            try { await ExecuteProfileRuleAsync(timer, scheduledTime); }
            catch (Exception ex) { LoggerHelper.Error("命名配置定时未执行", ex); }
            return;
        }
        var manager = MaaProcessorManager.Instance;

        // 检查全局启动设置
        var globalStartEnabled = GlobalConfiguration.GetValue(ConfigurationKeys.GlobalStartEnabled, bool.FalseString) == bool.TrueString;
        if (globalStartEnabled && timer.TimerAction == TimerActionType.StartTask)
        {
            await StartAllEmulatorsAndRunTasks();
            return;
        }

        // 原有逻辑
        if (CustomConfig && !string.IsNullOrEmpty(timer.TimerConfig))
        {
            var targetInstanceId = timer.TimerConfig;
            manager.EnsureInstanceLoaded(targetInstanceId);
            var vm = manager.GetViewModel(targetInstanceId);
            if (vm == null) return;

            await DispatcherHelper.RunOnMainThreadAsync(() =>
            {
                Instances.InstanceTabBarViewModel.SwitchToInstanceById(targetInstanceId);
            });

            await Task.Delay(5000);

            DispatcherHelper.RunOnMainThread(() => ExecuteAction(timer, vm));
        }
        else
        {
            var vm = manager.GetViewModel(manager.Current.InstanceId);
            if (vm == null) return;

            DispatcherHelper.RunOnMainThread(() => ExecuteAction(timer, vm));
        }
    }

    private static async Task StartAllEmulatorsAndRunTasks()
    {
        await GlobalStartManager.StartAllAndRunTasks();
    }

    private void ExecuteAction(TimerProperties timer, TaskQueueViewModel vm)
    {
        if (timer.TimerAction == TimerActionType.StopTask)
        {
            if (!vm.IsRunning) return;

            if (timer.StopConnectedProcess && timer.StopMFA)
            {
                // 先关闭连接的进程，再关闭 MFA
                vm.StopTask(() => MaaProcessor.CloseSoftware(vm.Processor, Instances.ShutdownApplication));
            }
            else if (timer.StopConnectedProcess)
            {
                vm.StopTask(() => MaaProcessor.CloseSoftware(vm.Processor));
            }
            else if (timer.StopMFA)
            {
                vm.StopTask(Instances.ShutdownApplication);
            }
            else
            {
                vm.StopTask();
            }
        }
        else
        {
            if (ForceScheduledStart && vm.Processor.IsTaskRunActive)
                _ = RestartForTimerAsync(timer, vm);
            else
                vm.StartTask();
        }
    }

    private async Task RestartForTimerAsync(TimerProperties timer, TaskQueueViewModel vm)
    {
        MaaProcessor.BeginHandoff();
        var revision = timer.Revision;
        try
        {
            if (await vm.Processor.StopAndWaitAsync() && IsCurrent(timer, revision) && !vm.Processor.IsClosed)
                vm.StartTask();
        }
        finally { MaaProcessor.EndHandoff(); }
    }

    private bool IsCurrent(TimerProperties timer, int revision) =>
        timer.IsOn && timer.Revision == revision && Timers.Contains(timer);

    private static async Task<bool> StopForProfileTimerAsync(MaaProcessor processor, bool force) =>
        !processor.IsOccupied || (force && processor.IsTaskRunActive && await processor.StopAndWaitAsync());

    private TaskQueueViewModel? GetProfileOwner(TimerProperties timer)
    {
        var manager = MaaProcessorManager.Instance;
        var id = timer.TimerConfig;
        if (string.IsNullOrWhiteSpace(id)
            || !manager.GetAllInstanceIdsAndNames().Any(instance => instance.Id == id)) return null;
        manager.EnsureInstanceLoaded(id);
        return manager.GetViewModel(id);
    }

    private async Task<int?> PrepareProfileAsync(TimerProperties timer)
    {
        var vm = GetProfileOwner(timer);
        if (vm == null || !string.Equals(vm.SelectedDesktopProfile, timer.SourceProfile, StringComparison.OrdinalIgnoreCase))
            return null;
        var revision = timer.Revision;
        if (string.IsNullOrWhiteSpace(timer.TargetProfile)
            || string.Equals(vm.SelectedDesktopProfile, timer.TargetProfile, StringComparison.OrdinalIgnoreCase))
            return vm.DesktopProfileRevision;

        MaaProcessor.BeginHandoff();
        try
        {
            if (!await StopForProfileTimerAsync(vm.Processor, timer.ForceStart)) return null;
            if (!IsCurrent(timer, revision) || !string.Equals(vm.SelectedDesktopProfile, timer.SourceProfile, StringComparison.OrdinalIgnoreCase))
                return null;
            return await DesktopProfiles.TrySwitchAsync(vm, timer.TargetProfile) ? vm.DesktopProfileRevision : null;
        }
        catch (Exception ex)
        {
            LoggerHelper.Error("定时配置预切换失败", ex);
            return null;
        }
        finally { MaaProcessor.EndHandoff(); }
    }

    private async Task ExecuteProfileRuleAsync(TimerProperties timer, DateTime scheduledTime)
    {
        var vm = GetProfileOwner(timer);
        if (vm == null)
        {
            LoggerHelper.Warning($"定时规则的实例不存在，未运行：{timer.TimerName}");
            return;
        }
        var revision = timer.Revision;
        if (timer.TimerAction == TimerActionType.StopTask)
        {
            if (string.Equals(vm.SelectedDesktopProfile, timer.SourceProfile, StringComparison.OrdinalIgnoreCase))
                ExecuteAction(timer, vm);
            return;
        }

        MaaProcessor.BeginHandoff();
        try
        {
            var prepared = timer.PreparingFor == scheduledTime && timer.PreparationRevision == revision && timer.Preparation != null
                ? await timer.Preparation : null;
            if (!IsCurrent(timer, revision)) return;
            prepared ??= await PrepareProfileAsync(timer);
            if (prepared == null || prepared != vm.DesktopProfileRevision || !IsCurrent(timer, revision)) return;

            if (!await StopForProfileTimerAsync(vm.Processor, timer.ForceStart)) return;
            if (IsCurrent(timer, revision) && prepared == vm.DesktopProfileRevision && !vm.Processor.IsClosed)
                vm.StartTask();
        }
        finally { MaaProcessor.EndHandoff(); }
    }

    internal void RestoreFromBackup(string instanceId, string source, JObject? legacy, JArray? rules)
    {
        if (legacy == null && rules == null) return;

        // An overwrite import replaces this instance's old rules only; it never borrows another owner.
        var settings = new JObject();
        var next = 0;
        foreach (var timer in Timers.Where(timer => timer.TimerConfig != instanceId))
            foreach (var (key, value) in timer.GetSettingValues(next++))
                settings[key] = value;
        if (legacy != null)
            DesktopConfigMigration.AppendLegacyTimers(settings, instanceId, source, legacy, ref next);

        foreach (var rule in rules?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
        {
            var prefix = $"Timer.Timer{++next}";
            foreach (var suffix in TimerProperties.BackupSuffixes)
                if (DesktopConfigMigration.Value(rule, "timer" + suffix) is { } value)
                    settings[prefix + suffix] = value;
            settings[prefix + ".Config"] = instanceId;
        }
        settings["Timer.Count"] = next.ToString();
        var oldKeys = Enumerable.Range(1, Timers.Count).SelectMany(i =>
            TimerProperties.BackupSuffixes.Select(suffix => $"Timer.Timer{i}{suffix}"));
        if (!GlobalConfiguration.TrySetTimerValues(settings.Properties().Select(property =>
                KeyValuePair.Create(property.Name, (string)property.Value!)), oldKeys))
            throw new IOException("未能保存备份中的定时规则");

        foreach (var timer in Timers) timer.Unsubscribe();
        Timers.Clear();
        for (var i = 0; i < next; i++) Timers.Add(new TimerProperties(i, this));
        RefreshInstanceList();
        PlatformTimerScheduler.RequestReschedule();
    }

    /// <summary>
    /// 实例条目，用于 UI ComboBox 绑定
    /// </summary>
    public partial class InstanceEntry : ObservableObject
    {
        public string InstanceId { get; }

        [ObservableProperty] private string _name;

        public InstanceEntry(string instanceId, string name)
        {
            InstanceId = instanceId;
            _name = name;
        }
    }

    public partial class TimerProperties : ViewModelBase
    {
        private readonly TimerModel _parent;
        public ObservableCollection<InstanceEntry> InstanceList => _parent.InstanceList;

        public TimerProperties(int timeId, TimerModel parent, bool isNew = false, string? owner = null,
            string? source = null)
        {
            TimerId = timeId;
            _parent = parent;

            if (isNew)
            {
                _time = TimeSpan.FromHours((timeId * 3) % 24);
                _timerConfig = owner;
                _sourceProfile = source ?? "";
                _targetProfile = "";
                _forceStart = source != null && parent.ForceScheduledStart;
                _scheduleConfig = new TimerScheduleConfig(string.Empty);
            }
            else
            {
                _isOn = GlobalConfiguration.GetTimer(timeId, bool.FalseString) == bool.TrueString;
                var timeStr = GlobalConfiguration.GetTimerTime(timeId, $"{(timeId * 3) % 24}:0");
                _time = TimeSpan.TryParse(timeStr, out var parsed) ? parsed : TimeSpan.Zero;
                _timerConfig = GlobalConfiguration.GetTimerConfig(timeId, string.Empty);
                _sourceProfile = GlobalConfiguration.GetValue(Key(".SourceProfile"));
                _targetProfile = GlobalConfiguration.GetValue(Key(".TargetProfile"));
                _forceStart = GlobalConfiguration.GetValue(Key(".ForceStart")) == bool.TrueString;
                var actionStr = GlobalConfiguration.GetTimerAction(timeId, "0");
                _timerAction = int.TryParse(actionStr, out var actionVal) ? (TimerActionType)actionVal : TimerActionType.StartTask;
                _stopConnectedProcess = GlobalConfiguration.GetTimerStopConnectedProcess(timeId, bool.FalseString) == bool.TrueString;
                _stopMFA = GlobalConfiguration.GetTimerStopMFA(timeId, bool.FalseString) == bool.TrueString;
                _scheduleConfig = new TimerScheduleConfig(GlobalConfiguration.GetTimerSchedule(timeId, string.Empty));
            }

            TimerName = $"{LangKeys.Timer.ToLocalization()} {TimerId + 1}";
            LanguageHelper.LanguageChanged += OnLanguageChanged;
        }

        public int TimerId { get; private set; }

        /// <summary>
        /// 上次触发时间，防止同一分钟内重复执行
        /// </summary>
        public DateTime? LastTriggered { get; set; }

        internal DateTime? PreparingFor { get; set; }
        internal int PreparationRevision { get; set; }
        internal Task<int?>? Preparation { get; set; }
        internal int Revision { get; private set; }

        private string Key(string suffix) => $"Timer.Timer{TimerId + 1}{suffix}";
        internal static readonly string[] BackupSuffixes =
            ["", "Time", ".Config", ".Schedule", ".Action", ".StopConnectedProcess", ".StopMFA", ".SourceProfile", ".TargetProfile", ".ForceStart"];
        internal JObject ToBackup() => new()
        {
            ["timer"] = IsOn.ToString(),
            ["timerTime"] = Time.ToString(@"h\:mm"),
            ["timer.Config"] = TimerConfig ?? "",
            ["timer.Schedule"] = ScheduleConfig.Serialize(),
            ["timer.Action"] = ((int)TimerAction).ToString(),
            ["timer.StopConnectedProcess"] = StopConnectedProcess.ToString(),
            ["timer.StopMFA"] = StopMFA.ToString(),
            ["timer.SourceProfile"] = SourceProfile,
            ["timer.TargetProfile"] = TargetProfile,
            ["timer.ForceStart"] = ForceStart.ToString()
        };

        public record ProfileChoice(string Value, string Label);
        public IReadOnlyList<string> ProfileNames => string.IsNullOrWhiteSpace(TimerConfig) ? []
            : DesktopProfiles.Names(TimerConfig, new InstanceConfiguration(TimerConfig));
        public IReadOnlyList<ProfileChoice> TargetProfiles => ProfileNames.Select(name => new ProfileChoice(name, name))
            .Prepend(new ProfileChoice("", "不切换配置")).ToList();

        public bool IsProfileRule => !string.IsNullOrWhiteSpace(SourceProfile);
        public bool ShowScheduleDetails => IsOn || IsProfileRule;
        internal void RefreshProfileChoices()
        {
            OnPropertyChanged(nameof(ProfileNames));
            OnPropertyChanged(nameof(TargetProfiles));
            OnPropertyChanged(nameof(SourceProfile));
            OnPropertyChanged(nameof(TargetProfile));
        }
        public bool ShowOrdinaryInstanceSelector => !IsProfileRule && _parent.CustomConfig;
        internal void RefreshOrdinaryInstanceSelector() => OnPropertyChanged(nameof(ShowOrdinaryInstanceSelector));
        private string _sourceProfile;
        public string SourceProfile
        {
            get => _sourceProfile;
            set
            {
                if (string.IsNullOrWhiteSpace(value) || _sourceProfile == value) return;
                if (!TrySaveTimerValues(new() { [Key(".SourceProfile")] = value }))
                {
                    OnPropertyChanged(nameof(SourceProfile));
                    return;
                }
                ++Revision;
                SetProperty(ref _sourceProfile, value);
            }
        }

        private string _targetProfile;
        public string TargetProfile
        {
            get => _targetProfile;
            set
            {
                if (value == null || _targetProfile == value) return;
                if (!TrySaveTimerValues(new() { [Key(".TargetProfile")] = value }))
                {
                    OnPropertyChanged(nameof(TargetProfile));
                    return;
                }
                ++Revision;
                SetProperty(ref _targetProfile, value);
            }
        }

        private bool _forceStart;
        public bool ForceStart
        {
            get => _forceStart;
            set
            {
                if (_forceStart == value) return;
                if (!TrySaveTimerValues(new() { [Key(".ForceStart")] = value.ToString() }))
                {
                    OnPropertyChanged(nameof(ForceStart));
                    return;
                }
                ++Revision;
                SetProperty(ref _forceStart, value);
            }
        }

        internal void Unsubscribe() => LanguageHelper.LanguageChanged -= OnLanguageChanged;

        [ObservableProperty] private string _timerName;

        private void OnLanguageChanged(object sender, EventArgs e)
        {
            TimerName = $"{LangKeys.Timer.ToLocalization()} {TimerId + 1}";
        }

        private bool _isOn;
        public bool IsOn
        {
            get => _isOn;
            set
            {
                if (!SetProperty(ref _isOn, value)) return;
                ++Revision;
                OnPropertyChanged(nameof(ShowScheduleDetails));
                GlobalConfiguration.SetTimer(TimerId, value.ToString());
                PlatformTimerScheduler.RequestReschedule();
            }
        }

        private TimeSpan _time;
        public TimeSpan Time
        {
            get => _time;
            set
            {
                if (!SetProperty(ref _time, value)) return;
                ++Revision;
                GlobalConfiguration.SetTimerTime(TimerId, value.ToString(@"h\:mm"));
                PlatformTimerScheduler.RequestReschedule();
            }
        }

        /// <summary>
        /// 存储的是实例ID（原来存配置名，现在存多开实例ID）
        /// </summary>
        private string? _timerConfig;
        public string? TimerConfig
        {
            get => _timerConfig;
            set
            {
                if (IsProfileRule)
                {
                    if (string.IsNullOrWhiteSpace(value) || value == _timerConfig) return;
                    var source = DesktopProfiles.Current(new InstanceConfiguration(value));
                    if (!TrySaveTimerValues(new()
                    {
                        [Key(".Config")] = value,
                        [Key(".SourceProfile")] = source,
                        [Key(".TargetProfile")] = ""
                    }))
                    {
                        OnPropertyChanged(nameof(TimerConfig));
                        return;
                    }

                    _timerConfig = value;
                    _sourceProfile = source;
                    _targetProfile = "";
                    ++Revision;
                    OnPropertyChanged(nameof(TimerConfig));
                    RefreshProfileChoices();
                }
                else if (SetProperty(ref _timerConfig, value ?? string.Empty))
                {
                    ++Revision;
                    GlobalConfiguration.SetTimerConfig(TimerId, _timerConfig);
                }
            }
        }

        private TimerScheduleConfig _scheduleConfig;
        public TimerScheduleConfig ScheduleConfig
        {
            get => _scheduleConfig;
            set
            {
                SetNewProperty(ref _scheduleConfig, value);
                ++Revision;
                GlobalConfiguration.SetTimerSchedule(TimerId, _scheduleConfig?.Serialize() ?? string.Empty);
                OnPropertyChanged(nameof(ScheduleDisplayText));
                PlatformTimerScheduler.RequestReschedule();
            }
        }

        private TimerActionType _timerAction;
        public TimerActionType TimerAction
        {
            get => _timerAction;
            set
            {
                if (!SetProperty(ref _timerAction, value)) return;
                ++Revision;
                GlobalConfiguration.SetTimerAction(TimerId, ((int)value).ToString());
            }
        }

        public int TimerActionIndex
        {
            get => (int)_timerAction;
            set => TimerAction = (TimerActionType)value;
        }

        private bool _stopConnectedProcess;
        public bool StopConnectedProcess
        {
            get => _stopConnectedProcess;
            set
            {
                SetProperty(ref _stopConnectedProcess, value);
                GlobalConfiguration.SetTimerStopConnectedProcess(TimerId, value.ToString());
            }
        }

        private bool _stopMFA;
        public bool StopMFA
        {
            get => _stopMFA;
            set
            {
                SetProperty(ref _stopMFA, value);
                GlobalConfiguration.SetTimerStopMFA(TimerId, value.ToString());
            }
        }

        [RelayCommand]
        private void Remove() => _parent.RemoveTimer(this);

        public string ScheduleDisplayText => _scheduleConfig.GetDisplayText();

        public void UpdateScheduleConfig()
        {
            ++Revision;
            GlobalConfiguration.SetTimerSchedule(TimerId, _scheduleConfig.Serialize());
            OnPropertyChanged(nameof(ScheduleDisplayText));
            PlatformTimerScheduler.RequestReschedule();
        }

        internal Dictionary<string, string> GetSettingValues(int timerId) =>
            ToBackup().Properties().ToDictionary(
                property => $"Timer.Timer{timerId + 1}{property.Name["timer".Length..]}",
                property => (string)property.Value);

        internal void Renumber(int timerId)
        {
            TimerId = timerId;
            OnLanguageChanged(this, EventArgs.Empty);
        }
    }
}
