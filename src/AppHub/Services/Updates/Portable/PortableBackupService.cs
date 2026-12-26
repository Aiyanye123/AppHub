using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AppHub.Models;
using AppHub.Models.Updates;

namespace AppHub.Services.Updates;

public sealed class PortablePlan
{
	internal PortablePlan(string appDataRoot, ApplicationItem app, IReadOnlyList<ApplicationItem> apps, UpdateTransaction transaction,
		string workspace, string launchEntry, string packageEntry, IReadOnlyList<string> persistPaths, string preview)
	{
		AppDataRoot = appDataRoot;
		App = app;
		Apps = apps;
		Transaction = transaction;
		Workspace = workspace;
		LaunchEntry = launchEntry;
		PackageEntry = packageEntry;
		PersistPaths = persistPaths;
		Preview = preview;
	}

	internal string AppDataRoot { get; }
	internal ApplicationItem App { get; }
	internal IReadOnlyList<ApplicationItem> Apps { get; }
	internal UpdateTransaction Transaction { get; }
	internal string Workspace { get; }
	internal string LaunchEntry { get; }
	internal string PackageEntry { get; }
	internal IReadOnlyList<string> PersistPaths { get; }
	public string Preview { get; }
}

public sealed class PortableCleanupException(Exception innerException)
	: IOException("版本已切换，备份索引或保留数量整理失败，AppHub 下次启动时将重试。", innerException)
{
}

public sealed class PortableBackupService(string appDataRoot)
{
	private readonly PortableTransactionStore _store = new(appDataRoot);

	public PortablePlan Prepare(ApplicationItem app, string zip, string version, IReadOnlyList<ApplicationItem> apps, CancellationToken token)
	{
		var setup = ReadSetup(app, apps);
		UpdateTransaction transaction = StartTransaction(app, setup.Root, version);
		string workspace = _store.Begin(transaction);
		try
		{
			string stage = PortableTransactionStore.Stage(workspace);
			bool strippedShell = PortableZip.Extract(zip, stage, setup.PackageEntry, token);
			// The directory swap would otherwise leave the downloaded ZIP only in the old snapshot.
			if (PortablePaths.Contains(setup.Root, zip))
			{
				string relative = PortablePaths.RelativePath(Path.GetRelativePath(setup.Root, zip));
				if (!setup.PersistPaths.Any(path => PortablePaths.Contains(path, relative)))
				{
					token.ThrowIfCancellationRequested();
					PortablePaths.RejectLinks(zip);
					string destination = Path.Combine(stage, relative);
					Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
					File.Copy(zip, destination, overwrite: false);
				}
			}
			string heading = strippedShell ? "已解压更新包并移除一层外部目录。" : "已解压更新包。";
			return CreatePlan(app, apps, transaction, workspace, setup.LaunchEntry, setup.PackageEntry, setup.PersistPaths, heading, token);
		}
		catch (Exception exception)
		{
			DiscardAfterFailure(workspace, transaction.Id, exception);
			throw;
		}
	}

