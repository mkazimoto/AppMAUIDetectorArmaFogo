using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ArmaDetector.Services;

public sealed class HuggingFaceDetectionService(HttpClient httpClient)
{
	private const long MaximumModelSize = 1024L * 1024 * 1024;
	private const string BundledModelId = "tinylens/weapon-detector-small";
	private const string BundledModelFile = "onnx/model_quantized.onnx";
	private readonly ConcurrentDictionary<string, Lazy<InferenceSession>> _sessions = new(StringComparer.Ordinal);
	private readonly ConcurrentDictionary<string, IReadOnlyDictionary<int, string>> _labels = new(StringComparer.Ordinal);
	private readonly ConcurrentDictionary<string, ImagePreprocessor> _preprocessors = new(StringComparer.Ordinal);

	public async Task<IReadOnlyList<DetectionResult>> DetectAsync(
		byte[] image,
		string modelId,
		string modelFileName,
		float minimumConfidence,
		CancellationToken cancellationToken)
	{
		if (image.Length == 0)
		{
			throw new ArgumentException("A imagem capturada está vazia.", nameof(image));
		}

		if (string.IsNullOrWhiteSpace(modelId))
		{
			throw new ArgumentException("Informe o ID do modelo Hugging Face.", nameof(modelId));
		}

		if (!IsValidRepositoryId(modelId))
		{
			throw new ArgumentException("O ID do repositório deve estar no formato organização/modelo.", nameof(modelId));
		}

		if (!IsValidModelFileName(modelFileName))
		{
			throw new ArgumentException("Informe o caminho de um arquivo .onnx no repositório.", nameof(modelFileName));
		}

		if (!float.IsFinite(minimumConfidence) || minimumConfidence < 0 || minimumConfidence > 1)
		{
			throw new ArgumentOutOfRangeException(nameof(minimumConfidence), "A confiança mínima deve estar entre 0 e 1.");
		}

		var modelPath = await EnsureModelDownloadedAsync(modelId, modelFileName, cancellationToken);
		var labels = await GetLabelsAsync(modelId, cancellationToken);
		var preprocessor = await GetPreprocessorAsync(modelId, cancellationToken);
		var session = _sessions.GetOrAdd(
			modelPath,
			static path => new Lazy<InferenceSession>(() => new InferenceSession(path), LazyThreadSafetyMode.ExecutionAndPublication)).Value;

		return await Task.Run(() => RunInference(session, image, labels, preprocessor, minimumConfidence), cancellationToken);
	}

	private async Task<string> EnsureModelDownloadedAsync(
		string modelId,
		string modelFileName,
		CancellationToken cancellationToken)
	{
		var cacheDirectory = Path.Combine(FileSystem.AppDataDirectory, "models");
		Directory.CreateDirectory(cacheDirectory);
		var cacheName = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{modelId}/{modelFileName}")));
		var modelPath = Path.Combine(cacheDirectory, $"{cacheName}.onnx");
		if (File.Exists(modelPath))
		{
			return modelPath;
		}

		var bundledAssetName = GetBundledAssetName(modelId, modelFileName);
		if (bundledAssetName is not null)
		{
			await CopyBundledAssetAsync(bundledAssetName, modelPath, cancellationToken);
			return modelPath;
		}

		var downloadUrl = BuildHubUrl(modelId, modelFileName);
		using var response = await httpClient.GetAsync(
			downloadUrl,
			HttpCompletionOption.ResponseHeadersRead,
			cancellationToken);
		if (!response.IsSuccessStatusCode)
		{
			var detail = await response.Content.ReadAsStringAsync(cancellationToken);
			throw new HttpRequestException(
				$"Não foi possível baixar o modelo ONNX do Hugging Face ({(int)response.StatusCode}): {detail}",
				null,
				response.StatusCode);
		}

		if (response.Content.Headers.ContentLength is > MaximumModelSize)
		{
			throw new InvalidOperationException("O modelo excede o limite de 1 GB para download no dispositivo.");
		}

		var temporaryPath = $"{modelPath}.download";
		try
		{
			await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
			await using var destination = File.Create(temporaryPath);
			var buffer = new byte[81920];
			long totalBytes = 0;
			int bytesRead;
			while ((bytesRead = await source.ReadAsync(buffer, cancellationToken)) > 0)
			{
				totalBytes += bytesRead;
				if (totalBytes > MaximumModelSize)
				{
					throw new InvalidOperationException("O modelo excede o limite de 1 GB para download no dispositivo.");
				}

				await destination.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
			}
			await destination.FlushAsync(cancellationToken);
			File.Move(temporaryPath, modelPath, true);
		}
		finally
		{
			if (File.Exists(temporaryPath))
			{
				File.Delete(temporaryPath);
			}
		}

		return modelPath;
	}

