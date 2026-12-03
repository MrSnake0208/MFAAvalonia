using Avalonia.Controls;
using MFAAvalonia.Configuration;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.Helper.ValueType;
using MFAAvalonia.ViewModels.Other;
using MFAAvalonia.ViewModels.Pages;
using MFAAvalonia.ViewModels.UsersControls.Settings;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Xunit;

namespace MFAAvalonia.OptionDefaults.Tests;

public partial class OptionControlsTests
{
    [Fact]
    public Task DesktopPythonDeltaPreservesUnchangedFilesAndFullPruningCanRollback() => Run(() =>
    {
        var installed = Path.Combine(AppPaths.InstallRoot, "python-runtime");
        Assert.False(Directory.Exists(installed), "This test requires a separate test output directory.");
        var temporary = Directory.CreateTempSubdirectory("mfa-runtime-update-");
        try
        {
            var source = Path.Combine(temporary.FullName, "source");
            var executable = Path.Combine(source, "python-runtime", OperatingSystem.IsWindows() ? "python.exe" : "bin/python3");
            Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
            File.WriteAllText(executable, "updated interpreter");
            Directory.CreateDirectory(installed);
            var unchanged = Path.Combine(installed, "unchanged-dependency.py");
            File.WriteAllText(unchanged, "installed dependency");
            var transactionType = typeof(VersionChecker).GetNestedType("UpdateFileTransaction", BindingFlags.NonPublic)!;
            var prune = typeof(VersionChecker).GetMethod("RemoveObsoleteBundledPythonFiles", BindingFlags.NonPublic | BindingFlags.Static)!;
            using (var transaction = (IDisposable)Activator.CreateInstance(transactionType, [temporary.FullName])!)
            {
                prune.Invoke(null, [source, transaction, false]);
                Assert.Equal("installed dependency", File.ReadAllText(unchanged));
                prune.Invoke(null, [source, transaction, true]);
                Assert.False(File.Exists(unchanged));
            }
            Assert.Equal("installed dependency", File.ReadAllText(unchanged));
        }
        finally
        {
            if (Directory.Exists(installed)) Directory.Delete(installed, true);
            temporary.Delete(true);
        }
    });

    [Theory]
    [InlineData("syoius", "MaaYuan", "desktop-v2.4.0-beta.2", true, "v2.4.0-beta.2")]
    [InlineData("syoius", "MaaYuan", "desktop-", true, null)]
    [InlineData("syoius", "MaaYuan", "desktop-v2.4", true, null)]
    [InlineData("syoius", "MaaYuan", "v2.5.0", true, null)]
    [InlineData("syoius", "MaaYuan", "desktop-v2.4.0-beta.2", false, null)]
    [InlineData("syoius", "MaaYuan", "v2.5.0", false, "v2.5.0")]
    [InlineData("MaaXYZ", "MFAAvalonia", "v2.16.6", true, "v2.16.6")]
    public void GitHubDesktopUpdatesUseOnlyTheDedicatedFeed(string owner, string repo, string tag, bool desktop,
        string? version) => Assert.Equal(version, VersionChecker.GetGitHubReleaseVersion(owner, repo, tag, desktop));

