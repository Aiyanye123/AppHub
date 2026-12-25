using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AppHub.Models;

namespace AppHub.Services.Updates;

internal static class UpdateFileLocks
{
	private const int MoreData = 234;

	public static string[] FindOwners(ApplicationItem app, bool portable, CancellationToken token)
	{
		var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		if (File.Exists(app.TargetPath))
		{
			paths.Add(Path.GetFullPath(app.TargetPath));
		}
		if (portable)
		{
			var options = new EnumerationOptions
			{
				RecurseSubdirectories = true,
				AttributesToSkip = FileAttributes.ReparsePoint,
				IgnoreInaccessible = false
			};
			foreach (string file in Directory.EnumerateFiles(app.Update!.InstallRoot, "*", options))
			{
				token.ThrowIfCancellationRequested();
				paths.Add(Path.GetFullPath(file));
			}
		}
		if (paths.Count == 0)
		{
			return Array.Empty<string>();
		}
		Check(RmStartSession(out uint session, 0, new StringBuilder(33)));
		try
		{
			foreach (string[] batch in paths.Chunk(1024))
			{
				token.ThrowIfCancellationRequested();
				Check(RmRegisterResources(session, (uint)batch.Length, batch, 0, 0, 0, 0));
			}
			uint count = 0;
			Owner[]? owners = null;
			for (int i = 0; i < 4; i++)
			{
				uint result = RmGetList(session, out uint needed, ref count, owners, out _);
				if (result != MoreData)
				{
					Check(result);
					return (owners ?? Array.Empty<Owner>()).Take((int)count)
						.Select(o => $"{o.Name} (PID {o.ProcessId})").Distinct().ToArray();
				}
				count = needed;
				owners = new Owner[needed];
			}
			throw new IOException("文件占用状态正在变化，请重新检测。");
		}
		finally
		{
			RmEndSession(session);
		}
	}

	private static void Check(uint result)
	{
		if (result != 0)
		{
			throw new Win32Exception((int)result, "无法可靠检测文件占用，已停止安装。");
		}
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct Owner
	{
		public uint ProcessId;
		public System.Runtime.InteropServices.ComTypes.FILETIME Start;
		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Name;
		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Service;
		public uint Type, Status, Session;
		public int Restartable;
	}

	[DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern uint RmStartSession(out uint session, uint flags, StringBuilder key);

	[DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern uint RmRegisterResources(uint session, uint count, string[] paths,
		uint appCount, nint apps, uint serviceCount, nint services);

	[DllImport("rstrtmgr.dll")]
	private static extern uint RmGetList(uint session, out uint needed, ref uint count, [Out] Owner[]? owners, out uint reasons);

	[DllImport("rstrtmgr.dll")]
	private static extern uint RmEndSession(uint session);
}
