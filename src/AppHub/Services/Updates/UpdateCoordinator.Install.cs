using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AppHub.Models;
using AppHub.Models.Updates;

namespace AppHub.Services.Updates;

public sealed partial class UpdateCoordinator
{
	internal string BackupNotice => _settings.BackupCount <= 0 ? "\n当前保留份数为 0，完成后无法从更新中心回滚。" : "";

	public void ConfirmAsset(UpdateJob job)
	{
		if (!job.Editable || job.Selection is not { } asset || job.Candidate?.Assets.Contains(asset) != true)
		{
			return;
		}
		var profile = job.Profile.Clone();
		var rule = GitHubUpdateProvider.Remember(asset);
		rule.Pattern = profile.AssetRule.Pattern;
		rule.Confirmed = true;
		profile.AssetRule = rule;
		job.State.Binding = UpdateStateStore.BindingKey(WithProfile(job.App, profile), _settings.IncludePrerelease);
		job.ConfirmedAsset = asset;
		_catalog.SaveUpdateProfile(job.App.Id, profile);
		job.WriteLog("已确认资源：" + asset.Name);
		job.Notify();
	}

	public async Task ApplyAllAsync()
	{
		var targets = Jobs.Where(j => j.HasUpdate && j.Editable && j.State.Status == UpdateStatus.Available).ToArray();
		var round = Guid.NewGuid();
		await Task.WhenAll(targets.Where(j => j.Candidate == null).Select(j => CheckAsync(j, round)));
		await Task.WhenAll(targets.Where(j => j.CanInstall && j.State.Status == UpdateStatus.Available)
			.Select(j => ApplyAsync(j)));
	}

	public Task ApplyAsync(UpdateJob job, UpdateSnapshot? snapshot = null, bool restoreData = false)
	{
		if (snapshot == null && !job.CanInstall)
		{
			return Task.CompletedTask;
		}
		if (snapshot != null && (!job.Snapshots.Contains(snapshot) || job.Profile.Mode != UpdateMode.Portable))
		{
			return Task.CompletedTask;
		}
		return RunAsync(job, async token =>
		{
			var app = job.App.Clone();
			string? file = null;
			IUpdateApplier applier;
			if (snapshot != null)
			{
				applier = new PortableUpdateApplier(_backups);
			}
			else if (job.Profile.Source == UpdateSource.GitHub)
			{
				UpdateAsset asset = job.Selection!;
				if (asset != job.ConfirmedAsset || !job.Candidate!.Assets.Contains(asset))
				{
					throw new InvalidOperationException("请先确认当前版本的下载资源。");
				}
				string extension = Path.GetExtension(asset.Name).ToLowerInvariant();
				applier = (job.Profile.Mode, extension) switch
				{
					(UpdateMode.Portable, ".zip") => new PortableUpdateApplier(_backups),
					(UpdateMode.Installer, ".exe" or ".msi") => new InstallerUpdateApplier(),
					_ => new DownloadOnlyApplier()
				};
				job.Stage($"下载 {asset.Name} · {asset.SizeText}");
				var progress = new Progress<int>(value =>
				{
					if (job.Cancellation?.Token == token && job.Message.StartsWith("下载 ", StringComparison.Ordinal))
					{
						job.SetProgress(value);
					}
				});
				file = await _downloads.DownloadAsync(app, asset, progress, token, new Progress<string>(job.WriteLog));
				job.WriteLog("保存位置：" + file);
				job.WriteLog(asset.Digest == null ? "下载完成 · 发布者未提供摘要" : "下载完成 · 摘要一致");
			}
			else
			{
				var provider = (IPackageProvider)_providers[job.Profile.Source];
				applier = job.Profile.Source == UpdateSource.WinGet ? new WinGetUpdateApplier(provider) : new ScoopUpdateApplier(provider);
			}

			var operation = new UpdateOperation(this, job, app, file, snapshot, restoreData, token);
			var outcome = await applier.ApplyAsync(operation);
			if (outcome.InstalledVersion != null)
			{
				job.State.LocalVersion = outcome.InstalledVersion;
				job.State.InstalledRelease = snapshot == null ? job.Candidate!.ReleaseId : "";
				job.State.Status = snapshot == null ? UpdateStatus.Current :
					UpdateVersionService.GetStatus(outcome.InstalledVersion, job.State.RemoteVersion);
				if (!string.IsNullOrEmpty(job.Profile.ManualVersion))
				{
					var profile = job.Profile.Clone();
					profile.ManualVersion = outcome.InstalledVersion;
					job.State.Binding = UpdateStateStore.BindingKey(WithProfile(job.App, profile), _settings.IncludePrerelease);
					_catalog.SaveUpdateProfile(job.App.Id, profile);
				}
			}
			job.Stage(outcome.Message);
			if (outcome.Refresh)
			{
				LoadSnapshots(job);
				Installed?.Invoke(job.App);
			}
		}, history: true);
	}

