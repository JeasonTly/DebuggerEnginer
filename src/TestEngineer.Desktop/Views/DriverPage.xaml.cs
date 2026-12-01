using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using TestEngineer.Desktop.ViewModels;

namespace TestEngineer.Desktop.Views;

public partial class DriverPage : UserControl
{
    private double _savedExpandedHeight = 195;
    private DriverShellDrawerViewModel? _drawerVm;

    public DriverPage()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_drawerVm is not null)
        {
            _drawerVm.PropertyChanged -= OnDrawerPropertyChanged;
        }

        _drawerVm = (e.NewValue as DriverPageViewModel)?.ShellDrawer;
        if (_drawerVm is not null)
        {
            _drawerVm.PropertyChanged += OnDrawerPropertyChanged;
            ApplyDrawerRowHeight(_drawerVm.IsExpanded);
        }
    }

    private void OnDrawerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DriverShellDrawerViewModel.IsExpanded) && _drawerVm is not null)
        {
            ApplyDrawerRowHeight(_drawerVm.IsExpanded);
        }
    }

    private void ApplyDrawerRowHeight(bool expanded)
    {
        if (expanded)
        {
            DrawerSplitterRow.Height = new GridLength(5);
            DrawerRow.MinHeight = 120;
            DrawerRow.Height = new GridLength(Math.Max(120, _savedExpandedHeight));
        }
        else
        {
            if (DrawerRow.ActualHeight >= 100)
            {
                _savedExpandedHeight = DrawerRow.ActualHeight;
            }

            DrawerSplitterRow.Height = new GridLength(0);
            DrawerRow.MinHeight = 0;
            DrawerRow.Height = GridLength.Auto;
        }
    }
}
