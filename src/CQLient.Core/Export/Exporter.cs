using System.Text;
using System.Text.Json;
using CQLient.Core.Cql;
using CQLient.Core.Data;
using CQLient.Core.Schema;
using CQLient.Core.Session;
using CsvHelper;

namespace CQLient.Core.Export;

public enum ExportFormat { Csv, Json, Cql }

public sealed record ExportOptions(ExportFormat Format)
{
    public char Delimiter { get; init; } = ',';
    public bool Header { get; init; } = true;
    public string NullText { get; init; } = "";
    /// <summary>Target of the INSERT statements; required for CQL.</summary>
    public TableInfo? Table { get; init; }
}

public static class Exporter
{
    /// <summary>Writes beside the target and swaps in at the end, so a failed or cancelled export never leaves a partial file.</summary>
    public static async Task<long> ToFileAsync(string path, IAsyncEnumerable<ResultPage> pages, ExportOptions options,
        IProgress<long>? progress = null, CancellationToken ct = default)
    {
        var partial = path + "." + Guid.NewGuid().ToString("N")[..8] + ".partial";
        try
        {
            long rows;
            await using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                rows = await WriteAsync(stream, pages, options, progress, ct).ConfigureAwait(false);
            File.Move(partial, path, overwrite: true);
            return rows;
        }
        finally { File.Delete(partial); }
    }

    public static Task<long> WriteAsync(Stream stream, IAsyncEnumerable<ResultPage> pages, ExportOptions options,
        IProgress<long>? progress = null, CancellationToken ct = default) => options.Format switch
    {
        ExportFormat.Csv => WriteCsv(stream, pages, options, progress, ct),
        ExportFormat.Json => WriteJson(stream, pages, progress, ct),
        _ => WriteCql(stream, pages, options.Table ?? throw new ArgumentException("CQL export needs a table."), progress, ct)
    };

    /// <summary>INSERT export only makes sense when the result is plain columns of one table, including its whole key.</summary>
    public static bool CanExportCql(IReadOnlyList<ResultColumn> columns, TableInfo? table) =>
        table is not null && columns.All(c => c.Keyspace == table.Keyspace && c.Table == table.Name && table.Column(c.Name) is not null)
        && table.KeyColumns.All(k => columns.Any(c => c.Name == k.Name));

    private static async Task<long> WriteCsv(Stream stream, IAsyncEnumerable<ResultPage> pages, ExportOptions options, IProgress<long>? progress, CancellationToken ct)
    {
        await using var csv = CsvWriter.Create(stream, new CsvWriterOptions { Separator = options.Delimiter, NullValue = options.NullText }, leaveOpen: true);
        long count = 0;
        var first = true;
        await foreach (var page in pages.WithCancellation(ct).ConfigureAwait(false))
        {
            if (first && options.Header)
            {
                foreach (var column in page.Columns) csv.WriteField(column.Name);
                csv.EndRecord();
            }
            first = false;
            foreach (var row in page.Rows)
            {
                for (var i = 0; i < row.Length; i++)
                {
                    var text = row[i] is null ? null : CqlValue.ToDisplay(row[i], page.Columns[i].Type);
                    // Quoting text that equals the null marker keeps empty strings and nulls apart.
                    if (text is not null && text == options.NullText) csv.WriteField(text, CsvQuoting.Always);
                    else csv.WriteField(text);
                }
                csv.EndRecord();
            }
            await csv.FlushAsync(ct).ConfigureAwait(false);
            count += page.Rows.Count;
            progress?.Report(count);
        }
        return count;
    }

    private static async Task<long> WriteJson(Stream stream, IAsyncEnumerable<ResultPage> pages, IProgress<long>? progress, CancellationToken ct)
    {
        await using var json = new Utf8JsonWriter(stream, CqlValue.JsonOptions);
        long count = 0;
        json.WriteStartArray();
        await foreach (var page in pages.WithCancellation(ct).ConfigureAwait(false))
        {
            foreach (var row in page.Rows)
            {
                json.WriteStartObject();
                for (var i = 0; i < row.Length; i++)
                {
                    json.WritePropertyName(page.Columns[i].Name);
                    CqlValue.WriteJson(json, row[i]);
                }
                json.WriteEndObject();
            }
            await json.FlushAsync(ct).ConfigureAwait(false);
            count += page.Rows.Count;
            progress?.Report(count);
        }
        json.WriteEndArray();
        return count;
    }

    private static async Task<long> WriteCql(Stream stream, IAsyncEnumerable<ResultPage> pages, TableInfo table, IProgress<long>? progress, CancellationToken ct)
    {
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
        long count = 0;
        await foreach (var page in pages.WithCancellation(ct).ConfigureAwait(false))
        {
            foreach (var row in page.Rows)
            {
                var values = page.Columns.Select((c, i) => (c, i))
                    .ToDictionary(x => x.c.Name, x => row[x.i] is null ? null : CqlValue.ToLiteral(row[x.i], x.c.Type));
                await writer.WriteLineAsync(MutationBuilder.Insert(table, values)).ConfigureAwait(false);
            }
            count += page.Rows.Count;
            progress?.Report(count);
        }
        return count;
    }
}
