using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using MFAAvalonia.Helper;
using MFAAvalonia.YuanHub;
using System;

namespace MFAAvalonia.Views.Pages;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        DataContext = Instances.SettingsViewModel;
        InitializeComponent();
        if (OperatingSystem.IsAndroid()) SettingsLayout.Items.Remove(DesktopProfileSettings);
        if (!YuanHubAccounts.Enabled) SettingsLayout.Items.Remove(YuanHubSettings);
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(ForceRelayout);
    }

    private void ForceRelayout()
    {
        SettingsLayout?.InvalidateMeasure();
        SettingsLayout?.InvalidateArrange();
        Settings?.InvalidateMeasure();
        Settings?.InvalidateArrange();
        InvalidateMeasure();
        InvalidateArrange();
    }
}

