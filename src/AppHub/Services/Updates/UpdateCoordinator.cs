using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AppHub.Infrastructure;
using AppHub.Models;
using AppHub.Models.Updates;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AppHub.Services.Updates;

// Catalog, jobs and decisions belong to the dispatcher. Workers get immutable per-operation copies.
public sealed partial class UpdateCoordinator : ObservableObject, IDisposable
{
	private readonly AppCatalogService _catalog;
	private readonly ProcessControlService _process;
	private readonly UpdateSettings _settings;
	private readonly AppLogger _logger;
	private readonly UpdateStateStore _store;
	private readonly PortableBackupService _backups;
	private readonly UpdateCheckScheduler _scheduler;
	private HttpClient _http;
	private UpdateDownloadService _downloads;
	private readonly Dictionary<UpdateSource, IUpdateProvider> _providers;
	private readonly SemaphoreSlim _install = new(1);
	private readonly Dictionary<Guid, UpdateJob> _lookup = new();
	private int _probes;
	private bool _cleaning, _disposed;
	private Task? _commit;
	private volatile ApplicationItem? _installing;
	private readonly string _root;

	public ObservableCollection<UpdateJob> Jobs { get; } = new();
	public string RecoveryWarning { get; private set; } = "";
	public bool HasActiveJobs => _probes > 0 || _cleaning || Jobs.Any(j => j.Busy);
	public bool IsCommitting => _commit is { IsCompleted: false };
	public bool HasToken => _store.HasToken;
	public int AvailableCount => Jobs.Count(j => j.HasUpdate);
	public bool HasAvailable => AvailableCount > 0;
	public event Action? Changed;
	public event Action<ApplicationItem>? Installed;

	public UpdateCoordinator(string appDataRoot, AppCatalogService catalog, ProcessControlService process,
		UpdateSettings settings, AppLogger logger)
	{
		_root = appDataRoot;
		_catalog = catalog;
		_process = process;
		_settings = settings;
		_logger = logger;
		_store = new UpdateStateStore(appDataRoot);
		_backups = new PortableBackupService(appDataRoot);
		Uri? proxy = null;
		try
		{
			proxy = GitHubHttp.ParseProxy(settings.GitHubProxy);
		}
		catch (ArgumentException)
		{
			_logger.Warn("GitHub 更新代理格式无效，已恢复系统代理。");
			settings.GitHubProxy = "";
		}
		_http = GitHubHttp.CreateClient(proxy);
		_downloads = new UpdateDownloadService(_store.CacheRoot, _store.GetToken, _http);
		_scheduler = new UpdateCheckScheduler(this, settings, logger);
		_providers = new()
		{
			[UpdateSource.GitHub] = new GitHubUpdateProvider(_store.CacheRoot, _store.GetToken, _http),
			[UpdateSource.WinGet] = new WinGetUpdateProvider(),
			[UpdateSource.Scoop] = new ScoopUpdateProvider(),
			[UpdateSource.Manual] = new ManualUpdateProvider()
		};
		RecoveryWarning = string.Join(Environment.NewLine, new UpdateRecoveryService(appDataRoot).Recover(catalog.GetAllApps()));
		Dictionary<Guid, UpdateState> saved = new();
		try
		{
			saved = _store.Load();
		}
		catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
		{
			_logger.Error("Cannot load update check history", ex);
		}
		SyncCatalog(saved);
		catalog.Changed += OnCatalogChanged;
	}

	public UpdateJob? Find(Guid id) => _lookup.GetValueOrDefault(id);

	public void Start() => _scheduler.Start();

	public void SetToken(string? token)
	{
		if (HasActiveJobs)
		{
			throw new InvalidOperationException("请等待当前更新任务完成后再更换凭据。");
		}
		_store.SetToken(token);
		_providers[UpdateSource.GitHub] = new GitHubUpdateProvider(_store.CacheRoot, _store.GetToken, _http);
	}

