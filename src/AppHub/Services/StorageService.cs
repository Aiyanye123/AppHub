using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using AppHub.Helpers;

namespace AppHub.Services;

public sealed class StorageService : IDisposable
{
	private const string ConfigFileName = "config.json";

	private readonly JsonSerializerOptions _jsonOptions = new JsonSerializerOptions
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		WriteIndented = true
	};

	private readonly object _sync = new object();

	private readonly string _appDataDirectory;

	private Timer? _debounceTimer;

	private string? _pendingJson;

	private long _saveDueAt;

	private bool _sealedForRestart;

	private bool _disposed;

	internal event Action<Exception>? BackgroundSaveFailed;

	public StorageService()
		: this(PathHelper.GetAppDataDirectory())
	{
	}

	public StorageService(string appDataDirectory)
	{
		if (string.IsNullOrWhiteSpace(appDataDirectory))
		{
			throw new ArgumentException("App data directory is required.", nameof(appDataDirectory));
		}

		_appDataDirectory = Path.GetFullPath(appDataDirectory);
	}

	public T? Load<T>()
	{
		lock (_sync)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			string path = Path.Combine(_appDataDirectory, ConfigFileName);
			ReadResult primary = ReadFile(path, out T? value);
			if (primary == ReadResult.Valid)
			{
				return value;
			}

			if (primary == ReadResult.Invalid)
			{
				CopyReplacing(path, path + ".corrupt");
			}

			string backupPath = path + ".bak";
			if (ReadFile(backupPath, out value) != ReadResult.Valid)
			{
				return default;
			}

			CopyReplacing(backupPath, path);
			return value;
		}
	}

	public void Save<T>(T data)
	{
		lock (_sync)
		{
			EnsureWritable();
			WriteFile(JsonSerializer.Serialize(data, _jsonOptions));
			ClearPending();
		}
	}

	public void SaveForRestart<T>(T data)
	{
		lock (_sync)
		{
			EnsureWritable();
			string json = JsonSerializer.Serialize(data, _jsonOptions);
			FlushPending();
			WriteFile(json);
			_sealedForRestart = true;
		}
	}

	private void EnsureWritable()
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (_sealedForRestart)
		{
			throw new InvalidOperationException("Configuration has already been saved for restart.");
		}
	}

	public void ScheduleSave<T>(T data, int debounceMs = 500)
	{
		lock (_sync)
		{
			if (_sealedForRestart)
			{
				return;
			}
			ObjectDisposedException.ThrowIf(_disposed, this);
			ArgumentOutOfRangeException.ThrowIfLessThan(debounceMs, Timeout.Infinite);
			_pendingJson = JsonSerializer.Serialize(data, _jsonOptions);
			_saveDueAt = debounceMs == Timeout.Infinite ? long.MaxValue : Environment.TickCount64 + debounceMs;
			_debounceTimer ??= new Timer(OnDebounceElapsed);
			_debounceTimer.Change(debounceMs, Timeout.Infinite);
		}
	}

	public string GetPath(string filename)
	{
		PathHelper.EnsureDirectory(_appDataDirectory);
		return Path.Combine(_appDataDirectory, filename);
	}

	public void FlushNow()
	{
		lock (_sync)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			FlushPending();
		}
	}

	private void OnDebounceElapsed(object? state)
	{
		try
		{
			lock (_sync)
			{
				if (_disposed || _pendingJson == null || _saveDueAt == long.MaxValue)
				{
					return;
				}
				long remaining = _saveDueAt - Environment.TickCount64;
				if (remaining > 0)
				{
					_debounceTimer!.Change(remaining, Timeout.Infinite);
					return;
				}
				FlushPending();
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			System.Diagnostics.Trace.TraceError("Could not save AppHub configuration: {0}", ex);
			BackgroundSaveFailed?.Invoke(ex);
		}
	}

	private void FlushPending()
	{
		if (_pendingJson != null)
		{
			WriteFile(_pendingJson);
			ClearPending();
		}
	}

	private void ClearPending()
	{
		_pendingJson = null;
		_debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
	}

	private ReadResult ReadFile<T>(string path, out T? value)
	{
		value = default;
		try
		{
			string json = File.ReadAllText(path);
			if (string.IsNullOrWhiteSpace(json))
			{
				return ReadResult.Invalid;
			}

			value = JsonSerializer.Deserialize<T>(json, _jsonOptions);
			return value != null ? ReadResult.Valid : ReadResult.Invalid;
		}
		catch (JsonException)
		{
			return ReadResult.Invalid;
		}
		catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
		{
			return ReadResult.Missing;
		}
	}

	private void WriteFile(string json)
	{
		string path = GetPath(ConfigFileName);
		string tempPath = path + ".tmp";
		File.WriteAllText(tempPath, json);
		if (File.Exists(path))
		{
			File.Replace(tempPath, path, path + ".bak");
		}
		else
		{
			File.Move(tempPath, path);
		}
	}

	private static void CopyReplacing(string source, string destination)
	{
		string tempPath = destination + ".tmp";
		File.Copy(source, tempPath, overwrite: true);
		File.Move(tempPath, destination, overwrite: true);
	}

	public void Dispose()
	{
		lock (_sync)
		{
			if (_disposed)
			{
				return;
			}
			try
			{
				FlushPending();
			}
			finally
			{
				_disposed = true;
				_debounceTimer?.Dispose();
			}
		}
	}

	private enum ReadResult
	{
		Missing,
		Invalid,
		Valid
	}
}
