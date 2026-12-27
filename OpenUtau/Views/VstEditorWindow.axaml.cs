using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core.Vst;

namespace OpenUtau.App.Views;

/// <summary>The plug-in keeps its own editor. Only the fallback lives in the workspace.</summary>
public partial class VstEditorWindow : WorkspaceToolView {
    readonly VstEditorViewModel viewModel;

    public VstEditorWindow() : this(new VstEditorViewModel()) { }

    public VstEditorWindow(VstEffect fx, Func<bool> current, string? failure)
        : this(new VstEditorViewModel(fx, current, failure)) { }

    internal VstEditorWindow(VstEditorViewModel model) {
        InitializeComponent();
        DataContext = viewModel = model;
    }

    async void OnOpenEditorClick(object? sender, RoutedEventArgs e) {
        if (!IsClosed && await viewModel.RetryAsync(WindowHost.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero)) Close();
    }

    void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
