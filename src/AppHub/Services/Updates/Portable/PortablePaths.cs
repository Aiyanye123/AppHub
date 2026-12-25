using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using AppHub.Helpers;
using AppHub.Models;

namespace AppHub.Services.Updates;

internal static class PortablePaths
{
	internal const string WorkspaceName = ".AppHub-Updates";
	internal static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

	internal static string InstallRoot(ApplicationItem app, IReadOnlyList<ApplicationItem> apps, string appDataRoot)
	{
		string root = LocalPath(app.Update?.InstallRoot ?? "");
		string volume = Path.GetPathRoot(root)!;
		if (Comparer.Equals(root, volume) || root.Split(Path.DirectorySeparatorChar).Contains(WorkspaceName, Comparer))
		{
			throw new IOException("绿色更新需要独立安装目录。");
		}

		RejectLinks(root);
		string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		if (Contains(root, userProfile) || Contains(root, ResolveRegisteredPath(userProfile)))
		{
			throw new IOException("绿色更新不能切换用户主目录。");
		}

		string[] protectedPaths =
		[
			Environment.GetFolderPath(Environment.SpecialFolder.Windows),
			Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
			Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
			Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
			Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
			DownloadsPath(userProfile),
			Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
			PathHelper.GetAppDataDirectory(),
			appDataRoot
		];
		if (protectedPaths.Any(path => Overlaps(root, path) || Overlaps(root, ResolveRegisteredPath(path))))
		{
			throw new IOException("安装目录与系统、桌面、下载或 AppHub 数据目录重叠。");
		}

		string workspace = Path.Combine(Path.GetDirectoryName(root)!, WorkspaceName);
		foreach (ApplicationItem other in apps)
		{
			if (other.Id == app.Id)
			{
				continue;
			}
			if (RegisteredOverlap(root, workspace, other.Update?.InstallRoot) || RegisteredOverlap(root, workspace, other.TargetPath) ||
				RegisteredInside(root, other.WorkingDirectory) || RegisteredInside(root, other.ShortcutPath))
			{
				throw new IOException($"安装目录与已登记的应用“{other.DisplayName}”共用路径。");
			}
		}

		EntryPath(app, root);
		RejectLinks(workspace);
		return root;
	}

	internal static string EntryPath(ApplicationItem app, string root)
	{
		if (app.SourceType == SourceType.Folder)
		{
			throw new IOException("绿色更新需要安装目录内的可执行入口。");
		}
		string target = LocalPath(app.TargetPath);
		if (Comparer.Equals(target, root) || !Contains(root, target))
		{
			throw new IOException("应用入口必须位于安装目录内。");
		}
		RejectLinks(target);
		return RelativePath(Path.GetRelativePath(root, target));
	}

	internal static List<string> PersistPaths(IEnumerable<string> paths)
	{
		var result = new List<string>();
		foreach (string supplied in paths)
		{
			string path = RelativePath(supplied);
			if (result.Any(existing => Overlaps(existing, path)))
			{
				throw new IOException($"保留路径重叠：{supplied}");
			}
			result.Add(path);
		}
		return result;
	}

