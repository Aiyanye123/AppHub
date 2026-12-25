using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AppHub.Models;
using AppHub.Models.Updates;

namespace AppHub.Services.Updates;

public sealed class UpdateRecoveryService(string appDataRoot)
{
	private readonly PortableTransactionStore _store = new(appDataRoot);

	public IReadOnlyList<string> Recover(IReadOnlyList<ApplicationItem> apps)
	{
		var errors = new List<string>();
		string[] indexes;
		try
		{
			indexes = _store.IndexFiles().ToArray();
		}
		catch (Exception exception) when (IsRecoveryError(exception))
		{
			return [exception.Message];
		}
		foreach (string indexPath in indexes)
		{
			try
			{
				RecoverOne(indexPath, apps);
			}
			catch (Exception exception) when (IsRecoveryError(exception))
			{
				errors.Add($"绿色更新事务 {Path.GetFileNameWithoutExtension(indexPath)} 恢复失败：{exception.Message}");
			}
		}
		return errors;
	}

	private void RecoverOne(string indexPath, IReadOnlyList<ApplicationItem> apps)
	{
		PortableTransactionStore.Index index = _store.ReadIndex(indexPath);
		ApplicationItem app = apps.FirstOrDefault(item => item.Id == index.AppId) ?? throw new IOException("找不到该事务对应的已登记应用。");
		string root = PortablePaths.InstallRoot(app, apps, _store.AppDataRoot);
		if (!PortablePaths.Comparer.Equals(root, index.InstallRoot))
		{
			throw new InvalidDataException("事务安装目录与已登记的安装目录不符。");
		}
		string workspace = PortableTransactionStore.Workspace(root, index.Id);
		if (PortablePaths.RejectLinks(workspace) == null)
		{
			PortablePaths.RequireDirectory(root);
			_store.Forget(index.Id);
			return;
		}
		if (!PortableTransactionStore.HasJournal(workspace) &&
			PortablePaths.RejectLinks(PortableTransactionStore.Stage(workspace)) == null &&
			PortablePaths.RejectLinks(PortableTransactionStore.Backup(workspace)) == null)
		{
			PortablePaths.RequireDirectory(root);
			_store.Discard(workspace, index.Id);
			return;
		}
		UpdateTransaction transaction = PortableTransactionStore.ReadJournal(workspace, index);
		if (transaction.Phase == UpdateTransactionPhase.Committed)
		{
			PortablePaths.RequireDirectory(root);
			_store.Complete(workspace, transaction);
			return;
		}
		if (transaction.Phase == UpdateTransactionPhase.Switching)
		{
			RestorePrevious(root, workspace, transaction.ReusedPaths, PortablePaths.EntryPath(app, root));
		}
		else if (PortablePaths.RejectLinks(PortableTransactionStore.Backup(workspace)) != null)
		{
			throw new InvalidDataException("尚未切换的事务包含旧版本备份。");
		}
		_store.Discard(workspace, index.Id);
	}

	internal static void RestorePrevious(string root, string workspace, IReadOnlyList<string> reused, string entryPath)
	{
		List<string> relativePaths = PortablePaths.PersistPaths(reused);
		if (relativePaths.Any(path => PortablePaths.Overlaps(path, entryPath)))
		{
			throw new InvalidDataException("事务中的共享数据路径包含应用入口。");
		}
		string backup = PortableTransactionStore.Backup(workspace);
		if (PortablePaths.RejectLinks(backup) == null)
		{
			PortablePaths.RequireDirectory(root);
			return;
		}
		PortablePaths.RequireDirectory(backup);
		string stage = PortableTransactionStore.Stage(workspace);
		bool hasActive = PortablePaths.RejectLinks(root) != null;
		bool hasStage = PortablePaths.RejectLinks(stage) != null;
		if (hasActive == hasStage)
		{
			throw new IOException("无法确认切换中的目录状态，已保留现有数据。");
		}
		string newVersion = hasActive ? root : stage;
		PortablePaths.RequireDirectory(newVersion);
		var moves = new List<string>();
		foreach (string relative in relativePaths)
		{
			FileAttributes? inBackup = PortablePaths.RejectLinks(Path.Combine(backup, relative));
			FileAttributes? inNewVersion = PortablePaths.RejectLinks(Path.Combine(newVersion, relative));
			if (inBackup.HasValue == inNewVersion.HasValue || ((inBackup ?? inNewVersion) & FileAttributes.Directory) == 0)
			{
				throw new IOException($"无法确认共享数据目录的位置：{relative}");
			}
			if (inNewVersion.HasValue)
			{
				moves.Add(relative);
			}
		}
		if (hasActive)
		{
			PortablePaths.Move(root, stage);
		}
		foreach (string relative in moves)
		{
			string destination = Path.Combine(backup, relative);
			Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
			PortablePaths.Move(Path.Combine(stage, relative), destination);
		}
		PortablePaths.Move(backup, root);
	}

	private static bool IsRecoveryError(Exception exception) => exception is IOException or UnauthorizedAccessException or
		InvalidDataException or JsonException or ArgumentException or NotSupportedException or OperationCanceledException;
}