    [Theory]
    [InlineData("copilot_restart_report.txt", true)]
    [InlineData("AgentNameOcrComparison-fixture/report.json", true)]
    [InlineData("AgentDiscOcrComparison-fixture/images/frame.png", true)]
    [InlineData("resource/data/monopoly_base.json", true)]
    [InlineData("resource\\data\\monopoly_zh_tw.json", true)]
    [InlineData("resource/data/catalogue.json", false)]
    [InlineData("agent/main.py", false)]
    public void DesktopUpdateKeepsRuntimeReportsAndMonopolyState(string path, bool preserved)
    {
        var predicate = typeof(VersionChecker).GetMethod("IsMaaYuanUserData", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Equal(preserved, (bool)predicate.Invoke(null, [path])!);
    }

    [Fact]
    public Task DesktopMigrationPreservesCatalogueOnlyLegacyQueuesAndExplicitEmptyQueuesOnReopen() => Run(() =>
    {
        using var data = new DesktopTestData();
        File.WriteAllText(AppPaths.GlobalConfigPath, """
            {"Instances.List":"default,qa-named,qa-empty","Instances.LastActive":"qa-named",
             "Instance.qa-named.Config":"Farm"}
            """);
        var oldDefault = Path.Combine(AppPaths.ConfigDirectory, "config.json");
        var oldFarm = Path.Combine(AppPaths.ConfigDirectory, "mfa_Farm.json");
        const string defaultJson = """
            {"CurrentTasks":["Home<|||>Home"],"Instance.qa-empty.TaskItems":[],
             "Instance.qa-empty.CurrentTasks":["Home<|||>Home"]}
            """;
        const string farmJson = """
            {"instance.qa-named.currenttasks":["Home<|||>Home"]}
            """;
        File.WriteAllText(oldDefault, defaultJson);
        File.WriteAllText(oldFarm, farmJson);

        DesktopConfigMigration.Run();

        Assert.True(DesktopConfigMigration.IsComplete);
        Assert.Equal("qa-named", (string?)DesktopConfigMigration.Read(AppPaths.GlobalConfigPath)[ConfigurationKeys.LastActiveInstance]);
        var catalogue = new MaaInterface
        {
            Task = [new() { Name = "Home", Entry = "Home" }, new() { Name = "New", Entry = "New" }]
        };
        foreach (var id in new[] { "default", "qa-named", "qa-empty" })
        {
            var config = new InstanceConfiguration(id);
            Assert.True(config.TryReadTaskState(out var state, out var error), error);
            Assert.Equal("Home<|||>Home", Assert.Single(state.CurrentTasks));
            Assert.Empty(state.Tasks);
            var reconciled = TaskQueueReconciler.Reconcile(state, catalogue, "launch", true, new HashSet<string>()).State;
            if (id == "qa-empty")
            {
                Assert.True(state.KeepEmpty);
                Assert.Empty(reconciled.Tasks);
            }
            else
            {
                Assert.False(state.KeepEmpty);
                Assert.Equal("New", Assert.Single(reconciled.Tasks).Name);
            }
        }

        var named = new InstanceConfiguration("qa-named");
        Assert.Equal("Farm", DesktopProfiles.Current(named));
        Assert.Contains("Farm", DesktopProfiles.Names("qa-named", named));
        named.SetValue(ConfigurationKeys.InstanceName, "retained after restart");
        var savedAfterMigration = File.ReadAllText(named.GetConfigFilePath());
        DesktopConfigMigration.Run();
        Assert.Equal(savedAfterMigration, File.ReadAllText(named.GetConfigFilePath()));
        Assert.False(File.Exists(oldFarm));
        var original = Path.Combine(AppPaths.ConfigDirectory, ".maayuan-desktop-upgrade", "original");
        Assert.Equal(defaultJson, File.ReadAllText(Path.Combine(original, "config.json")));
        Assert.Equal(farmJson, File.ReadAllText(Path.Combine(original, "mfa_Farm.json")));
    });

    [Theory]
    [InlineData(false, "\"TaskItems\":{\"value\":\"do-not-log\"}", "TaskItems")]
    [InlineData(false, "\"TaskItems\":[{\"name\":\"\",\"option\":\"do-not-log\"}]", "TaskItems")]
    [InlineData(false, "\"CurrentTasks\":[0,\"do-not-log\"]", "CurrentTasks")]
    [InlineData(true, "\"CurrentTasks\":[\"do-not-log\"]", "TaskItems")]
    public Task DesktopMigrationRejectsCorruptionAndPointsToTheExistingBackup(bool current, string field, string expectedField) => Run(() =>
    {
        using var data = new DesktopTestData();
        File.WriteAllText(AppPaths.GlobalConfigPath, """
            {"Instances.List":"qa-bad","Instance.qa-bad.Config":"Farm"}
            """);
        var oldProfile = Path.Combine(AppPaths.ConfigDirectory, "mfa_Farm.json");
        var legacy = current ? """{"CurrentTasks":["Home<|||>Home"]}""" : "{" + field + "}";
        File.WriteAllText(oldProfile, legacy);
        var existing = Path.Combine(AppPaths.InstancesDirectory, "qa-bad.json");
        if (current) File.WriteAllText(existing, "{" + field + "}");

        var error = Assert.Throws<IOException>(DesktopConfigMigration.Run);

        var preparing = Path.Combine(AppPaths.ConfigDirectory, ".maayuan-desktop-upgrade.preparing");
        var backup = Path.Combine(preparing, "original");
        Assert.Contains(expectedField + " (JsonSerializationException)", error.Message);
        Assert.Contains(Path.Combine(preparing, "new", "instances", "qa-bad.json"), error.Message);
        Assert.Contains(backup, error.Message);
        Assert.DoesNotContain("do-not-log", error.ToString());
        Assert.DoesNotContain("磁盘空间", error.Message);
        Assert.False(DesktopConfigMigration.IsComplete);
        Assert.Equal(legacy, File.ReadAllText(oldProfile));
        Assert.Equal(legacy, File.ReadAllText(Path.Combine(backup, "mfa_Farm.json")));
        if (current) Assert.Equal("{" + field + "}", File.ReadAllText(existing));
        else Assert.False(File.Exists(existing));
    });

    [Fact]
    public Task ExternalUpgradeRejectsCorruptInactiveSnapshotAfterMigrationIsComplete() => Run(() =>
    {
        using var data = new DesktopTestData();
        File.WriteAllText(Path.Combine(AppPaths.ConfigDirectory, "mfa_Farm.json"), """{"TaskItems":[]}""");
        Assert.Null(DesktopConfigMigration.ApplyFromExternalUpdater());
        Assert.True(DesktopConfigMigration.IsComplete);

        var path = Path.Combine(AppPaths.ConfigDirectory, "profiles", "default.json");
        const string damaged = """{"Farm":{"TaskItems":[{"name":"","option":"do-not-log"}]}}""";
        File.WriteAllText(path, damaged);
        var diagnostic = Assert.IsType<string>(DesktopConfigMigration.ApplyFromExternalUpdater());
        Assert.Contains("TaskItems (JsonSerializationException)", diagnostic);
        Assert.Contains(path, diagnostic);
        Assert.DoesNotContain("do-not-log", diagnostic);
        Assert.Equal(damaged, File.ReadAllText(path));
    });

    [Fact]
    public Task DesktopMigrationKeepsMixedInstanceIdsAndNamedProfilesAndTimersRoundTrip() => Run(async () =>
    {
        using var context = new OptionControlsTestContext();
        using var data = new DesktopTestData(("Home", "Home"), ("Farm", "Farm"));
        File.WriteAllText(AppPaths.GlobalConfigPath, """
            {"Instances.List":"qa-a,qa-b","Instances.Order":"qa-a,qa-b","Instances.LastActive":"qa-a",
             "Instance.qa-a.Config":"Default","Instance.qa-b.Config":"Farm","Timer.Count":"0"}
            """);
        var legacyPath = Path.Combine(AppPaths.ConfigDirectory, "mfa_Farm.json");
        File.WriteAllText(Path.Combine(AppPaths.ConfigDirectory, "config.json"), """
            {"CurrentLanguage":"zh-CN","Instance.qa-a.Timer.Timer1":"True","Instance.qa-a.Timer.Timer1Time":"13:27",
             "Instance.qa-a.Timer.Timer1.Config":"Farm","Instance.qa-a.Timer.Timer1.Schedule":"1|1,3|",
             "Instance.qa-a.CustomConfig":"True","Instance.qa-a.ForceScheduledStart":"True"}
            """);
        File.WriteAllText(legacyPath, """
            {"instance.qa-a.TaskItems":[{"name":"Farm","entry":"Farm","default_check":true}],
             "instance.qa-b.TaskItems":[{"name":"Home","entry":"Home","default_check":false}],
             "instance.qa-a.CurrentTasks":["Home<|||>Home","Farm<|||>Farm"],
             "instance.qa-b.CurrentTasks":["Home<|||>Home","Farm<|||>Farm"],
             "CurrentLanguage":"en-US","ExternalNotificationCustomSuccessText":"farm only"}
            """);
        data.WriteInstance("QA-A", new JObject
        {
            [ConfigurationKeys.TaskItems] = new JArray(new JObject
            {
                ["name"] = "Home", ["entry"] = "Home", ["default_check"] = true
            }),
            [ConfigurationKeys.CurrentTasks] = new JArray("Home<|||>Home", "Farm<|||>Farm"),
            ["keep_existing"] = "user-owned"
        });

        DesktopConfigMigration.Run();

        var settings = DesktopConfigMigration.Read(AppPaths.GlobalConfigPath);
        Assert.Equal("QA-A,qa-b", (string?)settings[ConfigurationKeys.InstanceOrder]);
        Assert.Equal("QA-A", (string?)settings[ConfigurationKeys.LastActiveInstance]);
        Assert.True(DesktopConfigMigration.IsComplete);
        Assert.False(File.Exists(legacyPath));
        Assert.True(File.Exists(Path.Combine(AppPaths.ConfigDirectory, ".maayuan-desktop-upgrade", "original", "mfa_Farm.json")));
        Assert.Equal("user-owned", new InstanceConfiguration("QA-A").GetValue("keep_existing", ""));
        Assert.Equal("zh-CN", new InstanceConfiguration("QA-A").GetValue(ConfigurationKeys.CurrentLanguage, ""));
        Assert.Equal("en-US", new InstanceConfiguration("qa-b").GetValue(ConfigurationKeys.CurrentLanguage, ""));

        var a = data.OpenInstance("QA-A");
        var b = data.OpenInstance("qa-b");
        Assert.Equal("Home", Assert.Single(a.TaskItemViewModels).InterfaceItem!.Name);
        Assert.Equal("Home", Assert.Single(b.TaskItemViewModels).InterfaceItem!.Name);
        Assert.False(b.TaskItemViewModels[0].IsChecked);

        Assert.True(DesktopProfiles.SaveAs(a, "Copy"));
        var profileNames = a.DesktopProfileNames.ToArray();
        var refreshedProfileNames = false;
        a.PropertyChanged += (_, args) => refreshedProfileNames |= args.PropertyName == nameof(a.DesktopProfileNames);
        a.TaskItemViewModels[0].IsChecked = false;
        Assert.True(await DesktopProfiles.TrySwitchAsync(a, "Farm"));
        Assert.Equal("Farm", Assert.Single(a.TaskItemViewModels).InterfaceItem!.Name);
        Assert.Equal("farm only", ConfigurationManager.ReadProfilePreferences(a.Processor.InstanceConfiguration)
            .GetValue(ConfigurationKeys.ExternalNotificationCustomSuccessText, ""));
        Assert.True(await DesktopProfiles.TrySwitchAsync(a, "Default"));
        Assert.False(Assert.Single(a.TaskItemViewModels).IsChecked);
        Assert.True(await DesktopProfiles.TrySwitchAsync(a, "Copy"));
        Assert.True(Assert.Single(a.TaskItemViewModels).IsChecked);
        Assert.Equal("Copy", DesktopProfiles.Current(new InstanceConfiguration("QA-A")));
        Assert.Equal(profileNames, a.DesktopProfileNames.ToArray());
        Assert.False(refreshedProfileNames);

        var timers = TimerModel.Instance;
        var migrated = Assert.Single(timers.Timers);
        Assert.Equal("QA-A", migrated.TimerConfig);
        Assert.Equal("Default", migrated.SourceProfile);
        Assert.Equal("Farm", migrated.TargetProfile);
        Assert.Equal(new TimeSpan(13, 27, 0), migrated.Time);
        Assert.Equal("1|1,3|", migrated.ScheduleConfig.Serialize());
        Assert.True(migrated.IsOn);
        Assert.True(migrated.ForceStart);

        try
        {
            Assert.True(data.Manager.SwitchCurrent(a.Processor.InstanceId));
            timers.RefreshInstanceList();
            timers.AddProfileTimerCommand.Execute(null);
            var added = timers.Timers.Last();
            added.SourceProfile = "Default";
            added.TargetProfile = "Farm";
            added.ForceStart = true;
            added.Time = new TimeSpan(4, 15, 0);
            added.ScheduleConfig = new TimerScheduleConfig("2||9,20");

            var reopened = new TimerModel.TimerProperties(added.TimerId, timers);
            try
            {
                Assert.Equal("QA-A", reopened.TimerConfig);
                Assert.Equal("Default", reopened.SourceProfile);
                Assert.Equal("Farm", reopened.TargetProfile);
                Assert.Equal("2||9,20", reopened.ScheduleConfig.Serialize());
                Assert.Equal(new TimeSpan(4, 15, 0), reopened.Time);
                Assert.True(reopened.ForceStart);
                Assert.False(reopened.IsOn);
            }
            finally { reopened.Unsubscribe(); }

            DesktopProfiles.Delete(a, "Farm");
            Assert.Contains("Farm", a.DesktopProfileNames);
            migrated.TargetProfile = string.Empty;
            DesktopProfiles.Delete(a, "Farm");
            Assert.Contains("Farm", a.DesktopProfileNames); // Disabled rules also protect a profile.
            added.TimerConfig = b.Processor.InstanceId;
            Assert.Equal("Farm", added.SourceProfile);
            Assert.Empty(added.TargetProfile);
            DesktopProfiles.Delete(a, "Farm");
            Assert.DoesNotContain("Farm", a.DesktopProfileNames);
            Assert.Contains("Farm", b.DesktopProfileNames);

            timers.AddTimer();
            Assert.False(timers.Timers.Last().IsProfileRule);

            var otherRules = new JArray(timers.Timers.Where(rule => rule.TimerConfig != b.Processor.InstanceId)
                .Select(rule => rule.ToBackup()));
            var backup = DesktopProfiles.Export(b);
            added.ForceStart = false;
            GlobalConfiguration.SetValue("KeepOnTimerRestore", "retained");
            await DesktopProfiles.ImportAsync(b, backup);
            var restored = Assert.Single(timers.Timers, rule => rule.TimerConfig == b.Processor.InstanceId);
            Assert.True(JToken.DeepEquals(Assert.Single((JArray)backup["timers"]!), restored.ToBackup()));
            Assert.True(JToken.DeepEquals(otherRules, new JArray(timers.Timers.Where(rule => rule.TimerConfig != b.Processor.InstanceId)
                .Select(rule => rule.ToBackup()))));
            Assert.Equal("retained", GlobalConfiguration.GetValue("KeepOnTimerRestore"));
        }
        finally
        {
            foreach (var timer in timers.Timers.ToList()) timers.RemoveTimer(timer);
        }
    });

    [Fact]
    public Task InlineResourceOptionsAreDetachedAndLinkOnlyTheirOwnInstance() => Run(() =>
    {
        using var context = new OptionControlsTestContext();
        using var data = new DesktopTestData(("Home", "Home"));
        var simplified = data.Catalogue.Resources["TestResource"];
        var traditional = new MaaInterface.MaaInterfaceResource { Name = "Traditional", Option = ["Login"], Path = simplified.Path };
        simplified.Option = ["Login"];
        data.Catalogue.Resources.Add("Traditional", traditional);
        data.Catalogue.Option = new()
        {
            ["Login"] = new() { Type = "input", Inputs = [new() { Name = "token", Password = true }] }
        };
        foreach (var (id, code) in new[] { ("qa-a", "a-original"), ("qa-b", "b-original") })
            data.WriteInstance(id, new JObject
            {
                [ConfigurationKeys.ResourceOptionItems] = new JObject
                {
                    ["TestResource"] = new JArray(new JObject { ["name"] = "Login", ["data"] = new JObject { ["token"] = code } })
                }
            });

        var a = data.OpenInstance("qa-a");
        var b = data.OpenInstance("qa-b");
        var row = a.CurrentResourceOptionRow!;
        var selection = Assert.Single(row.ResourceItem!.SelectOptions!);
        Assert.Equal("a-original", selection.Data!["token"]);
        Assert.Null(simplified.SelectOptions);
        selection.Data["token"] = "a-edited";
        Assert.True(a.Processor.InstanceConfiguration.TryReadTaskState(out var original, out var error), error);
        var stored = Assert.IsType<Dictionary<string, List<MaaInterface.MaaInterfaceSelectOption>>>(
            original.ExtraValues[ConfigurationKeys.ResourceOptionItems]);
        Assert.Equal("a-original", Assert.Single(stored["TestResource"]).Data!["token"]);
        a.SaveInlineResourceInput(row, selection);
        a.CurrentResource = "Traditional";
        Assert.Equal("a-edited", Assert.Single(a.CurrentResourceOptionRow!.ResourceItem!.SelectOptions!).Data!["token"]);
        Assert.Equal("b-original", Assert.Single(b.CurrentResourceOptionRow!.ResourceItem!.SelectOptions!).Data!["token"]);
        Assert.DoesNotContain("a-edited", File.ReadAllText(a.Processor.InstanceConfiguration.GetConfigFilePath()));
    });

    [Fact]
    public Task SwitchInstanceTargetSurvivesSavingAndRenamingAndBusyOwnerRejectsHandoff() => Run(() =>
    {
        using var context = new OptionControlsTestContext();
        using var data = new DesktopTestData(("Home", "Home"));
        var a = data.OpenInstance("switch-a");
        var b = data.OpenInstance("switch-b");
        MaaProcessor.Interface!.Resource!.Single().Task = ["Home"];

        a.AddTaskCommand.Execute(null);
        using var add = Assert.IsType<AddTaskDialogViewModel>(context.Dialog?.ViewModel);
        var special = Assert.Single(add.SpecialTasks, item => item.SpecialActionName == "SwitchInstanceAction");
        special.AddCount = 1;
        add.AddCommand.Execute(null);

        ComboBox RenderTarget()
        {
            var row = Assert.Single(a.TaskItemViewModels, item => item.InterfaceItem?.Entry == "SwitchInstanceAction");
            Assert.True(row.IsTaskSupported);
            var panel = new StackPanel();
            new TaskOptionGenerator(a, () => Assert.True(a.TrySaveTaskItems())).GeneratePanelContent(panel, row);
            context.Show(panel);
            return Assert.Single(panel.Children.OfType<Grid>().SelectMany(grid => grid.Children).OfType<ComboBox>());
        }

        var choice = RenderTarget();
        choice.SelectedItem = data.Manager.GetInstanceName(b.Processor.InstanceId);
        var disk = new InstanceConfiguration(a.Processor.InstanceId);
        Assert.True(disk.TryReadTaskState(out var saved, out var error), error);
        var task = Assert.Single(saved.Tasks, row => row.Entry == "SwitchInstanceAction");
        Assert.Equal(b.Processor.InstanceId,
            (string?)task.PipelineOverride!["SwitchInstanceAction"]["custom_action_param"]!["target_instance"]);

        data.Manager.SetInstanceName(b.Processor.InstanceId, "Renamed B");
        Assert.True(a.Processor.InitializeData());
        Assert.Equal("Renamed B", RenderTarget().SelectedItem);

        Assert.True(b.Processor.TryBeginRecording());
        try
        {
            var bConfigPath = b.Processor.InstanceConfiguration.GetConfigFilePath();
            var beforeReselect = File.ReadAllText(bConfigPath);
            b.CurrentResource = string.Empty; // The ComboBox clears its selection while reattaching.
            Assert.Equal("TestResource", b.CurrentResource);
            Assert.Equal(beforeReselect, File.ReadAllText(bConfigPath));
            Assert.False(b.Processor.StartWithReconnect());
            Assert.False(b.Processor.StartQueue());
            Assert.True(b.Processor.IsRecording);
            Assert.False(b.Processor.IsTaskRunActive);
        }
        finally { b.Processor.EndRecording(); }
    });

    [Fact]
    public Task CopilotRunPreparationKeepsTheStandaloneSnapshotSeparateFromTheSameNamedHomeTask() => Run(() =>
    {
        using var context = new OptionControlsTestContext();
        using var data = new DesktopTestData((CopilotTaskFactory.DefaultTaskName, "Copilot"));
        var a = data.OpenInstance("copilot-a");
        var home = Assert.Single(a.TaskItemViewModels);
        home.InterfaceItem!.RepeatCount = 11;
        Assert.True(a.TrySaveTaskItems());
        var config = a.Processor.InstanceConfiguration;
        var savedCopilot = new MaaInterface.MaaInterfaceTask { Name = CopilotTaskFactory.DefaultTaskName, RepeatCount = 3 };
        config.SetValue(ConfigurationKeys.CopilotTask, savedCopilot);
        var before = File.ReadAllText(config.GetConfigFilePath());
        var storedCopilot = config.GetValue<MaaInterface.MaaInterfaceTask?>(ConfigurationKeys.CopilotTask, null);
        var snapshot = new DragItemViewModel(CopilotTaskFactory.Create(MaaProcessor.Interface, storedCopilot)!, observeLanguage: false);
        try
        {
            savedCopilot.RepeatCount = 7;
            var prepared = a.Processor.PrepareRunTasks([snapshot], ignoreCheckedState: false, standalone: true, out _, out _);
            Assert.Same(snapshot, Assert.Single(prepared!));
            Assert.Equal(3, snapshot.InterfaceItem!.RepeatCount);
            Assert.Same(home, Assert.Single(a.TaskItemViewModels));
            Assert.Equal(11, home.InterfaceItem.RepeatCount);
            Assert.Equal(before, File.ReadAllText(config.GetConfigFilePath()));
            Assert.Equal(3, new InstanceConfiguration(a.Processor.InstanceId)
                .GetValue<MaaInterface.MaaInterfaceTask?>(ConfigurationKeys.CopilotTask, null)!.RepeatCount);
        }
        finally { snapshot.DetachLanguage(); }
    });

    private sealed class DesktopTestData : IDisposable
    {
        private static readonly FieldInfo ConfigDirectoryField = typeof(AppPaths)
            .GetField("_configDirectory", BindingFlags.Static | BindingFlags.NonPublic)!;
        private static readonly FieldInfo InterfaceField = typeof(MaaProcessor)
            .GetField("<Interface>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)!;

        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("mfa-desktop-upgrade-");
        private readonly string _previousConfigDirectory;
        private readonly MaaInterface? _previousInterface;
        private readonly List<string> _instanceIds = [];
        private string? _previousInstance;
        private readonly MaaInterface _catalogue;
        public MaaInterface Catalogue => _catalogue;
        public MaaProcessorManager Manager => MaaProcessorManager.Instance;

        public DesktopTestData(params (string Name, string Entry)[] tasks)
        {
            AppPaths.Initialize();
            _previousConfigDirectory = AppPaths.ConfigDirectory;
            _previousInterface = MaaProcessor.Interface;
            ConfigDirectoryField.SetValue(null, Path.Combine(_directory.FullName, "config"));
            Directory.CreateDirectory(AppPaths.InstancesDirectory);

            var resource = new MaaInterface.MaaInterfaceResource
            {
                Name = "TestResource", Path = [Path.Combine(_directory.FullName, "resource")]
            };
            _catalogue = new MaaInterface
            {
                Task = tasks.Select(task => new MaaInterface.MaaInterfaceTask
                {
                    Name = task.Name, Entry = task.Entry, Check = true, Repeatable = true
                }).ToList(),
                Resource = [resource]
            };
            _catalogue.Resources.Add("TestResource", resource);
        }

        public void WriteInstance(string id, JObject values)
        {
            values[ConfigurationKeys.Resource] = "TestResource";
            values[ConfigurationKeys.EnableLiveView] = false;
            values[ConfigurationKeys.AutoConnectAfterRefresh] = false;
            values[ConfigurationKeys.AutoDetectOnConnectionFailed] = false;
            values[ConfigurationKeys.InstanceName] ??= id;
            DesktopConfigMigration.Write(Path.Combine(AppPaths.InstancesDirectory, id + ".json"), values);
        }

        public TaskQueueViewModel OpenInstance(string id)
        {
            // Construct the real manager before supplying a resource, as the app does during bootstrap.
            _previousInstance ??= Manager.Current.InstanceId;
            var path = Path.Combine(AppPaths.InstancesDirectory, id + ".json");
            WriteInstance(id, DesktopConfigMigration.Read(path));
            InterfaceField.SetValue(null, _catalogue);
            var processor = Manager.CreateInstance(id, setCurrent: false);
            _instanceIds.Add(id);
            Assert.True(processor.InitializeData());
            return Manager.GetViewModel(id)!;
        }

        public void Dispose()
        {
            if (_previousInstance != null) Manager.SwitchCurrent(_previousInstance);
            foreach (var id in _instanceIds) Manager.RemoveInstance(id);
            InterfaceField.SetValue(null, _previousInterface);
            ConfigDirectoryField.SetValue(null, _previousConfigDirectory);
            _directory.Delete(recursive: true);
        }
    }
}
