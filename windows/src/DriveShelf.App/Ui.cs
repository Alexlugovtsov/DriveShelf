using DriveShelf.Core;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace DriveShelf.App;

/// Small helpers for building the interface in code.
static class Ui
{
    public static Brush Res(string key) => (Brush)Application.Current.Resources[key];
    public static Brush Secondary => Res("TextFillColorSecondaryBrush");
    public static Brush Accent => Res("AccentFillColorDefaultBrush");
    public static Brush Card => Res("CardBackgroundFillColorDefaultBrush");
    public static Brush Stroke => Res("CardStrokeColorDefaultBrush");

    public static SolidColorBrush Rgb(byte r, byte g, byte b) => new(Color.FromArgb(255, r, g, b));
    public static readonly SolidColorBrush Green = Rgb(52, 199, 89);
    public static readonly SolidColorBrush Orange = Rgb(255, 149, 0);
    public static readonly SolidColorBrush Red = Rgb(255, 69, 58);
    public static readonly SolidColorBrush Gray = Rgb(142, 142, 147);
    public static readonly SolidColorBrush Blue = Rgb(10, 132, 255);

    public static readonly string[] LabelColors = ["blue", "green", "orange", "purple", "red", "teal", "yellow", "gray"];
    public static SolidColorBrush Label(string? name) => name switch
    {
        "blue" => Blue, "green" => Green, "orange" => Orange, "purple" => Rgb(175, 82, 222), "red" => Red,
        "teal" => Rgb(48, 176, 199), "yellow" => Rgb(255, 204, 0), _ => Gray,
    };

    public const string DriveGlyph = "";
    public const string CardGlyph = "";
    public const string FolderGlyph = "";
    public const string FileGlyph = "";

    public static TextBlock Text(string s, double size = 14, bool secondary = false, bool bold = false, bool wrap = false)
    {
        var t = new TextBlock { Text = s, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        if (secondary) t.Foreground = Secondary;
        if (bold) t.FontWeight = FontWeights.SemiBold;
        if (wrap) { t.TextWrapping = TextWrapping.Wrap; t.TextTrimming = TextTrimming.None; }
        return t;
    }

    public static FontIcon Icon(string glyph, double size = 16, Brush? color = null)
    {
        var i = new FontIcon { Glyph = glyph, FontSize = size };
        if (color != null) i.Foreground = color;
        return i;
    }

    public static Ellipse Dot(Brush color, double size = 8) => new() { Width = size, Height = size, Fill = color, VerticalAlignment = VerticalAlignment.Center };

    public static Brush FillColor(double fill) => fill >= 0.95 ? Red : fill >= 0.85 ? Orange : Blue;

    public static FrameworkElement FillBar(double fraction, double width = 80, double height = 6)
    {
        var g = new Grid { Width = width, Height = height, VerticalAlignment = VerticalAlignment.Center };
        g.Children.Add(new Border { CornerRadius = new CornerRadius(height / 2), Background = Res("ControlStrongFillColorDisabledBrush") });
        g.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(height / 2), Background = FillColor(fraction), HorizontalAlignment = HorizontalAlignment.Left,
            Width = Math.Max(height, width * Math.Clamp(fraction, 0, 1)),
        });
        return g;
    }

    /// A rounded card that groups related controls, like a section of a grouped form.
    public static Border Section(string? title, params UIElement[] children)
    {
        var stack = new StackPanel { Spacing = 8 };
        if (title != null) stack.Children.Add(Text(title, 13, bold: true));
        foreach (var c in children) stack.Children.Add(c);
        return new Border
        {
            Child = stack, Padding = new Thickness(14), CornerRadius = new CornerRadius(8),
            Background = Card, BorderBrush = Stroke, BorderThickness = new Thickness(1),
        };
    }

    public static Grid Row(UIElement left, UIElement? right = null)
    {
        var g = new Grid { ColumnSpacing = 12 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(left);
        if (right != null) { Grid.SetColumn((FrameworkElement)right, 1); g.Children.Add(right); }
        return g;
    }

    public static Grid Pair(string label, string value) => Row(Text(label, 13, secondary: true), Text(value, 13));

    public static Button Button(string text, Action click, bool accent = false)
    {
        var b = new Button { Content = text };
        if (accent) b.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        b.Click += (_, _) => click();
        return b;
    }

    public static HyperlinkButton Link(string text, Action click)
    {
        var b = new HyperlinkButton { Content = text, Padding = new Thickness(4, 0, 4, 0) };
        b.Click += (_, _) => click();
        return b;
    }

    public static MenuFlyoutItem Item(string text, Action click, bool enabled = true)
    {
        var i = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
        i.Click += (_, _) => click();
        return i;
    }

    public static string FilesText(Drive d, bool card) => card ? "card" : d.LastIndexed == null ? "–" : d.FileCount.ToString("N0");
}