	public PortablePlan PrepareRollback(ApplicationItem app, UpdateSnapshot snapshot, bool restoreData, IReadOnlyList<ApplicationItem> apps,
		CancellationToken token)
	{
		var setup = ReadSetup(app, apps);
		UpdateSnapshot saved = _store.Snapshot(snapshot.Id);
		if (saved.AppId != app.Id || !PortablePaths.Comparer.Equals(saved.InstallRoot, setup.Root))
		{
			throw new IOException("备份与当前应用的安装目录不符。");
		}
		string snapshotWorkspace = PortableTransactionStore.Workspace(setup.Root, saved.Id);
		var index = new PortableTransactionStore.Index(saved.Id, app.Id, saved.InstallRoot);
		UpdateTransaction old = PortableTransactionStore.ReadJournal(snapshotWorkspace, index);
		if (old.Phase != UpdateTransactionPhase.Committed)
		{
			throw new InvalidDataException("该备份对应的事务尚未完成。");
		}
		List<string> reused = PortablePaths.PersistPaths(old.ReusedPaths);
		if (reused.Any(path => PortablePaths.Overlaps(path, setup.LaunchEntry) || PortablePaths.Overlaps(path, setup.PackageEntry)))
		{
			throw new InvalidDataException("备份中共享的数据目录覆盖了当前应用入口。");
		}
		List<string> persist = restoreData ? reused : setup.PersistPaths;
		if (!restoreData)
		{
			foreach (string path in reused)
			{
				if (persist.Any(current => PortablePaths.Contains(current, path)))
				{
					continue;
				}
				persist.RemoveAll(current => PortablePaths.Contains(path, current));
				persist.Add(path);
			}
		}
		UpdateTransaction transaction = StartTransaction(app, setup.Root, UpdateVersionService.ReadLocal(app));
		string workspace = _store.Begin(transaction);
		try
		{
			PortableFiles.Copy(PortableTransactionStore.Backup(snapshotWorkspace), PortableTransactionStore.Stage(workspace), token);
			string heading = restoreData
				? $"将回滚到 {saved.Version} 并恢复备份中的数据。已同卷复用的数据目录继续使用当前数据。"
				: $"将回滚到 {saved.Version} 并保留当前数据。";
			return CreatePlan(app, apps, transaction, workspace, setup.LaunchEntry, setup.PackageEntry, persist, heading, token);
		}
		catch (Exception exception)
		{
			DiscardAfterFailure(workspace, transaction.Id, exception);
			throw;
		}
	}

	public void Commit(PortablePlan plan, int keepCount) => Commit(plan, keepCount, null);

	internal void Commit(PortablePlan plan, int keepCount, Action? verifyInstalled)
	{
		EnsureOwner(plan);
		UpdateTransaction transaction = plan.Transaction;
		if (transaction.Phase != UpdateTransactionPhase.Prepared)
		{
			throw new InvalidOperationException("该绿色更新已开始切换。");
		}
		string root = PortablePaths.InstallRoot(plan.App, plan.Apps, _store.AppDataRoot);
		if (!PortablePaths.Comparer.Equals(root, transaction.InstallRoot) ||
			!PortablePaths.Comparer.Equals(PortablePaths.EntryPath(plan.App, root), plan.LaunchEntry))
		{
			throw new IOException("安装目录或应用入口已更改，请重新准备更新。");
		}
		PortablePaths.RequireDirectory(root);
		string stage = PortableTransactionStore.Stage(plan.Workspace);
		PortablePaths.RequireDirectory(stage);
		string backup = PortableTransactionStore.Backup(plan.Workspace);
		if (PortablePaths.RejectLinks(backup) != null)
		{
			throw new IOException("准备中的绿色更新已存在旧版本目录。");
		}

		bool switching = false;
		try
		{
			PreparePersistedData(plan, root, stage);
			RequireFile(stage, plan.LaunchEntry);
			RequireFile(stage, plan.PackageEntry);
			transaction.KeepCount = Math.Max(0, keepCount);
			transaction.Phase = UpdateTransactionPhase.Switching;
			PortableTransactionStore.WriteJournal(plan.Workspace, transaction);
			switching = true;

			PortablePaths.Move(root, backup);
			foreach (string relative in transaction.ReusedPaths)
			{
				PortablePaths.Move(Path.Combine(backup, relative), Path.Combine(stage, relative));
			}
			PortablePaths.Move(stage, root);
			// Keep the journal reversible until the actual live paths have been verified.
			RequireFile(root, plan.LaunchEntry);
			RequireFile(root, plan.PackageEntry);
			verifyInstalled?.Invoke();
			transaction.Phase = UpdateTransactionPhase.Committed;
			PortableTransactionStore.WriteJournal(plan.Workspace, transaction);
		}
		catch (Exception exception)
		{
			try
			{
				if (switching)
				{
					transaction.Phase = UpdateTransactionPhase.Switching;
					UpdateRecoveryService.RestorePrevious(root, plan.Workspace, transaction.ReusedPaths, plan.LaunchEntry);
				}
				transaction.Phase = UpdateTransactionPhase.Prepared;
				_store.Discard(plan.Workspace, transaction.Id);
			}
			catch (Exception rollbackError)
			{
				throw new AggregateException("绿色更新中断，事务已保留供下次启动恢复。", exception, rollbackError);
			}
			throw;
		}

		try
		{
			_store.Complete(plan.Workspace, transaction);
		}
		catch (Exception exception)
		{
			throw new PortableCleanupException(exception);
		}
	}

