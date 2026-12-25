using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AppHub.Helpers;
using AppHub.Infrastructure;
using AppHub.Models;

namespace AppHub.Services;

public sealed class AppCatalogService
{
	private static readonly HashSet<string> SupportedFileExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
	{
		".exe",
		".lnk",
		".bat"
	};

	private readonly StorageService _storage;

	private readonly AppConfig _config;

	private readonly AppLogger _logger;

	public event EventHandler? Changed;

	internal event Action<Guid>? ProcessTrackingInvalidated;

	public AppCatalogService(StorageService storage, AppConfig config, AppLogger logger)
	{
		_storage = storage;
		_config = config;
		_logger = logger;
	}

	public IReadOnlyList<ApplicationItem> GetAllApps()
	{
		return _config.Apps.OrderBy((ApplicationItem app) => app.SortIndex).ToList();
	}

	public ApplicationItem? GetAppById(Guid id)
	{
		return _config.Apps.FirstOrDefault((ApplicationItem app) => app.Id == id);
	}

	public ApplicationItem AddApp(string path)
	{
		return CommitNewApp(CreateDraft(path));
	}

	public ApplicationItem CommitNewApp(ApplicationItem item)
	{
		ArgumentNullException.ThrowIfNull(item);
		if (GetAppById(item.Id) != null)
		{
			throw new InvalidOperationException("App already exists.");
		}
		NormalizeEditableFields(item);
		item.SortIndex = _config.Apps.Count == 0 ? 0 : _config.Apps.Max(app => app.SortIndex) + 1;
		_config.Apps.Add(item);
		try
		{
			// Publish before queuing the immutable snapshot so a failed addition cannot be saved later.
			Changed?.Invoke(this, EventArgs.Empty);
			_storage.ScheduleSave(_config);
		}
		catch
		{
			_config.Apps.Remove(item);
			throw;
		}
		return item;
	}

	public bool IsSupportedPath(string path)
	{
		if (string.IsNullOrWhiteSpace(path))
		{
			return false;
		}
		string normalizedPath = path.Trim();
		if (Directory.Exists(normalizedPath))
		{
			return true;
		}
		if (!File.Exists(normalizedPath))
		{
			return false;
		}
		string extension = Path.GetExtension(normalizedPath);
		return IsSupportedFileExtension(extension);
	}

	public IReadOnlyList<string> GetSupportedInputPaths(IEnumerable<string> paths)
	{
		ArgumentNullException.ThrowIfNull(paths, "paths");
		List<string> result = new List<string>();
		HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (string path in paths)
		{
			if (!IsSupportedPath(path))
			{
				continue;
			}
			string normalizedPath = PathHelper.NormalizePath(path.Trim());
			if (seen.Add(normalizedPath))
			{
				result.Add(path.Trim());
			}
		}
		return result;
	}

	public void SaveUpdateProfile(Guid id, AppHub.Models.Updates.UpdateProfile profile)
	{
		var app = GetAppById(id) ?? throw new InvalidOperationException("应用已移除。");
		app.Update = profile.Clone();
		SaveChanges();
	}

	public void UpdateApp(ApplicationItem item)
	{
		ApplicationItem existing = GetAppById(item.Id) ?? throw new InvalidOperationException("App not found.");
		bool trackingChanged = existing.TrackProcess != item.TrackProcess
			|| !string.Equals(existing.TargetPath, item.TargetPath, StringComparison.OrdinalIgnoreCase);
		existing.DisplayName = item.DisplayName;
		existing.SourceType = item.SourceType;
		existing.Update = item.SourceType == SourceType.Folder ? null : item.Update?.Clone();
		existing.TargetPath = item.TargetPath;
		existing.ShortcutPath = item.ShortcutPath;
		existing.Arguments = item.Arguments;
		existing.WorkingDirectory = item.WorkingDirectory;
		existing.IconSource = item.IconSource;
		existing.CustomIconPath = item.CustomIconPath;
		existing.GroupName = item.GroupName;
		existing.TrackProcess = item.TrackProcess;
		existing.IsPinned = item.IsPinned;
		existing.GroupStates = item.GroupStates;
		NormalizeEditableFields(existing);
		if (trackingChanged)
		{
			ProcessTrackingInvalidated?.Invoke(existing.Id);
		}
		SaveChanges();
	}

	public void SetPinned(Guid id, string groupScope, bool isPinned)
	{
		ApplicationItem item = GetAppById(id) ?? throw new InvalidOperationException("App not found.");
		string normalizedScope = AppGroupScope.Normalize(groupScope);
		item.SetPinned(normalizedScope, isPinned);
		if (string.Equals(normalizedScope, AppGroupScope.AllGroups, StringComparison.OrdinalIgnoreCase))
		{
			item.IsPinned = isPinned;
		}
		SaveChanges();
	}

	public void RemoveApp(Guid id)
	{
		RemoveApps(new[] { id });
	}

