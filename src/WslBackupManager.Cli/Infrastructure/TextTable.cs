namespace WslBackupManager.Cli;

/// <summary>Plain, left-aligned columns separated by two spaces; ASCII only so it survives any code page.</summary>
internal sealed class TextTable(params string[] headers)
{
    private readonly List<string[]> _rows = [];
    private readonly HashSet<int> _rightAligned = [];

    public TextTable AlignRight(params int[] columns)
    {
        _rightAligned.UnionWith(columns);
        return this;
    }

    public void Add(params string?[] cells) =>
        _rows.Add(Enumerable.Range(0, headers.Length).Select(i => i < cells.Length ? cells[i] ?? "" : "").ToArray());

    public void Write(TextWriter writer)
    {
        var widths = headers.Select((h, i) => _rows.Select(r => r[i].Length).Append(h.Length).Max()).ToArray();
        WriteRow(writer, headers, widths);
        foreach (var row in _rows)
            WriteRow(writer, row, widths);
    }

    private void WriteRow(TextWriter writer, string[] cells, int[] widths)
    {
        var parts = cells.Select((cell, i) =>
            _rightAligned.Contains(i) ? cell.PadLeft(widths[i])
            : i == cells.Length - 1 ? cell
            : cell.PadRight(widths[i]));
        writer.WriteLine(string.Join("  ", parts).TrimEnd());
    }
}
