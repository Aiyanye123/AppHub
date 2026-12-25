using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AppHub.Infrastructure;
using AppHub.Models;

namespace AppHub.Services;

public sealed class LaunchService
{
	private readonly AppCatalogService _catalog;

	private readonly ProcessControlService _processControl;

	private readonly AppLogger _logger;

	internal Func<ApplicationItem, bool>? IsUpdating { get; set; }

	public LaunchService(AppCatalogService catalog, ProcessControlService processControl, AppLogger logger)
	{
		_catalog = catalog;
		_processControl = processControl;
		_logger = logger;
	}

	public LaunchResult Launch(Guid appId)
	{
		ApplicationItem app = _catalog.GetAppById(appId);
		if (app == null)
		{
			return new LaunchResult
			{
				Success = false,
				ErrorMessage = "\u5e94\u7528\u4e0d\u5b58\u5728\u3002"
			};
		}
		return LaunchInternal(app, app.Arguments, AppServices.Config.Settings.LaunchBehavior == LaunchBehavior.FocusExisting);
	}

	public LaunchResult LaunchWithArgs(Guid appId, string args)
	{
		ApplicationItem app = _catalog.GetAppById(appId);
		if (app == null)
		{
			return new LaunchResult
			{
				Success = false,
				ErrorMessage = "\u5e94\u7528\u4e0d\u5b58\u5728\u3002"
			};
		}
		return LaunchInternal(app, args, focusExisting: false);
	}

	public Task OpenFileLocationAsync(Guid appId)
	{
		ApplicationItem? app = _catalog.GetAppById(appId);
		if (app == null)
		{
			return Task.CompletedTask;
		}
		string path = app.TargetPath;
		TaskCompletionSource completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		// Shell calls require COM and can block while Explorer resolves the location.
		Thread thread = new Thread(() =>
		{
			try
			{
				OpenFileLocation(path);
				completion.SetResult();
			}
			catch (Exception ex)
			{
				completion.SetException(ex);
			}
		})
		{
			IsBackground = true,
			Name = "Open file location"
		};
		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();
		return completion.Task;
	}