	public void Discard(PortablePlan plan)
	{
		EnsureOwner(plan);
		if (plan.Transaction.Phase == UpdateTransactionPhase.Prepared &&
			PortablePaths.RejectLinks(PortableTransactionStore.Backup(plan.Workspace)) == null)
		{
			_store.Discard(plan.Workspace, plan.Transaction.Id);
		}
	}

	public IReadOnlyList<UpdateSnapshot> GetSnapshots(Guid appId) => _store.Snapshots(appId);

	private (string Root, string LaunchEntry, string PackageEntry, List<string> PersistPaths) ReadSetup(ApplicationItem app, IReadOnlyList<ApplicationItem> apps)
	{
		string root = PortablePaths.InstallRoot(app, apps, _store.AppDataRoot);
		PortablePaths.RequireDirectory(root);
		string launchEntry = PortablePaths.EntryPath(app, root);
		List<string> persist = PortablePaths.PersistPaths(app.Update!.PersistPaths);
		string packageEntry = launchEntry;
		if (persist.Any(path => PortablePaths.Overlaps(path, launchEntry)))
		{
			string extension = Path.GetExtension(launchEntry);
			if (!persist.Contains(launchEntry, PortablePaths.Comparer) ||
				!(string.Equals(extension, ".bat", StringComparison.OrdinalIgnoreCase) || string.Equals(extension, ".cmd", StringComparison.OrdinalIgnoreCase)))
			{
				throw new IOException("保留路径不能覆盖应用入口，可以单独保留 BAT 或 CMD 启动脚本。");
			}
			string? probe = app.Update.VersionProbePath;
			if (!string.IsNullOrWhiteSpace(probe))
			{
				string path = Path.IsPathFullyQualified(probe) ? PortablePaths.LocalPath(probe) : Path.Combine(root, PortablePaths.RelativePath(probe));
				if (!PortablePaths.Contains(root, path))
				{
					throw new IOException("启动脚本的版本检测文件必须位于安装目录内。");
				}
				packageEntry = PortablePaths.RelativePath(Path.GetRelativePath(root, path));
				if (!PortablePaths.Comparer.Equals(packageEntry, launchEntry) && persist.Any(relative => PortablePaths.Overlaps(relative, packageEntry)))
				{
					throw new IOException("保留路径不能覆盖更新包中的版本检测文件。");
				}
			}
		}
		return (root, launchEntry, packageEntry, persist);
	}

	private static UpdateTransaction StartTransaction(ApplicationItem app, string root, string version)
	{
		if (app.Id == Guid.Empty)
		{
			throw new IOException("更新前需要有效的应用登记记录。");
		}
		return new UpdateTransaction
		{
			Id = Guid.NewGuid(), AppId = app.Id, InstallRoot = root, Version = version, CreatedUtc = DateTime.UtcNow
		};
	}

	private PortablePlan CreatePlan(ApplicationItem app, IReadOnlyList<ApplicationItem> apps, UpdateTransaction transaction, string workspace,
		string launchEntry, string packageEntry, IReadOnlyList<string> persist, string heading, CancellationToken token)
	{
		string stage = PortableTransactionStore.Stage(workspace);
		RequireFile(stage, packageEntry);
		string launchRoot = persist.Contains(launchEntry, PortablePaths.Comparer) &&
			PortablePaths.RejectLinks(Path.Combine(transaction.InstallRoot, launchEntry)) != null ? transaction.InstallRoot : stage;
		RequireFile(launchRoot, launchEntry);

		var preview = new StringBuilder(heading).AppendLine().AppendLine($"安装目录：{transaction.InstallRoot}");
		AppendRootChanges(preview, transaction.InstallRoot, stage, persist);
		foreach (string relative in persist)
		{
			token.ThrowIfCancellationRequested();
			string current = Path.Combine(transaction.InstallRoot, relative);
			if (PortablePaths.RejectLinks(current) == null)
			{
				continue;
			}
			preview.Append(PortableFiles.IsLargeDirectory(current, token) ? "同卷移动并复用，备份不含旧副本：" : "保留数据并在备份中保留旧副本：");
			preview.AppendLine(relative);
			if (PortableFiles.FindConflict(stage, relative) is { } conflict)
			{
				preview.AppendLine($"另存包内默认项：{Path.GetRelativePath(stage, conflict)}");
			}
		}
		return new PortablePlan(_store.AppDataRoot, app, apps, transaction, workspace, launchEntry, packageEntry, persist, preview.ToString().TrimEnd());
	}