	public void SetGitHubProxy(string? address)
	{
		if (HasActiveJobs)
		{
			throw new InvalidOperationException("请等待检查和下载完成后再切换代理。");
		}
		Uri? proxy = GitHubHttp.ParseProxy(address);
		var previous = _http;
		_http = GitHubHttp.CreateClient(proxy);
		_providers[UpdateSource.GitHub] = new GitHubUpdateProvider(_store.CacheRoot, _store.GetToken, _http);
		_downloads = new UpdateDownloadService(_store.CacheRoot, _store.GetToken, _http);
		_settings.GitHubProxy = proxy?.GetLeftPart(UriPartial.Authority) ?? "";
		previous.Dispose();
	}

	public void SettingsChanged()
	{
		SyncCatalog();
		_scheduler.Start();
	}

	public void PrepareImport(AppConfig imported)
	{
		if (HasActiveJobs || RecoveryWarning.Length > 0 || HasPendingTransactions())
		{
			throw new InvalidOperationException("请先完成或取消更新并处理未恢复的事务。");
		}
		imported.Settings.Updates ??= new();
		// An imported configuration must not reroute this machine's authenticated requests.
		imported.Settings.Updates.GitHubProxy = _settings.GitHubProxy;
		if (imported.Apps.Any(app => app == null || app.Id == Guid.Empty) ||
			imported.Apps.Select(app => app.Id).Distinct().Count() != imported.Apps.Count)
		{
			throw new InvalidDataException("配置中的应用标识重复或无效。");
		}
		foreach (var app in imported.Apps)
		{
			if (app.SourceType == SourceType.Folder)
			{
				app.Update = null;
			}
			if (app.Update is { } profile)
			{
				if (!Enum.IsDefined(profile.Source) || !Enum.IsDefined(profile.Mode) || profile.AssetRule == null ||
					profile.PersistPaths == null || profile.AssetRule.IncludeKeywords == null || profile.AssetRule.ExcludeKeywords == null)
				{
					throw new InvalidDataException("配置包含无效的更新规则。");
				}
				profile.NeedsConfirmation = true;
				profile.AssetRule.Confirmed = false;
			}
		}
	}

	private bool HasPendingTransactions()
	{
		string folder = Path.Combine(_root, "updates", "transactions");
		return Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.json").Any();
	}

	public async Task ClearCacheAsync()
	{
		if (HasActiveJobs || RecoveryWarning.Length > 0 || HasPendingTransactions())
		{
			throw new InvalidOperationException("检查、下载或恢复期间无法清理缓存。");
		}
		_cleaning = true;
		try
		{
			await Task.Run(_store.ClearCache);
		}
		finally
		{
			_cleaning = false;
		}
	}

	private void OnCatalogChanged(object? sender, EventArgs e) => SyncCatalog();

	private static bool Configured(ApplicationItem app) => app.SourceType != SourceType.Folder && app.Update is { Enabled: true };

	private string BindingKey(ApplicationItem app) => UpdateStateStore.BindingKey(app, _settings.IncludePrerelease);

	private void SyncCatalog(Dictionary<Guid, UpdateState>? saved = null)
	{
		bool changed = false;
		var apps = _catalog.GetAllApps().Where(Configured).ToDictionary(app => app.Id);
		foreach (var job in Jobs.ToArray())
		{
			if (!apps.TryGetValue(job.App.Id, out var app) || !ReferenceEquals(job.App, app))
			{
				job.Cancel();
				if (!job.Busy)
				{
					_lookup.Remove(job.App.Id);
					Jobs.Remove(job);
					changed = true;
				}
				else
				{
					apps.Remove(job.App.Id);
				}
				continue;
			}
			apps.Remove(app.Id);
			if (ReferenceEquals(job.BoundProfile, app.Update) && job.BoundTarget == app.TargetPath &&
				job.Prerelease == (app.Update!.IncludePrerelease ?? _settings.IncludePrerelease))
			{
				continue;
			}
			string key = BindingKey(app);
			if (job.State.Binding != key)
			{
				if (job.Busy)
				{
					job.Cancel();
					continue;
				}
				job.State = new UpdateState { Binding = key, History = job.State.History };
				job.Message = "";
				job.Candidate = null;
				job.Selection = null;
				LoadSnapshots(job);
				changed = true;
			}
			job.CaptureBinding(_settings.IncludePrerelease);
			job.Notify();
		}
		foreach (var app in apps.Values)
		{
			string key = BindingKey(app);
			var state = saved?.GetValueOrDefault(app.Id);
			if (state == null || state.Binding != key)
			{
				state = new UpdateState { Binding = key, History = state?.History ?? new() };
			}
			var job = new UpdateJob(app, state);
			job.CaptureBinding(_settings.IncludePrerelease);
			LoadSnapshots(job);
			_lookup.Add(app.Id, job);
			Jobs.Add(job);
			changed = true;
		}
		if (changed)
		{
			Publish();
		}
	}