	private static void OpenFileLocation(string path)
	{
		FileAttributes attributes = File.GetAttributes(path);
		Marshal.ThrowExceptionForHR(CoInitializeEx(IntPtr.Zero, 2));
		try
		{
			if ((attributes & FileAttributes.Directory) != 0)
			{
				using Process? process = Process.Start(new ProcessStartInfo(path)
				{
					UseShellExecute = true
				});
				return;
			}
			nint itemIdList = IntPtr.Zero;
			try
			{
				Marshal.ThrowExceptionForHR(SHParseDisplayName(path, IntPtr.Zero, out itemIdList, 0, out _));
				// A zero item count opens the parent and selects this absolute item.
				Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(itemIdList, 0, IntPtr.Zero, 0));
			}
			finally
			{
				Marshal.FreeCoTaskMem(itemIdList);
			}
		}
		finally
		{
			CoUninitialize();
		}
	}

	public LaunchResult ActivateRunningWindow(Guid appId)
	{
		ProcessStatus? existingStatus = _processControl.FindRunningStatus(appId);
		if (existingStatus == null)
		{
			return new LaunchResult
			{
				Success = false,
				ErrorMessage = "\u5e94\u7528\u4e0d\u5b58\u5728\u3002"
			};
		}
		if (!existingStatus.IsRunning)
		{
			return new LaunchResult
			{
				Success = false,
				ErrorMessage = "\u5e94\u7528\u672a\u8fd0\u884c\u3002"
			};
		}
		if (TryActivateRunningWindow(existingStatus.MatchedProcesses, out int focusedPid))
		{
			return new LaunchResult
			{
				Success = true,
				ProcessId = focusedPid
			};
		}
		return new LaunchResult
		{
			Success = false,
			ErrorMessage = "\u68c0\u6d4b\u5230\u5e94\u7528\u5df2\u8fd0\u884c\uff0c\u4f46\u65e0\u6cd5\u5207\u6362\u5230\u5df2\u6709\u7a97\u53e3\u3002"
		};
	}

	private LaunchResult LaunchInternal(ApplicationItem app, string args, bool focusExisting)
	{
		if (IsUpdating?.Invoke(app) == true)
		{
			return new LaunchResult { ErrorMessage = "此应用正在更新或等待恢复，请先查看更新中心。" };
		}
		if (focusExisting)
		{
			ProcessStatus existingStatus = _processControl.GetRunningStatus(app.Id);
			if (existingStatus.IsRunning)
			{
				if (TryActivateRunningWindow(existingStatus.MatchedProcesses, out int focusedPid))
				{
					AppServices.StatusScheduler.RequestImmediateRefresh();
					return new LaunchResult
					{
						Success = true,
						ProcessId = focusedPid
					};
				}
				return new LaunchResult
				{
					Success = false,
					ErrorMessage = "\u68c0\u6d4b\u5230\u5e94\u7528\u5df2\u8fd0\u884c\uff0c\u4f46\u65e0\u6cd5\u5207\u6362\u5230\u5df2\u6709\u7a97\u53e3\u3002"
				};
			}
		}
		if (string.IsNullOrWhiteSpace(app.TargetPath) || (!File.Exists(app.TargetPath) && !Directory.Exists(app.TargetPath)))
		{
			return new LaunchResult
			{
				Success = false,
				ErrorMessage = "\u76ee\u6807\u8def\u5f84\u65e0\u6548\u3002"
			};
		}
		try
		{
			bool isDirectory = Directory.Exists(app.TargetPath);
			using Process? process = Process.Start(new ProcessStartInfo
			{
				FileName = app.TargetPath,
				Arguments = isDirectory ? string.Empty : args,
				WorkingDirectory = ResolveWorkingDirectory(app, isDirectory),
				UseShellExecute = true
			});
			if (process == null && !isDirectory)
			{
				return new LaunchResult
				{
					Success = false,
					ErrorMessage = "\u542f\u52a8\u8fdb\u7a0b\u5931\u8d25\u3002"
				};
			}
			_catalog.RecordLaunch(app.Id);
			if (app.TrackProcess && !isDirectory && process != null)
			{
				_processControl.RegisterProcess(app.Id, process);
			}
			AppServices.StatusScheduler.RequestImmediateRefresh();
			return new LaunchResult
			{
				Success = true,
				ProcessId = process?.Id
			};
		}
		catch (Exception ex)
		{
			_logger.Error("Launch failed", ex);
			return new LaunchResult
			{
				Success = false,
				ErrorMessage = ex.Message
			};
		}
	}

	private static string ResolveWorkingDirectory(ApplicationItem app, bool isDirectory)
	{
		if (!string.IsNullOrWhiteSpace(app.WorkingDirectory))
		{
			return app.WorkingDirectory;
		}
		if (isDirectory)
		{
			return app.TargetPath;
		}
		return Path.GetDirectoryName(app.TargetPath) ?? string.Empty;
	}

	private static bool TryActivateRunningWindow(IReadOnlyList<ProcessIdentity> processes, out int focusedPid)
	{
		foreach (ProcessIdentity expected in processes)
		{
			try
			{
				using Process process = Process.GetProcessById(expected.Pid);
				if (!ProcessIdentity.TryRead(process, out ProcessIdentity actual) || actual != expected)
				{
					continue;
				}
				nint handle = process.MainWindowHandle;
				if (handle == IntPtr.Zero)
				{
					continue;
				}
				if (IsIconic(handle))
				{
					ShowWindowAsync(handle, 9);
				}
				SetForegroundWindow(handle);
				focusedPid = expected.Pid;
				return true;
			}
			catch
			{
			}
		}
		focusedPid = 0;
		return false;
	}

	[DllImport("ole32.dll")]
	private static extern int CoInitializeEx(nint reserved, uint coInit);

	[DllImport("ole32.dll")]
	private static extern void CoUninitialize();

	[DllImport("shell32.dll", CharSet = CharSet.Unicode)]
	private static extern int SHParseDisplayName(string name, nint bindContext, out nint itemIdList, uint attributes, out uint resultAttributes);

	[DllImport("shell32.dll")]
	private static extern int SHOpenFolderAndSelectItems(nint itemIdList, uint itemCount, nint items, uint flags);

	[DllImport("user32.dll")]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool IsIconic(nint hWnd);

	[DllImport("user32.dll")]
	private static extern bool SetForegroundWindow(nint hWnd);

	[DllImport("user32.dll")]
	private static extern bool ShowWindowAsync(nint hWnd, int nCmdShow);
}
