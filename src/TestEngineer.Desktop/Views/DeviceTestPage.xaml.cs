using System.Data;
using System.Windows.Controls;

namespace TestEngineer.Desktop.Views;

public partial class DeviceTestPage : UserControl
{
    public DeviceTestPage()
    {
        InitializeComponent();
    }

    /// <summary>明细表的列名是 c0、c1…，标题取 DataColumn.Caption。</summary>
    private void OnDetailColumn(object sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        if (sender is DataGrid { ItemsSource: DataView view } && view.Table?.Columns[e.PropertyName] is { } column)
        {
            e.Column.Header = column.Caption;
        }
    }
}
