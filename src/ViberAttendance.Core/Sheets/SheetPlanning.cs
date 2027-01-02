using System.Globalization;
using System.Text.RegularExpressions;
using ViberAttendance.Core.Configuration;
using ViberAttendance.Core.Models;

namespace ViberAttendance.Core.Sheets;

public sealed record SheetCell(int Row, int Column, string Value);

public sealed record SheetColor(int Row, int Column, string Hex);

public sealed record SheetNote(int Row, int Column, string Text);

public sealed record SheetInsert(int BeforeRow, int Count);

public sealed record DetailSheetPlan(
    IReadOnlyList<SheetCell> Cells,
    IReadOnlyList<SheetInsert> Inserts);

public sealed record DetailSheetPerson(
    string RecordId,
    string Name,
    string OnlineText,
    string OfflineText,
    string Status,
    string DurationText,
    string? StableUiIdentity = null);

public sealed record TimeSheetPerson(
    string Name,
    DateTimeOffset FirstOnlineLocal,
    TimeSpan TotalDuration,
    string Note,
    string? StableUiIdentity = null);

public sealed record TimeSheetPlan(
    IReadOnlyList<SheetCell> Cells,
    IReadOnlyList<SheetColor> Colors,
    IReadOnlyList<SheetNote> Notes,
    IReadOnlyList<SheetInsert> Inserts,
    IReadOnlyList<int> WrittenRows);

public static class AttendanceSheetRows
{
    public static IReadOnlyList<DetailSheetPerson> BuildDetail(
        Guid callId,
        IReadOnlyList<AttendanceIntervalRecord> intervals) =>
        Group(intervals).Select(group =>
        {
            var online = group.Min(item => item.OnlineAtUtc ?? item.FirstSeenAtUtc);
            var offline = group
                .Select(item => item.OfflineAtUtc)
                .Where(item => item is not null)
                .Select(item => item!.Value)
                .DefaultIfEmpty(online)
                .Max();
            var status = StatusOf(group);
            var identity = group
                .Select(item => item.StableUiIdentity)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            return new DetailSheetPerson(
                $"{callId:N}:{group.Key:N}",
                group.First().DisplayName,
                FormatClock(online),
                status == OnlineStatus ? string.Empty : FormatClock(offline),
                status,
                FormatMinutes(TimeSpan.FromTicks(group.Sum(item => Math.Max(0, item.Duration.Ticks)))),
                identity);
        }).ToArray();

    public static IReadOnlyList<TimeSheetPerson> BuildTime(IReadOnlyList<AttendanceIntervalRecord> intervals) =>
        Group(intervals).Select(group =>
        {
            var ordered = group.OrderBy(item => item.OnlineAtUtc ?? item.FirstSeenAtUtc).ToArray();
            var first = ordered[0].OnlineAtUtc ?? ordered[0].FirstSeenAtUtc;
            var identity = ordered
                .Select(item => item.StableUiIdentity)
                .LastOrDefault(value => !string.IsNullOrWhiteSpace(value));
            return new TimeSheetPerson(
                ordered[^1].DisplayName,
                first.ToLocalTime(),
                TimeSpan.FromTicks(ordered.Sum(item => Math.Max(0, item.Duration.Ticks))),
                FormatNote(ordered),
                identity);
        }).ToArray();

    public static string FormatTimeCell(TimeSheetPerson person, TimeMarkScheme scheme)
    {
        var (symbol, _) = scheme.Resolve(person.TotalDuration);
        var minutes = (int)Math.Floor(Math.Max(0, person.TotalDuration.TotalMinutes));
        var text = string.Create(
            CultureInfo.InvariantCulture,
            $"{person.FirstOnlineLocal:M/d} {symbol} {minutes}分钟");
        if (!string.IsNullOrWhiteSpace(scheme.Suffix))
        {
            text = $"{text} {scheme.Suffix.Trim()}";
        }

        if (!string.IsNullOrWhiteSpace(scheme.PrefixText) && minutes >= scheme.PrefixMinimumMinutes)
        {
            text = $"{scheme.PrefixText.Trim()} {text}";
        }

        return text;
    }

