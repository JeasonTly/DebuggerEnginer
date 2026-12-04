using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TestEngineer.Desktop.ViewModels;

namespace TestEngineer.Desktop.Views;

public partial class FilesPage : UserControl
{
    // 按住时允许的抖动。超过就不再算长按。
    private const double HoldSlop = 8;
    // 明确移开才开始拖出，和长按分开。
    private const double DragSlop = 20;
    private static readonly TimeSpan LongPressDuration = TimeSpan.FromMilliseconds(500);

    private Point _dragStart;
    private bool _dragPending;
    private bool _dragArmed;
    private bool _movedPastHold;
    private bool _suppressRowToggle;
    private bool _longPressTriggered;
    private DispatcherTimer? _longPressTimer;
    private FileRowItem? _longPressRow;

    public FilesPage()
    {
        InitializeComponent();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is FilesPageViewModel vm)
        {
            await vm.RefreshCommand.ExecuteAsync(null);
        }
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        CancelLongPress();
        if (DataContext is not FilesPageViewModel vm) return;
        var row = FindRowItem(e.OriginalSource as DependencyObject)
                  ?? FileList.SelectedItem as FileRowItem;
        if (row is { CanInteract: true, IsDirectory: true })
        {
            vm.EnterCommand.Execute(row);
        }
    }

    private void OnCheckBoxClick(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: FileRowItem row }
            && DataContext is FilesPageViewModel vm)
        {
            e.Handled = true;
            vm.ToggleSelectCommand.Execute(row);
        }
    }

    private void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        CancelLongPress();
        if (DataContext is not FilesPageViewModel vm) return;
        var row = FindRowItem(e.OriginalSource as DependencyObject);
        if (row is null || !row.CanInteract)
        {
            e.Handled = true;
            return;
        }

        vm.FocusedEntry = row;
    }

    private void OnDeleteMenuClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is FilesPageViewModel vm)
        {
            vm.DeleteCommand.Execute(vm.FocusedEntry);
        }
    }

    private void OnListPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount >= 2)
        {
            _dragPending = false;
            _suppressRowToggle = true;
            CancelLongPress();
            return;
        }

        CancelLongPress();
        _suppressRowToggle = false;
        _longPressTriggered = false;
        _movedPastHold = false;
        _dragStart = e.GetPosition(this);
        _dragPending = true;

        if (DataContext is not FilesPageViewModel vm) return;

        var row = FindRowItem(e.OriginalSource as DependencyObject);
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control
            || (Keyboard.Modifiers & ModifierKeys.Windows) == ModifierKeys.Windows)
        {
            if (row is { CanInteract: true })
            {
                if (!vm.IsSelectionMode)
                {
                    vm.BeginSelectionCommand.Execute(row);
                }
                else
                {
                    vm.ToggleSelectCommand.Execute(row);
                }

                vm.FocusedEntry = row;
                e.Handled = true;
                _dragPending = false;
            }

            return;
        }

        if (!vm.IsSelectionMode && row is { CanInteract: true })
        {
            ArmLongPress(row);
        }
    }

    private void OnListPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_longPressTriggered || _dragArmed)
        {
            e.Handled = true;
            return;
        }

        if (!_dragPending || e.LeftButton != MouseButtonState.Pressed
            || DataContext is not FilesPageViewModel vm)
        {
            return;
        }

        var pos = e.GetPosition(this);
        if (!MovedPast(_dragStart, pos, HoldSlop))
        {
            return;
        }

        // 指针已经离开按住范围，这次按下只可能变成拖出。
        _movedPastHold = true;
        StopLongPressTimer();
        if (!MovedPast(_dragStart, pos, DragSlop))
        {
            return;
        }

        _dragPending = false;
        var row = _longPressRow ?? FindRowItem(e.OriginalSource as DependencyObject);
        if (!vm.TryPrepareDrag(row) || Mouse.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        _dragArmed = true;
        Mouse.OverrideCursor = Cursors.Hand;
        FileList.CaptureMouse();
        e.Handled = true;
    }

    private async void OnListPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var moved = _movedPastHold;
        _movedPastHold = false;
        CancelLongPress();

        if (_suppressRowToggle || _longPressTriggered)
        {
            _suppressRowToggle = false;
            _longPressTriggered = false;
            _dragPending = false;
            e.Handled = true;
            return;
        }

        if (!_dragArmed)
        {
            var pending = _dragPending;
            _dragPending = false;
            if (pending
                && !moved
                && DataContext is FilesPageViewModel { IsSelectionMode: true }
                && !IsWithinCheckBox(e.OriginalSource as DependencyObject))
            {
                ToggleRowFromClick(e.OriginalSource as DependencyObject);
            }

            return;
        }

        EndDragGesture();
        if (DataContext is not FilesPageViewModel vm)
        {
            return;
        }

        var folder = ExplorerDropFolder.TryGetFolderAtCursor();
        if (string.IsNullOrWhiteSpace(folder))
        {
            vm.CancelDragExport();
            vm.Status = Loc.T("请把条目拖到资源管理器里打开的文件夹上再松开");
            return;
        }

        await vm.ExportDroppedAsync(folder);
    }

    private void OnListPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete
            && DataContext is FilesPageViewModel vm
            && vm.DeleteSelectionCommand.CanExecute(null))
        {
            vm.DeleteSelectionCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (!_dragArmed || e.Key != Key.Escape)
        {
            return;
        }

        EndDragGesture();
        e.Handled = true;
        if (DataContext is FilesPageViewModel page)
        {
            page.CancelDragExport();
            page.Status = Loc.T("已取消拖出");
        }
    }

    private void ArmLongPress(FileRowItem row)
    {
        _longPressRow = row;
        _longPressTimer ??= new DispatcherTimer { Interval = LongPressDuration };
        _longPressTimer.Stop();
        _longPressTimer.Tick -= OnLongPress;
        _longPressTimer.Tick += OnLongPress;
        _longPressTimer.Start();
    }

    private void OnLongPress(object? sender, EventArgs e)
    {
        StopLongPressTimer();
        if (_longPressTriggered || _movedPastHold || _dragArmed || Mouse.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        if (MovedPast(_dragStart, Mouse.GetPosition(this), HoldSlop))
        {
            _movedPastHold = true;
            return;
        }

        if (DataContext is not FilesPageViewModel vm || _longPressRow is not { CanInteract: true } row)
        {
            return;
        }

        _longPressTriggered = true;
        _dragPending = false;
        vm.BeginSelectionCommand.Execute(row);
        vm.FocusedEntry = row;
    }

    private void StopLongPressTimer()
    {
        _longPressTimer?.Stop();
    }

    private void CancelLongPress()
    {
        StopLongPressTimer();
        _longPressRow = null;
    }

    private static bool MovedPast(Point origin, Point current, double slop)
        => Math.Abs(current.X - origin.X) >= slop || Math.Abs(current.Y - origin.Y) >= slop;

    private void EndDragGesture()
    {
        _dragArmed = false;
        _dragPending = false;
        CancelLongPress();
        if (FileList.IsMouseCaptured)
        {
            FileList.ReleaseMouseCapture();
        }

        Mouse.OverrideCursor = null;
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (DataContext is not FilesPageViewModel vm) return;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;
        await vm.PushLocalFilesAsync(files);
    }

    private void ToggleRowFromClick(DependencyObject? origin)
    {
        if (DataContext is not FilesPageViewModel vm)
        {
            return;
        }

        var row = FindRowItem(origin);
        if (row is not { CanInteract: true })
        {
            return;
        }

        vm.ToggleSelectCommand.Execute(row);
        vm.FocusedEntry = row;
    }

    private static bool IsWithinCheckBox(DependencyObject? origin)
    {
        while (origin is not null)
        {
            if (origin is CheckBox)
            {
                return true;
            }

            origin = VisualTreeHelper.GetParent(origin);
        }

        return false;
    }

    private static FileRowItem? FindRowItem(DependencyObject? origin)
    {
        while (origin is not null)
        {
            if (origin is FrameworkElement { DataContext: FileRowItem row })
            {
                return row;
            }

            origin = VisualTreeHelper.GetParent(origin);
        }

        return null;
    }
}
