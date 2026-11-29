using AiStudioProxy.ViewModels;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace AiStudioProxy.Views;

public partial class LogsView : UserControl
{
    private LogsViewModel? _vm;

    public LogsView()
    {
        InitializeComponent();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    public void Attach(LogsViewModel viewModel)
    {
        _vm = viewModel;
        DataContext = viewModel;
        viewModel.ScrollToEndRequested += ScrollToEnd;
    }

    public void ScrollToEnd() =>
        this.FindControl<ScrollViewer>("LogScroller")?.ScrollToEnd();
}
