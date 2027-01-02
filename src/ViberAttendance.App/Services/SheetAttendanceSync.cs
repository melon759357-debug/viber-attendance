using ViberAttendance.Core.Configuration;
using ViberAttendance.Core.Contracts;
using ViberAttendance.Core.Models;
using ViberAttendance.Core.Sheets;

namespace ViberAttendance.App.Services;

public sealed class SheetAttendanceSync(
    AppSettings settings,
    IAttendanceRepository attendanceRepository,
    ISheetGridClient sheetClient,
    IDiagnosticLogger logger,
    IClock clock,
    ISettingsStore settingsStore) : ISheetAttendanceSync, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _watchCts;
    private Guid? _watchedCallId;

    private readonly object _lifetime = new();
    private Task _watchTask = Task.CompletedTask;
    private Task? _shutdown;

    private Guid? WatchedCallId
    {
        get { lock (_lifetime) { return _watchedCallId; } }
    }

    public void Watch(Guid callId)
    {
        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            _watchedCallId = callId;
            if (_watchCts is null)
            {
                _watchCts = new CancellationTokenSource();
                _watchTask = RunWatchAsync(_watchTask, _watchCts.Token);
            }
        }
    }

    private async Task RunWatchAsync(Task previous, CancellationToken token)
    {
        await previous.ConfigureAwait(false);
        await WatchLoopAsync(token).ConfigureAwait(false);
    }

    private static async Task StopWatchAsync(Task watch, CancellationTokenSource source)
    {
        using (source)
        {
            await Task.WhenAll(source.CancelAsync(), watch).ConfigureAwait(false);
        }
    }

    public void Unwatch()
    {
        lock (_lifetime)
        {
            _watchedCallId = null;
            var source = _watchCts;
            _watchCts = null;
            if (source is not null)
            {
                _watchTask = StopWatchAsync(_watchTask, source);
            }
        }
    }

    private Task EnterAsync(CancellationToken cancellationToken)
    {
        lock (_lifetime)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            return _gate.WaitAsync(cancellationToken);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_lifetime)
        {
            return new ValueTask(_shutdown ??= ShutdownAsync());
        }
    }

    private async Task ShutdownAsync()
    {
        Unwatch();
        try
        {
            await _watchTask.ConfigureAwait(false);
        }
        finally
        {
            // 停止接收新任务，待已排队的写入退出后释放信号量。
            await _gate.WaitAsync().ConfigureAwait(false);
            _gate.Dispose();
        }
    }

    public async Task PushInterruptedAsync(CancellationToken cancellationToken = default)
    {
        if (!CanSync())
        {
            return;
        }

        var cutoff = clock.UtcNow.AddHours(-36);
        var calls = await attendanceRepository.GetCallsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var call in calls.Where(call =>
                     call.Status == UserFacingStatuses.InterruptedStatus &&
                     call.EndedAtUtc is DateTimeOffset ended &&
                     ended >= cutoff))
        {
            await PushCallAsync(call.CallId, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<string> PushHistoryAsync(CancellationToken cancellationToken = default)
    {
        var sheet = settings.SheetSync;
        if (!CanSync() || !sheet.DetailEnabled || string.IsNullOrWhiteSpace(sheet.DetailSpreadsheetUrl))
        {
            return "请先在实时页面打开「写入实时表格」并保存。";
        }

        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var calls = await attendanceRepository.GetCallsAsync(cancellationToken).ConfigureAwait(false);
            var people = new List<DetailSheetPerson>();
            var callCount = 0;
            foreach (var call in calls)
            {
                var intervals = await attendanceRepository.GetCallIntervalsAsync(call.CallId, cancellationToken)
                    .ConfigureAwait(false);
                if (intervals.Count == 0)
                {
                    continue;
                }

                callCount++;
                people.AddRange(AttendanceSheetRows.BuildDetail(call.CallId, intervals));
            }

            if (people.Count == 0)
            {
                return "没有可写入的历史记录。";
            }

            await WriteDetailPeopleAsync(people, cancellationToken).ConfigureAwait(false);
            await logger.WriteAsync(
                DiagnosticLogLevel.Information,
                "sheet.history.completed",
                $"历史通话={callCount}，明细行={people.Count}。",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return $"已写入实时表格：{callCount} 场，{people.Count} 人。";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await logger.WriteAsync(
                DiagnosticLogLevel.Warning,
                "sheet.history.failed",
                $"历史写入失败：{exception.GetType().Name}",
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
            return UserFailure(exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task PushCallAsync(Guid callId, CancellationToken cancellationToken = default)
    {
        if (!CanSync())
        {
            return;
        }

        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var intervals = await attendanceRepository.GetCallIntervalsAsync(callId, cancellationToken)
                .ConfigureAwait(false);
            if (intervals.Count == 0)
            {
                return;
            }

            var detailCount = 0;
            var sheet = settings.SheetSync;
            if (sheet.DetailEnabled && !string.IsNullOrWhiteSpace(sheet.DetailSpreadsheetUrl))
            {
                detailCount = await WriteDetailAsync(callId, intervals, cancellationToken).ConfigureAwait(false);
            }

            await logger.WriteAsync(
                DiagnosticLogLevel.Information,
                "sheet.sync.completed",
                $"明细行={detailCount}。",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await logger.WriteAsync(
                DiagnosticLogLevel.Warning,
                "sheet.sync.failed",
                $"谷歌表格写入失败：{exception.GetType().Name}",
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<int> WriteDetailAsync(
        Guid callId,
        IReadOnlyList<AttendanceIntervalRecord> intervals,
        CancellationToken cancellationToken)
    {
        var people = AttendanceSheetRows.BuildDetail(callId, intervals);
        await WriteDetailPeopleAsync(people, cancellationToken).ConfigureAwait(false);
        return people.Count;
    }

    private async Task WriteDetailPeopleAsync(
        IReadOnlyList<DetailSheetPerson> people,
        CancellationToken cancellationToken)
    {
        var sheet = settings.SheetSync;
        var columns = DetailSheetColumns.From(sheet);
        var codes = CustomNumberDirectory.Index(sheet.CustomNumbers);
        var url = sheet.DetailSpreadsheetUrl;
        var tab = sheet.DetailSheetName;
        var width = new[] { columns.Name, columns.Online, columns.Offline, columns.Status,
            columns.Duration, columns.Code ?? 0 }.Max() + 1;
        var grid = await sheetClient.ReadAsync(url, tab, width, cancellationToken).ConfigureAwait(false);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var plan = DetailSheetPlanner.Plan(grid, people, columns, codes);
            var changes = plan.Cells.Where(cell =>
                cell.Row > grid.Count || cell.Column >= grid[cell.Row - 1].Count
                    ? cell.Value.Length != 0
                    : grid[cell.Row - 1][cell.Column] != cell.Value).ToList();
            if (changes.Count == 0)
            {
                return;
            }

            await sheetClient.WriteLayoutAsync(url, tab, changes, [], [], plan.Inserts, cancellationToken)
                .ConfigureAwait(false);
            grid = await sheetClient.ReadAsync(url, tab, width, cancellationToken).ConfigureAwait(false);
            if (plan.Cells.Where(cell => cell.Column == columns.Name).All(cell =>
                cell.Row <= grid.Count && cell.Column < grid[cell.Row - 1].Count &&
                grid[cell.Row - 1][cell.Column].Trim() == cell.Value.Trim()) &&
                changes.Where(cell => cell.Column == columns.Duration).All(cell =>
                    cell.Row <= grid.Count && cell.Column < grid[cell.Row - 1].Count &&
                    grid[cell.Row - 1][cell.Column].Trim() == cell.Value.Trim()))
            {
                return;
            }
        }

        throw new InvalidOperationException("实时表写入后未能核对姓名或时长，请检查工作表名称及受保护的单元格。");
    }

    public Task<string> RegisterTimeAsync(CancellationToken cancellationToken = default) =>
        RegisterTimeAsync([], cancellationToken);

    public async Task<string> RegisterTimeAsync(
        IReadOnlyCollection<Guid> callIds,
        CancellationToken cancellationToken = default)
    {
        var sheet = settings.SheetSync;
        if (!sheet.TimeEnabled || string.IsNullOrWhiteSpace(sheet.TimeSpreadsheetUrl))
        {
            return "请先打开「写入最终表格」并填写链接。";
        }

        var ids = callIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (ids.Count == 0)
        {
            var callId = WatchedCallId;
            if (callId is null)
            {
                var calls = await attendanceRepository.GetCallsAsync(cancellationToken).ConfigureAwait(false);
                callId = calls.Count == 0 ? null : calls[0].CallId;
            }

            if (callId is not Guid id)
            {
                return "没有可登记的通话。";
            }

            ids.Add(id);
        }

        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var intervals = new List<AttendanceIntervalRecord>();
            foreach (var id in ids)
            {
                intervals.AddRange(await attendanceRepository.GetCallIntervalsAsync(id, cancellationToken).ConfigureAwait(false));
            }

            if (intervals.Count == 0)
            {
                return "这些记录里还没有可以登记的人。";
            }

            var (written, linkCannotNote, notesUnread) = await WriteTimeAsync(intervals, cancellationToken).ConfigureAwait(false);
            await logger.WriteAsync(
                DiagnosticLogLevel.Information,
                "sheet.time.registered",
                $"时间行={written}，记录={ids.Count}。",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var message = $"已登记 {written} 人。上下线时间写在时间列的备注里。";
            if (linkCannotNote)
            {
                message += "链接方式不能插入备注。";
            }

            if (notesUnread)
            {
                message += "请重新部署脚本后再登记，这样才不会盖掉原来的备注。";
            }

            await settingsStore.SaveAsync(settings, cancellationToken).ConfigureAwait(false);
            return message;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await logger.WriteAsync(
                DiagnosticLogLevel.Warning,
                "sheet.time.failed",
                $"最终表格登记失败：{exception.GetType().Name}",
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
            return UserFailure(exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> ClearTimeExportAsync(CancellationToken cancellationToken = default)
    {
        var sheet = settings.SheetSync;
        if (!sheet.TimeEnabled || string.IsNullOrWhiteSpace(sheet.TimeSpreadsheetUrl))
        {
            return "请先打开「写入最终表格」并填写链接。";
        }

        if (!SheetColumns.TryParse(sheet.NameColumn, out _) ||
            !SheetColumns.TryParse(sheet.TimeColumn, out _))
        {
            return "请先填好姓名列和时间列。";
        }

        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (sheet.LastTimeExportCells.Count == 0)
            {
                return "没有可清空的最终表格数据。";
            }

            if (sheet.LastExportTarget.Length > 0 && sheet.LastExportTarget != ExportTarget(sheet))
            {
                return "当前工作表或列已更改，请切回上次登记的位置再清空。";
            }

            var cells = sheet.LastTimeExportCells
                .Where(item => !item.IsNote)
                .Select(item => new SheetCell(item.Row, item.Column, item.Value))
                .ToList();
            var notes = sheet.LastTimeExportCells
                .Where(item => item.IsNote)
                .Select(item => new SheetNote(item.Row, item.Column, item.Value))
                .ToList();
            await sheetClient.WriteLayoutAsync(
                sheet.TimeSpreadsheetUrl,
                sheet.TimeSheetName,
                cells,
                [],
                notes,
                [],
                cancellationToken).ConfigureAwait(false);
            var forget = sheet.LastTimeExportCallIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            sheet.TimeContributions = sheet.TimeContributions
                .Where(item => item.Target != sheet.LastExportTarget || !forget.Contains(item.CallId.ToString("D")))
                .Concat(sheet.LastReplacedContributions).ToList();
            sheet.LastReplacedContributions = [];
            sheet.LastExportTarget = string.Empty;
            sheet.RegisteredTimeCallIds = sheet.RegisteredTimeCallIds
                .Where(id => !forget.Contains(id))
                .ToList();
            sheet.LastTimeExportCallIds = [];
            sheet.LastTimeExportCells = [];
            sheet.LastTimeExportRows = [];
            await settingsStore.SaveAsync(settings, cancellationToken).ConfigureAwait(false);
            return $"已恢复 {cells.Count} 个登记前的格子。";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await logger.WriteAsync(
                DiagnosticLogLevel.Warning,
                "sheet.time.clear.failed",
                $"最终表格清空失败：{exception.GetType().Name}",
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
            return UserFailure(exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> RefreshCustomNumbersAsync(CancellationToken cancellationToken = default)
    {
        var sheet = settings.SheetSync;
        var live = sheet.DetailEnabled && sheet.DetailCodeEnabled && !string.IsNullOrWhiteSpace(sheet.DetailSpreadsheetUrl)
            ? await PushHistoryAsync(cancellationToken).ConfigureAwait(false)
            : "实时表格这次没有写号码。";

        if (!sheet.TimeEnabled || !sheet.TimeCodeEnabled || string.IsNullOrWhiteSpace(sheet.TimeSpreadsheetUrl))
        {
            return live + "最终表格这次没有写号码。";
        }

        if (!SheetColumns.TryParse(sheet.NameColumn, out var nameColumn) ||
            !SheetColumns.TryParse(sheet.TimeCodeColumn, out var codeColumn) ||
            codeColumn == nameColumn ||
            (SheetColumns.TryParse(sheet.TimeColumn, out var timeColumn) && codeColumn == timeColumn))
        {
            return live + "最终表格的号码列和姓名或时间列撞在一起，没有写。";
        }

        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var grid = await ReadGridAsync(sheet.TimeSpreadsheetUrl, sheet.TimeSheetName, cancellationToken)
                .ConfigureAwait(false);
            var codes = CustomNumberDirectory.Index(sheet.CustomNumbers);
            var cells = new List<SheetCell>();
            for (var row = sheet.StartRow; row <= grid.Count; row++)
            {
                var line = row - 1;
                var name = line >= 0 && line < grid.Count && nameColumn < grid[line].Count
                    ? grid[line][nameColumn]
                    : string.Empty;
                if (CustomNumberDirectory.Key(name).Length == 0)
                {
                    continue;
                }

                if (!codes.TryMatchNameRow(name, out var code))
                {
                    continue;
                }

                cells.Add(new SheetCell(row, codeColumn, code));
            }

            if (cells.Count == 0)
            {
                return live + "最终表格里没有已有的人，号码没有写。";
            }

            await sheetClient.WriteAsync(sheet.TimeSpreadsheetUrl, sheet.TimeSheetName, cells, [], cancellationToken)
                .ConfigureAwait(false);
            return live + "最终表格里已有的人已补上号码，时间格子没有改。";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await logger.WriteAsync(
                DiagnosticLogLevel.Warning,
                "sheet.numbers.failed",
                $"自定义号码没有写进最终表格：{exception.GetType().Name}",
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
            return live + "最终表格这次没有写上。";
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(int Written, bool LinkCannotNote, bool NotesUnread)> WriteTimeAsync(
        IReadOnlyList<AttendanceIntervalRecord> intervals,
        CancellationToken cancellationToken)
    {
        var people = AttendanceSheetRows.BuildTime(intervals);
        var sheet = settings.SheetSync;
        var grid = await ReadGridAsync(sheet.TimeSpreadsheetUrl, sheet.TimeSheetName, cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyDictionary<int, string> existingNotes = new Dictionary<int, string>();
        var replaceNotes = true;
        if (SheetColumns.TryParse(sheet.TimeColumn, out var timeColumn))
        {
            try
            {
                existingNotes = await sheetClient.ReadNotesAsync(
                    sheet.TimeSpreadsheetUrl,
                    sheet.TimeSheetName,
                    timeColumn,
                    sheet.StartRow,
                    Math.Max(sheet.StartRow, grid.Count),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception) when (exception.Message.Contains("未知操作", StringComparison.Ordinal))
            {
                replaceNotes = false;
            }
        }

        var target = ExportTarget(sheet);
        var callIds = intervals.Select(item => item.CallId).Distinct().ToHashSet();
        var current = intervals.GroupBy(item => item.CallId)
            .SelectMany(group => AttendanceSheetRows.BuildTime(group.ToList()).Select(person =>
                new TimeContribution(target, group.Key,
                    CustomNumberDirectory.MergeToken(person.Name, person.StableUiIdentity),
                    person.TotalDuration.Ticks, person.Note))).ToList();
        var prior = sheet.TimeContributions
            .Where(item => item.Target == target && callIds.Contains(item.CallId)).ToList();
        var legacy = sheet.RegisteredTimeCallIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tracked = sheet.TimeContributions.Select(item => item.CallId).ToHashSet();
        var nameColumn = SheetColumns.ParseRequired(sheet.NameColumn);
        var names = people.ToLookup(person => CustomNumberDirectory.MergeToken(person.Name, person.StableUiIdentity));
        // 旧版本没有逐场明细，必须同时核对姓名与该行的上下线备注。
        foreach (var item in current)
        {
            if (!legacy.Contains(item.CallId.ToString("D")) || tracked.Contains(item.CallId)) continue;
            var key = CustomNumberDirectory.Key(names[item.PersonKey].First().Name);
            foreach (var (row, note) in existingNotes)
            {
                if (row < sheet.StartRow || row > grid.Count || grid[row - 1].Count <= nameColumn ||
                    !string.Equals(CustomNumberDirectory.Key(grid[row - 1][nameColumn]), key, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (note.Contains(item.Note, StringComparison.Ordinal))
                {
                    prior.Add(item);
                    break;
                }

                // 旧版在通话中登记时，备注还没有下线时间。用当时保存的基线还原该场的分钟数。
                if (sheet.LastTimeExportCallIds.Count != 1 ||
                    !sheet.LastTimeExportCallIds.Contains(item.CallId.ToString("D"), StringComparer.OrdinalIgnoreCase) ||
                    grid[row - 1].Count <= timeColumn) continue;
                var baseline = sheet.LastTimeExportCells.FirstOrDefault(cell =>
                    !cell.IsNote && cell.Column == timeColumn && cell.Row == row);
                var oldNote = note.Split('\n').LastOrDefault();
                if (baseline is null || string.IsNullOrEmpty(oldNote) ||
                    !oldNote.EndsWith("未下线", StringComparison.Ordinal) ||
                    !item.Note.StartsWith(oldNote[..^3], StringComparison.Ordinal)) continue;
                var delta = TimeSheetPlanner.LeadingMinutes(grid[row - 1][timeColumn]) -
                    TimeSheetPlanner.LeadingMinutes(baseline.Value);
                prior.Add(item with { Ticks = TimeSpan.FromMinutes(Math.Max(0, delta)).Ticks, Note = oldNote });
                break;
            }
        }

        var retained = sheet.TimeContributions.Where(item => item.Target == target && !callIds.Contains(item.CallId))
            .GroupBy(item => item.PersonKey, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Sum(item => item.Ticks), StringComparer.Ordinal);
        var plan = TimeSheetPlanner.Plan(grid, sheet, people, existingNotes, replaceNotes, prior, retained);
        if (plan.Inserts.Any(item => item.BeforeRow <= grid.Count) &&
            sheet.WriteMode.Equals("Link", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("只填链接时不能把下面已有的内容往下移。请改用密钥或脚本。");
        }

        await sheetClient.WriteLayoutAsync(
            sheet.TimeSpreadsheetUrl,
            sheet.TimeSheetName,
            plan.Cells,
            plan.Colors,
            plan.Notes,
            plan.Inserts,
            cancellationToken).ConfigureAwait(false);
        sheet.LastReplacedContributions = prior;
        sheet.LastExportTarget = target;
        sheet.TimeContributions = sheet.TimeContributions
            .Where(item => item.Target != target || !callIds.Contains(item.CallId))
            .Concat(current).ToList();
        sheet.LastTimeExportRows = plan.WrittenRows.Distinct().Order().ToList();
        sheet.LastTimeExportCells = TimeExportLedger.Capture(grid, existingNotes, plan);
        sheet.LastTimeExportCallIds = callIds.Select(id => id.ToString("D")).ToList();
        var known = sheet.RegisteredTimeCallIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var id in sheet.LastTimeExportCallIds)
        {
            if (known.Add(id))
            {
                sheet.RegisteredTimeCallIds.Add(id);
            }
        }

        var written = plan.WrittenRows.Distinct().Count();
        var linkCannotNote = plan.Notes.Count > 0 &&
            sheet.WriteMode.Equals("Link", StringComparison.OrdinalIgnoreCase);
        return (written, linkCannotNote, !replaceNotes);
    }

    private static string ExportTarget(SheetSyncSettings sheet)
    {
        var id = LinkSheetProtocol.TryParseSpreadsheetId(sheet.TimeSpreadsheetUrl, out var parsed)
            ? parsed : sheet.TimeSpreadsheetUrl.Trim();
        return string.Join('|', id, sheet.TimeSheetName.Trim().ToUpperInvariant(),
            sheet.NameColumn.ToUpperInvariant(), sheet.TimeColumn.ToUpperInvariant());
    }

    private async Task WatchLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(settings.SheetSync.IntervalSeconds), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (WatchedCallId is not Guid callId)
            {
                continue;
            }

            try
            {
                await PushCallAsync(callId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal static string UserFailure(Exception exception)
    {
        if (exception is Google.GoogleApiException google)
        {
            var reason = google.Error?.Errors?.FirstOrDefault()?.Reason;
            return (int)google.HttpStatusCode switch
            {
                403 when reason == "accessNotConfigured" => "请在服务账号对应的项目中启用 Google Sheets API。",
                403 when reason is "rateLimitExceeded" or "userRateLimitExceeded" => "请求过于频繁，请稍后重试或调大写入间隔。",
                403 => "Google 拒绝访问，请将这份表格共享给服务账号并授予编辑权限，检查工作表和列保护。",
                404 => "找不到表格，请检查表格链接和服务账号的共享权限。",
                401 => "Google 身份验证失败，请重新选择有效的服务账号 JSON。",
                400 when google.Message.Contains("protected", StringComparison.OrdinalIgnoreCase) => "目标区域受保护，请允许服务账号编辑指定列。",
                400 => "Google 拒绝了表格范围，请检查底部工作表标签、列名和行列数量。",
                429 => "Google 写入额度暂时用尽，请稍后重试或调大写入间隔。",
                _ => $"Google 表格请求失败（HTTP {(int)google.HttpStatusCode}），请稍后重试。"
            };
        }

        if (exception is Google.Apis.Auth.OAuth2.Responses.TokenResponseException)
        {
            return "服务账号认证失败，请检查电脑时间和 JSON 密钥是否有效。";
        }

        if (exception is System.Net.Http.HttpRequestException or TimeoutException or TaskCanceledException)
        {
            return "连接 Google 超时或网络不可用，请检查本机网络和代理后重试。";
        }

        var message = exception.Message;
        return exception is InvalidOperationException &&
               message.Length <= 80 &&
               !message.Contains("http", StringComparison.OrdinalIgnoreCase)
            ? message
            : "表格写入没有成功。";
    }

    private bool CanSync() =>
        settings.SheetSync.Enabled &&
        (settings.SheetSync.DetailEnabled || settings.SheetSync.TimeEnabled);

    private Task<IReadOnlyList<IReadOnlyList<string>>> ReadGridAsync(
        string spreadsheetUrl,
        string sheetName,
        CancellationToken cancellationToken) =>
        sheetClient.ReadAsync(
            spreadsheetUrl,
            sheetName,
            SheetColumns.ReadColumnCount(settings.SheetSync),
            cancellationToken);

    private static HashSet<string> NamesInRange(IReadOnlyList<IReadOnlyList<string>> rows, SheetSyncSettings sheet)
    {
        var column = SheetColumns.ParseRequired(sheet.NameColumn);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var row = sheet.StartRow; row <= rows.Count; row++)
        {
            var line = rows[row - 1];
            if (column >= line.Count)
            {
                continue;
            }

            var key = CustomNumberDirectory.Key(line[column]);
            if (key.Length > 0)
            {
                names.Add(key);
            }
        }

        return names;
    }
}
