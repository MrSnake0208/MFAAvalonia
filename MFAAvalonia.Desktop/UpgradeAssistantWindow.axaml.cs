using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace MFAAvalonia.Desktop;

public partial class UpgradeAssistantWindow : Window
{
    private string? _target;
    private string? _record;
    private bool _succeeded;
    internal bool IsUpgrading { get; private set; }

    public UpgradeAssistantWindow()
    {
        InitializeComponent();
        Opened += (_, _) => ChooseFolder.Focus();
        Closing += (_, args) => args.Cancel = IsUpgrading;
    }

    private async void ChooseFolder_Click(object? sender, RoutedEventArgs args)
    {
        ChooseFolder.IsEnabled = StartUpgrade.IsEnabled = false;
        var selected = false;
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择旧版 MaaYuan 所在的文件夹",
                AllowMultiple = false
            });
            if (folders.Count == 0) return;

            using var folder = folders[0];
            var path = folder.TryGetLocalPath();
            if (string.IsNullOrEmpty(path))
            {
                Status.Text = "请选择本机上的旧安装文件夹。";
                return;
            }

            SetTarget(path);
            selected = true;
        }
        catch (Exception)
        {
            Status.Text = "未能打开文件夹选择器，请重试。";
        }
        finally
        {
            ChooseFolder.IsEnabled = true;
            StartUpgrade.IsEnabled = _target is not null;
            if (selected) StartUpgrade.Focus();
        }
    }

    private void SetTarget(string path)
    {
        _target = path;
        SelectedPath.Text = path;
        _succeeded = false;
        _record = null;
        OpenRecord.IsVisible = false;
        Status.Text = null;
        StartUpgrade.Content = "开始升级";
        StartUpgrade.IsEnabled = true;
    }

    private async void StartUpgrade_Click(object? sender, RoutedEventArgs args)
    {
        if (IsUpgrading || _target is not { } target) return;
        if (_succeeded)
        {
            OpenInstalled(target);
            return;
        }

        IsUpgrading = true;
        StartUpgrade.IsEnabled = ChooseFolder.IsEnabled = OpenRecord.IsEnabled = false;
        OpenRecord.IsVisible = false;
        Progress.IsVisible = true;
        Status.Text = "正在检查旧安装。请保持此窗口开启。";
        try
        {
            var result = await RunUpgradeAsync(target);
            _succeeded = result.State == "success";
            _record = result.Path;
            Status.Text = string.IsNullOrEmpty(_record) ? result.Message : $"{result.Message}\n{_record}";
        }
        catch (Win32Exception)
        {
            Status.Text = "无法启动整包内的升级程序。请重新解压完整包，然后重试。";
        }
        catch (Exception)
        {
            Status.Text = "升级未能报告结果。请保留两个目录，退出旧版 MaaYuan 后点「重试升级」检查恢复状态。";
        }
        finally
        {
            IsUpgrading = false;
            Progress.IsVisible = false;
            StartUpgrade.Content = _succeeded ? "打开 MaaYuan" : "重试升级";
            StartUpgrade.IsEnabled = ChooseFolder.IsEnabled = OpenRecord.IsEnabled = true;
            OpenRecord.Content = _succeeded ? "打开旧版备份" : "打开记录位置";
            OpenRecord.IsVisible = _record is not null && Directory.Exists(_record);
            StartUpgrade.Focus();
        }
    }

    private static string InstalledExecutable => OperatingSystem.IsWindows() ? "MaaYuan.exe" : "MaaYuan";

    private void OpenInstalled(string target)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(target, InstalledExecutable))
            {
                WorkingDirectory = target,
                UseShellExecute = false
            });
        }
        catch (Exception)
        {
            Status.Text = $"升级已完成，但未能打开 MaaYuan。请从此目录启动：\n{target}";
        }
    }

    private async void OpenRecord_Click(object? sender, RoutedEventArgs args)
    {
        if (_record is not { } path) return;
        try
        {
            if (!await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path)))
                Status.Text = $"请在文件管理器中打开：\n{path}";
        }
        catch (Exception)
        {
            Status.Text = $"请在文件管理器中打开：\n{path}";
        }
    }

    private async Task<UpgradeStatus> RunUpgradeAsync(string target)
    {
        var root = AppContext.BaseDirectory;
        var windows = OperatingSystem.IsWindows();
        var start = new ProcessStartInfo(Path.Combine(root, windows ? "python-runtime/python.exe" : "python-runtime/bin/python3"))
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var argument in new[] { "-I", "-B", "-Xutf8", Path.Combine(root, "upgrade_desktop.py"), "--gui", target })
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("升级程序未启动");
        // Drain stderr without presenting raw process output as a user-visible diagnostic.
        var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        UpgradeStatus? result = null;
        while (await process.StandardOutput.ReadLineAsync() is { } line)
        {
            var status = JsonSerializer.Deserialize<UpgradeStatus>(line);
            if (status?.State == "progress")
                Status.Text = $"{status.Message}\n请保持此窗口开启。";
            else if (status is not null)
                result = status;
        }
        await process.WaitForExitAsync();
        await drain;
        if (result is null || (process.ExitCode == 0) != (result.State == "success"))
            throw new InvalidOperationException("升级程序未返回完整结果");
        return result;
    }

    private sealed record UpgradeStatus(
        [property: JsonPropertyName("state")] string State,
        [property: JsonPropertyName("message")] string Message,
        [property: JsonPropertyName("path")] string? Path);
}