	private async Task<IReadOnlyDictionary<int, string>> GetLabelsAsync(
		string modelId,
		CancellationToken cancellationToken)
	{
		if (_labels.TryGetValue(modelId, out var cachedLabels))
		{
			return cachedLabels;
		}

		var configJson = await GetMetadataAsync(modelId, "config.json", cancellationToken);
		using var config = JsonDocument.Parse(configJson);
		if (!config.RootElement.TryGetProperty("id2label", out var idToLabel) ||
			idToLabel.ValueKind != JsonValueKind.Object)
		{
			throw new InvalidOperationException("O config.json do modelo precisa conter o mapa id2label.");
		}

		var labels = new Dictionary<int, string>();
		foreach (var label in idToLabel.EnumerateObject())
		{
			if (int.TryParse(label.Name, out var index) && label.Value.ValueKind == JsonValueKind.String)
			{
				labels[index] = label.Value.GetString() ?? string.Empty;
			}
		}

		if (labels.Count == 0)
		{
			throw new InvalidOperationException("O mapa id2label do modelo está vazio ou inválido.");
		}

		return _labels.GetOrAdd(modelId, labels);
	}

	private async Task<ImagePreprocessor> GetPreprocessorAsync(
		string modelId,
		CancellationToken cancellationToken)
	{
		if (_preprocessors.TryGetValue(modelId, out var cachedPreprocessor))
		{
			return cachedPreprocessor;
		}

		var preprocessorJson = await GetMetadataAsync(modelId, "preprocessor_config.json", cancellationToken);
		using var config = JsonDocument.Parse(preprocessorJson);
		var root = config.RootElement;
		var doRescale = GetBoolean(root, "do_rescale", true);
		var doNormalize = GetBoolean(root, "do_normalize", true);
		var rescaleFactor = GetNumber(root, "rescale_factor", 1f / 255f);
		var mean = GetNumberArray(root, "image_mean", [0.485f, 0.456f, 0.406f]);
		var standardDeviation = GetNumberArray(root, "image_std", [0.229f, 0.224f, 0.225f]);
		if (mean.Length != 3 ||
			standardDeviation.Length != 3 ||
			mean.Any(value => !float.IsFinite(value)) ||
			standardDeviation.Any(value => !float.IsFinite(value) || value == 0) ||
			!float.IsFinite(rescaleFactor))
		{
			throw new InvalidOperationException("As estatísticas de normalização do preprocessor_config.json são inválidas.");
		}

		return _preprocessors.GetOrAdd(
			modelId,
			new ImagePreprocessor(doRescale, doNormalize, rescaleFactor, mean, standardDeviation));
	}

	private async Task<string> GetMetadataAsync(
		string modelId,
		string fileName,
		CancellationToken cancellationToken)
	{
		var metadataDirectory = Path.Combine(FileSystem.AppDataDirectory, "models", "metadata");
		Directory.CreateDirectory(metadataDirectory);
		var cacheName = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{modelId}/{fileName}")));
		var metadataPath = Path.Combine(metadataDirectory, $"{cacheName}.json");
		if (File.Exists(metadataPath))
		{
			return await File.ReadAllTextAsync(metadataPath, cancellationToken);
		}

		var bundledAssetName = GetBundledAssetName(modelId, fileName);
		string content;
		if (bundledAssetName is not null)
		{
			await using var bundledStream = await FileSystem.OpenAppPackageFileAsync(bundledAssetName);
			using var reader = new StreamReader(bundledStream);
			content = await reader.ReadToEndAsync(cancellationToken);
		}
		else
		{
			using var response = await httpClient.GetAsync(BuildHubUrl(modelId, fileName), cancellationToken);
			if (!response.IsSuccessStatusCode)
			{
				throw new HttpRequestException(
					$"Não foi possível baixar {fileName} do Hugging Face ({(int)response.StatusCode}).",
					null,
					response.StatusCode);
			}

			content = await response.Content.ReadAsStringAsync(cancellationToken);
		}

		var temporaryPath = $"{metadataPath}.download";
		try
		{
			await File.WriteAllTextAsync(temporaryPath, content, cancellationToken);
			File.Move(temporaryPath, metadataPath, true);
		}
		finally
		{
			if (File.Exists(temporaryPath))
			{
				File.Delete(temporaryPath);
			}
		}

		return content;
	}