    private static string FormatNote(IReadOnlyList<AttendanceIntervalRecord> segments) =>
        string.Join("；", segments.Select(segment =>
        {
            var online = (segment.OnlineAtUtc ?? segment.FirstSeenAtUtc).ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
            var interrupted = segment.Status == UserFacingStatuses.InterruptedStatus;
            var offline = segment.OfflineAtUtc is DateTimeOffset value
                ? value.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)
                : "未下线";
            return interrupted
                ? $"上线 {online} 下线 {offline} 程序中断"
                : $"上线 {online} 下线 {offline}";
        }));

    private const string OnlineStatus = "entrar en línea";
    private const string OfflineStatus = "desconectado";

    private static string StatusOf(IGrouping<Guid, AttendanceIntervalRecord> group)
    {
        if (group.Any(item => item.Status is "Online" or "CandidateOffline"))
        {
            return OnlineStatus;
        }

        return group.Any(item => item.Status == UserFacingStatuses.InterruptedStatus)
            ? "程序中断"
            : OfflineStatus;
    }

    private static IEnumerable<IGrouping<Guid, AttendanceIntervalRecord>> Group(
        IReadOnlyList<AttendanceIntervalRecord> intervals) =>
        intervals.GroupBy(item => item.MemberId);

    private static string FormatClock(DateTimeOffset value) =>
        value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public static IReadOnlyList<DetailSheetPerson> CollapseByName(IReadOnlyList<DetailSheetPerson> people)
    {
        var merged = new List<DetailSheetPerson>();
        var indexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        var unique = 0;
        foreach (var person in people)
        {
            var key = CustomNumberDirectory.MergeToken(person.Name, person.StableUiIdentity);
            if (key.Length == 0)
            {
                key = "\u0000" + (unique++).ToString(CultureInfo.InvariantCulture);
            }

            if (!indexByKey.TryGetValue(key, out var index))
            {
                indexByKey[key] = merged.Count;
                merged.Add(person);
                continue;
            }

            var current = merged[index];
            var minutes = ReadMinutes(current.DurationText) + ReadMinutes(person.DurationText);
            merged[index] = current with
            {
                DurationText = minutes.ToString(CultureInfo.InvariantCulture) + "分钟"
            };
        }

        return merged;
    }

    private static string FormatMinutes(TimeSpan value)
    {
        var minutes = (int)Math.Floor(Math.Max(0, value.TotalMinutes));
        return minutes.ToString(CultureInfo.InvariantCulture) + "分钟";
    }

    private static int ReadMinutes(string text)
    {
        var digits = text.Trim();
        var end = 0;
        while (end < digits.Length && digits[end] is >= '0' and <= '9')
        {
            end++;
        }

        return end > 0 && int.TryParse(digits[..end], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            ? minutes
            : 0;
    }
}

public readonly record struct DetailSheetColumns(
    int Name,
    int Online,
    int Offline,
    int Status,
    int Duration,
    int? Code = null)
{
    public static DetailSheetColumns Default { get; } = new(0, 1, 2, 3, 4);

    public static DetailSheetColumns From(SheetSyncSettings settings)
    {
        var name = SheetColumns.ParseRequired(settings.DetailNameColumn);
        var online = SheetColumns.ParseRequired(settings.DetailOnlineColumn);
        var offline = SheetColumns.ParseRequired(settings.DetailOfflineColumn);
        var status = SheetColumns.ParseRequired(settings.DetailStatusColumn);
        var duration = SheetColumns.ParseRequired(settings.DetailDurationColumn);
        int? code = null;
        if (settings.DetailCodeEnabled &&
            SheetColumns.TryParse(settings.DetailCodeColumn, out var parsed) &&
            parsed != name &&
            parsed != online &&
            parsed != offline &&
            parsed != status &&
            parsed != duration)
        {
            code = parsed;
        }

        return new(name, online, offline, status, duration, code);
    }
}

public static class DetailSheetPlanner
{
    public static DetailSheetPlan Plan(
        IReadOnlyList<IReadOnlyList<string>> rows,
        IReadOnlyList<DetailSheetPerson> people) =>
        Plan(rows, people, DetailSheetColumns.Default);

