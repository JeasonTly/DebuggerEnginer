using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TestEngineer.Desktop.ViewModels;

namespace TestEngineer.Desktop.Views;

public partial class DriverShellDrawer : UserControl
{
    private DriverShellDrawerViewModel? _boundVm;

    public DriverShellDrawer()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        _boundVm = e.NewValue as DriverShellDrawerViewModel;
    }

    private void OnInputPreviewKeyDown(object sender, KeyEventArgs e)
    {
        _boundVm?.HandleInputPreviewKeyDown(e);
    }

    private void OnHistoryRowClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: string cmd } && _boundVm is not null)
        {
            _boundVm.Input = cmd;
            _boundVm.IsHistoryVisible = false;
            InputBox.Focus();
            InputBox.CaretIndex = InputBox.Text.Length;
        }
    }
}
