using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using AppHub.Helpers;

namespace AppHub.Infrastructure;

public sealed class AppLogger
{
	private readonly object _sync = new object();

	private string _logDirectory;

	private long _maxLogSizeBytes;

	private bool _isEnabled = true;

	private Exception? _lastError;

	public Exception? LastError
	{
		get
		{
			lock (_sync)
			{
				return _lastError;
			}
		}
	}

	public AppLogger(string logDirectory)
	{
		_logDirectory = logDirectory;
	}

	public void SetLogDirectory(string logDirectory)
	{
		lock (_sync)
		{
			_logDirectory = logDirectory;
		}
	}

	public void SetLogMaxSizeBytes(long maxLogSizeBytes)
	{
		lock (_sync)
		{
			_maxLogSizeBytes = maxLogSizeBytes;
		}
	}

	public void SetEnabled(bool isEnabled)
	{
		lock (_sync)
		{
			_isEnabled = isEnabled;
		}
	}

	public void Debug(string message)
	{
		Log(LogLevel.Debug, message);
	}

	public void Info(string message)
	{
		Log(LogLevel.Info, message);
	}

	public void Warn(string message)
	{
		Log(LogLevel.Warn, message);
	}

	public void Error(string message, Exception? ex = null)
	{
		Log(LogLevel.Error, message, ex);
	}

	public void Fatal(string message, Exception? ex = null)
	{
		Log(LogLevel.Fatal, message, ex);
	}

	public int DeleteAllLogs()
	{
		lock (_sync)
		{
			if (!Directory.Exists(_logDirectory))
			{
				return 0;
			}
			int deleted = 0;
			foreach (string path in Directory.EnumerateFiles(_logDirectory, "*.log", SearchOption.TopDirectoryOnly))
			{
				if (TryDeleteLogFile(path))
				{
					deleted++;
				}
			}
			return deleted;
		}
	}

	private void Log(LogLevel level, string message, Exception? ex = null)
	{
		lock (_sync)
		{
			if (!_isEnabled)
			{
				return;
			}
			DateTime timestamp = DateTime.Now;
			string line = $"[{timestamp:HH:mm:ss}] [{level}] {message}";
			if (ex != null)
			{
				line += $" | {ex}";
			}
			try
			{
				PathHelper.EnsureDirectory(_logDirectory);
				string fileName = $"{timestamp:yyyy-MM-dd}.log";
				string path = Path.Combine(_logDirectory, fileName);
				File.AppendAllText(path, line + Environment.NewLine);
				EnforceLogLimit(fileName);
			}
			catch (Exception error) when (IsLogFileException(error))
			{
				RecordFailure($"Write or retain logs in '{_logDirectory}'", error);
			}
		}
	}

	private void EnforceLogLimit(string currentFileName)
	{
		if (_maxLogSizeBytes <= 0)
		{
			return;
		}
		List<FileInfo> files = new DirectoryInfo(_logDirectory).EnumerateFiles("*.log", SearchOption.TopDirectoryOnly).ToList();
		long totalSize = 0L;
		foreach (FileInfo file in files)
		{
			totalSize += file.Length;
		}
		if (totalSize <= _maxLogSizeBytes)
		{
			return;
		}
		// Keep the active log intact even if it alone exceeds the limit.
		foreach (FileInfo file in files
			.Where(file => !string.Equals(file.Name, currentFileName, StringComparison.OrdinalIgnoreCase))
			.OrderBy(file => file.LastWriteTimeUtc)
			.ThenBy(file => file.Name, StringComparer.OrdinalIgnoreCase))
		{
			if (totalSize <= _maxLogSizeBytes)
			{
				break;
			}
			long fileSize = file.Length;
			if (TryDeleteLogFile(file.FullName))
			{
				totalSize -= fileSize;
			}
		}
	}

	private bool TryDeleteLogFile(string path)
	{
		try
		{
			File.Delete(path);
			return true;
		}
		catch (Exception error) when (IsLogFileException(error))
		{
			RecordFailure($"Delete log '{path}'", error);
			return false;
		}
	}

	private void RecordFailure(string operation, Exception error)
	{
		_lastError = error;
		System.Diagnostics.Debug.WriteLine($"AppHub logging failed ({operation}): {error}");
	}

	private static bool IsLogFileException(Exception error)
	{
		return error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException;
	}
}
