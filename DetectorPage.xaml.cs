using ArmaDetector.Services;
using CommunityToolkit.Maui.Core;
using CommunityToolkit.Maui.Views;
using Plugin.Maui.Audio;
using SkiaSharp;
using System.Globalization;

namespace ArmaDetector;

public partial class DetectorPage : ContentPage
{
	private const string DefaultModel = "tinylens/weapon-detector-small";
	private const string ModelPreferenceKey = "huggingface_model";
	private const string ModelFilePreferenceKey = "huggingface_model_file";
	private const string ConfidencePreferenceKey = "minimum_detection_confidence_percent";
	private const string DefaultModelFile = "onnx/model_quantized.onnx";
	private const int DefaultConfidencePercent = 30;

	private readonly ICameraProvider _cameraProvider;
	private readonly HuggingFaceDetectionService _detectionService;
	private readonly DetectionHistoryService _historyService;
	private readonly IAudioManager _audioManager;
	private CancellationTokenSource? _detectionCancellation;
	private Task? _detectionTask;
	private IAudioPlayer? _alarmPlayer;
	private Stream? _alarmStream;
	private string? _historyError;
	private bool _settingsLoaded;
	private bool _isPageVisible;
	private bool _restartAfterStop;
	private bool _weaponDetectedInPreviousFrame;
	private int _frameNumber;
	private int _confidencePercent = DefaultConfidencePercent;

	public DetectorPage(
		ICameraProvider cameraProvider,
		HuggingFaceDetectionService detectionService,
		DetectionHistoryService historyService,
		IAudioManager audioManager)
	{
		InitializeComponent();
		_cameraProvider = cameraProvider;
		_detectionService = detectionService;
		_historyService = historyService;
		_audioManager = audioManager;
	}

	protected override async void OnAppearing()
	{
		base.OnAppearing();
		_isPageVisible = true;
		HistoryStatusLabel.Text = _historyError;
		HistoryStatusLabel.IsVisible = _historyError is not null;

		try
		{
			await LoadSettingsAsync();
			await InitializeCameraAsync();
			if (_isPageVisible && Camera.SelectedCamera is not null)
			{
				if (_detectionCancellation?.IsCancellationRequested == true)
				{
					_restartAfterStop = true;
				}
				else
				{
					StartContinuousDetection();
				}
			}
		}
		catch (Exception exception)
		{
			CameraStatusLabel.Text = $"Não foi possível iniciar: {exception.Message}";
		}
	}

	protected override void OnDisappearing()
	{
		_isPageVisible = false;
		_restartAfterStop = false;
		_detectionCancellation?.Cancel();
		base.OnDisappearing();
	}

	private Task LoadSettingsAsync()
	{
		if (_settingsLoaded)
		{
			return Task.CompletedTask;
		}

		ModelEntry.Text = Preferences.Default.Get(ModelPreferenceKey, DefaultModel);
		ModelFileEntry.Text = Preferences.Default.Get(ModelFilePreferenceKey, DefaultModelFile);
		_confidencePercent = Preferences.Default.Get(ConfidencePreferenceKey, DefaultConfidencePercent);
		ConfidenceEntry.Text = _confidencePercent.ToString(CultureInfo.CurrentCulture);
		_settingsLoaded = true;
		return Task.CompletedTask;
	}

	private async Task InitializeCameraAsync()
	{
		CameraStatusLabel.Text = "Solicitando permissão da câmera...";
		var permission = await Permissions.RequestAsync<Permissions.Camera>();
		if (permission != PermissionStatus.Granted)
		{
			CameraStatusLabel.Text = "Permita o acesso à câmera para continuar.";
			CameraPlaceholder.IsVisible = true;
			AnalyzeButton.IsEnabled = false;
			return;
		}

		await _cameraProvider.RefreshAvailableCameras(CancellationToken.None);
		var frontCamera = _cameraProvider.AvailableCameras?
			.FirstOrDefault(camera => camera.Position == CameraPosition.Front);

		if (frontCamera is null)
		{
			CameraStatusLabel.Text = "Este dispositivo não disponibilizou uma câmera frontal.";
			CameraPlaceholder.IsVisible = true;
			AnalyzeButton.IsEnabled = false;
			return;
		}

		Camera.SelectedCamera = frontCamera;
		Camera.IsVisible = true;
		CameraPlaceholder.IsVisible = false;
		CameraStatusLabel.Text = $"Câmera frontal ativa: {frontCamera.Name}";
		AnalyzeButton.IsEnabled = true;
	}

