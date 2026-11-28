using System;
using System.ComponentModel;
using System.Diagnostics;

namespace AppHub.Models;

internal readonly record struct ProcessIdentity(int Pid, DateTime StartTimeUtc)
{
	internal static bool TryRead(Process process, out ProcessIdentity identity)
	{
		try
		{
			identity = new ProcessIdentity(process.Id, process.StartTime.ToUniversalTime());
			return true;
		}
		catch (Exception ex) when (IsQueryFailure(ex))
		{
			identity = default;
			return false;
		}
	}

	internal static bool IsQueryFailure(Exception ex)
	{
		return ex is Win32Exception or UnauthorizedAccessException or InvalidOperationException or NotSupportedException;
	}
}
