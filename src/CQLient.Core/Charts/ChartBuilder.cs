using System.Globalization;
using System.Numerics;
using CQLient.Core.Cql;
using CQLient.Core.Session;

namespace CQLient.Core.Charts;

public enum ChartKind { Bar, Line, Scatter, Histogram }
public enum Aggregation { None, Count, Sum, Average, Min, Max }

public sealed record ChartRequest(ChartKind Kind, int X, IReadOnlyList<int> Y, Aggregation Aggregation = Aggregation.None, int Bins = 20);
public sealed record ChartSeries(string Name, double[] Xs, double[] Ys);

public sealed record ChartData(ChartKind Kind, IReadOnlyList<ChartSeries> Series, string XLabel, string YLabel)
{
    /// <summary>Tick labels for positions 0, 1, 2 … when X is not a number or date.</summary>
    public IReadOnlyList<string>? Categories { get; init; }
    public bool XIsDate { get; init; }
    public double BinWidth { get; init; }
    /// <summary>Anything left out or simplified, so the chart never silently misrepresents the data.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
}

public static class ChartBuilder
{
    public const int MaxCategories = 50;
    /// <summary>Beyond these counts, series colours stop being reliably distinguishable.</summary>
    public static int MaxSeries(ChartKind kind) => kind == ChartKind.Scatter ? 3 : 8;

    public static bool IsPlottable(CqlType type) => type.IsNumeric;

    /// <exception cref="FormatException">The chosen columns cannot be drawn as this chart.</exception>
    public static ChartData Build(IReadOnlyList<ResultColumn> columns, IReadOnlyList<object?[]> rows, ChartRequest request)
    {
        if (rows.Count == 0) throw new FormatException("There are no rows to chart.");
        if (request.X < 0 || request.X >= columns.Count) throw new FormatException("Choose a column for the X axis.");
        if (request.Kind == ChartKind.Histogram) return Histogram(columns, rows, request);

        var countOnly = request is { Kind: ChartKind.Bar, Aggregation: Aggregation.Count };
        if (request.Y.Count == 0 && !countOnly) throw new FormatException("Choose at least one numeric column for the Y axis.");
        if (request.Y.Count > MaxSeries(request.Kind)) throw new FormatException($"This chart can show at most {MaxSeries(request.Kind)} series.");
        return request.Kind == ChartKind.Bar ? Bars(columns, rows, request, countOnly) : Points(columns, rows, request);
    }

    private static ChartData Bars(IReadOnlyList<ResultColumn> columns, IReadOnlyList<object?[]> rows, ChartRequest request, bool countOnly)
    {
        var groups = request.Aggregation == Aggregation.None
            ? rows.Select(r => (Label: Label(r[request.X]), Rows: new[] { r })).ToArray()
            : rows.GroupBy(r => Label(r[request.X])).Select(g => (Label: g.Key, Rows: g.ToArray())).ToArray();
        var notes = new List<string>();
        if (groups.Length > MaxCategories)
        {
            notes.Add($"Showing the first {MaxCategories} of {groups.Length:N0} bars.");
            groups = groups[..MaxCategories];
        }

        var positions = Enumerable.Range(0, groups.Length).Select(i => (double)i).ToArray();
        ChartSeries[] series;
        if (countOnly) series = [new("Rows", positions, groups.Select(g => (double)g.Rows.Length).ToArray())];
        else series = request.Y.Select(y => new ChartSeries(columns[y].Name, positions, groups.Select(g =>
        {
            var values = g.Rows.Select(r => Number(r[y])).OfType<double>().ToArray();
            if (values.Length == 0) return double.NaN;
            return request.Aggregation switch
            {
                Aggregation.Sum => values.Sum(), Aggregation.Average => values.Average(),
                Aggregation.Min => values.Min(), Aggregation.Max => values.Max(), _ => values[0]
            };
        }).ToArray())).ToArray();
        if (series.Any(s => s.Ys.Any(double.IsNaN))) notes.Add("Bars without a value are left empty.");

        var measure = countOnly ? "Rows" : string.Join(", ", request.Y.Select(y => columns[y].Name));
        var label = countOnly || request.Aggregation == Aggregation.None ? measure : $"{request.Aggregation} of {measure}";
        return new(ChartKind.Bar, series, columns[request.X].Name, label) { Categories = groups.Select(g => g.Label).ToArray(), Notes = notes };
    }

