using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace FileOrganizer.Desktop;

/// <summary>The app's colours, and buttons that keep their own colour when pointed at.</summary>
internal static class Palette
{
    public static readonly IBrush Background = Brush("#0f2029"), Panel = Brush("#17303c"), PanelRaised = Brush("#1f3d4b"), Ink = Brush("#f3efe4"),
        Soft = Brush("#a3b8c0"), Line = Brush("#2b4a58"), Track = Brush("#0c1a21"),
        Coral = Brush("#ff7a59"), Yellow = Brush("#ffc857"), Teal = Brush("#3ecfb2"), Sky = Brush("#6cb8ff"), Lilac = Brush("#b79cf2"), Grey = Brush("#3f5c69");

    public static IBrush Brush(string hex) => new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.Parse(hex));

    public static Button Flat(Button button, IBrush background, IBrush foreground, IBrush? hover = null)
    {
        button.Background = background;
        button.Foreground = foreground;
        button.BorderThickness = new Thickness(0);
        foreach (var state in new[] { "PointerOver", "Pressed" })
        {
            button.Resources["ButtonBackground" + state] = hover ?? background;
            button.Resources["ButtonForeground" + state] = foreground;
        }
        return button;
    }

    public static Button Link(string text) => Flat(new Button { Content = text, FontWeight = FontWeight.SemiBold, Padding = new Thickness(8, 4) }, Brushes.Transparent, Yellow, PanelRaised);
}
