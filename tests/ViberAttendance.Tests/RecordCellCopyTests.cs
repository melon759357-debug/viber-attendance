using System.Windows.Controls;
using System.Windows.Data;
using ViberAttendance.App.ViewModels;
using ViberAttendance.App.Views;
using ViberAttendance.Core.Sheets;

namespace ViberAttendance.Tests;

public sealed class RecordCellCopyTests
{
    [Fact]
    public void EmptyAndDashCellsCopyNothing()
    {
        Assert.Equal(string.Empty, RecordCellCopy.Text(null));
        Assert.Equal(string.Empty, RecordCellCopy.Text("  "));
        Assert.Equal(string.Empty, RecordCellCopy.Text("—"));
        Assert.Equal(string.Empty, RecordCellCopy.Text(" – "));
        Assert.Equal(string.Empty, RecordCellCopy.Choose("下线时间", "—"));
        Assert.Equal(string.Empty, RecordCellCopy.Choose("内部编号", "-"));
    }

    [Fact]
    public void ACellCopiesTheTextTheUserSees()
    {
        var participant = new ParticipantRowViewModel(
            Guid.NewGuid(), "张三", "abc", "08:01:02", "—", true, "5分钟", "12分钟", "在线", "18");
        var call = new CallHistoryRowViewModel(
            Guid.NewGuid(), "2026-11-21", "08:00:00", "—", 3, "20分钟", "已保存");
        var detail = new HistoryIntervalRowViewModel(
            Guid.NewGuid(), call.CallId, "张三", "—", "08:01:02", "09:00:00", "58分钟", "已离线", "18");

        Assert.Equal("张三", RecordCellCopy.Choose("用户", participant.AvatarText, participant.DisplayName, participant.StatusText));
        Assert.NotEqual(participant.AvatarText, RecordCellCopy.Choose("用户", participant.AvatarText, participant.DisplayName));
        Assert.Equal("在线", RecordGridCopy.Text("当前状态", participant));
        Assert.Equal("18", RecordGridCopy.Text("自定义号码", participant));
        Assert.Equal("abc", RecordGridCopy.Text("内部编号", participant));
        Assert.Equal("08:01:02", RecordGridCopy.Text("上线时间", participant));
        Assert.Equal(string.Empty, RecordGridCopy.Text("下线时间", participant));
        Assert.Equal("5分钟", RecordGridCopy.Text("本段时长", participant));
        Assert.Equal("12分钟", RecordGridCopy.Text("累计时长", participant));
        Assert.Equal("2026-11-21", RecordGridCopy.Text("日期", call));
        Assert.Equal("3", RecordGridCopy.Text("人数", call));
        Assert.Equal(string.Empty, RecordGridCopy.Text("结束", call));
        Assert.Equal("已保存", RecordGridCopy.Text("状态", call));
        Assert.Equal("张三", RecordGridCopy.Text("姓名", detail));
        Assert.Equal(string.Empty, RecordGridCopy.Text("内部编号", detail));
        Assert.Equal("已离线", RecordGridCopy.Text("状态", detail));
        Assert.Equal("58分钟", RecordGridCopy.Text("在线时长", detail));
    }

    [Fact]
    public void ReadingACellLeavesTheSelectedRowInPlace()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var first = new HistoryIntervalRowViewModel(
                    Guid.NewGuid(), Guid.NewGuid(), "张三", "aaa", "08:00:00", "—", "5分钟", "在线", "18");
                var second = new HistoryIntervalRowViewModel(
                    Guid.NewGuid(), first.CallId, "李四", "bbb", "09:00:00", "09:10:00", "10分钟", "已离线", "27");
                var grid = new DataGrid
                {
                    AutoGenerateColumns = false,
                    IsReadOnly = true,
                    SelectionUnit = DataGridSelectionUnit.FullRow,
                    SelectionMode = DataGridSelectionMode.Single,
                    ItemsSource = new[] { first, second }
                };
                grid.Columns.Add(new DataGridTextColumn
                {
                    Header = "姓名",
                    Binding = new Binding(nameof(HistoryIntervalRowViewModel.DisplayName))
                });
                grid.SelectedItem = second;

                var copied = RecordGridCopy.Text("姓名", grid.SelectedItem);

                if (copied != "李四" || !ReferenceEquals(grid.SelectedItem, second) || !grid.IsReadOnly)
                {
                    failure = new InvalidOperationException(
                        $"copied={copied}; selected={grid.SelectedItem}; readOnly={grid.IsReadOnly}");
                }
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(failure?.ToString());
    }
}
