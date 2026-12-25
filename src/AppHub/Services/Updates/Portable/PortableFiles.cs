using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace AppHub.Services.Updates;

internal static class PortableFiles
{
	private const long ReuseDirectoryBytes = 256L * 1024 * 1024;

	internal static bool IsLargeDirectory(string path, CancellationToken token)
	{
		if (PortablePaths.RejectLinks(path) is not { } attributes || (attributes & FileAttributes.Directory) == 0)
		{
			return false;
		}
		long remaining = ReuseDirectoryBytes;
		var directories = new Stack<string>();
		directories.Push(path);
		while (directories.TryPop(out string? directory))
		{
			foreach (FileSystemInfo item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
			{
				token.ThrowIfCancellationRequested();
				RejectLink(item);
				if (item is DirectoryInfo)
				{
					directories.Push(item.FullName);
				}
				else if (remaining > 0)
				{
					remaining -= ((FileInfo)item).Length;
				}
			}
		}
		return remaining <= 0;
	}

	internal static void Copy(string source, string destination, CancellationToken token)
	{
		token.ThrowIfCancellationRequested();
		FileAttributes attributes = PortablePaths.RejectLinks(source) ?? throw new FileNotFoundException("保留数据已不存在。", source);
		PortablePaths.RejectLinks(destination);
		if ((attributes & FileAttributes.Directory) == 0)
		{
			CopyFile(source, destination, token);
			return;
		}

		var directories = new Stack<(string Source, string Destination)>();
		directories.Push((source, destination));
		while (directories.TryPop(out var current))
		{
			token.ThrowIfCancellationRequested();
			Directory.CreateDirectory(current.Destination);
			foreach (FileSystemInfo item in new DirectoryInfo(current.Source).EnumerateFileSystemInfos())
			{
				RejectLink(item);
				string target = Path.Combine(current.Destination, item.Name);
				if (item is DirectoryInfo)
				{
					directories.Push((item.FullName, target));
				}
				else
				{
					CopyFile(item.FullName, target, token);
				}
			}
		}
	}

	private static void CopyFile(string source, string destination, CancellationToken token)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
		using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
		using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
		{
			byte[] buffer = new byte[80 * 1024];
			int read;
			while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
			{
				token.ThrowIfCancellationRequested();
				output.Write(buffer, 0, read);
			}
			output.Flush(flushToDisk: true);
		}
		File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
	}

	private static void RejectLink(FileSystemInfo item)
	{
		if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
		{
			throw new IOException($"保留数据或备份中包含链接：{item.FullName}");
		}
	}

	internal static string? FindConflict(string stage, string relative)
	{
		string path = stage;
		foreach (string part in relative.Split(Path.DirectorySeparatorChar))
		{
			path = Path.Combine(path, part);
			if (PortablePaths.RejectLinks(path) is not { } attributes)
			{
				return null;
			}
			if ((attributes & FileAttributes.Directory) == 0)
			{
				break;
			}
		}
		return path;
	}

	internal static void SavePackagedDefault(string stage, string conflict, IReadOnlyList<string> persistPaths)
	{
		string parent = Path.GetDirectoryName(conflict)!;
		string name = Path.GetFileName(conflict);
		string saved;
		int index = 0;
		do
		{
			string suffix = index == 0 ? ".apphub-new-default" : $".apphub-new-default-{index}";
			saved = Path.Combine(parent, name[..Math.Min(name.Length, 255 - suffix.Length)] + suffix);
			index++;
		}
		while (PortablePaths.RejectLinks(saved) != null || persistPaths.Any(path => PortablePaths.Overlaps(Path.Combine(stage, path), saved)));

		PortablePaths.Move(conflict, saved);
	}
}