    public static DetailSheetPlan Plan(
        IReadOnlyList<IReadOnlyList<string>> rows,
        IReadOnlyList<DetailSheetPerson> people,
        DetailSheetColumns columns,
        CustomNumberIndex? codes = null)
    {
        var headers = new List<(int Column, string Text)>
        {
            (columns.Name, "姓名"),
            (columns.Online, "上线时间"),
            (columns.Offline, "下线时间"),
            (columns.Status, "当前状态"),
            (columns.Duration, "累计时长")
        };
        if (columns.Code is int headerColumn)
        {
            headers.Add((headerColumn, "自定义号码"));
        }
        var cells = new List<SheetCell>();
        var hasHeader = rows.Count > 0 && Cell(rows, 0, columns.Name).Trim() == "姓名";
        var writeHeader = !hasHeader && (rows.Count == 0 || headers.All(h => string.IsNullOrWhiteSpace(Cell(rows, 0, h.Column))));
        if (writeHeader)
        {
            var written = new HashSet<int>();
            foreach (var (column, text) in headers)
            {
                if (written.Add(column))
                {
                    cells.Add(new SheetCell(1, column, text));
                }
            }
        }
        else if (hasHeader && columns.Code is int codeColumn && string.IsNullOrWhiteSpace(Cell(rows, 0, codeColumn)))
        {
            cells.Add(new SheetCell(1, codeColumn, "自定义号码"));
        }

        var cursor = writeHeader || hasHeader ? 2 : 1;
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var sharedRows = new SheetRowPool();
        var collapsed = AttendanceSheetRows.CollapseByName(people);
        var sharedNames = CustomNumberDirectory.SharedNameKeys(collapsed.Select(person => person.Name));
        for (var index = cursor - 1; index < rows.Count; index++)
        {
            var rowNumber = index + 1;
            var name = Cell(rows, index, columns.Name);
            if (!string.IsNullOrWhiteSpace(name))
            {
                cursor = rowNumber + 1;
            }
            var key = CustomNumberDirectory.Key(name);
            if (key.Length == 0)
            {
                continue;
            }

            if (sharedNames.Contains(key))
            {
                var existingCode = columns.Code is int existingCodeColumn ? Cell(rows, index, existingCodeColumn) : string.Empty;
                sharedRows.Add(key, rowNumber, existingCode);
            }
            else
            {
                byName.TryAdd(key, rowNumber);
            }
        }

        var appends = 0;
        foreach (var person in collapsed)
        {
            var key = CustomNumberDirectory.Key(person.Name);
            var personCode = CustomNumberDirectory.Find(codes, person.Name, person.StableUiIdentity);
            int row;
            if (key.Length > 0 && !sharedNames.Contains(key) && byName.TryGetValue(key, out var existing))
            {
                row = existing;
            }
            else if (key.Length > 0 && sharedNames.Contains(key) &&
                     sharedRows.TryTake(key, columns.Code is null ? string.Empty : personCode, out var claimed))
            {
                row = claimed;
            }
            else
            {
                row = cursor++;
                if (key.Length > 0 && !sharedNames.Contains(key))
                {
                    byName[key] = row;
                }
            }

            if (row > rows.Count)
            {
                appends++;
            }

            cells.Add(new SheetCell(row, columns.Name, person.Name));
            cells.Add(new SheetCell(row, columns.Online, person.OnlineText));
            cells.Add(new SheetCell(row, columns.Offline, person.OfflineText));
            cells.Add(new SheetCell(row, columns.Status, person.Status));
            cells.Add(new SheetCell(row, columns.Duration, person.DurationText));
            if (columns.Code is int codeColumn)
            {
                if (personCode.Length > 0 || string.IsNullOrWhiteSpace(Cell(rows, row - 1, codeColumn)))
                {
                    cells.Add(new SheetCell(row, codeColumn, personCode));
                }
            }
        }

        var inserts = appends == 0
            ? Array.Empty<SheetInsert>()
            : new[] { new SheetInsert(rows.Count + 1, appends) };
        return new DetailSheetPlan(cells, inserts);
    }

    private static string Cell(IReadOnlyList<IReadOnlyList<string>> rows, int row, int column) =>
        row < rows.Count && column < rows[row].Count ? rows[row][column] : string.Empty;
}

