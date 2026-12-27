using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ViberAttendance.App.ViewModels;
using ViberAttendance.Core.Sheets;

namespace ViberAttendance.App.Views;

public static class RecordGridCopy
{
    public static void CopyClickedCell(MouseButtonEventArgs e, Action copied)
    {
        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        var cell = FindAncestor<DataGridCell>(source);
        if (cell is null)
        {
            return;
        }

        var text = Text(cell.Column.Header as string, cell.DataContext);
        if (text.Length == 0)
        {
            return;
        }

        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception)
        {
            return;
        }

        copied();
    }

    public static string Text(string? header, object? row)
    {
        var shown = (header, row) switch
        {
            ("用户", ParticipantRowViewModel participant) => participant.DisplayName,
            ("自定义号码", ParticipantRowViewModel participant) => participant.CustomNumber,
            ("内部编号", ParticipantRowViewModel participant) => participant.StableUiIdentity,
            ("上线时间", ParticipantRowViewModel participant) => participant.OnlineAt,
            ("下线时间", ParticipantRowViewModel participant) => participant.OfflineAt,
            ("当前状态", ParticipantRowViewModel participant) => participant.StatusText,
            ("本段时长", ParticipantRowViewModel participant) => participant.CurrentDuration,
            ("累计时长", ParticipantRowViewModel participant) => participant.TotalDuration,
            ("日期", CallHistoryRowViewModel call) => call.CallDate,
            ("开始", CallHistoryRowViewModel call) => call.StartedAt,
            ("结束", CallHistoryRowViewModel call) => call.EndedAt,
            ("持续时长", CallHistoryRowViewModel call) => call.TotalDuration,
            ("人数", CallHistoryRowViewModel call) => call.ParticipantCount.ToString(CultureInfo.CurrentCulture),
            ("状态", CallHistoryRowViewModel call) => call.StatusText,
            ("姓名", HistoryIntervalRowViewModel detail) => detail.DisplayName,
            ("自定义号码", HistoryIntervalRowViewModel detail) => detail.CustomNumber,
            ("内部编号", HistoryIntervalRowViewModel detail) => detail.StableUiIdentity,
            ("上线时间", HistoryIntervalRowViewModel detail) => detail.OnlineAt,
            ("下线时间", HistoryIntervalRowViewModel detail) => detail.OfflineAt,
            ("在线时长", HistoryIntervalRowViewModel detail) => detail.Duration,
            ("状态", HistoryIntervalRowViewModel detail) => detail.StatusText,
            _ => null
        };
        return RecordCellCopy.Text(shown);
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match)
            {
                return match;
            }

            source = VisualTreeHelper.GetParent(source) ?? LogicalTreeHelper.GetParent(source);
        }

        return null;
    }
}