	internal static string LocalPath(string path)
	{
		if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || Path.GetPathRoot(path) is not { Length: 3 })
		{
			throw new IOException("需要本机磁盘上的绝对路径。");
		}
		string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
		string volume = Path.GetPathRoot(full)!;
		if (DosMapping(volume).StartsWith(@"\??\", StringComparison.Ordinal))
		{
			throw new IOException($"不支持映射的磁盘路径：{path}");
		}
		if (full.Length > volume.Length)
		{
			RelativePath(full[volume.Length..]);
		}
		return full;
	}

	internal static string RelativePath(string path)
	{
		if (string.IsNullOrEmpty(path) || path.Length > 1024)
		{
			throw new InvalidDataException($"无效的相对路径：{path}");
		}
		string[] segments = path.Split(['/', '\\']);
		if (segments.Length > 64 || segments.Any(InvalidSegment))
		{
			throw new InvalidDataException($"不安全的相对路径：{path}");
		}
		return string.Join(Path.DirectorySeparatorChar, segments);
	}

	private static bool InvalidSegment(string segment)
	{
		if (segment.Length == 0 || segment.Length > 255 || segment[^1] is '.' or ' ' ||
			segment.Any(character => character < ' ' || "<>:\"|?*".Contains(character)))
		{
			return true;
		}
		string stem = segment.Split('.')[0].TrimEnd().ToUpperInvariant();
		return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" or "CLOCK$" ||
			stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
			"0123456789¹²³".Contains(stem[3]);
	}

	internal static bool Contains(string root, string path)
	{
		return path.Length != 0 && (Comparer.Equals(root, path) ||
			path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
	}

	internal static bool Overlaps(string first, string second) => second.Length != 0 && (Contains(first, second) || Contains(second, first));

	private static bool RegisteredOverlap(string root, string workspace, string? path)
	{
		string full = AbsolutePathOrEmpty(path);
		if (Overlaps(root, full) || Overlaps(workspace, full))
		{
			return true;
		}
		string resolved = ResolveRegisteredPath(full);
		return Overlaps(root, resolved) || Overlaps(workspace, resolved);
	}

	private static bool RegisteredInside(string root, string? path)
	{
		string full = AbsolutePathOrEmpty(path);
		return Contains(root, full) || Contains(root, ResolveRegisteredPath(full));
	}

	internal static FileAttributes? Attributes(string path)
	{
		try
		{
			return File.GetAttributes(path);
		}
		catch (FileNotFoundException)
		{
			return null;
		}
		catch (DirectoryNotFoundException)
		{
			return null;
		}
	}

	internal static FileAttributes? RejectLinks(string path)
	{
		string? parent = Path.GetDirectoryName(path);
		if (parent != null)
		{
			RejectLinks(parent);
		}
		FileAttributes? attributes = Attributes(path);
		if (attributes.HasValue && ((attributes.Value & FileAttributes.ReparsePoint) != 0 || !Comparer.Equals(LongPath(path), path)))
		{
			throw new IOException($"不支持链接或别名路径：{path}");
		}
		return attributes;
	}

	internal static void RequireDirectory(string path)
	{
		if (RejectLinks(path) is not { } attributes || (attributes & FileAttributes.Directory) == 0)
		{
			throw new DirectoryNotFoundException($"找不到目录：{path}");
		}
	}

	internal static void Move(string source, string destination, bool replace = false)
	{
		RejectLinks(source);
		RejectLinks(destination);
		const uint writeThrough = 0x8;
		const uint replaceExisting = 0x1;
		uint flags = replace ? writeThrough | replaceExisting : writeThrough;
		if (!MoveFileEx(ExtendedPath(source), ExtendedPath(destination), flags))
		{
			var error = new Win32Exception(Marshal.GetLastWin32Error());
			throw new IOException($"无法移动 {source} 到 {destination}：{error.Message}", error);
		}
	}

	private static string ResolveRegisteredPath(string? path)
	{
		string full = AbsolutePathOrEmpty(path);
		if (full.Length == 0)
		{
			return string.Empty;
		}
		string resolved = Path.GetPathRoot(full)!;
		string remainder = full[resolved.Length..];
		string mapping = DosMapping(resolved);
		if (mapping.StartsWith(@"\??\", StringComparison.Ordinal) && Path.IsPathFullyQualified(mapping[4..]))
		{
			resolved = Path.TrimEndingDirectorySeparator(mapping[4..]);
		}
		foreach (string segment in remainder.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
		{
			resolved = Path.Combine(resolved, segment);
			if (Attributes(resolved) is not { } attributes)
			{
				continue;
			}
			if ((attributes & FileAttributes.ReparsePoint) != 0)
			{
				FileSystemInfo info = (attributes & FileAttributes.Directory) != 0 ? new DirectoryInfo(resolved) : new FileInfo(resolved);
				resolved = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? resolved;
			}
			resolved = LongPath(resolved);
		}
		return resolved;
	}

	private static string AbsolutePathOrEmpty(string? path)
	{
		return string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
			? string.Empty : Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
	}

	private static string LongPath(string path)
	{
		if (!OperatingSystem.IsWindows())
		{
			return path;
		}
		string extended = ExtendedPath(path);
		var result = new StringBuilder(extended.Length + 1);
		uint length = GetLongPathName(extended, result, (uint)result.Capacity);
		if (length >= result.Capacity)
		{
			result.EnsureCapacity(checked((int)length + 1));
			length = GetLongPathName(extended, result, (uint)result.Capacity);
		}
		if (length == 0)
		{
			return path;
		}
		string expanded = result.ToString();
		if (expanded.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
		{
			return @"\\" + expanded[8..];
		}
		return expanded.StartsWith(@"\\?\", StringComparison.Ordinal) ? expanded[4..] : expanded;
	}

	private static string ExtendedPath(string path)
	{
		if (path.Length < 248 || path.StartsWith(@"\\?\", StringComparison.Ordinal))
		{
			return path;
		}
		return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
	}

	private static string DosMapping(string volume)
	{
		if (!OperatingSystem.IsWindows() || volume.Length != 3)
		{
			return string.Empty;
		}
		var device = new StringBuilder(1024);
		return QueryDosDevice(volume[..2], device, device.Capacity) == 0 ? string.Empty : device.ToString();
	}

	private static string DownloadsPath(string userProfile)
	{
		Guid folder = new("374DE290-123F-4565-9164-39C4925E467B");
		if (OperatingSystem.IsWindows() && SHGetKnownFolderPath(in folder, 0x4000, IntPtr.Zero, out IntPtr path) == 0)
		{
			try
			{
				return Marshal.PtrToStringUni(path) ?? string.Empty;
			}
			finally
			{
				Marshal.FreeCoTaskMem(path);
			}
		}
		return string.IsNullOrEmpty(userProfile) ? string.Empty : Path.Combine(userProfile, "Downloads");
	}

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
	private static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint capacity);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
	private static extern uint QueryDosDevice(string deviceName, StringBuilder targetPath, int capacity);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool MoveFileEx(string source, string destination, uint flags);

	[DllImport("shell32.dll", ExactSpelling = true)]
	private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, IntPtr token, out IntPtr path);
}