	private static void AppendRootChanges(StringBuilder preview, string currentRoot, string stage, IReadOnlyList<string> persist)
	{
		string[] current = Directory.EnumerateFileSystemEntries(currentRoot).Select(path => Path.GetFileName(path)!).ToArray();
		string[] incoming = Directory.EnumerateFileSystemEntries(stage).Select(path => Path.GetFileName(path)!).ToArray();
		var currentNames = current.ToHashSet(PortablePaths.Comparer);
		var incomingNames = incoming.ToHashSet(PortablePaths.Comparer);
		var complete = persist.ToHashSet(PortablePaths.Comparer);
		var partial = persist.Select(path => path.Split(Path.DirectorySeparatorChar)[0]).ToHashSet(PortablePaths.Comparer);
		AppendNames(preview, "根目录新增", incoming.Where(name => !currentNames.Contains(name)));
		AppendNames(preview, "根目录替换", incoming.Where(name => currentNames.Contains(name) && !complete.Contains(name)));
		AppendNames(preview, "根目录移除（未纳入保留）", current.Where(name => !incomingNames.Contains(name) && !partial.Contains(name)));
		AppendNames(preview, "仅保留指定子项", current.Where(name => !incomingNames.Contains(name) && partial.Contains(name) && !complete.Contains(name)));
	}

	private static void AppendNames(StringBuilder preview, string caption, IEnumerable<string> names)
	{
		const int displayLimit = 10;
		string[] sorted = names.OrderBy(name => name, PortablePaths.Comparer).ToArray();
		if (sorted.Length == 0)
		{
			return;
		}
		preview.Append(caption).Append('：').AppendJoin("、", sorted.Take(displayLimit));
		if (sorted.Length > displayLimit)
		{
			preview.Append($"等 {sorted.Length} 项");
		}
		preview.AppendLine();
	}

	private static void PreparePersistedData(PortablePlan plan, string root, string stage)
	{
		foreach (string relative in plan.PersistPaths)
		{
			string source = Path.Combine(root, relative);
			if (PortablePaths.RejectLinks(source) == null)
			{
				continue;
			}
			if (PortableFiles.FindConflict(stage, relative) is { } conflict)
			{
				PortableFiles.SavePackagedDefault(stage, conflict, plan.PersistPaths);
			}
			string destination = Path.Combine(stage, relative);
			if (PortableFiles.IsLargeDirectory(source, CancellationToken.None))
			{
				Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
				plan.Transaction.ReusedPaths.Add(relative);
			}
			else
			{
				PortableFiles.Copy(source, destination, CancellationToken.None);
			}
		}
	}

	private void EnsureOwner(PortablePlan plan)
	{
		if (!PortablePaths.Comparer.Equals(plan.AppDataRoot, _store.AppDataRoot))
		{
			throw new InvalidOperationException("该绿色更新计划属于另一个数据目录。");
		}
	}

	private void DiscardAfterFailure(string workspace, Guid id, Exception exception)
	{
		try
		{
			_store.Discard(workspace, id);
		}
		catch (Exception cleanupError)
		{
			throw new AggregateException("绿色更新准备失败，事务目录清理失败。", exception, cleanupError);
		}
	}

	private static void RequireFile(string root, string relative)
	{
		if (PortablePaths.RejectLinks(Path.Combine(root, relative)) is not { } attributes || (attributes & FileAttributes.Directory) != 0)
		{
			throw new InvalidDataException($"更新包或备份缺少应用入口：{relative}");
		}
	}
}