	private void LoadSnapshots(UpdateJob job)
	{
		try
		{
			job.Snapshots = job.Profile.Mode == UpdateMode.Portable && !job.NeedsConfirmation
				? _backups.GetSnapshots(job.App.Id) : Array.Empty<UpdateSnapshot>();
		}
		catch (Exception ex)
		{
			_logger.Error("Cannot read portable update snapshot", ex);
			job.Message = "读取回滚记录失败";
		}
	}

	private void Publish()
	{
		OnPropertyChanged(nameof(AvailableCount));
		OnPropertyChanged(nameof(HasAvailable));
		Changed?.Invoke();
	}

	public async Task<IReadOnlyList<string>> SearchAsync(UpdateSource source, string query, CancellationToken token)
	{
		if (_providers[source] is not IPackageProvider provider || _cleaning)
		{
			throw new InvalidOperationException("当前无法查询软件包。");
		}
		_probes++;
		try
		{
			return await Task.Run(() => provider.SearchAsync(query, token), token);
		}
		finally
		{
			_probes--;
		}
	}

	public Task<UpdateCheckResult> ProbeAsync(ApplicationItem app, CancellationToken token) =>
		QueryAsync(app, "", Guid.NewGuid(), token);

	private async Task<UpdateCheckResult> QueryAsync(ApplicationItem app, string lastId, Guid round, CancellationToken token)
	{
		if (_cleaning || !Configured(app) || app.Update!.NeedsConfirmation)
		{
			throw new InvalidOperationException("请先确认本机更新设置，并等待缓存清理完成。");
		}
		var copy = app.Clone();
		var provider = _providers[copy.Update!.Source];
		bool prerelease = copy.Update.IncludePrerelease ?? _settings.IncludePrerelease;
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
		timeout.CancelAfter(TimeSpan.FromMinutes(5));
		_probes++;
		try
		{
			return await Task.Run(() => provider.CheckAsync(copy, prerelease, lastId, round, timeout.Token), timeout.Token);
		}
		catch (OperationCanceledException) when (!token.IsCancellationRequested)
		{
			throw new TimeoutException("检查超时或共享查询已取消，请重试。");
		}
		finally
		{
			_probes--;
		}
	}

	public async Task CheckAllAsync(bool onlyDue = false)
	{
		if (_disposed || _cleaning)
		{
			return;
		}
		var cutoff = DateTime.UtcNow.AddHours(-Math.Clamp(_settings.IntervalHours, 1, 720));
		Guid round = Guid.NewGuid();
		var due = Jobs.Where(j => j.Editable && (!onlyDue || (!j.IsManual && !(j.State.CheckedUtc > cutoff)))).ToArray();
		await Task.WhenAll(due.Select(j => CheckAsync(j, round)));
		if (due.Length > 0)
		{
			await SaveStateAsync();
		}
	}

	public Task CheckAsync(UpdateJob job, Guid? round = null) =>
		RunAsync(job, async token =>
		{
			job.Stage("正在检查更新");
			job.Candidate = null;
			job.Selection = null;
			var result = await QueryAsync(job.App, job.State.InstalledRelease, round ?? Guid.NewGuid(), token);
			token.ThrowIfCancellationRequested();
			job.Candidate = result.Candidate;
			job.Selection = result.Candidate.Recommended;
			job.ConfirmedAsset = job.Profile.AssetRule.Confirmed && job.Selection != null &&
				result.Candidate.Assets.Count(a => GitHubUpdateProvider.Matches(a, job.Profile)) == 1 &&
				GitHubUpdateProvider.Matches(job.Selection, job.Profile) ? job.Selection : null;
			job.State.LocalVersion = result.LocalVersion;
			job.State.RemoteVersion = result.Candidate.Version;
			job.State.Status = result.Status;
			job.State.CheckedUtc = DateTime.UtcNow;
			job.Message = "";
			job.WriteLog(job.Summary);
		}, history: false, save: !round.HasValue);

