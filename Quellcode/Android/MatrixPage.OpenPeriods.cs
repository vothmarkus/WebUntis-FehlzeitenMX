using WebUntisAuswertung.Core;
using static WebUntisAuswertung.Mobile.MobileStyle;

namespace WebUntisAuswertung.Mobile;

internal sealed partial class MatrixPage
{
    private readonly Label openPeriodsSummary = MobileStyle.Label("", 13, Muted);
    private readonly CollectionView openPeriodsList = new() { SelectionMode = SelectionMode.None };
    private readonly Grid openPeriodsView = new()
    {
        RowSpacing = 6, RowDefinitions = { new(GridLength.Auto), new(GridLength.Star) }, IsVisible = false
    };

    private void BuildOpenPeriodsView(Thickness margin)
    {
        openPeriodsView.Margin = margin;
        SemanticProperties.SetDescription(openPeriodsList, "Offene Stunden aus WebUntis");
        openPeriodsList.ItemsLayout = new LinearItemsLayout(ItemsLayoutOrientation.Vertical) { ItemSpacing = 5 };
        openPeriodsList.ItemTemplate = new DataTemplate(() =>
        {
            var time = new VerticalStackLayout { Spacing = 2, Children =
            {
                BoundLabel(nameof(OpenPeriod.DateLabel), bold: true), BoundLabel(nameof(OpenPeriod.TimeLabel), color: Muted)
            } };
            var lesson = new VerticalStackLayout { Spacing = 2, Children =
            {
                BoundLabel(nameof(OpenPeriod.ClassName), bold: true), BoundLabel(nameof(OpenPeriod.Subject), color: Muted)
            } };
            var missing = BoundLabel(nameof(OpenPeriod.Missing), color: Error);
            missing.VerticalOptions = LayoutOptions.Center;
            var row = new Grid { ColumnSpacing = 12, ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Star) } };
            row.Add(time);
            row.Add(lesson, 1);
            row.Add(missing, 2);
            return Card(row, new Thickness(10, 7));
        });
        openPeriodsView.Add(openPeriodsSummary);
        openPeriodsView.Add(openPeriodsList, 0, 1);
        ResetOpenPeriods();

        static Label BoundLabel(string property, Color? color = null, bool bold = false)
        {
            var label = MobileStyle.Label("", 14, color, bold);
            label.SetBinding(Microsoft.Maui.Controls.Label.TextProperty, property);
            return label;
        }
    }

    private async Task LoadOpenPeriodsAsync()
    {
        var loaded = await RunAsync(async (service, progress, token) =>
        {
            var entries = await service.OpenPeriodsAsync(progress, token);
            token.ThrowIfCancellationRequested();
            openPeriodsList.ItemsSource = entries;
            openPeriodsSummary.Text = $"{OpenPeriod.CountLabel(entries.Length)} · Stand {DateTime.Now:dd.MM.yyyy HH:mm}";
            status.Text = "Aus WebUntis geladen";
        });
        if (!loaded && !locked && openPeriodsList.ItemsSource == null)
            openPeriodsSummary.Text = "Tippe auf ↻, um offene Stunden zu laden.";
    }

    private void ResetOpenPeriods()
    {
        openPeriodsList.ItemsSource = null;
        openPeriodsSummary.Text = "Offene Stunden aus WebUntis laden";
    }
}
