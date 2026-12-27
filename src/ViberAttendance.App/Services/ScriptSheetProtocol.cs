using System.Text.Json;
using System.Text.RegularExpressions;
using ViberAttendance.Core.Sheets;

namespace ViberAttendance.App.Services;

public static partial class ScriptSheetProtocol
{
    public const string AppsScript = """
        function doPost(e) {
          var lock = LockService.getScriptLock();
          lock.waitLock(20000);
          try {
            var body = JSON.parse(e.postData.contents);
            var spreadsheet = SpreadsheetApp.openByUrl(body.spreadsheetUrl);
            var sheet = body.sheetName
              ? spreadsheet.getSheetByName(body.sheetName)
              : spreadsheet.getSheets()[0];
            if (!sheet) {
              return respond_({ ok: false, error: "找不到工作表" });
            }
            if (body.action === "read") {
              return respond_({ ok: true, rows: readRows_(sheet, body.endColumn) });
            }
            if (body.action === "readNotes") {
              var noteColumn = (Number(body.column) || 0) + 1;
              var noteStart = Math.max(1, Number(body.startRow) || 1);
              var noteEnd = Math.max(noteStart, Number(body.endRow) || noteStart);
              var noteValues = sheet.getRange(noteStart, noteColumn, noteEnd - noteStart + 1, 1).getNotes();
              var noteRows = [];
              for (var noteIndex = 0; noteIndex < noteValues.length; noteIndex++) {
                var noteText = noteValues[noteIndex][0] ? String(noteValues[noteIndex][0]) : "";
                if (noteText) {
                  noteRows.push({ row: noteStart + noteIndex, text: noteText });
                }
              }
              return respond_({ ok: true, notes: noteRows });
            }
            if (body.action === "write") {
              var inserts = body.inserts || [];
              inserts.sort(function (left, right) { return right.beforeRow - left.beforeRow; });
              for (var k = 0; k < inserts.length; k++) {
                var count = Number(inserts[k].count) || 0;
                var beforeRow = Number(inserts[k].beforeRow) || 0;
                if (count > 0 && beforeRow > 0) {
                  sheet.insertRows(beforeRow, count);
                }
              }
              var cells = body.cells || [];
              for (var i = 0; i < cells.length; i++) {
                var value = asPlainText_(cells[i].value);
                var cell = sheet.getRange(cells[i].row, cells[i].column + 1);
                cell.setNumberFormat("@");
                cell.setValue(value);
              }
              var colors = body.colors || [];
              for (var j = 0; j < colors.length; j++) {
                var hex = String(colors[j].hex || "");
                if (!/^#[0-9A-Fa-f]{6}$/.test(hex)) {
                  continue;
                }
                sheet.getRange(colors[j].row, colors[j].column + 1).setBackground(hex);
              }
              var notes = body.notes || [];
              for (var n = 0; n < notes.length; n++) {
                sheet.getRange(notes[n].row, notes[n].column + 1).setNote(String(notes[n].text || ""));
              }
              return respond_({ ok: true });
            }
            return respond_({ ok: false, error: "未知操作" });
          } catch (error) {
            return respond_({ ok: false, error: String(error) });
          } finally {
            lock.releaseLock();
          }
        }

        function asPlainText_(value) {
          var text = value == null ? "" : String(value);
          var first = text.charAt(0);
          if (first === "=" || first === "@" || first === "\t" || first === "\r") {
            return "'" + text;
          }
          return text;
        }

        function readRows_(sheet, endColumn) {
          var lastRow = sheet.getLastRow();
          if (lastRow < 1) {
            return [];
          }
          var width = Math.max(26, Number(endColumn) || 26);
          return sheet.getRange(1, 1, lastRow, width).getDisplayValues().map(function (row) {
            return row.map(function (cell) { return String(cell); });
          });
        }

        function respond_(payload) {
          return ContentService
            .createTextOutput(JSON.stringify(payload))
            .setMimeType(ContentService.MimeType.JSON);
        }
        """;

