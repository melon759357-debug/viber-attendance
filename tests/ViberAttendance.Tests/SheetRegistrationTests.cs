using Sheet = Google.Apis.Sheets.v4.Data.Sheet;
using SheetProperties = Google.Apis.Sheets.v4.Data.SheetProperties;
using GridProperties = Google.Apis.Sheets.v4.Data.GridProperties;
using ViberAttendance.App.Services;
using ViberAttendance.Core.Configuration;
using ViberAttendance.Core.Contracts;
using ViberAttendance.Core.Models;
using ViberAttendance.Core.Sheets;
using static ViberAttendance.Tests.MonitoringConnectionStateTests;

namespace ViberAttendance.Tests;

public sealed class SheetRegistrationTests
{
    private readonly AppSettings _settings = new();
    private readonly FakeAttendanceRepository _repo = new();
    private readonly Grid _grid = new();
    private readonly Guid _call = Guid.NewGuid();
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private SheetAttendanceSync CreateSync()
    {
        var sheet = _settings.SheetSync;
        sheet.Enabled = sheet.DetailEnabled = sheet.TimeEnabled = true;
        sheet.DetailSpreadsheetUrl = "live";
        sheet.TimeSpreadsheetUrl = "final";
        sheet.Normalize();
        _repo.Sessions.Add(Session(_call, 10, 0));
        return new SheetAttendanceSync(_settings, _repo, _grid, new FakeLogger(), new FakeClock(), _grid);
    }

    private static AttendanceIntervalRecord Session(Guid call, int minutes, int hour)
    {
        var start = DateTimeOffset.UtcNow.Date.AddHours(hour);
        var end = start.AddMinutes(minutes);
        return new AttendanceIntervalRecord(Guid.NewGuid(), call, Guid.Empty, "测试人", start, start, end, end,
            TimeSpan.FromMinutes(minutes), "Offline");
    }

    [Fact]
    public async Task ReRegisterUpdatesOnlySelectedCallAndRetainsOtherMinutes()
    {
        await using var sync = CreateSync();
        _grid.Rows.Add(["测试人", "5分钟"]);
        _grid.Notes[2] = "原有备注";
        await sync.RegisterTimeAsync([_call], Token);
        var second = Guid.NewGuid();
        _repo.Sessions.Add(Session(second, 20, 2));
        await sync.RegisterTimeAsync([second], Token);
        _repo.Sessions[0] = Session(_call, 15, 0);
        await sync.RegisterTimeAsync([_call], Token);
        await sync.RegisterTimeAsync([_call, second], Token);
        Assert.Contains("40分钟", _grid.Rows[1][1], StringComparison.Ordinal);
        var segments = _grid.Notes[2].Split(['\n', '；']);
        Assert.Equal(3, segments.Length);
        foreach (var session in _repo.Sessions)
        {
            var note = Assert.Single(AttendanceSheetRows.BuildTime([session])).Note;
            Assert.Single(segments, text => text == note);
        }
        Assert.StartsWith("原有备注", _grid.Notes[2], StringComparison.Ordinal);
        Assert.Equal(4, _grid.Writes);
    }

