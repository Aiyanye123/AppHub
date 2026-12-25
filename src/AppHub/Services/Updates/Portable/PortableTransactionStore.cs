using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AppHub.Models.Updates;
using Microsoft.VisualBasic.FileIO;

namespace AppHub.Services.Updates;

internal sealed class PortableTransactionStore
{
	internal sealed record Index(Guid Id, Guid AppId, string InstallRoot);

	private readonly string _transactions;
	private readonly string _snapshots;

	internal PortableTransactionStore(string appDataRoot)
	{
		AppDataRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDataRoot));
		_transactions = Path.Combine(AppDataRoot, "updates", "transactions");
		_snapshots = Path.Combine(AppDataRoot, "updates", "snapshots");
	}

	internal string AppDataRoot { get; }

	internal static string Workspace(string root, Guid id) => Path.Combine(Path.GetDirectoryName(root)!, PortablePaths.WorkspaceName, id.ToString("N"));
	internal static string Stage(string workspace) => Path.Combine(workspace, "staged");
	internal static string Backup(string workspace) => Path.Combine(workspace, "backup");
	private static string Journal(string workspace) => Path.Combine(workspace, "transaction.json");
	private static string ItemPath(string directory, Guid id) => Path.Combine(directory, id.ToString("N") + ".json");

	internal string Begin(UpdateTransaction transaction)
	{
		string workspace = Workspace(transaction.InstallRoot, transaction.Id);
		if (PortablePaths.RejectLinks(workspace) != null)
		{
			throw new IOException("事务目录已存在。");
		}
		try
		{
			Write(ItemPath(_transactions, transaction.Id), new Index(transaction.Id, transaction.AppId, transaction.InstallRoot));
			Directory.CreateDirectory(workspace);
			WriteJournal(workspace, transaction);
			Directory.CreateDirectory(Stage(workspace));
			return workspace;
		}
		catch
		{
			Discard(workspace, transaction.Id);
			throw;
		}
	}

	internal static void WriteJournal(string workspace, UpdateTransaction transaction) => Write(Journal(workspace), transaction);
	internal static bool HasJournal(string workspace) => PortablePaths.RejectLinks(Journal(workspace)) != null;

	internal static UpdateTransaction ReadJournal(string workspace, Index index)
	{
		UpdateTransaction transaction = Read<UpdateTransaction>(Journal(workspace));
		if (transaction.Id != index.Id || transaction.AppId != index.AppId || !PortablePaths.Comparer.Equals(transaction.InstallRoot, index.InstallRoot) ||
			!Enum.IsDefined(transaction.Phase) || transaction.ReusedPaths == null || transaction.KeepCount < 0)
		{
			throw new InvalidDataException("绿色更新事务日志与登记记录不符。");
		}
		return transaction;
	}

	internal IEnumerable<string> IndexFiles() => ItemFiles(_transactions);
	internal Index ReadIndex(string path)
	{
		Index index = Read<Index>(path);
		if (index.Id == Guid.Empty || index.AppId == Guid.Empty || !PortablePaths.Comparer.Equals(path, ItemPath(_transactions, index.Id)))
		{
			throw new InvalidDataException("绿色更新事务索引无效。");
		}
		return index;
	}

	internal IReadOnlyList<UpdateSnapshot> Snapshots(Guid appId)
	{
		return ItemFiles(_snapshots).Select(ReadSnapshot).Where(snapshot => snapshot.AppId == appId)
			.OrderByDescending(snapshot => snapshot.CreatedUtc).ThenBy(snapshot => snapshot.Id).ToArray();
	}

	internal UpdateSnapshot Snapshot(Guid id) => ReadSnapshot(ItemPath(_snapshots, id));

	private UpdateSnapshot ReadSnapshot(string path)
	{
		UpdateSnapshot snapshot = Read<UpdateSnapshot>(path);
		if (snapshot.Id == Guid.Empty || snapshot.AppId == Guid.Empty || !PortablePaths.Comparer.Equals(path, ItemPath(_snapshots, snapshot.Id)))
		{
			throw new InvalidDataException("绿色更新备份索引无效。");
		}
		return snapshot;
	}

	internal void Complete(string workspace, UpdateTransaction transaction)
	{
		if (transaction.KeepCount > 0)
		{
			PortablePaths.RequireDirectory(Backup(workspace));
			Write(ItemPath(_snapshots, transaction.Id), new UpdateSnapshot
			{
				Id = transaction.Id,
				AppId = transaction.AppId,
				InstallRoot = transaction.InstallRoot,
				Version = transaction.Version,
				CreatedUtc = transaction.CreatedUtc
			});
		}

		int keepOthers = Math.Max(0, transaction.KeepCount - 1);
		foreach (UpdateSnapshot old in Snapshots(transaction.AppId)
			.Where(snapshot => snapshot.Id != transaction.Id && PortablePaths.Comparer.Equals(snapshot.InstallRoot, transaction.InstallRoot))
			.Skip(keepOthers))
		{
			string oldWorkspace = Workspace(transaction.InstallRoot, old.Id);
			if (PortablePaths.RejectLinks(oldWorkspace) != null)
			{
				var index = new Index(old.Id, transaction.AppId, transaction.InstallRoot);
				if (ReadJournal(oldWorkspace, index).Phase != UpdateTransactionPhase.Committed)
				{
					throw new InvalidDataException("旧备份对应的绿色更新事务尚未完成。");
				}
				RecycleDirectory(oldWorkspace);
			}
			RecycleFile(ItemPath(_snapshots, old.Id));
		}

		if (transaction.KeepCount == 0)
		{
			RecycleDirectory(workspace);
		}
		Forget(transaction.Id);
	}

	internal void Discard(string workspace, Guid id)
	{
		RecycleDirectory(workspace);
		Forget(id);
	}

	internal void Forget(Guid id) => RecycleFile(ItemPath(_transactions, id));

	private static IEnumerable<string> ItemFiles(string path)
	{
		return PortablePaths.RejectLinks(path) == null ? Array.Empty<string>() : Directory.EnumerateFiles(path, "*.json");
	}

	private static T Read<T>(string path) where T : class
	{
		PortablePaths.RejectLinks(path);
		using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
		if (stream.Length > 1024 * 1024)
		{
			throw new InvalidDataException("绿色更新元数据文件过大。");
		}
		return JsonSerializer.Deserialize<T>(stream) ?? throw new InvalidDataException("绿色更新元数据为空。");
	}

	private static void Write<T>(string path, T value)
	{
		PortablePaths.RejectLinks(path);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
		using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
		{
			JsonSerializer.Serialize(stream, value);
			stream.Flush(flushToDisk: true);
		}
		PortablePaths.Move(temporary, path, replace: true);
	}

	private static void RecycleDirectory(string path)
	{
		if (PortablePaths.RejectLinks(path) != null)
		{
			FileSystem.DeleteDirectory(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
		}
	}

	private static void RecycleFile(string path)
	{
		if (PortablePaths.RejectLinks(path) != null)
		{
			FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
		}
	}
}
