using ArmaDetector.Services;
using System.Collections.ObjectModel;
using System.Globalization;

namespace ArmaDetector;

public sealed class HistoryPage : ContentPage
{
	private const int PageSize = 20;
	private readonly DetectionHistoryService _historyService;
	private readonly ObservableCollection<HistoryItem> _items = [];
	private readonly Label _status;
	private readonly Button _loadMore;
	private int? _beforeId;
	private bool _loading;

	public HistoryPage(DetectionHistoryService historyService)
	{
		_historyService = historyService;
		Title = "Histórico";
		BackgroundColor = Color.FromArgb("#0B1110");

		var title = new Label
		{
			Text = "HISTÓRICO DE DETECÇÕES",
			FontSize = 20,
			FontAttributes = FontAttributes.Bold,
			TextColor = Color.FromArgb("#F4F7F5")
		};
		var close = new Button { Text = "VOLTAR" };
		close.Clicked += async (_, _) => await Navigation.PopModalAsync();
		_status = new Label { TextColor = Color.FromArgb("#C2D0C8") };
		_loadMore = new Button { Text = "CARREGAR MAIS", IsVisible = false };
		_loadMore.Clicked += async (_, _) => await LoadMoreAsync();
		var clear = new Button { Text = "LIMPAR HISTÓRICO" };
		clear.Clicked += async (_, _) => await ClearAsync();

		var list = new CollectionView
		{
			ItemsSource = _items,
			ItemTemplate = new DataTemplate(CreateItemView),
			SelectionMode = SelectionMode.None
		};
		var layout = new Grid
		{
			Padding = 20,
			RowSpacing = 12,
			RowDefinitions =
			{
				new RowDefinition(GridLength.Auto),
				new RowDefinition(GridLength.Auto),
				new RowDefinition(GridLength.Star),
				new RowDefinition(GridLength.Auto),
				new RowDefinition(GridLength.Auto),
				new RowDefinition(GridLength.Auto)
			}
		};
		layout.Add(title, 0, 0);
		layout.Add(_status, 0, 1);
		layout.Add(list, 0, 2);
		layout.Add(_loadMore, 0, 3);
		layout.Add(clear, 0, 4);
		layout.Add(close, 0, 5);
		Content = layout;
	}

	protected override async void OnAppearing()
	{
		base.OnAppearing();
		if (_items.Count == 0 && _beforeId is null)
		{
			await LoadMoreAsync();
		}
	}

	private async Task LoadMoreAsync()
	{
		if (_loading) return;
		_loading = true;
		_loadMore.IsEnabled = false;
		_status.Text = "Carregando histórico...";
		try
		{
			var records = await _historyService.GetPageAsync(_beforeId, PageSize);
			foreach (var record in records)
			{
				_items.Add(new HistoryItem(record));
			}

			if (records.Count > 0) _beforeId = records[^1].Id;
			_loadMore.IsVisible = records.Count == PageSize;
			_loadMore.Text = "CARREGAR MAIS";
			_status.Text = _items.Count == 0
				? "Nenhuma detecção registrada."
				: "Fotos ocupam espaço no dispositivo e podem ser incluídas nos backups.";
		}
		catch (Exception exception)
		{
			_status.Text = $"Não foi possível carregar o histórico: {exception.Message}";
			_loadMore.IsVisible = true;
			_loadMore.Text = "TENTAR NOVAMENTE";
		}
		finally
		{
			_loading = false;
			_loadMore.IsEnabled = true;
		}
	}

	private async Task ClearAsync()
	{
		if (_loading) return;
		if (!await DisplayAlertAsync("Limpar histórico", "Excluir todas as detecções e fotos salvas neste dispositivo?", "Excluir", "Cancelar"))
		{
			return;
		}

		_loading = true;
		try
		{
			await _historyService.ClearAsync();
			_items.Clear();
			_beforeId = null;
			_loadMore.IsVisible = false;
			_status.Text = "Nenhuma detecção registrada.";
		}
		catch (Exception exception)
		{
			_status.Text = $"Não foi possível limpar o histórico: {exception.Message}";
		}
		finally
		{
			_loading = false;
		}
	}

	private static View CreateItemView()
	{
		var date = new Label { TextColor = Color.FromArgb("#8EA29A"), FontAttributes = FontAttributes.Bold };
		date.SetBinding(Label.TextProperty, nameof(HistoryItem.Date));
		var details = new Label { TextColor = Color.FromArgb("#F4F7F5") };
		details.SetBinding(Label.TextProperty, nameof(HistoryItem.Details));
		var image = new Image { HeightRequest = 240, Aspect = Aspect.AspectFit };
		image.SetBinding(Image.SourceProperty, nameof(HistoryItem.Image));
		return new Border
		{
			Padding = 12,
			Margin = new Thickness(0, 0, 0, 12),
			Stroke = Color.FromArgb("#293A33"),
			BackgroundColor = Color.FromArgb("#111A17"),
			Content = new VerticalStackLayout { Spacing = 8, Children = { date, details, image } }
		};
	}

	private sealed class HistoryItem
	{
		public HistoryItem(DetectionHistoryRecord record)
		{
			Date = DateTimeOffset.FromUnixTimeMilliseconds(record.CapturedAtUnixMilliseconds)
				.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
			Details = record.Summary;
			Image = ImageSource.FromStream(() => new MemoryStream(record.Image, writable: false));
		}

		public string Date { get; }
		public string Details { get; }
		public ImageSource Image { get; }
	}
}