	public void RemoveApps(IEnumerable<Guid> appIds)
	{
		HashSet<Guid> ids = appIds.ToHashSet();
		_config.Apps.RemoveAll(app => ids.Contains(app.Id));
		foreach (Guid id in ids)
		{
			ProcessTrackingInvalidated?.Invoke(id);
		}
		SaveChanges();
	}

	public ApplicationItem RestoreApp(ApplicationItem item)
	{
		ArgumentNullException.ThrowIfNull(item, "item");
		ApplicationItem? existing = GetAppById(item.Id);
		if (existing != null)
		{
			return existing;
		}
		ApplicationItem restored = item.Clone();
		_config.Apps.Add(restored);
		SaveChanges();
		return restored;
	}

	public void ReorderApps(IReadOnlyList<Guid> ids)
	{
		for (int i = 0; i < ids.Count; i++)
		{
			ApplicationItem app = GetAppById(ids[i]);
			if (app != null)
			{
				app.SortIndex = i;
			}
		}
		SaveChanges();
	}

	public void RecordLaunch(Guid id)
	{
		ApplicationItem item = GetAppById(id) ?? throw new InvalidOperationException("App not found.");
		item.LastLaunchTime = DateTime.Now;
		SaveChanges();
	}

	private void SaveChanges()
	{
		_storage.ScheduleSave(_config);
		Changed?.Invoke(this, EventArgs.Empty);
	}

	public IReadOnlyList<ApplicationItem> SearchApps(string keyword)
	{
		if (string.IsNullOrWhiteSpace(keyword))
		{
			return GetAllApps();
		}
		string term = keyword.Trim();
		return (from app in _config.Apps
			where app.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase) || app.GroupName?.Contains(term, StringComparison.OrdinalIgnoreCase) == true
			orderby app.SortIndex
			select app).ToList();
	}

	public IReadOnlyList<string> GetGroupNames()
	{
		return _config.Apps.Select((ApplicationItem app) => NormalizeGroupName(app.GroupName))
			.Where((string groupName) => !string.IsNullOrWhiteSpace(groupName))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.OrderBy((string groupName) => groupName, StringComparer.CurrentCultureIgnoreCase)
			.ToList();
	}

	public ApplicationItem CreateDraft(string path)
	{
		if (string.IsNullOrWhiteSpace(path))
		{
			throw new ArgumentException("Path is required.", "path");
		}
		string normalizedPath = path.Trim();
		if (Directory.Exists(normalizedPath))
		{
			string directoryName = new DirectoryInfo(normalizedPath).Name;
			return new ApplicationItem
			{
				DisplayName = (string.IsNullOrWhiteSpace(directoryName) ? normalizedPath : directoryName),
				SourceType = SourceType.Folder,
				TargetPath = normalizedPath,
				WorkingDirectory = normalizedPath,
				TrackProcess = false
			};
		}
		if (!File.Exists(normalizedPath))
		{
			throw new FileNotFoundException("Path does not exist.", normalizedPath);
		}
		string extension = Path.GetExtension(normalizedPath);
		if (extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
		{
			ShortcutInfo info = ShortcutHelper.Resolve(normalizedPath);
			return new ApplicationItem
			{
				DisplayName = Path.GetFileNameWithoutExtension(normalizedPath),
				SourceType = SourceType.Shortcut,
				TargetPath = info.TargetPath,
				ShortcutPath = normalizedPath,
				Arguments = info.Arguments,
				WorkingDirectory = info.WorkingDirectory
			};
		}
		if (extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
		{
			return new ApplicationItem
			{
				DisplayName = Path.GetFileNameWithoutExtension(normalizedPath),
				SourceType = SourceType.Exe,
				TargetPath = normalizedPath,
				WorkingDirectory = (Path.GetDirectoryName(normalizedPath) ?? string.Empty)
			};
		}
		_logger.Warn("Unsupported file type: " + normalizedPath);
		throw new InvalidOperationException("Unsupported file type: " + normalizedPath);
	}

	private static bool IsSupportedFileExtension(string extension)
	{
		return SupportedFileExtensions.Contains(extension);
	}

	private static void NormalizeEditableFields(ApplicationItem item)
	{
		if (item.IconSource != IconSource.Custom)
		{
			item.CustomIconPath = null;
		}
		item.GroupName = NormalizeGroupName(item.GroupName);
		item.GroupStates = NormalizeGroupStates(item.GroupStates);
	}

	private static string NormalizeGroupName(string? groupName)
	{
		return string.IsNullOrWhiteSpace(groupName) ? string.Empty : groupName.Trim();
	}

	private static Dictionary<string, ApplicationGroupState> NormalizeGroupStates(Dictionary<string, ApplicationGroupState>? source)
	{
		Dictionary<string, ApplicationGroupState> result = new Dictionary<string, ApplicationGroupState>();
		if (source == null)
		{
			return result;
		}
		foreach (KeyValuePair<string, ApplicationGroupState> pair in source)
		{
			string scope = AppGroupScope.Normalize(pair.Key);
			result[scope] = new ApplicationGroupState
			{
				IsPinned = pair.Value?.IsPinned ?? false
			};
		}
		return result;
	}
}
