using System.Windows.Controls;
using System.Windows.Input;
using ViberAttendance.App.ViewModels;

namespace ViberAttendance.App.Views;

public partial class CurrentRecordView : UserControl
{
    public CurrentRecordView()
    {
        InitializeComponent();
    }

    private void CopyCell_Click(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not MainViewModel main)
        {
            return;
        }

        RecordGridCopy.CopyClickedCell(e, main.ShowCopied);
    }
}
