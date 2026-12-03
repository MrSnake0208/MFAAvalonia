using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace MFAAvalonia.Desktop;

// A separate lifetime: no game application, configuration, scheduling or network bootstrap.
internal sealed class UpgradeAssistantApp : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new UpgradeAssistantWindow();
            desktop.MainWindow = window;
            desktop.ShutdownRequested += (_, args) => args.Cancel = window.IsUpgrading;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
