using SQLite;
using System.Text.Json;

namespace ArmaDetector.Services;

public sealed class DetectionHistoryService
{
	private readonly SemaphoreSlim _initializationLock = new(1, 1);
	private SQLiteAsyncConnection? _database;
	private bool _sqliteInitialized;

	private async Task<SQLiteAsyncConnection> GetDatabaseAsync()
	{
		await _initializationLock.WaitAsync();
		try
		{
			if (_database is null)
			{
				if (!_sqliteInitialized)
				{
					SQLitePCL.Batteries_V2.Init();
					_sqliteInitialized = true;
				}

				var path = Path.Combine(FileSystem.AppDataDirectory, "detection-history.db3");
				var database = new SQLiteAsyncConnection(path);
				await database.CreateTableAsync<DetectionHistoryRecord>();
				_database = database;
			}

			return _database;
		}
		finally
		{
			_initializationLock.Release();
		}
	}

	public async Task SaveAsync(
		DateTimeOffset capturedAt,
		IReadOnlyList<DetectionResult> detections,
		string summary,
		byte[] image)
	{
		var database = await GetDatabaseAsync();
		await database.InsertAsync(new DetectionHistoryRecord
		{
			CapturedAtUnixMilliseconds = capturedAt.ToUnixTimeMilliseconds(),
			DetectionsJson = JsonSerializer.Serialize(detections),
			Summary = summary,
			Image = image
		});
	}

	public async Task<List<DetectionHistoryRecord>> GetPageAsync(int? beforeId, int pageSize)
	{
		var database = await GetDatabaseAsync();
		var query = database.Table<DetectionHistoryRecord>();
		if (beforeId.HasValue)
		{
			query = query.Where(record => record.Id < beforeId.Value);
		}

		return await query.OrderByDescending(record => record.Id).Take(pageSize).ToListAsync();
	}

	public async Task ClearAsync()
	{
		var database = await GetDatabaseAsync();
		await database.DeleteAllAsync<DetectionHistoryRecord>();
	}
}

public sealed class DetectionHistoryRecord
{
	[PrimaryKey, AutoIncrement]
	public int Id { get; set; }
	public long CapturedAtUnixMilliseconds { get; set; }
	public string DetectionsJson { get; set; } = string.Empty;
	public string Summary { get; set; } = string.Empty;
	public byte[] Image { get; set; } = [];
}
