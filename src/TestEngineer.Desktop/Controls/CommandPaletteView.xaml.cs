using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TestEngineer.Desktop.Services;

namespace TestEngineer.Desktop.Controls;

/// <summary>命令面板视图。DataContext 为 <see cref="CommandPalette"/>。</summary>
public partial class CommandPaletteView : UserControl
{
    public CommandPaletteView()
    {
        InitializeComponent();
    }

    private CommandPalette? Palette => DataContext as CommandPalette;

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            Dispatcher.BeginInvoke(() =>
            {
                QueryBox.Focus();
                QueryBox.SelectAll();
            }, System.Windows.Threading.DispatcherPriority.Input);
        }
    }

    private void OnQueryKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                Palette?.Move(1);
                ResultList.ScrollIntoView(ResultList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Up:
                Palette?.Move(-1);
                ResultList.ScrollIntoView(ResultList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Enter:
                Palette?.Execute();
                e.Handled = true;
                break;
            case Key.Escape:
                Palette?.Close();
                e.Handled = true;
                break;
        }
    }

    private void OnBackdropClick(object sender, MouseButtonEventArgs e) => Palette?.Close();

    private void OnPanelClick(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void OnListClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source
            && ItemsControl.ContainerFromElement(ResultList, source) is ListBoxItem { DataContext: PaletteCommand command })
        {
            Palette?.Execute(command);
            e.Handled = true;
        }
    }
}