    [Fact]
    public async Task RepeatAfterManualClearAndUndoDoesNotRequireAnotherClear()
    {
        await using var sync = CreateSync();
        await sync.RegisterTimeAsync([_call], Token);
        _grid.Rows[1][1] = "";
        await sync.RegisterTimeAsync([_call], Token);
        Assert.Contains("10分钟", _grid.Rows[1][1], StringComparison.Ordinal);
        _repo.Sessions[0] = Session(_call, 18, 0);
        await sync.RegisterTimeAsync([_call], Token);
        await sync.ClearTimeExportAsync(Token);
        Assert.Contains("10分钟", _grid.Rows[1][1], StringComparison.Ordinal);
        await sync.RegisterTimeAsync([_call], Token);
        Assert.Contains("18分钟", _grid.Rows[1][1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task SplitAndCombinedRegistrationsKeepFractionalMinutes()
    {
        await using var sync = CreateSync();
        var second = Guid.NewGuid();
        _repo.Sessions[0] = Session(_call, 0, 0) with { Duration = TimeSpan.FromSeconds(40) };
        _repo.Sessions.Add(Session(second, 0, 1) with { Duration = TimeSpan.FromSeconds(40) });
        await sync.RegisterTimeAsync([_call], Token);
        await sync.RegisterTimeAsync([second], Token);
        Assert.Contains("1分钟", _grid.Rows[1][1], StringComparison.Ordinal);
        await sync.RegisterTimeAsync([_call, second], Token);
        Assert.Contains("1分钟", _grid.Rows[1][1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task LegacyRegistrationRefreshesWithoutDoubling()
    {
        await using var sync = CreateSync();
        await sync.RegisterTimeAsync([_call], Token);
        _settings.SheetSync.TimeContributions.Clear();
        await sync.RegisterTimeAsync([_call], Token);
        Assert.Contains("10分钟", _grid.Rows[1][1], StringComparison.Ordinal);
        Assert.DoesNotContain("\n", _grid.Notes[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task LegacyUnfinishedRegistrationCanBeUpdatedAfterHangup()
    {
        await using var sync = CreateSync();
        _grid.Rows.Add(["测试人", "5分钟"]);
        _repo.Sessions[0] = Session(_call, 10, 0) with { OfflineAtUtc = null };
        await sync.RegisterTimeAsync([_call], Token);
        _settings.SheetSync.TimeContributions.Clear();
        _repo.Sessions[0] = Session(_call, 30, 0);
        await sync.RegisterTimeAsync([_call], Token);
        Assert.Contains("35分钟", _grid.Rows[1][1], StringComparison.Ordinal);
        Assert.DoesNotContain("未下线", _grid.Notes[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherTabHasIndependentRegistrationAndCannotUndoFirstTab()
    {
        await using var sync = CreateSync();
        await sync.RegisterTimeAsync([_call], Token);
        _settings.SheetSync.TimeSheetName = "第二张";
        Assert.Contains("切回", await sync.ClearTimeExportAsync(Token), StringComparison.Ordinal);
        _grid.Rows[1][1] = "30分钟";
        _grid.Notes.Clear();
        await sync.RegisterTimeAsync([_call], Token);
        Assert.Contains("40分钟", _grid.Rows[1][1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveHistoryIgnoresFinalColumnsAndDoesNotRewriteUnchangedValues()
    {
        await using var sync = CreateSync();
        _settings.SheetSync.TimeColumn = "ZZ";
        Assert.Contains("已写入", await sync.PushHistoryAsync(Token), StringComparison.Ordinal);
        Assert.Equal(5, _grid.Width);
        Assert.Equal("测试人", _grid.Rows[1][0]);
        await sync.PushHistoryAsync(Token);
        Assert.Equal(1, _grid.Writes);
    }

    [Fact]
    public void LiveGridUsesActualTabAndOnlyExtendsMissingCapacity()
    {
        var tab = new SheetProperties { Title = "Live ", SheetId = 3,
            GridProperties = new GridProperties { RowCount = 100, ColumnCount = 6 } };
        Sheet[] tabs = [new() { Properties = new SheetProperties { Title = "首页" } }, new() { Properties = tab }];
        Assert.Same(tab, GoogleSheetGridClient.SelectTarget(tabs, "live"));
        Assert.Throws<InvalidOperationException>(() => GoogleSheetGridClient.SelectTarget(tabs, "不存在"));
        Assert.Empty(GoogleSheetGridClient.RequiredGrowth(tab, [new SheetCell(50, 5, "ok")]));
        var request = Assert.Single(GoogleSheetGridClient.RequiredGrowth(tab, [new SheetCell(103, 5, "ok")]));
        Assert.Equal(3, request.AppendDimension.Length);
        Assert.Null(request.InsertDimension);
    }

    [Fact]
    public void PermissionFailureExplainsSharingWithoutLeakingRemoteMessage()
    {
        var error = new Google.GoogleApiException("Sheets", "private-details")
            { HttpStatusCode = System.Net.HttpStatusCode.Forbidden };
        var message = SheetAttendanceSync.UserFailure(error);
        Assert.Contains("编辑权限", message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-details", message, StringComparison.Ordinal);
    }

    private sealed class Grid : ISheetGridClient, ISettingsStore
    {
        public List<List<string>> Rows { get; } = [["姓名", "时间"]];
        public Dictionary<int,string> Notes { get; } = [];
        public int Width { get; private set; }
        public int Writes { get; private set; }
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<IReadOnlyList<string>>> ReadAsync(string spreadsheetUrl, string sheetName,
            CancellationToken cancellationToken = default) => ReadAsync(spreadsheetUrl, sheetName, 26, cancellationToken);
        public Task<IReadOnlyList<IReadOnlyList<string>>> ReadAsync(string spreadsheetUrl, string sheetName,
            int columnCount, CancellationToken cancellationToken = default)
        {
            Width = columnCount;
            return Task.FromResult<IReadOnlyList<IReadOnlyList<string>>>(Rows.Select(r => r.ToArray()).ToArray());
        }
        public Task<IReadOnlyDictionary<int,string>> ReadNotesAsync(string spreadsheetUrl, string sheetName,
            int column, int startRow, int endRow, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<int,string>>(new Dictionary<int,string>(Notes));
        public Task WriteAsync(string spreadsheetUrl, string sheetName, IReadOnlyList<SheetCell> cells,
            IReadOnlyList<SheetColor> colors, CancellationToken cancellationToken = default) =>
            WriteLayoutAsync(spreadsheetUrl, sheetName, cells, colors, [], [], cancellationToken);
        public Task WriteLayoutAsync(string spreadsheetUrl, string sheetName, IReadOnlyList<SheetCell> cells,
            IReadOnlyList<SheetColor> colors, IReadOnlyList<SheetNote> notes, IReadOnlyList<SheetInsert> inserts,
            CancellationToken cancellationToken = default)
        {
            Writes++;
            foreach (var cell in cells)
            {
                while (Rows.Count < cell.Row) Rows.Add([]);
                var row = Rows[cell.Row - 1];
                while (row.Count <= cell.Column) row.Add("");
                row[cell.Column] = cell.Value;
            }
            foreach (var note in notes) Notes[note.Row] = note.Text;
            return Task.CompletedTask;
        }
    }
}
