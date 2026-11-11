using System.Windows;
using System.Windows.Input;
using ZenlessWallpaper.Models;

namespace ZenlessWallpaper.Settings;

public partial class MissingArtworkWindow : Window
{
    public sealed record MissingArtworkRow(string DisplayName, IReadOnlyList<string> MissingFiles);

    public MissingArtworkWindow(IReadOnlyList<CharacterEntry> characters)
    {
        InitializeComponent();

        Rows = (characters ?? Array.Empty<CharacterEntry>())
            .Select(character => new MissingArtworkRow(
                character.DisplayName,
                character.MissingArtwork.ToList()))
            .ToList();

        SummaryText.Text = Rows.Count == 1
            ? "1 character needs attention"
            : $"{Rows.Count} characters need your attention!";

        RowList.ItemsSource = Rows;
    }

    public IReadOnlyList<MissingArtworkRow> Rows { get; }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
