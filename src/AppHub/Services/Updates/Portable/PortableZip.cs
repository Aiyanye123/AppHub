using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;

namespace AppHub.Services.Updates;

internal static class PortableZip
{
	private const int MaximumEntries = 50_000;
	private const long MaximumEntryBytes = 16L * 1024 * 1024 * 1024;
	private const long MaximumTotalBytes = 32L * 1024 * 1024 * 1024;

	private sealed record PackageEntry(string Path, bool IsDirectory, ZipArchiveEntry Entry);

	internal static bool Extract(string zip, string stage, string entryPath, CancellationToken token)
	{
		using var stream = new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.Read);
		if (stream.Length > MaximumTotalBytes)
		{
			throw new InvalidDataException("ZIP 超出大小限制。");
		}
		using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
		if (archive.Entries.Count == 0 || archive.Entries.Count > MaximumEntries)
		{
			throw new InvalidDataException("ZIP 条目数量无效或超出限制。");
		}

		var nodes = new Dictionary<string, (string Path, bool Directory, bool Explicit)>(PortablePaths.Comparer);
		var entries = new List<PackageEntry>(archive.Entries.Count);
		long totalBytes = 0;
		foreach (ZipArchiveEntry entry in archive.Entries)
		{
			token.ThrowIfCancellationRequested();
			int unixType = (entry.ExternalAttributes >> 16) & 0xF000;
			if (unixType is not (0 or 0x4000 or 0x8000) || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
			{
				throw new InvalidDataException($"ZIP 包含链接或特殊文件：{entry.FullName}");
			}
			bool endsWithSeparator = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
			bool directory = endsWithSeparator || unixType == 0x4000 || (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0;
			string path = PortablePaths.RelativePath(endsWithSeparator ? entry.FullName[..^1] : entry.FullName);
			if (entry.Length < 0 || entry.Length > MaximumEntryBytes || entry.Length > MaximumTotalBytes - totalBytes ||
				(directory && (entry.Length != 0 || unixType == 0x8000)))
			{
				throw new InvalidDataException($"ZIP 条目大小无效或超出限制：{entry.FullName}");
			}
			totalBytes += entry.Length;

			Register(nodes, path, directory, explicitlyListed: true);
			for (string? parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
			{
				Register(nodes, parent, directory: true, explicitlyListed: false);
			}
			if (nodes.Count > MaximumEntries)
			{
				throw new InvalidDataException("ZIP 解压后的文件和目录数量超出限制。");
			}
			entries.Add(new PackageEntry(path, directory, entry));
		}

		string? shell = null;
		if (!IsFile(nodes, entryPath))
		{
			var topLevel = nodes.Values.Where(node => !node.Path.Contains(Path.DirectorySeparatorChar)).Take(2).ToArray();
			if (topLevel.Length != 1 || !topLevel[0].Directory || !IsFile(nodes, Path.Combine(topLevel[0].Path, entryPath)))
			{
				throw new InvalidDataException($"ZIP 内找不到应用入口：{entryPath}");
			}
			shell = topLevel[0].Path;
		}

		byte[] buffer = new byte[80 * 1024];
		foreach (PackageEntry item in entries)
		{
			token.ThrowIfCancellationRequested();
			if (shell != null && PortablePaths.Comparer.Equals(shell, item.Path))
			{
				continue;
			}
			string relative = shell == null ? item.Path : item.Path[(shell.Length + 1)..];
			string outputPath = Path.Combine(stage, relative);
			PortablePaths.RejectLinks(outputPath);
			if (item.IsDirectory)
			{
				Directory.CreateDirectory(outputPath);
				continue;
			}
			Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
			using Stream input = item.Entry.Open();
			using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
			long remaining = item.Entry.Length;
			int read;
			while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
			{
				token.ThrowIfCancellationRequested();
				if (read > remaining)
				{
					throw new InvalidDataException($"ZIP 实际解压大小超出声明大小：{item.Entry.FullName}");
				}
				output.Write(buffer, 0, read);
				remaining -= read;
			}
			if (remaining != 0)
			{
				throw new InvalidDataException($"ZIP 条目不完整：{item.Entry.FullName}");
			}
			output.Flush(flushToDisk: true);
		}
		return shell != null;
	}

	private static bool IsFile(Dictionary<string, (string Path, bool Directory, bool Explicit)> nodes, string path)
	{
		return nodes.TryGetValue(path, out var node) && !node.Directory;
	}

	private static void Register(Dictionary<string, (string Path, bool Directory, bool Explicit)> nodes,
		string path, bool directory, bool explicitlyListed)
	{
		if (nodes.TryGetValue(path, out var previous))
		{
			if (previous.Directory != directory || previous.Path != path || (previous.Explicit && explicitlyListed))
			{
				throw new InvalidDataException($"ZIP 包含重复或冲突的路径：{path}");
			}
			explicitlyListed |= previous.Explicit;
		}
		nodes[path] = (path, directory, explicitlyListed);
	}
}
