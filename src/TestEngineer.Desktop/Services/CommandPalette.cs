using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using TestEngineer.Core.Localization;

namespace TestEngineer.Desktop.Services;

/// <summary>命令面板中的一条命令。</summary>
public sealed record PaletteCommand(string Title, string Group, string? Shortcut, Action Run);

/// <summary>Ctrl+K 命令面板：模糊过滤页面跳转与常用操作。</summary>
public sealed partial class CommandPalette : ObservableObject
{
    private readonly Func<IEnumerable<PaletteCommand>> _provider;
    private List<PaletteCommand> _all = [];

    public CommandPalette(Func<IEnumerable<PaletteCommand>> provider)
    {
        _provider = provider;
    }

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private string _query = string.Empty;

    [ObservableProperty]
    private int _selectedIndex = -1;

    public ObservableCollection<PaletteCommand> Results { get; } = [];

    public string Placeholder => Loc.T("输入命令或页面名…");

    public string EmptyText => Loc.T("没有匹配的命令");

    public bool HasResults => Results.Count > 0;

    public void Open()
    {
        _all = _provider().ToList();
        Query = string.Empty;
        Refilter();
        IsOpen = true;
    }

    public void Close() => IsOpen = false;

    public void Toggle()
    {
        if (IsOpen)
        {
            Close();
        }
        else
        {
            Open();
        }
    }

    partial void OnQueryChanged(string value) => Refilter();

    public void Move(int delta)
    {
        if (Results.Count == 0)
        {
            return;
        }

        SelectedIndex = (SelectedIndex + delta + Results.Count) % Results.Count;
    }

    /// <summary>执行选中项（无选中则执行第一项），并关闭面板。</summary>
    public void Execute(PaletteCommand? command = null)
    {
        command ??= SelectedIndex >= 0 && SelectedIndex < Results.Count ? Results[SelectedIndex] : Results.FirstOrDefault();
        Close();
        command?.Run();
    }

    private void Refilter()
    {
        var q = Query.Trim();
        var matches = q.Length == 0
            ? _all
            : _all.Where(c => c.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                              || c.Group.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        Results.Clear();
        foreach (var m in matches)
        {
            Results.Add(m);
        }

        SelectedIndex = Results.Count > 0 ? 0 : -1;
        OnPropertyChanged(nameof(HasResults));
    }
}
