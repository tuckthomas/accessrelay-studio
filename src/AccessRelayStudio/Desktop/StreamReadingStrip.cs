using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace AccessRelayStudio.Desktop;

// Shared by the XAML player and the transparent window above native video.
internal sealed class StreamReadingStrip
{
    private readonly List<TextBlock> _values = [];
    private StreamReading[] _layout = [];
    private double _width;

    internal bool Update(StackPanel host, StreamReading[] fields, double available)
    {
        if (_width == available && _layout.Length == fields.Length && SameColumns(fields))
        {
            for (int i = 0; i < fields.Length; i++)
                if (_values[i].Text != fields[i].Value) _values[i].Text = fields[i].Value;
            return false;
        }

        _width = available;
        _layout = fields;
        _values.Clear();
        host.Children.Clear();
        var style = (Style)host.Resources["ReadingText"];
        TextBlock Text(string text) => new() { Style = style, Text = text };
        var unconstrained = new Size(double.PositiveInfinity, double.PositiveInfinity);
        const double gap = 14;
        double used = 0;
        StackPanel? row = null;
        foreach (var field in fields)
        {
            var item = new StackPanel { Orientation = Orientation.Horizontal };
            if (field.Label.Length > 0) item.Children.Add(Text(field.Label + "\u00a0"));

            // Measure a constant template once. Even a missing value gets its full space.
            // Unusually large counters scale inside that space without displacing neighbors.
            var value = Text(field.Template);
            value.Measure(unconstrained);
            double width = Math.Ceiling(value.DesiredSize.Width);
            double height = Math.Ceiling(value.DesiredSize.Height);
            value.MinWidth = width;
            value.TextAlignment = TextAlignment.Right;
            value.Text = field.Value;
            _values.Add(value);
            item.Children.Add(new Viewbox { Width = width, Height = height, Child = value });
            if (field.Unit.Length > 0) item.Children.Add(Text(field.Unit == "%" ? "%" : "\u00a0" + field.Unit));

            item.Measure(unconstrained);
            double itemWidth = Math.Ceiling(item.DesiredSize.Width);
            if (row is null || used + gap + itemWidth > available)
            {
                row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = gap,
                    HorizontalAlignment = HorizontalAlignment.Right };
                host.Children.Add(row);
                used = 0;
            }
            row.Children.Add(item);
            used += (used == 0 ? 0 : gap) + itemWidth;
        }
        return true;
    }

    private bool SameColumns(StreamReading[] fields)
    {
        for (int i = 0; i < fields.Length; i++)
            if (_layout[i].Label != fields[i].Label || _layout[i].Unit != fields[i].Unit ||
                _layout[i].Template != fields[i].Template) return false;
        return true;
    }
}
