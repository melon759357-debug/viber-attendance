using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Services;
using Google.Apis.Sheets.v4;
using Google.Apis.Sheets.v4.Data;
using SheetColorValue = Google.Apis.Sheets.v4.Data.Color;
using ViberAttendance.Core.Configuration;
using ViberAttendance.Core.Contracts;
using ViberAttendance.Core.Sheets;

namespace ViberAttendance.App.Services;

public sealed class GoogleSheetGridClient(AppSettings settings) : ISheetGridClient, IDisposable
{
    public void Dispose() => _service?.Dispose();

    private static readonly Regex SpreadsheetIdPattern = new(
        @"/spreadsheets/d/([A-Za-z0-9_-]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private SheetsService? _service;
    private string? _servicePath;

    public Task<IReadOnlyList<IReadOnlyList<string>>> ReadAsync(
        string spreadsheetUrl,
        string sheetName,
        CancellationToken cancellationToken = default) =>
        ReadAsync(spreadsheetUrl, sheetName, 26, cancellationToken);

    public async Task<IReadOnlyList<IReadOnlyList<string>>> ReadAsync(
        string spreadsheetUrl,
        string sheetName,
        int columnCount,
        CancellationToken cancellationToken = default)
    {
        var service = CreateService();
        var spreadsheetId = ParseSpreadsheetId(spreadsheetUrl);
        var title = await ResolveTitleAsync(service, spreadsheetId, sheetName, cancellationToken).ConfigureAwait(false);
        var end = SheetColumns.Letter(Math.Max(columnCount, 26) - 1);
        var response = await service.Spreadsheets.Values
            .Get(spreadsheetId, $"{Quote(title)}!A:{end}")
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);
        return response.Values?
            .Select(row => (IReadOnlyList<string>)row.Select(value => value?.ToString() ?? string.Empty).ToArray())
            .ToArray() ?? [];
    }

    public Task WriteAsync(
        string spreadsheetUrl,
        string sheetName,
        IReadOnlyList<SheetCell> cells,
        IReadOnlyList<SheetColor> colors,
        CancellationToken cancellationToken = default) =>
        WriteLayoutAsync(spreadsheetUrl, sheetName, cells, colors, [], [], cancellationToken);

