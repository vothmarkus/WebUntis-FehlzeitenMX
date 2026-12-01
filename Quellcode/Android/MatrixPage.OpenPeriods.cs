using WebUntisAuswertung.Core;
using static WebUntisAuswertung.Mobile.MobileStyle;

namespace WebUntisAuswertung.Mobile;

internal sealed partial class MatrixPage
{
    private Section sectionBeforeOpenPeriods;
    private readonly ImageButton openPeriodsToggle = new()
    {
        Source = "open_periods.png", WidthRequest = 44, HeightRequest = 44, Padding = 9,
        CornerRadius = 8, BackgroundColor = Tint, BorderColor = Accent
    };
    private readonly Label openPeriodsSummary = MobileStyle.Label("", 13, Muted);
    private readonly CollectionView openPeriodsList = new() { SelectionMode = SelectionMode.Single };
    private readonly Grid openPeriodsView = new()
    {
        RowSpacing = 6, RowDefinitions = { new(GridLength.Auto), new(GridLength.Star) }, IsVisible = false
    };

    private Task ToggleOpenPeriodsAsync() =>
        OpenSectionAsync(section == Section.OpenPeriods ? sectionBeforeOpenPeriods : Section.OpenPeriods);

    private void UpdateOpenPeriodsToggle(bool active)
    {
        openPeriodsToggle.IsEnabled = !ControlsLocked;
        openPeriodsToggle.BackgroundColor = active ? Line : Tint;
        openPeriodsToggle.BorderWidth = active ? 1 : 0;
        var label = active ? "Zur Fehlzeitenmatrix wechseln" : "Offene Stunden anzeigen";
        SemanticProperties.SetDescription(openPeriodsToggle, label);
        ToolTipProperties.SetText(openPeriodsToggle, label);
    }

    private void BuildOpenPeriodsView(Thickness margin)
    {
        openPeriodsView.Margin = margin;
        SemanticProperties.SetDescription(openPeriodsList, "Offene Stunden aus WebUntis");
        openPeriodsList.SelectionChanged += async (_, args) =>
        {
            if (args.CurrentSelection.FirstOrDefault() is not OpenPeriod period) return;
            openPeriodsList.SelectedItem = null;
            await ShowOpenPeriodAsync(period);
        };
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
            var row = new Grid { ColumnSpacing = 12, ColumnDefinitions =
                { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Star), new(GridLength.Auto) } };
            row.Add(time);
            row.Add(lesson, 1);
            row.Add(missing, 2);
            row.Add(MobileStyle.Label("›", 22, Muted), 3);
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
            ShowOpenPeriods(entries, "Aus WebUntis geladen");
        });
        if (!loaded && !locked && openPeriodsList.ItemsSource == null)
            openPeriodsSummary.Text = "Tippe auf ↻, um offene Stunden zu laden.";
    }

    private void ShowOpenPeriods(OpenPeriod[] entries, string message)
    {
        openPeriodsList.ItemsSource = entries;
        openPeriodsSummary.Text = $"{OpenPeriod.CountLabel(entries.Length)} · Stand {DateTime.Now:dd.MM.yyyy HH:mm}";
        status.Text = message;
    }

    private async Task ShowOpenPeriodAsync(OpenPeriod period)
    {
        if (ControlsLocked || menuOpen || activeDialog != null || Window == null) return;
        var actions = new List<OpenPeriodAction>();
        if (period.ContentMissing) actions.Add(OpenPeriodAction.Content);
        if (period.AttendanceAction) actions.Add(OpenPeriodAction.Attendance);
        if (period.Key.Length == 0 || actions.Count == 0)
        {
            await NoticeAsync(period.Caption, "WebUntis bietet für diese Stunde derzeit kein Formular an.");
            return;
        }

        var labels = actions.Select(action => action == OpenPeriodAction.Content ? "Lehrstoff eintragen" : "Abwesenheiten ansehen").ToArray();
        var selected = await ChooseAsync(period.Caption, labels, lifetime.Token);
        if (selected < 0 || locked || section != Section.OpenPeriods) return;
        var chosen = actions[selected];
        await RunAsync(async (service, progress, token) =>
        {
            var form = await service.ReadOpenPeriodFormAsync(period, chosen, progress, token);
            string? content = null;
            if (chosen == OpenPeriodAction.Content)
            {
                if (Platform.CurrentActivity is not { IsFinishing: false, IsDestroyed: false } activity) return;
                using var input = new global::Android.Widget.EditText(activity)
                {
                    Hint = "Lehrstoff",
                    Text = form.Content ?? "",
                    Gravity = global::Android.Views.GravityFlags.Top | global::Android.Views.GravityFlags.Start,
                    InputType = global::Android.Text.InputTypes.ClassText | global::Android.Text.InputTypes.TextFlagMultiLine |
                        global::Android.Text.InputTypes.TextFlagCapSentences
                };
                input.SetMinLines(3);
                input.SetMaxLines(6);
                if (await ShowDialogAsync(period.Caption, null, null, token, acceptLabel: "Lehrstoff speichern", content: input) < 0) return;
                content = input.Text;
                if (string.IsNullOrWhiteSpace(content))
                {
                    await NoticeAsync(period.Caption, "Trage zuerst einen Lehrstoff ein.");
                    return;
                }
            }
            else
            {
                var message = form.Absences.Length == 0 ? "Keine Abwesenheiten in WebUntis eingetragen." :
                    string.Join("\n\n", form.Absences);
                if (await ShowDialogAsync(period.Caption, null, message, token,
                    acceptLabel: form.CanSubmit ? "Kontrolle bestätigen" : null) < 0) return;
            }

            var entries = await service.SubmitOpenPeriodFormAsync(period, chosen, form, content, progress, token);
            token.ThrowIfCancellationRequested();
            ShowOpenPeriods(entries, chosen == OpenPeriodAction.Content ? "Lehrstoff gespeichert" : "Abwesenheitskontrolle bestätigt");
        });
    }

    private void ResetOpenPeriods()
    {
        openPeriodsList.ItemsSource = null;
        openPeriodsSummary.Text = "Offene Stunden aus WebUntis laden";
    }
}
