using System.Globalization;
using System.Text;

namespace Gamestash.Metrics;

/// <summary>
/// Writes the Prometheus text format (version 0.0.4) by hand: it is a few lines per metric, not worth a
/// dependency. Every family gets its HELP and TYPE once, and all its samples follow it directly, as the
/// format requires.
/// </summary>
public sealed class Exposition
{
    public const string ContentType = "text/plain; version=0.0.4; charset=utf-8";

    private readonly StringBuilder _sb = new();
    private readonly HashSet<string> _families = [];
    private string? _current;

    public Exposition Gauge(string name, string help) => Family(name, "gauge", help);

    public Exposition Counter(string name, string help)
    {
        if (!name.EndsWith("_total", StringComparison.Ordinal)) throw new ArgumentException($"counter {name} must end in _total");
        return Family(name, "counter", help);
    }

    private Exposition Family(string name, string type, string help)
    {
        if (!ValidName(name)) throw new ArgumentException($"invalid metric name {name}");
        // a second header for the same name would make Prometheus reject the whole scrape
        if (!_families.Add(name)) throw new InvalidOperationException($"metric {name} written twice");
        _current = name;
        _sb.Append("# HELP ").Append(name).Append(' ').Append(EscapeHelp(help)).Append('\n');
        _sb.Append("# TYPE ").Append(name).Append(' ').Append(type).Append('\n');
        return this;
    }

    /// <summary>A sample of the family written last; labels as name/value pairs.</summary>
    public Exposition Sample(double value, params (string Name, string Value)[] labels)
    {
        var name = _current ?? throw new InvalidOperationException("Sample before Gauge/Counter");
        _sb.Append(name);
        if (labels.Length > 0)
        {
            _sb.Append('{');
            for (var i = 0; i < labels.Length; i++)
            {
                if (i > 0) _sb.Append(',');
                _sb.Append(labels[i].Name).Append("=\"").Append(EscapeLabel(labels[i].Value)).Append('"');
            }
            _sb.Append('}');
        }
        _sb.Append(' ').Append(Format(value)).Append('\n');
        return this;
    }

    public Exposition Sample(bool value, params (string Name, string Value)[] labels) => Sample(value ? 1 : 0, labels);

    public override string ToString() => _sb.ToString();

    internal static string Format(double v) =>
        double.IsNaN(v) ? "NaN"
        : double.IsPositiveInfinity(v) ? "+Inf"
        : double.IsNegativeInfinity(v) ? "-Inf"
        // whole numbers as integers: byte counts stay exact and readable
        : v == Math.Floor(v) && Math.Abs(v) < 9e15 ? ((long)v).ToString(CultureInfo.InvariantCulture)
        : v.ToString("R", CultureInfo.InvariantCulture);

    internal static bool ValidName(string name) =>
        name.Length > 0 && !char.IsAsciiDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or ':');

    private static string EscapeLabel(string v) => v.Replace("\\", @"\\").Replace("\"", "\\\"").Replace("\n", @"\n");

    private static string EscapeHelp(string v) => v.Replace("\\", @"\\").Replace("\n", @"\n");
}
