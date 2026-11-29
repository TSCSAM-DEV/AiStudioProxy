using AiStudioProxy.ViewModels;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace AiStudioProxy.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    public void Attach(SettingsViewModel viewModel) => DataContext = viewModel;
}
