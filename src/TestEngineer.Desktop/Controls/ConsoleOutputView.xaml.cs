using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;

namespace TestEngineer.Desktop.Controls;

public partial class ConsoleOutputView : UserControl
{
    public static readonly DependencyProperty DocumentTextProperty =
        DependencyProperty.Register(
            nameof(DocumentText),
            typeof(string),
            typeof(ConsoleOutputView),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnDocumentTextChanged));

    public static readonly DependencyProperty ClearCommandProperty =
        DependencyProperty.Register(nameof(ClearCommand), typeof(ICommand), typeof(ConsoleOutputView));

    public static readonly DependencyProperty ShowSearchBarProperty =
        DependencyProperty.Register(nameof(ShowSearchBar), typeof(bool), typeof(ConsoleOutputView), new PropertyMetadata(true));

    public static readonly DependencyProperty IsReadOnlyOutputProperty =
        DependencyProperty.Register(nameof(IsReadOnlyOutput), typeof(bool), typeof(ConsoleOutputView), new PropertyMetadata(true));

    public static readonly DependencyProperty WrapTextProperty =
        DependencyProperty.Register(nameof(WrapText), typeof(TextWrapping), typeof(ConsoleOutputView), new PropertyMetadata(TextWrapping.NoWrap));

    public static readonly DependencyProperty SearchTextProperty =
        DependencyProperty.Register(
            nameof(SearchText),
            typeof(string),
            typeof(ConsoleOutputView),
            new PropertyMetadata(string.Empty, OnSearchParamsChanged));

    public static readonly DependencyProperty MatchCaseProperty =
        DependencyProperty.Register(
            nameof(MatchCase),
            typeof(bool),
            typeof(ConsoleOutputView),
            new PropertyMetadata(false, OnSearchParamsChanged));

    public static readonly DependencyProperty MatchStatusTextProperty =
        DependencyProperty.Register(nameof(MatchStatusText), typeof(string), typeof(ConsoleOutputView), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty IsScrollPausedProperty =
        DependencyProperty.Register(
            nameof(IsScrollPaused),
            typeof(bool),
            typeof(ConsoleOutputView),
            new PropertyMetadata(false, OnScrollPausedChanged));

    private SearchHighlightAdorner? _adorner;
    private readonly List<(int Start, int Length)> _matches = [];
    private int _currentMatchIndex = -1;
    private bool _stickToBottom = true;
    private bool _suppressScrollTracking;
    private bool _searchRefreshQueued;

    public ConsoleOutputView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataObject.AddCopyingHandler(OutputBox, OnCopying);
    }

    public string DocumentText
    {
        get => (string)GetValue(DocumentTextProperty);
        set => SetValue(DocumentTextProperty, value);
    }

    public ICommand? ClearCommand
    {
        get => (ICommand?)GetValue(ClearCommandProperty);
        set => SetValue(ClearCommandProperty, value);
    }

    public bool ShowSearchBar
    {
        get => (bool)GetValue(ShowSearchBarProperty);
        set => SetValue(ShowSearchBarProperty, value);
    }

    public bool IsReadOnlyOutput
    {
        get => (bool)GetValue(IsReadOnlyOutputProperty);
        set => SetValue(IsReadOnlyOutputProperty, value);
    }

    public TextWrapping WrapText
    {
        get => (TextWrapping)GetValue(WrapTextProperty);
        set => SetValue(WrapTextProperty, value);
    }

    public string SearchText
    {
        get => (string)GetValue(SearchTextProperty);
        set => SetValue(SearchTextProperty, value);
    }

    public bool MatchCase
    {
        get => (bool)GetValue(MatchCaseProperty);
        set => SetValue(MatchCaseProperty, value);
    }

    public string MatchStatusText
    {
        get => (string)GetValue(MatchStatusTextProperty);
        set => SetValue(MatchStatusTextProperty, value);
    }

    public bool IsScrollPaused
    {
        get => (bool)GetValue(IsScrollPausedProperty);
        set => SetValue(IsScrollPausedProperty, value);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        EnsureAdorner();
        SyncOutputFromDocument(forceScroll: !IsScrollPaused);
        RefreshSearch(resetCurrent: true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_adorner is not null)
        {
            var layer = AdornerLayer.GetAdornerLayer(OutputBox);
            layer?.Remove(_adorner);
            _adorner = null;
        }
    }

    private static void OnDocumentTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ConsoleOutputView view)
        {
            view.SyncOutputFromDocument(forceScroll: !view.IsScrollPaused && view._stickToBottom);
            view.QueueSearchRefresh(resetCurrent: false);
        }
    }

    private static void OnSearchParamsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ConsoleOutputView view)
        {
            view.QueueSearchRefresh(resetCurrent: true);
        }
    }

    private static void OnScrollPausedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ConsoleOutputView view) return;
        view.UpdatePauseMenuHeader();
        if (!view.IsScrollPaused)
        {
            view._stickToBottom = true;
            view.ScrollToEndSafe();
        }
    }

    private void SyncOutputFromDocument(bool forceScroll)
    {
        var text = DocumentText ?? string.Empty;
        if (string.Equals(OutputBox.Text, text, StringComparison.Ordinal))
        {
            if (forceScroll) ScrollToEndSafe();
            return;
        }

        var selectionLength = OutputBox.SelectionLength;
        var selectionStart = OutputBox.SelectionStart;
        OutputBox.Text = text;

        // 尽量保留用户选区（未暂停滚动且贴底时仍会滚到底）。
        if (selectionLength > 0 && selectionStart >= 0 && selectionStart + selectionLength <= text.Length)
        {
            OutputBox.Select(selectionStart, selectionLength);
        }

        if (forceScroll)
        {
            ScrollToEndSafe();
        }
    }

    private void EnsureAdorner()
    {
        if (_adorner is not null) return;
        var layer = AdornerLayer.GetAdornerLayer(OutputBox);
        if (layer is null) return;
        _adorner = new SearchHighlightAdorner(OutputBox);
        layer.Add(_adorner);
    }

    private void QueueSearchRefresh(bool resetCurrent)
    {
        if (_searchRefreshQueued) return;
        _searchRefreshQueued = true;
        _ = Dispatcher.BeginInvoke(() =>
        {
            _searchRefreshQueued = false;
            RefreshSearch(resetCurrent);
        }, DispatcherPriority.Background);
    }

    private void RefreshSearch(bool resetCurrent)
    {
        EnsureAdorner();
        _matches.Clear();

        var haystack = OutputBox.Text ?? string.Empty;
        var needle = SearchText ?? string.Empty;
        if (string.IsNullOrEmpty(needle) || haystack.Length == 0)
        {
            _currentMatchIndex = -1;
            MatchStatusText = string.Empty;
            _adorner?.Clear();
            return;
        }

        var comparison = MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var start = 0;
        while (start <= haystack.Length - needle.Length)
        {
            var index = haystack.IndexOf(needle, start, comparison);
            if (index < 0) break;
            _matches.Add((index, needle.Length));
            start = index + Math.Max(1, needle.Length);
        }

        if (_matches.Count == 0)
        {
            _currentMatchIndex = -1;
            MatchStatusText = Loc.T("无匹配");
            _adorner?.Clear();
            return;
        }

        if (resetCurrent || _currentMatchIndex < 0 || _currentMatchIndex >= _matches.Count)
        {
            _currentMatchIndex = 0;
        }

        MatchStatusText = $"{_currentMatchIndex + 1} / {_matches.Count}";
        _adorner?.Update(_matches, _currentMatchIndex);
        RevealCurrentMatch(selectText: false);
    }

    private void MoveMatch(int delta)
    {
        if (_matches.Count == 0)
        {
            RefreshSearch(resetCurrent: true);
            if (_matches.Count == 0) return;
        }

        _currentMatchIndex = (_currentMatchIndex + delta) % _matches.Count;
        if (_currentMatchIndex < 0) _currentMatchIndex += _matches.Count;
        MatchStatusText = $"{_currentMatchIndex + 1} / {_matches.Count}";
        _adorner?.Update(_matches, _currentMatchIndex);
        RevealCurrentMatch(selectText: true);
    }

    private void RevealCurrentMatch(bool selectText)
    {
        if (_currentMatchIndex < 0 || _currentMatchIndex >= _matches.Count) return;
        var (start, length) = _matches[_currentMatchIndex];
        if (start < 0 || length <= 0 || start + length > (OutputBox.Text?.Length ?? 0)) return;

        _suppressScrollTracking = true;
        try
        {
            if (selectText)
            {
                OutputBox.Focus();
                OutputBox.Select(start, length);
            }

            var rect = OutputBox.GetRectFromCharacterIndex(start);
            if (!rect.IsEmpty)
            {
                // 把命中行滚入可视区，但不强制贴底。
                OutputBox.ScrollToVerticalOffset(Math.Max(0, OutputBox.VerticalOffset + rect.Top - 24));
            }
        }
        finally
        {
            _suppressScrollTracking = false;
        }
    }

    private void ScrollToEndSafe()
    {
        if (IsScrollPaused) return;
        _suppressScrollTracking = true;
        try
        {
            if (OutputBox.SelectionLength == 0)
            {
                OutputBox.CaretIndex = OutputBox.Text?.Length ?? 0;
                OutputBox.ScrollToEnd();
            }
        }
        finally
        {
            _suppressScrollTracking = false;
            _stickToBottom = true;
        }
    }

    private void UpdatePauseMenuHeader()
    {
        if (PauseScrollMenuItem is not null)
        {
            PauseScrollMenuItem.Header = IsScrollPaused ? Loc.T("继续滚动") : Loc.T("暂停滚动");
        }
    }

    private void OnOutputTextChanged(object sender, TextChangedEventArgs e)
    {
        // DocumentText 是唯一数据源；避免只读框本地编辑回写。
        _adorner?.InvalidateVisual();
    }

    private void OnOutputScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_suppressScrollTracking) return;

        if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0)
        {
            // 用户手势滚动：离开底部则暂时不跟滚；滚回底部则恢复跟滚（显式「暂停滚动」除外）。
            _stickToBottom = OutputBox.VerticalOffset + OutputBox.ViewportHeight
                             >= OutputBox.ExtentHeight - 24;
        }
        else if (!IsScrollPaused && _stickToBottom && OutputBox.SelectionLength == 0)
        {
            ScrollToEndSafe();
        }

        _adorner?.InvalidateVisual();
    }

    private void OnOutputSizeChanged(object sender, SizeChangedEventArgs e) => _adorner?.InvalidateVisual();

    private void OnContextMenuOpened(object sender, RoutedEventArgs e) => UpdatePauseMenuHeader();

    private void OnTogglePauseScrollClick(object sender, RoutedEventArgs e)
    {
        IsScrollPaused = !IsScrollPaused;
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        if (ClearCommand?.CanExecute(null) == true)
        {
            ClearCommand.Execute(null);
            return;
        }

        DocumentText = string.Empty;
    }

    private void OnFindNextClick(object sender, RoutedEventArgs e) => MoveMatch(+1);

    private void OnFindPreviousClick(object sender, RoutedEventArgs e) => MoveMatch(-1);

    private void OnSearchBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            MoveMatch(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : +1);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SearchText = string.Empty;
            e.Handled = true;
        }
    }

    private static void OnCopying(object sender, DataObjectCopyingEventArgs e)
    {
        // 保持默认复制行为；此处理仅确保只读框选区可复制。
    }
}
