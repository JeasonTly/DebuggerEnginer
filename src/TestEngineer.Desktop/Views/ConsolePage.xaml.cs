using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TestEngineer.Desktop.ViewModels;

namespace TestEngineer.Desktop.Views;

public partial class ConsolePage : UserControl
{
    private bool _stickToBottom = true;
    private bool _suppressHistoryClick;
    private ConsolePageViewModel? _vm;

    /// <summary>当前 TextBox 里的内容（自己记一份，避免每次读 TextBox.Text 都重新拼整段字符串）。</summary>
    private string _shownOutput = string.Empty;

    public ConsolePage()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_vm is not null)
            {
                _vm.OutputAppended -= OnOutputAppended;
                _vm.PropertyChanged -= OnViewModelPropertyChanged;
            }

            _vm = DataContext as ConsolePageViewModel;
            if (_vm is not null)
            {
                _vm.OutputAppended += OnOutputAppended;
                _vm.PropertyChanged += OnViewModelPropertyChanged;
                ApplyOutput(_vm.Output);
            }
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConsolePageViewModel.Output) && _vm is not null)
        {
            ApplyOutput(_vm.Output);
        }
    }

    /// <summary>
    /// 新输出只是在末尾追加时用 AppendText：TextBox 只排新增的行。
    /// 整段重设 Text 会重排全部文本，流式 logcat 下每秒多次就会卡死界面。
    /// </summary>
    private void ApplyOutput(string? next)
    {
        next ??= string.Empty;
        if (ReferenceEquals(next, _shownOutput) || string.Equals(next, _shownOutput, StringComparison.Ordinal))
        {
            return;
        }

        if (_shownOutput.Length > 0 && next.Length > _shownOutput.Length && next.StartsWith(_shownOutput, StringComparison.Ordinal))
        {
            OutputBox.AppendText(next[_shownOutput.Length..]);
        }
        else
        {
            OutputBox.Text = next;
        }

        _shownOutput = next;
    }

    private void SyncInputToViewModel()
    {
        if (DataContext is ConsolePageViewModel vm)
        {
            vm.Input = InputBox.Text ?? string.Empty;
        }
    }

    private void OnInputPreviewKeyDown(object sender, KeyEventArgs e)
    {
        SyncInputToViewModel();
        if (DataContext is ConsolePageViewModel vm)
        {
            vm.OnPreviewKeyDown(e);
        }
    }

    private void OnRunPreviewDown(object sender, MouseButtonEventArgs e)
    {
        // 点击运行前先把输入框文本同步到 VM（避免绑定未提交导致空命令直接 return）
        SyncInputToViewModel();
    }

    private void OnHistoryRemovePreviewDown(object sender, MouseButtonEventArgs e)
    {
        _suppressHistoryClick = true;
    }

    private void OnHistoryItemClick(object sender, MouseButtonEventArgs e)
    {
        if (_suppressHistoryClick)
        {
            _suppressHistoryClick = false;
            return;
        }

        if (sender is not FrameworkElement { DataContext: string line })
        {
            return;
        }

        if (DataContext is ConsolePageViewModel vm)
        {
            vm.FillHistoryCommand.Execute(line);
        }
    }

    private void OnOutputScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0)
        {
            _stickToBottom = OutputBox.VerticalOffset + OutputBox.ViewportHeight
                             >= OutputBox.ExtentHeight - 24;
        }
    }

    private void OnOutputAppended(object? sender, EventArgs e)
    {
        if (!_stickToBottom) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (OutputBox.SelectionLength == 0)
            {
                OutputBox.ScrollToEnd();
            }
        });
    }
}
