using Microsoft.Maui.Controls.Shapes;

namespace VRCX.Mobile;

internal static class Theme
{
    internal static readonly Color Base = Color.FromArgb("#0C161D");
    internal static readonly Color Panel = Color.FromArgb("#152630");
    internal static readonly Color Ink = Color.FromArgb("#F1F7FB");
    internal static readonly Color Muted = Color.FromArgb("#A3B8C6");
    internal static readonly Color Mint = Color.FromArgb("#68E5CC");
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
        FontSize = 14, FontAttributes = FontAttributes.Bold, CornerRadius = 13,
        Padding = new Thickness(15, 8), MinimumHeightRequest = 46, TextTransform = TextTransform.None
    };

    internal static Border Card(View view, int padding = 16) => new()
    {
        Content = view, BackgroundColor = Panel, StrokeThickness = 0, Padding = padding,
        StrokeShape = new RoundRectangle { CornerRadius = 17 }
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
