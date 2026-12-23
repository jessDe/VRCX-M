using Microsoft.Maui.Controls.Shapes;

namespace VRCX.Mobile;

internal static class Theme
{
    internal static readonly Color Base = Color.FromArgb("#171717");
    internal static readonly Color Panel = Color.FromArgb("#262626");
    internal static readonly Color Ink = Color.FromArgb("#FAFAFA");
    internal static readonly Color Muted = Color.FromArgb("#A3A3A3");
    internal static readonly Color Mint = Color.FromArgb("#E5E5E5");
    internal static readonly Color Amber = Color.FromArgb("#FFD18A");

    internal static Label Text(string text, int size = 15, Color? color = null, bool bold = false) => new()
    {
        Text = text, FontSize = size, TextColor = color ?? Ink,
        FontAttributes = bold ? FontAttributes.Bold : FontAttributes.None,
        VerticalOptions = LayoutOptions.Center
    };

    internal static Button Action(string text, bool primary = false) => new()
    {
        Text = text, TextColor = primary ? Base : Ink, BackgroundColor = primary ? Mint : Panel,
        FontSize = 14, FontAttributes = FontAttributes.Bold, CornerRadius = 6,
        Padding = new Thickness(15, 8), MinimumHeightRequest = 46, TextTransform = TextTransform.None
    };

    internal static Border Card(View view, int padding = 16) => new()
    {
        Content = view, BackgroundColor = Panel, StrokeThickness = 1, Stroke = Color.FromArgb("#383838"), Padding = padding,
        StrokeShape = new RoundRectangle { CornerRadius = 8 }
    };

    internal static Grid Line(View left, View right)
    {
        var grid = new Grid
        {
            ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) },
            ColumnSpacing = 10
        };
        grid.Add(left);
        grid.Add(right, 1);
        return grid;
    }
}