	public void Ignore(UpdateJob job)
	{
		if (!job.Editable || job.State.RemoteVersion.Length == 0)
		{
			return;
		}
		var profile = job.Profile.Clone();
		profile.IgnoredVersion = job.Ignored ? "" : job.State.RemoteVersion;
		job.Message = "";
		_catalog.SaveUpdateProfile(job.App.Id, profile);
		Publish();
	}

	public async Task MarkInstalledAsync(UpdateJob job, string version)
	{
		if (!job.Editable || string.IsNullOrWhiteSpace(version))
		{
			return;
		}
		var profile = job.Profile.Clone();
		profile.ManualVersion = version.Trim();
		profile.IgnoredVersion = "";
		bool same = profile.ManualVersion == job.State.RemoteVersion;
		string release = same ? job.Candidate?.ReleaseId ?? "" : "";
		job.State.Binding = UpdateStateStore.BindingKey(WithProfile(job.App, profile), _settings.IncludePrerelease);
		_catalog.SaveUpdateProfile(job.App.Id, profile);
		job.State.LocalVersion = profile.ManualVersion;
		job.State.InstalledRelease = release;
		job.State.Status = same ? UpdateStatus.Current : UpdateStatus.Unknown;
		job.Message = "已手动记录 · " + profile.ManualVersion;
		Record(job);
		job.Notify();
		Publish();
		await SaveStateAsync();
	}

	private static ApplicationItem WithProfile(ApplicationItem app, UpdateProfile profile)
	{
		var copy = app.Clone();
		copy.Update = profile;
		return copy;
	}

	private async Task RunAsync(UpdateJob job, Func<CancellationToken, Task> work, bool history, bool save = true)
	{
		if (_disposed || _cleaning || !job.Editable || !Jobs.Contains(job))
		{
			return;
		}
		using var cancel = new CancellationTokenSource();
		job.Cancellation = cancel;
		job.Notify();
		Publish();
		try
		{
			await work(cancel.Token);
		}
		catch (OperationCanceledException) when (cancel.IsCancellationRequested)
		{
			job.Stage("操作已取消");
		}
		catch (UpdateRequestException ex)
		{
			job.Stage(ex.Message);
			job.WriteLog(ex.Diagnostic);
			_logger.Error($"GitHub update {job.App.Id} · {ex.Message} · {ex.Diagnostic}");
		}
		catch (Exception ex)
		{
			job.Stage("操作未完成 · " + ex.Message);
		}
		finally
		{
			if (history)
			{
				Record(job);
			}
			job.Cancellation = null;
			job.Notify();
			if (!Configured(job.App) || !ReferenceEquals(job.App, _catalog.GetAppById(job.App.Id)) ||
				job.State.Binding != BindingKey(job.App))
			{
				SyncCatalog();
			}
			Publish();
			if (save)
			{
				await SaveStateAsync();
			}
		}
	}

	private static void Record(UpdateJob job)
	{
		job.State.History.Insert(0, $"{DateTime.Now:yyyy-MM-dd HH:mm}  {job.Message}");
		if (job.State.History.Count > 20)
		{
			job.State.History.RemoveRange(20, job.State.History.Count - 20);
		}
	}

	private async Task SaveStateAsync()
	{
		try
		{
			await _store.SaveAsync(Jobs);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			_logger.Error("Cannot save update history", ex);
			ToastService.ShowWarning("无法保存更新历史。");
		}
	}

	public void Dispose()
	{
		_disposed = true;
		_scheduler.Dispose();
		_catalog.Changed -= OnCatalogChanged;
		foreach (var job in Jobs.ToArray())
		{
			job.Cancel();
		}
		_http.Dispose();
		// A commit runs entirely off-dispatcher, including its recovery journal.
		if (IsCommitting)
		{
			_commit!.GetAwaiter().GetResult();
		}
	}
}
