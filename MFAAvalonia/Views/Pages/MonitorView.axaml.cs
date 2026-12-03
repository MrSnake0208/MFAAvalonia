using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using MFAAvalonia.Helper;
using MFAAvalonia.ViewModels.Pages;
using System;
using System.Collections.Generic;
using System.Linq;

namespace MFAAvalonia.Views.Pages;

public partial class MonitorView : UserControl
{
    private bool _monitoring;
    private readonly List<Visual> _visibilitySources = [];

    public MonitorView()
    {
        InitializeComponent();
        if (!Design.IsDesignMode)
        {
            DataContext = Instances.MonitorViewModel;
            AttachedToVisualTree += (_, _) =>
            {
                foreach (var visual in this.GetVisualAncestors().Prepend(this))
                {
                    visual.PropertyChanged += OnVisibilityChanged;
                    _visibilitySources.Add(visual);
                }
                UpdateMonitoring();
            };
            DetachedFromVisualTree += (_, _) =>
            {
                foreach (var visual in _visibilitySources) visual.PropertyChanged -= OnVisibilityChanged;
                _visibilitySources.Clear();
                SetMonitoring(false);
            };
        }
    }

    private void OnVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty) UpdateMonitoring();
    }

    private void UpdateMonitoring() => SetMonitoring(this.GetVisualRoot() != null && IsEffectivelyVisible);

    private void SetMonitoring(bool active)
    {
        if (active == _monitoring) return;
        _monitoring = active;
        if (active) Instances.MonitorViewModel.EnterLiveViewOverride();
        else Instances.MonitorViewModel.LeaveLiveViewOverride();
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }

    private void OnCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Source is Visual source && (source is Button || source.GetVisualAncestors().OfType<Button>().Any()))
            return;
        if (sender is Control { DataContext: MonitorItemViewModel vm })
            vm.SwitchCommand.Execute(null);
    }
}