	private async void OnSaveSettingsClicked(object? sender, EventArgs e)
	{
		var modelId = ModelEntry.Text?.Trim();
		if (string.IsNullOrWhiteSpace(modelId) || modelId.Split('/').Length != 2)
		{
			await DisplayAlertAsync("Modelo inválido", "Informe um repositório público no formato organização/modelo.", "OK");
			return;
		}

		var modelFile = ModelFileEntry.Text?.Trim();
		if (string.IsNullOrWhiteSpace(modelFile) ||
			!modelFile.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase) ||
			modelFile.Split('/').Any(segment => segment is "" or "." or ".."))
		{
			await DisplayAlertAsync("Arquivo inválido", "Informe o caminho de um arquivo .onnx no repositório.", "OK");
			return;
		}

		if (!int.TryParse(ConfidenceEntry.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var confidencePercent) ||
			confidencePercent < 0 || confidencePercent > 100)
		{
			await DisplayAlertAsync("Confiança inválida", "Informe um percentual inteiro entre 0 e 100.", "OK");
			return;
		}

		Preferences.Default.Set(ModelPreferenceKey, modelId);
		Preferences.Default.Set(ModelFilePreferenceKey, modelFile);
		Preferences.Default.Set(ConfidencePreferenceKey, confidencePercent);
		_confidencePercent = confidencePercent;
		await DisplayAlertAsync("Configurações salvas", "A confiança mínima será aplicada às próximas análises locais.", "OK");
	}

	private void OnAnalyzeClicked(object? sender, EventArgs e)
	{
		if (_detectionCancellation is not null)
		{
			AnalyzeButton.IsEnabled = false;
			AnalyzeButton.Text = "PAUSANDO...";
			CameraStatusLabel.Text = "Parando a detecção contínua...";
			_detectionCancellation.Cancel();
			return;
		}

		if (Camera.SelectedCamera is null)
		{
			return;
		}

		StartContinuousDetection();
	}

	private async void OnHistoryClicked(object? sender, EventArgs e)
	{
		HistoryButton.IsEnabled = false;
		try
		{
			_detectionCancellation?.Cancel();
			if (_detectionTask is not null)
			{
				await _detectionTask;
			}
			await Navigation.PushModalAsync(new HistoryPage(_historyService));
		}
		finally
		{
			HistoryButton.IsEnabled = true;
		}
	}

	private void StartContinuousDetection()
	{
		if (!_isPageVisible || _detectionCancellation is not null || Camera.SelectedCamera is null)
		{
			return;
		}

		var cancellation = new CancellationTokenSource();
		_detectionCancellation = cancellation;
		AnalyzeButton.IsEnabled = true;
		AnalyzeButton.Text = "PAUSAR DETECÇÃO";
		CameraStatusLabel.Text = "Detecção contínua ativa; analisando capturas da câmera frontal.";
		_detectionTask = RunContinuousDetectionAsync(cancellation);
	}

	private async Task RunContinuousDetectionAsync(CancellationTokenSource cancellation)
	{
		var consecutiveCaptureTimeouts = 0;
		try
		{
			while (!cancellation.IsCancellationRequested)
			{
				try
				{
					await AnalyzeFrameAsync(cancellation.Token);
					consecutiveCaptureTimeouts = 0;
					await Task.Delay(TimeSpan.FromMilliseconds(500), cancellation.Token);
				}
				catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
				{
					break;
				}
				catch (TimeoutException exception)
				{
					cancellation.Token.ThrowIfCancellationRequested();
					AnnotatedCapture.IsVisible = false;
					AnnotatedCaptureLabel.IsVisible = false;
					consecutiveCaptureTimeouts++;
					ResultLabel.Text = "Aguardando a câmera";
					DetailsLabel.Text = exception.Message;
					DetailsLabel.IsVisible = true;
					if (consecutiveCaptureTimeouts >= 3)
					{
						ResultLabel.Text = "Falha na captura";
						DetailsLabel.Text = "A câmera não respondeu. Toque em iniciar detecção para tentar novamente.";
						break;
					}

					await Task.Delay(TimeSpan.FromSeconds(1), cancellation.Token);
				}
				catch (Exception exception)
				{
					if (_isPageVisible)
					{
						AnnotatedCapture.IsVisible = false;
						AnnotatedCaptureLabel.IsVisible = false;
						ResultLabel.Text = "Falha na análise contínua";
						DetailsLabel.Text = exception.Message;
						DetailsLabel.IsVisible = true;
					}

					await Task.Delay(TimeSpan.FromSeconds(2), cancellation.Token);
				}
			}
		}
		catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
		{
		}
		finally
		{
			if (ReferenceEquals(_detectionCancellation, cancellation))
			{
				_detectionCancellation = null;
				cancellation.Dispose();
				if (_isPageVisible)
				{
					AnalyzeButton.IsEnabled = Camera.SelectedCamera is not null;
					AnalyzeButton.Text = "INICIAR DETECÇÃO";
					CameraStatusLabel.Text = "Detecção contínua pausada.";
					if (_restartAfterStop)
					{
						_restartAfterStop = false;
						StartContinuousDetection();
					}
				}
			}
		}
	}

	private async Task AnalyzeFrameAsync(CancellationToken cancellationToken)
	{
		if (!_isPageVisible || Camera.SelectedCamera is null)
		{
			return;
		}

		CameraStatusLabel.Text = "Capturando imagem para a detecção contínua...";

		using var captureTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		captureTimeout.CancelAfter(TimeSpan.FromSeconds(5));
		Stream capturedImage;
		try
		{
			capturedImage = await Camera.CaptureImage(captureTimeout.Token);
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			throw new TimeoutException("A câmera ainda não respondeu; tentando novamente.");
		}

		using var image = capturedImage;
		var capturedAt = DateTimeOffset.UtcNow;
		using var imageBuffer = new MemoryStream();
		await image.CopyToAsync(imageBuffer, cancellationToken);
		var imageBytes = await Task.Run(
			() => ImageOrientation.Normalize(imageBuffer.ToArray()),
			cancellationToken);

		CameraStatusLabel.Text = "Executando análise local...";
		var detections = await _detectionService.DetectAsync(
			imageBytes,
			ModelEntry.Text?.Trim() ?? DefaultModel,
			ModelFileEntry.Text?.Trim() ?? DefaultModelFile,
			_confidencePercent / 100f,
			cancellationToken);
		var firearms = detections
			.Where(detection => IsFirearmLabel(detection.Label))
			.ToList();
		if (firearms.Count == 0)
		{
			_weaponDetectedInPreviousFrame = false;
		}
		else if (!_weaponDetectedInPreviousFrame)
		{
			_weaponDetectedInPreviousFrame = true;
			try
			{
				await PlayDetectionAlarmAsync();
			}
			catch (Exception exception)
			{
				AlarmStatusLabel.Text = $"Não foi possível tocar o alarme: {exception.Message}";
				AlarmStatusLabel.IsVisible = true;
			}
		}

		byte[]? annotatedImage = null;
		if (firearms.Count > 0)
		{
			annotatedImage = await Task.Run(() => AnnotateCapture(imageBytes, firearms), cancellationToken);
		}

		cancellationToken.ThrowIfCancellationRequested();
		UpdateDetectionResults(firearms, annotatedImage);
		CameraStatusLabel.Text = $"Detecção contínua ativa · captura {++_frameNumber}";
		if (annotatedImage is not null)
		{
			try
			{
				await _historyService.SaveAsync(capturedAt, firearms, DetailsLabel.Text, annotatedImage);
				_historyError = null;
				if (_isPageVisible)
				{
					HistoryStatusLabel.IsVisible = false;
				}
			}
			catch (Exception exception)
			{
				_historyError = $"Não foi possível salvar no histórico: {exception.Message}";
				if (_isPageVisible)
				{
					HistoryStatusLabel.Text = _historyError;
					HistoryStatusLabel.IsVisible = true;
				}
			}
		}
	}

	private async Task PlayDetectionAlarmAsync()
	{
		if (_alarmPlayer?.IsPlaying == true)
		{
			return;
		}

		_alarmStream ??= await FileSystem.OpenAppPackageFileAsync("alarm.wav");
		if (_alarmPlayer is null)
		{
			_alarmPlayer = _audioManager.CreatePlayer(_alarmStream);
			_alarmPlayer.Error += (_, _) => Dispatcher.Dispatch(() =>
			{
				AlarmStatusLabel.Text = "Ocorreu um erro durante a reprodução do alarme.";
				AlarmStatusLabel.IsVisible = true;
			});
		}

		_alarmPlayer.Stop();
		_alarmPlayer.Play();
		AlarmStatusLabel.IsVisible = false;
	}

	private void UpdateDetectionResults(IReadOnlyList<DetectionResult> firearms, byte[]? annotatedImage)
	{
		if (firearms.Count == 0)
		{
			ResultLabel.Text = "Nenhuma arma detectada";
			DetailsLabel.Text = "A análise contínua será atualizada. Isso não garante ausência de armas.";
		}
		else
		{
			ResultLabel.Text = firearms.Count == 1
				? "Possível arma detectada"
				: $"{firearms.Count} possíveis armas detectadas";
			DetailsLabel.Text = string.Join(
				Environment.NewLine,
				firearms.Select(detection =>
				{
					var box = detection.Box;
					var position = box is null
						? "posição indisponível"
						: $"posição na captura: ({box.XMin}, {box.YMin}) a ({box.XMax}, {box.YMax}) px";
					return $"{GetFirearmType(detection.Label)} — {detection.Score.ToString("P0", CultureInfo.CurrentCulture)}; {position}";
				}));
		}

		AnnotatedCapture.Source = annotatedImage is null
			? null
			: ImageSource.FromStream(() => new MemoryStream(annotatedImage, writable: false));
		AnnotatedCapture.IsVisible = annotatedImage is not null;
		AnnotatedCaptureLabel.IsVisible = annotatedImage is not null;
		DetailsLabel.IsVisible = true;
	}

	private static byte[] AnnotateCapture(byte[] image, IReadOnlyList<DetectionResult> firearms)
	{
		using var bitmap = SKBitmap.Decode(image)
			?? throw new InvalidOperationException("Não foi possível exibir a captura analisada.");
		using var canvas = new SKCanvas(bitmap);
		using var boxPaint = new SKPaint
		{
			Color = SKColors.Red,
			Style = SKPaintStyle.Stroke,
			StrokeWidth = Math.Max(2, bitmap.Width / 300f),
			IsAntialias = true
		};
		using var backgroundPaint = new SKPaint { Color = SKColors.Red, IsAntialias = true };
		using var textPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
		using var font = new SKFont { Size = Math.Clamp(bitmap.Width / 30f, 16, 48) };

		foreach (var detection in firearms)
		{
			if (detection.Box is not { } box)
			{
				continue;
			}

			canvas.DrawRect(new SKRect(box.XMin, box.YMin, box.XMax, box.YMax), boxPaint);
			var text = $"{GetFirearmType(detection.Label)} {detection.Score.ToString("P0", CultureInfo.CurrentCulture)}";
			var textWidth = font.MeasureText(text);
			var labelWidth = Math.Min(bitmap.Width, textWidth + 8);
			var left = Math.Clamp((float)box.XMin, 0, bitmap.Width - labelWidth);
			var top = Math.Max(0, box.YMin - font.Size - 8);
			canvas.DrawRect(left, top, labelWidth, font.Size + 8, backgroundPaint);
			canvas.DrawText(text, left + 4, top + font.Size, SKTextAlign.Left, font, textPaint);
		}

		using var annotated = SKImage.FromBitmap(bitmap);
		using var encoded = annotated.Encode(SKEncodedImageFormat.Jpeg, 85)
			?? throw new InvalidOperationException("Não foi possível gerar a captura anotada.");
		return encoded.ToArray();
	}

	private static string GetFirearmType(string label)
	{
		var normalized = label.Trim().ToLowerInvariant();
		if (normalized.Contains("shotgun", StringComparison.Ordinal)) return "Espingarda";
		if (normalized.Contains("rifle", StringComparison.Ordinal)) return "Rifle";
		if (normalized.Contains("pistol", StringComparison.Ordinal)) return "Pistola";
		if (normalized.Contains("handgun", StringComparison.Ordinal)) return "Arma curta";
		return normalized is "gun" or "firearm" ? "Arma de fogo" : label;
	}

	private static bool IsFirearmLabel(string label)
	{
		var normalized = label.Trim().ToLowerInvariant();
		return normalized.Contains("gun", StringComparison.Ordinal)
			|| normalized.Contains("firearm", StringComparison.Ordinal)
			|| normalized.Contains("pistol", StringComparison.Ordinal)
			|| normalized.Contains("handgun", StringComparison.Ordinal)
			|| normalized.Contains("rifle", StringComparison.Ordinal)
			|| normalized.Contains("shotgun", StringComparison.Ordinal);
	}

	private void OnCameraCaptureFailed(object? sender, MediaCaptureFailedEventArgs e)
	{
		Dispatcher.Dispatch(() => CameraStatusLabel.Text = $"Falha ao capturar imagem: {e.FailureReason}");
	}
}