    private static ChartData Points(IReadOnlyList<ResultColumn> columns, IReadOnlyList<object?[]> rows, ChartRequest request)
    {
        var type = columns[request.X].Type;
        var isDate = type.Name is "timestamp" or "date";
        var useCategories = !type.IsNumeric && !isDate;
        if (useCategories && request.Kind == ChartKind.Scatter) throw new FormatException("A scatter chart needs a numeric or date X column.");

        var notes = new List<string>();
        if (useCategories && rows.Count > MaxCategories)
        {
            notes.Add($"Showing the first {MaxCategories} of {rows.Count:N0} rows.");
            rows = rows.Take(MaxCategories).ToArray();
        }
        var skipped = 0;
        var series = request.Y.Select(y =>
        {
            var points = rows.Select((r, i) => (X: useCategories ? i : Number(r[request.X]), Y: Number(r[y]))).ToArray();
            var valid = points.Where(p => p.X is not null && p.Y is not null).Select(p => (X: p.X!.Value, Y: p.Y!.Value));
            var ordered = (request.Kind == ChartKind.Line ? valid.OrderBy(p => p.X) : valid).ToArray();
            skipped += points.Length - ordered.Length;
            return new ChartSeries(columns[y].Name, ordered.Select(p => p.X).ToArray(), ordered.Select(p => p.Y).ToArray());
        }).ToArray();
        if (series.All(s => s.Xs.Length == 0)) throw new FormatException("None of the rows has a value in both columns.");
        if (skipped > 0) notes.Add($"{skipped:N0} points without a value were skipped.");
        return new(request.Kind, series, columns[request.X].Name, string.Join(", ", series.Select(s => s.Name)))
        {
            XIsDate = isDate, Categories = useCategories ? rows.Select(r => Label(r[request.X])).ToArray() : null, Notes = notes
        };
    }

    private static ChartData Histogram(IReadOnlyList<ResultColumn> columns, IReadOnlyList<object?[]> rows, ChartRequest request)
    {
        var values = rows.Select(r => Number(r[request.X])).OfType<double>().ToArray();
        if (values.Length == 0) throw new FormatException("A histogram needs a numeric or date column with values.");
        double min = values.Min(), max = values.Max();
        var bins = Math.Clamp(request.Bins, 1, 200);
        var width = max > min ? (max - min) / bins : 1;
        if (max <= min) bins = 1;
        var counts = new double[bins];
        foreach (var v in values) counts[Math.Min(bins - 1, (int)((v - min) / width))]++;
        var skipped = rows.Count - values.Length;
        return new(ChartKind.Histogram, [new("Rows", Enumerable.Range(0, bins).Select(i => min + width * (i + 0.5)).ToArray(), counts)], columns[request.X].Name, "Rows")
        {
            BinWidth = width, XIsDate = columns[request.X].Type.Name is "timestamp" or "date",
            Notes = skipped > 0 ? [$"{skipped:N0} rows without a value were skipped."] : []
        };
    }

    private static string Label(object? value)
    {
        var text = value is null ? "(null)" : CqlValue.ToDisplay(value);
        return text.Length > 24 ? text[..23] + "…" : text;
    }

    /// <summary>Numbers as doubles and dates as OLE Automation days; anything else, or a non-finite number, is null.</summary>
    private static double? Number(object? value)
    {
        double? number = value switch
        {
            sbyte or short or int or long or float or double or decimal => Convert.ToDouble(value, CultureInfo.InvariantCulture),
            BigInteger n => (double)n,
            CqlNumber n => double.Parse(n.Text, CultureInfo.InvariantCulture),
            DateTimeOffset t => t.UtcDateTime.ToOADate(),
            Cassandra.LocalDate d when d.Year is >= 100 and <= 9999 => new DateTime(d.Year, d.Month, d.Day).ToOADate(),
            _ => null
        };
        return number is { } x && double.IsFinite(x) ? x : null;
    }
}
