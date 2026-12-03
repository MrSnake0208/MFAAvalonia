using MFAAvalonia.Configuration;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.Helper.Converters;
using MFAAvalonia.ViewModels.Other;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace MFAAvalonia.ViewModels.Pages;

public partial class TaskQueueViewModel
{
    public int DesktopProfileRevision { get; private set; }
    public IReadOnlyList<string> DesktopProfileNames => OperatingSystem.IsAndroid() ? [] :
        DesktopProfiles.Names(Processor.InstanceId, Processor.InstanceConfiguration);

    public IReadOnlyList<string> RemovableDesktopProfiles => DesktopProfileNames
        .Where(name => DesktopProfiles.CanDelete(name, Processor.InstanceConfiguration)).ToList();

    public bool HasRemovableDesktopProfiles => RemovableDesktopProfiles.Count > 0;

    public bool HasDesktopProfiles => DesktopProfileNames.Count > 1;

    public string SelectedDesktopProfile
    {
        get => DesktopProfiles.Current(Processor.InstanceConfiguration);
        set
        {
            if (!string.IsNullOrWhiteSpace(value) && value != SelectedDesktopProfile)
                _ = SelectDesktopProfileAsync(value);
        }
    }

    private async System.Threading.Tasks.Task SelectDesktopProfileAsync(string value)
    {
        if (!await DesktopProfiles.TrySwitchAsync(this, value))
            OnPropertyChanged(nameof(SelectedDesktopProfile));
    }

    internal void NotifyDesktopProfileChanged(bool profileReplaced = false, bool refreshNames = true)
    {
        if (profileReplaced)
        {
            DesktopProfileRevision++;
            OnPropertyChanged(nameof(DesktopProfileRevision));
        }
        // Replacing ComboBox.ItemsSource on selection can write the old item back through the two-way binding.
        if (refreshNames)
        {
            TimerModel.RefreshProfileChoices(Processor.InstanceId);
            OnPropertyChanged(nameof(DesktopProfileNames));
            OnPropertyChanged(nameof(HasDesktopProfiles));
        }
        OnPropertyChanged(nameof(RemovableDesktopProfiles));
        OnPropertyChanged(nameof(HasRemovableDesktopProfiles));
        OnPropertyChanged(nameof(SelectedDesktopProfile));
    }

    internal void PrimeSavedHandoffTarget()
    {
        if (CurrentController == MaaControllerTypes.PlayCover)
            TryReadPlayCoverConfig();
        else if (CurrentController == MaaControllerTypes.Adb && CurrentDevice == null)
            TryReadAdbDeviceFromConfig(inTask: false, allowAutoDetect: false);
    }

    internal void ReloadDesktopProfile()
    {
        var config = Processor.InstanceConfiguration;
        using var publication = SuppressTaskStateSaving();
        _refreshCancellationTokenSource?.Cancel();
        _customAdbTarget = null;
        Interlocked.Increment(ref _manualAdbSelectionVersion);
        Processor.Config.AdbDevice = new();
        Processor.Config.DesktopWindow = new();
        Processor.Config.MacOSWindow = new();
        Processor.Config.PlayCover = new();
        Processor.Config.WlRoots = new();
        Processor.Config.Gamepad = new();
        CurrentResourceOptionRow = null;
        TaskItemViewModels = new();
        _isSyncing = true;
        try
        {
            _savedControllerName = config.GetValue(ConfigurationKeys.CurrentControllerName, string.Empty);
            CurrentController = config.GetValue(ConfigurationKeys.CurrentController, MaaControllerTypes.Adb,
                MaaControllerTypes.None, new UniversalEnumConverter<MaaControllerTypes>());
            _lastAppliedControllerSettingsKey = (CurrentController, NormalizeControllerName(_savedControllerName));
            CurrentDevice = null;
            Devices = [];
            SetConnected(false);
            EnableLiveView = config.GetValue(ConfigurationKeys.EnableLiveView, true);
            LiveViewRefreshRate = config.GetValue(ConfigurationKeys.LiveViewRefreshRate, 30.0);
            InitializeControllerOptions();
            UpdateResourcesForController(config.GetValue(ConfigurationKeys.Resource, string.Empty), controllerChanged: true);
            TryReadPlayCoverConfig();
            // Publish a saved target without selecting a different emulator during the profile switch.
            if (CurrentController == MaaControllerTypes.Adb
                && config.TryGetValue(ConfigurationKeys.AdbDevice, out MaaFramework.Binding.AdbDeviceInfo device,
                    new UniversalEnumConverter<MaaFramework.Binding.AdbInputMethods>(),
                    new UniversalEnumConverter<MaaFramework.Binding.AdbScreencapMethods>()))
            {
                _suppressAutoConnect = true;
                try
                {
                    Devices = [device];
                    CurrentDevice = device;
                }
                finally { _suppressAutoConnect = false; }
            }
        }
        finally
        {
            _isSyncing = false;
        }
        if (!Processor.InitializeData())
            throw new IOException("配置资源或任务未能加载");

        if (ReferenceEquals(MaaProcessorManager.Instance.Current, Processor))
            Instances.ReloadConfigurationForSwitch(false);
    }
}