    public async Task WriteLayoutAsync(
        string spreadsheetUrl,
        string sheetName,
        IReadOnlyList<SheetCell> cells,
        IReadOnlyList<SheetColor> colors,
        IReadOnlyList<SheetNote> notes,
        IReadOnlyList<SheetInsert> inserts,
        CancellationToken cancellationToken = default)
    {
        if (cells.Count == 0 && colors.Count == 0 && notes.Count == 0 && inserts.Count == 0)
        {
            return;
        }

        var service = CreateService();
        var spreadsheetId = ParseSpreadsheetId(spreadsheetUrl);
        var title = await ResolveTitleAsync(service, spreadsheetId, sheetName, cancellationToken).ConfigureAwait(false);
        int? sheetId = null;
        if (inserts.Count > 0 || notes.Count > 0 || colors.Count > 0)
        {
            var metadata = await service.Spreadsheets.Get(spreadsheetId).ExecuteAsync(cancellationToken).ConfigureAwait(false);
            sheetId = metadata.Sheets
                .First(sheet => sheet.Properties.Title.Equals(title, StringComparison.Ordinal))
                .Properties.SheetId;
        }

        if (inserts.Count > 0)
        {
            var requests = inserts
                .Where(item => item.Count > 0 && item.BeforeRow > 0)
                .OrderByDescending(item => item.BeforeRow)
                .Select(item => new Request
                {
                    InsertDimension = new InsertDimensionRequest
                    {
                        Range = new DimensionRange
                        {
                            SheetId = sheetId,
                            Dimension = "ROWS",
                            StartIndex = item.BeforeRow - 1,
                            EndIndex = item.BeforeRow - 1 + item.Count
                        },
                        InheritFromBefore = item.BeforeRow > 1
                    }
                })
                .ToList();
            if (requests.Count > 0)
            {
                await service.Spreadsheets
                    .BatchUpdate(new BatchUpdateSpreadsheetRequest { Requests = requests }, spreadsheetId)
                    .ExecuteAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        if (cells.Count > 0)
        {
            var body = new BatchUpdateValuesRequest
            {
                ValueInputOption = "RAW",
                Data = cells.Select(cell => new ValueRange
                {
                    Range = SheetColumns.Cell(title, cell.Row, cell.Column),
                    Values = new List<IList<object>> { new List<object> { cell.Value } }
                }).ToList()
            };
            await service.Spreadsheets.Values
                .BatchUpdate(body, spreadsheetId)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var formatRequests = new List<Request>();
        foreach (var note in notes)
        {
            formatRequests.Add(new Request
            {
                UpdateCells = new UpdateCellsRequest
                {
                    Range = new GridRange
                    {
                        SheetId = sheetId,
                        StartRowIndex = note.Row - 1,
                        EndRowIndex = note.Row,
                        StartColumnIndex = note.Column,
                        EndColumnIndex = note.Column + 1
                    },
                    Rows = [new RowData { Values = [new CellData { Note = note.Text }] }],
                    Fields = "note"
                }
            });
        }

        foreach (var color in colors)
        {
            formatRequests.Add(new Request
            {
                RepeatCell = new RepeatCellRequest
                {
                    Range = new GridRange
                    {
                        SheetId = sheetId,
                        StartRowIndex = color.Row - 1,
                        EndRowIndex = color.Row,
                        StartColumnIndex = color.Column,
                        EndColumnIndex = color.Column + 1
                    },
                    Cell = new CellData
                    {
                        UserEnteredFormat = new CellFormat
                        {
                            BackgroundColor = ParseColor(color.Hex),
                            NumberFormat = new NumberFormat { Type = "TEXT" }
                        }
                    },
                    Fields = "userEnteredFormat.backgroundColor,userEnteredFormat.numberFormat"
                }
            });
        }

        if (formatRequests.Count > 0)
        {
            await service.Spreadsheets
                .BatchUpdate(new BatchUpdateSpreadsheetRequest { Requests = formatRequests }, spreadsheetId)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyDictionary<int, string>> ReadNotesAsync(
        string spreadsheetUrl,
        string sheetName,
        int column,
        int startRow,
        int endRow,
        CancellationToken cancellationToken = default)
    {
        if (endRow < startRow)
        {
            return new Dictionary<int, string>();
        }

        var service = CreateService();
        var spreadsheetId = ParseSpreadsheetId(spreadsheetUrl);
        var title = await ResolveTitleAsync(service, spreadsheetId, sheetName, cancellationToken).ConfigureAwait(false);
        var letter = SheetColumns.Letter(column);
        var request = service.Spreadsheets.Get(spreadsheetId);
        request.Ranges = $"{Quote(title)}!{letter}{startRow}:{letter}{endRow}";
        request.IncludeGridData = true;
        request.Fields = "sheets(properties(title),data(rowData(values(note))))";
        var metadata = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        var notes = new Dictionary<int, string>();
        var sheet = metadata.Sheets?.FirstOrDefault(item =>
            item.Properties?.Title != null &&
            item.Properties.Title.Equals(title, StringComparison.Ordinal));
        sheet ??= metadata.Sheets?.FirstOrDefault(item => item.Data?.FirstOrDefault()?.RowData is { Count: > 0 });
        var rows = sheet?.Data?.FirstOrDefault()?.RowData;
        if (rows is null)
        {
            return notes;
        }

        for (var index = 0; index < rows.Count; index++)
        {
            var text = rows[index].Values?.FirstOrDefault()?.Note;
            if (!string.IsNullOrWhiteSpace(text))
            {
                notes[startRow + index] = text;
            }
        }

        return notes;
    }

    private SheetsService CreateService()
    {
        var path = settings.SheetSync.ServiceAccountJsonPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new InvalidOperationException("未配置可用的服务账号密钥。");
        }

        if (_service is not null && string.Equals(_servicePath, path, StringComparison.OrdinalIgnoreCase))
        {
            return _service;
        }

        var credential = CredentialFactory.FromFile<ServiceAccountCredential>(path)
            .ToGoogleCredential()
            .CreateScoped(SheetsService.Scope.Spreadsheets);
        var replacement = new SheetsService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = "ViberAttendance"
        });
        var previous = _service;
        _service = replacement;
        _servicePath = path;
        previous?.Dispose();
        return _service;
    }

    private static async Task<string> ResolveTitleAsync(
        SheetsService service,
        string spreadsheetId,
        string sheetName,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(sheetName))
        {
            return sheetName;
        }

        var metadata = await service.Spreadsheets.Get(spreadsheetId).ExecuteAsync(cancellationToken).ConfigureAwait(false);
        return metadata.Sheets.First().Properties.Title;
    }

    private static string ParseSpreadsheetId(string url)
    {
        var match = SpreadsheetIdPattern.Match(url);
        if (!match.Success)
        {
            throw new InvalidOperationException("表格链接不正确。");
        }

        return match.Groups[1].Value;
    }

    private static string Quote(string sheetName) =>
        $"'{sheetName.Replace("'", "''", StringComparison.Ordinal)}'";

    private static SheetColorValue ParseColor(string hex)
    {
        var text = hex.Trim().TrimStart('#');
        if (text.Length != 6 || !int.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var packed))
        {
            packed = 0xE53935;
        }

        return new SheetColorValue
        {
            Red = ((packed >> 16) & 0xFF) / 255f,
            Green = ((packed >> 8) & 0xFF) / 255f,
            Blue = (packed & 0xFF) / 255f
        };
    }
}