    public static string CreateReadNotes(
        string spreadsheetUrl,
        string sheetName,
        int column,
        int startRow,
        int endRow) =>
        JsonSerializer.Serialize(new
        {
            action = "readNotes",
            spreadsheetUrl,
            sheetName,
            column,
            startRow,
            endRow
        });

    public static IReadOnlyDictionary<int, string> ReadNotes(string body)
    {
        using var document = Open(body);
        var notes = new Dictionary<int, string>();
        if (!document.RootElement.TryGetProperty("notes", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return notes;
        }

        foreach (var item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("row", out var rowValue) || !rowValue.TryGetInt32(out var row))
            {
                continue;
            }

            var text = item.TryGetProperty("text", out var textValue) ? textValue.GetString() : string.Empty;
            if (!string.IsNullOrWhiteSpace(text))
            {
                notes[row] = text;
            }
        }

        return notes;
    }

    public static string CreateRead(string spreadsheetUrl, string sheetName, int columnCount = 26) =>
        JsonSerializer.Serialize(new
        {
            action = "read",
            spreadsheetUrl,
            sheetName,
            endColumn = Math.Max(columnCount, 26)
        });

    public static string CreateWrite(
        string spreadsheetUrl,
        string sheetName,
        IReadOnlyList<SheetCell> cells,
        IReadOnlyList<SheetColor> colors,
        IReadOnlyList<SheetNote>? notes = null,
        IReadOnlyList<SheetInsert>? inserts = null) =>
        JsonSerializer.Serialize(new
        {
            action = "write",
            spreadsheetUrl,
            sheetName,
            cells = cells.Select(cell => new { row = cell.Row, column = cell.Column, value = AsPlainText(cell.Value) }),
            colors = colors.Select(color => new { row = color.Row, column = color.Column, hex = color.Hex }),
            notes = (notes ?? []).Select(note => new { row = note.Row, column = note.Column, text = note.Text }),
            inserts = (inserts ?? []).Select(insert => new { beforeRow = insert.BeforeRow, count = insert.Count })
        });

    public static bool IsScriptExecUrl(string? url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.Scheme == Uri.UriSchemeHttps &&
               uri.Host.Equals("script.google.com", StringComparison.OrdinalIgnoreCase) &&
               uri.AbsolutePath.Contains("/exec", StringComparison.OrdinalIgnoreCase);
    }

    public static string AsPlainText(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value[0] is '=' or '@' or '\t' or '\r' ? "'" + value : value;
    }

    public static IReadOnlyList<IReadOnlyList<string>> ReadRows(string body)
    {
        using var document = Open(body);
        if (!document.RootElement.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return rows.EnumerateArray()
            .Select(row => (IReadOnlyList<string>)row.EnumerateArray().Select(CellText).ToArray())
            .ToArray();
    }

    private static JsonDocument Open(string body)
    {
        var text = body.Trim();
        if (!text.StartsWith('{'))
        {
            throw new InvalidOperationException("脚本没有返回结果。部署时请选以我的身份运行，并且任何人可以访问。");
        }

        var document = JsonDocument.Parse(text);
        if (document.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
        {
            var error = document.RootElement.TryGetProperty("error", out var value)
                ? value.GetString()
                : "脚本写入失败。";
            document.Dispose();
            throw new InvalidOperationException(Redact(string.IsNullOrWhiteSpace(error) ? "脚本写入失败。" : error));
        }

        return document;
    }

    private static string CellText(JsonElement cell) => cell.ValueKind switch
    {
        JsonValueKind.String => cell.GetString() ?? string.Empty,
        JsonValueKind.Null => string.Empty,
        _ => cell.ToString()
    };

    private static string Redact(string value)
    {
        var text = UrlPattern().Replace(value, "<redacted-url>");
        return text.Length <= 300 ? text : text[..300];
    }

    [GeneratedRegex(@"https?://\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();
}
