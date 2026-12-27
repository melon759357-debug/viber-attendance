using ViberAttendance.Core.Configuration;
using ViberAttendance.Core.Contracts;
using ViberAttendance.Core.Sheets;

namespace ViberAttendance.App.Services;

public sealed class SheetGridClientRouter(
    AppSettings settings,
    GoogleSheetGridClient keyedClient,
    ScriptSheetGridClient scriptClient,
    LinkSheetGridClient linkClient) : ISheetGridClient
{
    public Task<IReadOnlyList<IReadOnlyList<string>>> ReadAsync(
        string spreadsheetUrl,
        string sheetName,
        CancellationToken cancellationToken = default) =>
        Client.ReadAsync(spreadsheetUrl, sheetName, cancellationToken);

    public Task<IReadOnlyList<IReadOnlyList<string>>> ReadAsync(
        string spreadsheetUrl,
        string sheetName,
        int columnCount,
        CancellationToken cancellationToken = default) =>
        Client.ReadAsync(spreadsheetUrl, sheetName, columnCount, cancellationToken);

    public Task WriteAsync(
        string spreadsheetUrl,
        string sheetName,
        IReadOnlyList<SheetCell> cells,
        IReadOnlyList<SheetColor> colors,
        CancellationToken cancellationToken = default) =>
        Client.WriteAsync(spreadsheetUrl, sheetName, cells, colors, cancellationToken);

    public Task WriteLayoutAsync(
        string spreadsheetUrl,
        string sheetName,
        IReadOnlyList<SheetCell> cells,
        IReadOnlyList<SheetColor> colors,
        IReadOnlyList<SheetNote> notes,
        IReadOnlyList<SheetInsert> inserts,
        CancellationToken cancellationToken = default) =>
        Client.WriteLayoutAsync(spreadsheetUrl, sheetName, cells, colors, notes, inserts, cancellationToken);

    public Task<IReadOnlyDictionary<int, string>> ReadNotesAsync(
        string spreadsheetUrl,
        string sheetName,
        int column,
        int startRow,
        int endRow,
        CancellationToken cancellationToken = default) =>
        Client.ReadNotesAsync(spreadsheetUrl, sheetName, column, startRow, endRow, cancellationToken);

    private ISheetGridClient Client => settings.SheetSync.WriteMode.ToUpperInvariant() switch
    {
        "SCRIPT" => scriptClient,
        "LINK" => linkClient,
        _ => keyedClient
    };
}
