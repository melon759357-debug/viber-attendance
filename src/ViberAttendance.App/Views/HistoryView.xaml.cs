using System.Windows.Controls;
using System.Windows.Input;
using ViberAttendance.App.ViewModels;

namespace ViberAttendance.App.Views;

public partial class HistoryView : UserControl
{
    public HistoryView()
    {
        InitializeComponent();
    }

    private void CopyCell_Click(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not HistoryViewModel history)
        {
            return;
        }

        RecordGridCopy.CopyClickedCell(e, history.ShowCopied);
    }
}