file sealed class SheetRowPool
{
    private readonly List<(string Name, int Row, string Code)> _rows = [];
    private readonly HashSet<int> _taken = [];

    public void Add(string nameKey, int row, string? code) =>
        _rows.Add((nameKey, row, code?.Trim() ?? string.Empty));

    public bool TryTake(string nameKey, string? code, out int row)
    {
        var wanted = code?.Trim() ?? string.Empty;
        foreach (var slot in _rows)
        {
            if (_taken.Contains(slot.Row) ||
                !slot.Name.Equals(nameKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var sameCode = wanted.Length > 0 && slot.Code.Equals(wanted, StringComparison.Ordinal);
            var bothEmpty = wanted.Length == 0 && slot.Code.Length == 0;
            if (!sameCode && !bothEmpty)
            {
                continue;
            }

            _taken.Add(slot.Row);
            row = slot.Row;
            return true;
        }

        row = 0;
        return false;
    }
}

public sealed record TimeContribution(string Target, Guid CallId, string PersonKey, long Ticks, string Note);

public static class TimeSheetPlanner
{
    public static TimeSheetPlan Plan(
        IReadOnlyList<IReadOnlyList<string>> rows,
        SheetSyncSettings settings,
        IReadOnlyList<TimeSheetPerson> source,
        IReadOnlyDictionary<int, string>? existingNotes = null,
        bool replaceExistingNotes = true,
        IReadOnlyList<TimeContribution>? previousCalls = null,
        IReadOnlyDictionary<string, long>? retainedTicks = null)
    {
        var people = Collapse(source);
        var sharedNames = CustomNumberDirectory.SharedNameKeys(people.Select(person => person.Name));
        var scheme = settings.ActiveScheme();
        var nameColumn = SheetColumns.ParseRequired(settings.NameColumn);
        var timeColumn = SheetColumns.ParseRequired(settings.TimeColumn);
        int? codeColumn = settings.TimeCodeEnabled &&
            SheetColumns.TryParse(settings.TimeCodeColumn, out var parsedCode) &&
            parsedCode != nameColumn &&
            parsedCode != timeColumn
            ? parsedCode
            : null;
        var codes = CustomNumberDirectory.Index(settings.CustomNumbers);
        var cells = new List<SheetCell>();
        var colors = new List<SheetColor>();
        var notes = new List<SheetNote>();
        var writtenRows = new List<int>();
        var blanks = new List<int>();
        var used = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var sharedRows = new SheetRowPool();
        var barrier = int.MaxValue;
        for (var row = Math.Max(1, settings.StartRow); row <= rows.Count; row++)
        {
            var key = CustomNumberDirectory.Key(Cell(rows, row - 1, nameColumn));
            if (key.Length == 0)
            {
                if (barrier == int.MaxValue)
                {
                    blanks.Add(row);
                }

                continue;
            }

            var matchesPeople = people.Any(person =>
                string.Equals(CustomNumberDirectory.Key(person.Name), key, StringComparison.OrdinalIgnoreCase));
            if (!sharedNames.Contains(key) && matchesPeople)
            {
                used.TryAdd(key, row);
                continue;
            }

            if (sharedNames.Contains(key) && matchesPeople)
            {
                var existingCode = codeColumn is int column ? Cell(rows, row - 1, column) : string.Empty;
                sharedRows.Add(key, row, existingCode);
                continue;
            }

            if (barrier == int.MaxValue)
            {
                barrier = row;
            }
        }

        var pending = new List<TimeSheetPerson>();
        foreach (var person in people)
        {
            var key = CustomNumberDirectory.Key(person.Name);
            var personCode = CustomNumberDirectory.Find(codes, person.Name, person.StableUiIdentity);
            if (key.Length > 0 && !sharedNames.Contains(key) && used.TryGetValue(key, out var existing))
            {
                WritePerson(existing, person, isNew: false);
                continue;
            }

            if (key.Length > 0 && sharedNames.Contains(key) &&
                sharedRows.TryTake(key, codeColumn is null ? string.Empty : personCode, out var claimed))
            {
                WritePerson(claimed, person, isNew: false);
                continue;
            }

            if (blanks.Count > 0)
            {
                var row = blanks[0];
                blanks.RemoveAt(0);
                if (key.Length > 0)
                {
                    used[key] = row;
                }

                WritePerson(row, person, isNew: true);
                continue;
            }

            pending.Add(person);
        }

        var inserts = new List<SheetInsert>();
        if (pending.Count > 0)
        {
            var at = barrier == int.MaxValue
                ? Math.Max(settings.StartRow, rows.Count + 1)
                : barrier;
            inserts.Add(new SheetInsert(at, pending.Count));
            Shift(at, pending.Count);
            for (var index = 0; index < pending.Count; index++)
            {
                WritePerson(at + index, pending[index], isNew: true);
            }
        }

        return new TimeSheetPlan(cells, colors, notes, inserts, writtenRows);

        void WritePerson(int row, TimeSheetPerson person, bool isNew)
        {
            if (isNew)
            {
                cells.Add(new SheetCell(row, nameColumn, person.Name));
            }

            var existingText = isNew ? string.Empty : Cell(rows, row - 1, timeColumn);
            var added = (int)Math.Floor(Math.Max(0, person.TotalDuration.TotalMinutes));
            var already = isNew ? 0 : LeadingMinutes(existingText);
            var previous = !isNew && existingNotes is not null && existingNotes.TryGetValue(row, out var note)
                ? note
                : string.Empty;
            if (!isNew && previousCalls is not null)
            {
                var personKey = CustomNumberDirectory.MergeToken(person.Name, person.StableUiIdentity);
                var prior = previousCalls.Where(item => item.PersonKey == personKey).ToList();
                // 保留未选场次不足一分钟的余数，避免分批、全选交替登记时出现舍入差异。
                var carry = !string.IsNullOrWhiteSpace(existingText) && retainedTicks is not null && retainedTicks.TryGetValue(personKey, out var ticks)
                    ? ticks % TimeSpan.TicksPerMinute : 0;
                added = (int)((person.TotalDuration.Ticks + carry) / TimeSpan.TicksPerMinute);
                var subtract = (prior.Sum(item => item.Ticks) + carry) / TimeSpan.TicksPerMinute;
                already = (int)Math.Max(0, already - subtract);
                foreach (var item in prior)
                {
                    if (item.Note.Length == 0) continue;
                    foreach (var segment in item.Note.Split('；', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var index = previous.LastIndexOf(segment, StringComparison.Ordinal);
                        if (index < 0) continue;
                        var end = index + segment.Length;
                        if (index > 0 && previous[index - 1] is not ('；' or '\n')) continue;
                        if (end < previous.Length && previous[end] is not ('；' or '\n' or '\r')) continue;
                        if (end < previous.Length) end += previous[end] == '\r' && end + 1 < previous.Length && previous[end + 1] == '\n' ? 2 : 1;
                        else if (index > 0) index--;
                        previous = previous.Remove(index, end - index);
                    }
                }
            }

            var total = TimeSpan.FromMinutes(already + added);
            var shown = person with
            {
                TotalDuration = total,
                FirstOnlineLocal = isNew ? person.FirstOnlineLocal : KeepDate(existingText, person.FirstOnlineLocal)
            };
            cells.Add(new SheetCell(row, timeColumn, AttendanceSheetRows.FormatTimeCell(shown, scheme)));
            colors.Add(new SheetColor(row, timeColumn, scheme.Resolve(total).Color));
            if (isNew || replaceExistingNotes)
            {
                var combined = string.IsNullOrWhiteSpace(previous)
                    ? person.Note
                    : string.IsNullOrWhiteSpace(person.Note) ? previous : previous + "\n" + person.Note;
                if (!string.IsNullOrWhiteSpace(combined))
                {
                    notes.Add(new SheetNote(row, timeColumn, combined));
                }
            }

            if (codeColumn is int column)
            {
                var code = CustomNumberDirectory.Find(codes, person.Name, person.StableUiIdentity);
                if (code.Length > 0 || string.IsNullOrWhiteSpace(Cell(rows, row - 1, column)))
                {
                    cells.Add(new SheetCell(row, column, code));
                }
            }

            writtenRows.Add(row);
        }

        void Shift(int at, int count)
        {
            for (var index = 0; index < cells.Count; index++)
            {
                if (cells[index].Row >= at)
                {
                    cells[index] = cells[index] with { Row = cells[index].Row + count };
                }
            }

            for (var index = 0; index < colors.Count; index++)
            {
                if (colors[index].Row >= at)
                {
                    colors[index] = colors[index] with { Row = colors[index].Row + count };
                }
            }

            for (var index = 0; index < notes.Count; index++)
            {
                if (notes[index].Row >= at)
                {
                    notes[index] = notes[index] with { Row = notes[index].Row + count };
                }
            }

            for (var index = 0; index < writtenRows.Count; index++)
            {
                if (writtenRows[index] >= at)
                {
                    writtenRows[index] += count;
                }
            }
        }
    }

    private static List<TimeSheetPerson> Collapse(IReadOnlyList<TimeSheetPerson> people)
    {
        var order = new List<string>();
        var merged = new Dictionary<string, TimeSheetPerson>(StringComparer.Ordinal);
        var unique = 0;
        foreach (var person in people)
        {
            var key = CustomNumberDirectory.MergeToken(person.Name, person.StableUiIdentity);
            if (key.Length == 0)
            {
                key = "\u0000" + (unique++).ToString(CultureInfo.InvariantCulture);
            }

            if (!merged.TryGetValue(key, out var current))
            {
                order.Add(key);
                merged[key] = person;
                continue;
            }

            merged[key] = current with
            {
                FirstOnlineLocal = current.FirstOnlineLocal <= person.FirstOnlineLocal
                    ? current.FirstOnlineLocal
                    : person.FirstOnlineLocal,
                TotalDuration = current.TotalDuration + person.TotalDuration,
                Note = string.IsNullOrWhiteSpace(current.Note)
                    ? person.Note
                    : string.IsNullOrWhiteSpace(person.Note) ? current.Note : current.Note + "\n" + person.Note
            };
        }

        return order.Select(key => merged[key]).ToList();
    }

    private static readonly Regex DateInCell = new(@"(?<!\d)(\d{1,2})/(\d{1,2})(?!\d)", RegexOptions.CultureInvariant);

    private static DateTimeOffset KeepDate(string existing, DateTimeOffset fallback)
    {
        var match = DateInCell.Match(existing);
        if (!match.Success ||
            !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var month) ||
            !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var day))
        {
            return fallback;
        }

        try
        {
            return new DateTimeOffset(fallback.Year, month, day, 0, 0, 0, fallback.Offset);
        }
        catch (ArgumentOutOfRangeException)
        {
            return fallback;
        }
    }

    public static int LeadingMinutes(string text)
    {
        var marker = text.IndexOf("分钟", StringComparison.Ordinal);
        if (marker <= 0)
        {
            return 0;
        }

        var start = marker;
        while (start > 0 && text[start - 1] is >= '0' and <= '9')
        {
            start--;
        }

        return start < marker && int.TryParse(text[start..marker], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            ? minutes
            : 0;
    }

    private static string Cell(IReadOnlyList<IReadOnlyList<string>> rows, int row, int column) =>
        row >= 0 && row < rows.Count && column < rows[row].Count ? rows[row][column] : string.Empty;
}

public sealed class TimeCellSnapshot
{
    public int Row { get; set; }
    public int Column { get; set; }
    public string Value { get; set; } = string.Empty;
    public bool IsNote { get; set; }
}

public static class TimeExportLedger
{
    public static IReadOnlyList<Guid> Unseen(IReadOnlyCollection<Guid> requested, IEnumerable<string>? registered)
    {
        var known = new HashSet<string>(registered ?? [], StringComparer.OrdinalIgnoreCase);
        return requested
            .Where(id => id != Guid.Empty && !known.Contains(id.ToString("D")))
            .Distinct()
            .ToList();
    }

    public static List<TimeCellSnapshot> Capture(
        IReadOnlyList<IReadOnlyList<string>> rows,
        IReadOnlyDictionary<int, string>? notes,
        TimeSheetPlan plan)
    {
        var snapshots = new List<TimeCellSnapshot>();
        foreach (var cell in plan.Cells)
        {
            snapshots.Add(new TimeCellSnapshot
            {
                Row = cell.Row,
                Column = cell.Column,
                Value = Previous(rows, notes, plan, cell.Row, cell.Column, note: false)
            });
        }

        foreach (var note in plan.Notes)
        {
            snapshots.Add(new TimeCellSnapshot
            {
                Row = note.Row,
                Column = note.Column,
                IsNote = true,
                Value = Previous(rows, notes, plan, note.Row, note.Column, note: true)
            });
        }

        return snapshots;
    }

    private static string Previous(
        IReadOnlyList<IReadOnlyList<string>> rows,
        IReadOnlyDictionary<int, string>? notes,
        TimeSheetPlan plan,
        int row,
        int column,
        bool note)
    {
        if (plan.Inserts.Any(item => row >= item.BeforeRow && row < item.BeforeRow + item.Count))
        {
            return string.Empty;
        }

        var original = row - plan.Inserts.Where(item => item.BeforeRow <= row).Sum(item => item.Count);
        if (note)
        {
            return notes is not null && notes.TryGetValue(original, out var text) ? text : string.Empty;
        }

        return original >= 1 && original - 1 < rows.Count && column >= 0 && column < rows[original - 1].Count
            ? rows[original - 1][column]
            : string.Empty;
    }
}