	private static async Task CopyBundledAssetAsync(
		string assetName,
		string destinationPath,
		CancellationToken cancellationToken)
	{
		var temporaryPath = $"{destinationPath}.download";
		try
		{
			await using var source = await FileSystem.OpenAppPackageFileAsync(assetName);
			await using var destination = File.Create(temporaryPath);
			await source.CopyToAsync(destination, cancellationToken);
			await destination.FlushAsync(cancellationToken);
			File.Move(temporaryPath, destinationPath, true);
		}
		finally
		{
			if (File.Exists(temporaryPath))
			{
				File.Delete(temporaryPath);
			}
		}
	}

	private static string? GetBundledAssetName(string modelId, string fileName)
	{
		if (!string.Equals(modelId, BundledModelId, StringComparison.Ordinal))
		{
			return null;
		}

		return fileName switch
		{
			BundledModelFile => "Models/weapon-detector-small.onnx",
			"config.json" => "Models/config.json",
			"preprocessor_config.json" => "Models/preprocessor_config.json",
			_ => null
		};
	}

	private static IReadOnlyList<DetectionResult> RunInference(
		InferenceSession session,
		byte[] image,
		IReadOnlyDictionary<int, string> labels,
		ImagePreprocessor preprocessor,
		float minimumConfidence)
	{
		using var bitmap = SKBitmap.Decode(image)
			?? throw new InvalidOperationException("A câmera retornou uma imagem que não pôde ser decodificada.");

		var inputMetadata = session.InputMetadata.FirstOrDefault();
		if (string.IsNullOrEmpty(inputMetadata.Key))
		{
			throw new InvalidOperationException("O modelo ONNX não possui uma entrada válida.");
		}

		var inputShape = inputMetadata.Value.Dimensions;
		var height = inputShape.Length > 2 && inputShape[^2] > 0 ? inputShape[^2] : 800;
		var width = inputShape.Length > 3 && inputShape[^1] > 0 ? inputShape[^1] : 800;
		using var resized = bitmap.Resize(
			new SKImageInfo(width, height),
			new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
			?? throw new InvalidOperationException("Não foi possível redimensionar a imagem para o modelo.");

		var tensor = new DenseTensor<float>(new[] { 1, 3, height, width });
		for (var y = 0; y < height; y++)
		{
			for (var x = 0; x < width; x++)
			{
				var color = resized.GetPixel(x, y);
				tensor[0, 0, y, x] = preprocessor.Process(color.Red, 0);
				tensor[0, 1, y, x] = preprocessor.Process(color.Green, 1);
				tensor[0, 2, y, x] = preprocessor.Process(color.Blue, 2);
			}
		}

		var input = NamedOnnxValue.CreateFromTensor(inputMetadata.Key, tensor);
		using var outputs = session.Run(new[] { input });
		var classScoresOutput = outputs.FirstOrDefault(output =>
			output.Name.Contains("logits", StringComparison.OrdinalIgnoreCase));
		var isLogits = classScoresOutput is not null;
		classScoresOutput ??= outputs.FirstOrDefault(output =>
			output.Name.Contains("scores", StringComparison.OrdinalIgnoreCase));
		var boxesOutput = outputs.FirstOrDefault(output =>
			output.Name.Contains("pred_boxes", StringComparison.OrdinalIgnoreCase))
			?? outputs.FirstOrDefault(output => output.Name.Contains("boxes", StringComparison.OrdinalIgnoreCase));
		if (classScoresOutput is null || boxesOutput is null)
		{
			throw new InvalidOperationException(
				"O modelo ONNX precisa produzir scores/boxes ou logits/pred_boxes.");
		}

		var classScores = classScoresOutput.AsTensor<float>();
		var boxes = boxesOutput.AsTensor<float>();
		if (classScores.Rank != 3 || boxes.Rank != 3 || boxes.Dimensions[^1] != 4)
		{
			throw new InvalidOperationException("As saídas do modelo ONNX não possuem um formato de detecção compatível.");
		}

		var classCount = classScores.Dimensions[^1] - (isLogits ? 1 : 0);
		var result = new List<DetectionResult>();
		for (var query = 0; query < classScores.Dimensions[1]; query++)
		{
			var bestClass = 0;
			var bestLogit = float.NegativeInfinity;
			var maxLogit = float.NegativeInfinity;
			for (var classIndex = 0; classIndex < classCount; classIndex++)
			{
				maxLogit = Math.Max(maxLogit, classScores[0, query, classIndex]);
				if (classScores[0, query, classIndex] > bestLogit)
				{
					bestClass = classIndex;
					bestLogit = classScores[0, query, classIndex];
				}
			}

			if (isLogits)
			{
				var denominator = 0d;
				for (var classIndex = 0; classIndex < classCount; classIndex++)
				{
					denominator += Math.Exp(classScores[0, query, classIndex] - maxLogit);
				}
				denominator += Math.Exp(classScores[0, query, classCount] - maxLogit);
				var score = (float)(Math.Exp(bestLogit - maxLogit) / denominator);
				AddDetection(score, bestClass);
			}
			else
			{
				for (var classIndex = 0; classIndex < classCount; classIndex++)
				{
					AddDetection(classScores[0, query, classIndex], classIndex);
				}
			}

			void AddDetection(float score, int classIndex)
			{
				if (score < minimumConfidence || !labels.TryGetValue(classIndex, out var label))
				{
					return;
				}

				var centerX = boxes[0, query, 0] * bitmap.Width;
				var centerY = boxes[0, query, 1] * bitmap.Height;
				var boxWidth = boxes[0, query, 2] * bitmap.Width;
				var boxHeight = boxes[0, query, 3] * bitmap.Height;
				result.Add(new DetectionResult
				{
					Label = label,
					Score = score,
					Box = new DetectionBox
					{
						XMin = (int)Math.Clamp(centerX - boxWidth / 2, 0, bitmap.Width),
						YMin = (int)Math.Clamp(centerY - boxHeight / 2, 0, bitmap.Height),
						XMax = (int)Math.Clamp(centerX + boxWidth / 2, 0, bitmap.Width),
						YMax = (int)Math.Clamp(centerY + boxHeight / 2, 0, bitmap.Height)
					}
				});
			}
		}

		return result;
	}

	private static bool GetBoolean(JsonElement root, string propertyName, bool defaultValue)
	{
		return root.TryGetProperty(propertyName, out var value) &&
			value.ValueKind is JsonValueKind.True or JsonValueKind.False
			? value.GetBoolean()
			: defaultValue;
	}

	private static float GetNumber(JsonElement root, string propertyName, float defaultValue)
	{
		return root.TryGetProperty(propertyName, out var value) && value.TryGetSingle(out var number)
			? number
			: defaultValue;
	}

	private static float[] GetNumberArray(JsonElement root, string propertyName, float[] defaultValue)
	{
		if (!root.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.Array)
		{
			return defaultValue;
		}

		return value.EnumerateArray()
			.Select(item => item.TryGetSingle(out var number) ? number : float.NaN)
			.ToArray();
	}

	private static string BuildHubUrl(string modelId, string fileName)
	{
		var repository = string.Join("/", modelId.Split('/').Select(Uri.EscapeDataString));
		var path = string.Join("/", fileName.Split('/').Select(Uri.EscapeDataString));
		return $"https://huggingface.co/{repository}/resolve/main/{path}";
	}

	private static bool IsValidRepositoryId(string modelId)
	{
		var segments = modelId.Split('/');
		return segments.Length == 2 && segments.All(IsValidPathSegment);
	}

	private static bool IsValidModelFileName(string fileName)
	{
		return !string.IsNullOrWhiteSpace(fileName) &&
			fileName.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase) &&
			fileName.Split('/').All(IsValidPathSegment);
	}

