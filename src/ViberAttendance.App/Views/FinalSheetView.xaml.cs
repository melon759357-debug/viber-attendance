using System.Windows.Controls;
using ViberAttendance.App.ViewModels;

namespace ViberAttendance.App.Views;

public partial class FinalSheetView : UserControl
{
    public FinalSheetView()
    {
        InitializeComponent();
        Loaded += async (_, _) => await LoadChoicesAsync().ConfigureAwait(true);
        DataContextChanged += async (_, _) => await LoadChoicesAsync().ConfigureAwait(true);
    }

    private async Task LoadChoicesAsync()
    {
        if (DataContext is SettingsViewModel model)
        {
            await model.LoadHistoryChoicesAsync().ConfigureAwait(true);
        }
    }
}