	internal IReadOnlyList<ApplicationItem> GetCatalogSnapshot() =>
		_catalog.GetAllApps().Select(app => app.Clone()).ToArray();

	public bool BlocksLaunch(ApplicationItem app)
	{
		var active = _installing;
		if (RecoveryWarning.Length > 0 && app.Update?.Mode == UpdateMode.Portable)
		{
			return true;
		}
		if (active == null)
		{
			return false;
		}
		if (active.Id == app.Id || string.Equals(active.TargetPath, app.TargetPath, StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}
		var profile = active.Update!;
		if (profile.Mode == UpdateMode.Portable && Path.IsPathFullyQualified(profile.InstallRoot) &&
			PortablePaths.Contains(Path.GetFullPath(profile.InstallRoot), Path.GetFullPath(app.TargetPath)))
		{
			return true;
		}
		return profile.Source is UpdateSource.WinGet or UpdateSource.Scoop && profile.Source == app.Update?.Source &&
			string.Equals(profile.PackageId, app.Update.PackageId, StringComparison.OrdinalIgnoreCase);
	}

	internal async Task<UpdateOutcome> InstallAsync(UpdateOperation op, bool portable, Func<Task<UpdateOutcome>> execute)
	{
		op.Job.Stage("正在等待安装");
		await _install.WaitAsync(op.Token);
		try
		{
			_installing = op.App;
			if (portable && RecoveryWarning.Length != 0)
			{
				throw new IOException("存在尚未恢复的事务，请先处理更新中心中的恢复提示。");
			}
			while (true)
			{
				op.Job.Stage("检查运行进程与文件占用");
				var owners = await Task.Run(() => UpdateFileLocks.FindOwners(op.App, portable, op.Token), op.Token);
				var status = await Task.Run(() => _process.GetRunningStatus(op.App.Id), op.Token);
				if (owners.Length == 0 && !status.IsRunning)
				{
					break;
				}
				string names = owners.Length > 0 ? string.Join("、", owners) : op.App.DisplayName;
				var answer = await op.Job.AskAsync(UpdatePrompt.Occupied,
					$"请保存工作并关闭 {names}。仅向本应用请求正常关闭，其他占用者请手动退出。", op.Token);
				if (answer == UpdateDecision.CloseNormally)
				{
					op.Job.Stage("等待正常退出");
					await _process.RequestGracefulExitAsync(op.App.Id, op.Token);
				}
			}
			op.Token.ThrowIfCancellationRequested();
			if (_disposed || !ReferenceEquals(_catalog.GetAppById(op.App.Id), op.Job.App) ||
				BindingKey(op.Job.App) != op.Job.State.Binding)
			{
				throw new InvalidOperationException("应用配置已变化，请重新检查更新。");
			}
			return await execute();
		}
		finally
		{
			_installing = null;
			_install.Release();
		}
	}

	internal async Task CommitAsync(UpdateOperation op, PortablePlan plan)
	{
		var apps = GetCatalogSnapshot();
		int keep = Math.Clamp(_settings.BackupCount, 0, 20);
		op.Token.ThrowIfCancellationRequested();
		op.Job.Critical = true;
		op.Job.Notify();
		try
		{
			_commit = Task.Run(() =>
			{
				// The catalog may have gained another entry while awaiting the preview.
				PortablePaths.InstallRoot(op.App, apps, _root);
				_backups.Commit(plan, keep, () =>
				{
					if (op.Profile.ManualVersion.Length > 0)
					{
						return;
					}
					string expected = op.Rollback?.Version ?? op.Candidate.Version;
					string actual = UpdateVersionService.ReadLocal(op.App);
					if (UpdateVersionService.TryCompareVersions(actual, expected, out int result) && result != 0)
					{
						throw new InvalidDataException($"程序文件版本 {actual} 与目标 {expected} 不符，已中止切换。");
					}
				});
			});
			await _commit;
		}
		catch (PortableCleanupException ex)
		{
			op.Job.WriteLog("新版已就位，重启 AppHub 后继续整理备份。" + ex.Message);
		}
		catch (AggregateException ex)
		{
			RecoveryWarning = ex.Message;
			OnPropertyChanged(nameof(RecoveryWarning));
			throw;
		}
		finally
		{
			_commit = null;
			op.Job.Critical = false;
			op.Job.Notify();
		}
	}
}