	private static bool IsValidPathSegment(string segment)
	{
		return segment.Length > 0 &&
			segment != "." &&
			segment != ".." &&
			segment.All(character => char.IsLetterOrDigit(character) || character is '-' or '_' or '.');
	}

	private sealed record ImagePreprocessor(
		bool DoRescale,
		bool DoNormalize,
		float RescaleFactor,
		float[] Mean,
		float[] StandardDeviation)
	{
		public float Process(float channelValue, int channel)
		{
			var value = DoRescale ? channelValue * RescaleFactor : channelValue / 255f;
			return DoNormalize ? (value - Mean[channel]) / StandardDeviation[channel] : value;
		}
	}
}

public sealed class DetectionResult
{
	[JsonPropertyName("label")]
	public string Label { get; init; } = string.Empty;

	[JsonPropertyName("score")]
	public double Score { get; init; }

	[JsonPropertyName("box")]
	public DetectionBox? Box { get; init; }
}

public sealed class DetectionBox
{
	[JsonPropertyName("xmin")]
	public int XMin { get; init; }

	[JsonPropertyName("ymin")]
	public int YMin { get; init; }

	[JsonPropertyName("xmax")]
	public int XMax { get; init; }

	[JsonPropertyName("ymax")]
	public int YMax { get; init; }
}
