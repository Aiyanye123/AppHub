using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AppHub.Models;
using AppHub.Models.Updates;
using Microsoft.VisualBasic.FileIO;

namespace AppHub.Services.Updates;

public sealed class UpdateStateStore
{
	private readonly string _statePath;
	private readonly string _credentialPath;
	private readonly SemaphoreSlim _writer = new(1);
	public string CacheRoot { get; }
	public bool HasToken => File.Exists(_credentialPath);

	public UpdateStateStore(string appDataRoot)
	{
		string root = Path.GetFullPath(appDataRoot);
		_statePath = Path.Combine(root, "updates", "state.json");
		_credentialPath = Path.Combine(root, "updates", "github.dpapi");
		CacheRoot = Path.Combine(root, "cache", "updates");
	}

	public static string BindingKey(ApplicationItem app, bool includePrerelease)
	{
		var profile = app.Update!.Clone();
		profile.IgnoredVersion = "";
		profile.IncludePrerelease ??= includePrerelease;
		byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { app.TargetPath, profile });
		return Convert.ToHexString(SHA512.HashData(bytes));
	}

	public Dictionary<Guid, UpdateState> Load()
	{
		if (!File.Exists(_statePath))
		{
			return new();
		}
		return JsonSerializer.Deserialize<Dictionary<Guid, UpdateState>>(File.ReadAllBytes(_statePath)) ?? new();
	}

	public async Task SaveAsync(IEnumerable<UpdateJob> jobs)
	{
		// Capture on the catalog thread, serialize writes in the same order.
		byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(jobs.ToDictionary(job => job.App.Id, job => job.State));
		await _writer.WaitAsync();
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
			await File.WriteAllBytesAsync(_statePath + ".tmp", bytes);
			File.Move(_statePath + ".tmp", _statePath, true);
		}
		finally
		{
			_writer.Release();
		}
	}

	public string? GetToken()
	{
		if (!HasToken)
		{
			return null;
		}
		byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(_credentialPath), null, DataProtectionScope.CurrentUser);
		try
		{
			return Encoding.UTF8.GetString(plain);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(plain);
		}
	}

	public void SetToken(string? token)
	{
		if (string.IsNullOrWhiteSpace(token))
		{
			if (HasToken)
			{
				FileSystem.DeleteFile(_credentialPath, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
			}
			return;
		}
		if (token.Trim().Any(char.IsWhiteSpace))
		{
			throw new ArgumentException("令牌不能包含空白字符。");
		}
		Directory.CreateDirectory(Path.GetDirectoryName(_credentialPath)!);
		byte[] plain = Encoding.UTF8.GetBytes(token.Trim());
		try
		{
			File.WriteAllBytes(_credentialPath + ".tmp", ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser));
			File.Move(_credentialPath + ".tmp", _credentialPath, true);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(plain);
		}
	}

	public void ClearCache()
	{
		foreach (string component in new[] { "http", "releases", "downloads" })
		{
			string path = Path.Combine(CacheRoot, component);
			if (!Directory.Exists(path))
			{
				continue;
			}
			for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
			{
				if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
				{
					throw new IOException("缓存路径包含目录链接，已停止清理。");
				}
			}
			FileSystem.DeleteDirectory(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
		}
	}
}
