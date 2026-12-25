using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using AppHub.Helpers;
using AppHub.Infrastructure;
using AppHub.Models;

namespace AppHub.Services;

public sealed class ProcessControlService
{
	private const int MinCloseGracePeriodMs = 200;

	private const int MaxCloseGracePeriodMs = 120000;

	private const int DefaultCloseGracePeriodMs = 5000;

	private readonly AppCatalogService _catalog;

	private readonly AppSettings _settings;

	private readonly AppLogger _logger;

	private readonly Dictionary<Guid, TrackingTarget> _trackingTargets = new Dictionary<Guid, TrackingTarget>();

	private readonly object _trackingSync = new object();

	private int _refreshing;

	private long _nextScanNumber;

	public event EventHandler<ProcessStatusesChangedEventArgs>? ProcessStatusesChanged;

	public ProcessControlService(AppCatalogService catalog, AppSettings settings, AppLogger logger)
	{
		_catalog = catalog;
		_settings = settings;
		_logger = logger;
		_catalog.ProcessTrackingInvalidated += InvalidateTracking;
	}

	internal void RegisterProcess(Guid appId, Process process)
	{
		if (!ProcessIdentity.TryRead(process, out ProcessIdentity identity))
		{
			_logger.Debug("Launched process identity unavailable; process was not registered.");
			return;
		}
		ScanTarget? scan = CaptureTarget(appId);
		if (scan is { Target.TrackProcess: true } captured)
		{
			lock (_trackingSync)
			{
				if (IsCurrent(captured.Target))
				{
					captured.Target.Processes.Add(identity);
				}
			}
		}
	}

	public ProcessStatus GetRunningStatus(Guid appId)
	{
		return FindRunningStatus(appId) ?? new ProcessStatus();
	}

	internal ProcessStatus? FindRunningStatus(Guid appId)
	{
		ScanTarget? target = CaptureTarget(appId);
		return target is { } captured ? ScanStatus(captured) : null;
	}

	public IReadOnlyDictionary<Guid, ProcessStatus> GetRunningStatuses(IReadOnlyList<ApplicationItem> apps)
	{
		ScanTarget[] targets = OnCatalogThread(() => apps.Select(CaptureTarget).ToArray());
		return BuildStatuses(targets, CaptureSnapshotFor(targets));
	}

	private ScanTarget? CaptureTarget(Guid appId)
	{
		return OnCatalogThread<ScanTarget?>(() =>
		{
			ApplicationItem? app = _catalog.GetAppById(appId);
			return app == null ? null : CaptureTarget(app);
		});
	}

	private ScanTarget CaptureTarget(ApplicationItem app)
	{
		lock (_trackingSync)
		{
			if (!_trackingTargets.TryGetValue(app.Id, out TrackingTarget? target)
				|| target.TrackProcess != app.TrackProcess
				|| !string.Equals(target.TargetPath, app.TargetPath, StringComparison.OrdinalIgnoreCase))
			{
				target = new TrackingTarget(app.Id, app.TargetPath, app.TrackProcess);
				_trackingTargets[app.Id] = target;
			}
			return new ScanTarget(target, target.Processes.ToArray());
		}
	}

	private static T OnCatalogThread<T>(Func<T> read)
	{
		// Catalog mutations and settings changes are owned by the WPF thread.
		Dispatcher? dispatcher = Application.Current?.Dispatcher;
		return dispatcher == null || dispatcher.CheckAccess() ? read() : dispatcher.Invoke(read);
	}

	private void InvalidateTracking(Guid appId)
	{
		lock (_trackingSync)
		{
			_trackingTargets.Remove(appId);
		}
	}

	public async Task RefreshAllStatusAsync(CancellationToken cancellationToken = default)
	{
		if (Interlocked.Exchange(ref _refreshing, 1) == 1)
		{
			return;
		}
		try
		{
			Dispatcher? dispatcher = Application.Current?.Dispatcher;
			ScanTarget[] CaptureTargets() => _catalog.GetAllApps().Select(CaptureTarget).ToArray();
			ScanTarget[] targets = dispatcher == null || dispatcher.CheckAccess()
				? CaptureTargets()
				: await dispatcher.InvokeAsync(CaptureTargets, DispatcherPriority.Normal, cancellationToken);
			ProcessSnapshot snapshot = await Task.Run(() => CaptureSnapshotFor(targets), cancellationToken);
			cancellationToken.ThrowIfCancellationRequested();
			void Publish()
			{
				ProcessStatusesChanged?.Invoke(this, new ProcessStatusesChangedEventArgs(BuildStatuses(targets, snapshot)));
			}
			if (dispatcher == null || dispatcher.CheckAccess())
			{
				Publish();
			}
			else
			{
				await dispatcher.InvokeAsync(Publish, DispatcherPriority.Normal, cancellationToken);
			}
		}
		finally
		{
			Interlocked.Exchange(ref _refreshing, 0);
		}
	}

	// Updates must never inherit the ordinary close command's forced termination policy.
	public async Task RequestGracefulExitAsync(Guid appId, CancellationToken token)
	{
		if (CaptureTarget(appId) is not { } scan)
		{
			return;
		}
		var status = await Task.Run(() => ScanStatus(scan), token);
		if (!status.IsRunning)
		{
			return;
		}
		token.ThrowIfCancellationRequested();
		CloseMatchingProcesses(scan.Target, status.MatchedProcesses, force: false);
		int timeout = NormalizeCloseGracePeriodMs(_settings.CloseGracePeriodMs);
		long deadline = Environment.TickCount64 + timeout;
		while (Environment.TickCount64 < deadline && status.MatchedProcesses.Any(IsPossiblyStillRunning))
		{
			await Task.Delay(200, token);
		}
	}

	public async Task<CloseResult> CloseAppAsync(Guid appId, bool force)
	{
		if (CaptureTarget(appId) is not { } target)
		{
			return new CloseResult
			{
				Success = false,
				ErrorMessage = "应用不存在。"
			};
		}
		ProcessStatus status = await Task.Run(() => ScanStatus(target));
		if (!status.IsRunning)
		{
			return new CloseResult
			{
				Success = false,
				ErrorMessage = "应用未运行。"
			};
		}
		return force
			? await ForceCloseAppAsync(target.Target, status.MatchedProcesses)
			: await CloseAppNormallyAsync(target.Target, status.MatchedProcesses);
	}

	private async Task<CloseResult> CloseAppNormallyAsync(TrackingTarget target, IReadOnlyList<ProcessIdentity> processes)
	{
		CloseMatchingProcesses(target, processes, force: false);
		await Task.Delay(NormalizeCloseGracePeriodMs(_settings.CloseGracePeriodMs));
		if (!await Task.Run(() => processes.Any(IsPossiblyStillRunning)))
		{
			AppServices.StatusScheduler.RequestImmediateRefresh();
			return new CloseResult
			{
				Success = true
			};
		}
		if (_settings.AllowForceKill)
		{
			return await ForceCloseAppAsync(target, processes);
		}
		return new CloseResult
		{
			Success = false,
			ErrorMessage = "应用未在限定时间内退出。"
		};
	}

	private async Task<CloseResult> ForceCloseAppAsync(TrackingTarget target, IReadOnlyList<ProcessIdentity> processes)
	{
		lock (_trackingSync)
		{
			if (!IsCurrent(target))
			{
				return new CloseResult { ErrorMessage = "应用的进程跟踪设置已更改。" };
			}
		}
		if (!_settings.AllowForceKill)
		{
			return new CloseResult
			{
				Success = false,
				ErrorMessage = "已禁用强制结束进程。"
			};
		}
		CloseMatchingProcesses(target, processes, force: true);
		await Task.Delay(300);
		bool remaining = await Task.Run(() => processes.Any(IsPossiblyStillRunning));
		AppServices.StatusScheduler.RequestImmediateRefresh();
		return remaining
			? new CloseResult { ErrorMessage = "终止进程失败，或无法确认进程已退出。" }
			: new CloseResult { Success = true };
	}

	private void CloseMatchingProcesses(TrackingTarget target, IReadOnlyList<ProcessIdentity> processes, bool force)
	{
		lock (_trackingSync)
		{
			if (!IsCurrent(target))
			{
				return;
			}
			foreach (ProcessIdentity expected in processes)
			{
				try
				{
					using Process process = Process.GetProcessById(expected.Pid);
					if (force)
					{
						// Retain the verified process handle until Kill completes.
						_ = process.SafeHandle;
					}
					if (!ProcessIdentity.TryRead(process, out ProcessIdentity actual))
					{
						_logger.Warn($"Close skipped for pid {expected.Pid}: process identity unavailable.");
						continue;
					}
					if (actual != expected || process.HasExited)
					{
						continue;
					}
					if (force)
					{
						process.Kill(entireProcessTree: true);
					}
					else
					{
						foreach (nint window in ProcessHelper.GetTopLevelWindows(expected.Pid))
						{
							ProcessHelper.SendClose(window);
						}
					}
				}
				catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
				{
					// The selected process has already exited.
				}
				catch (Exception ex) when (ProcessIdentity.IsQueryFailure(ex) || ex is AggregateException)
				{
					_logger.Warn($"Close failed for pid {expected.Pid}: {ex.Message}");
				}
			}
		}
	}

	private static bool IsPossiblyStillRunning(ProcessIdentity expected)
	{
		try
		{
			using Process process = Process.GetProcessById(expected.Pid);
			return !process.HasExited &&
				(!ProcessIdentity.TryRead(process, out ProcessIdentity actual) || actual == expected);
		}
		catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
		{
			return false;
		}
		catch (Exception ex) when (ProcessIdentity.IsQueryFailure(ex))
		{
			return true;
		}
	}

	private ProcessStatus ScanStatus(ScanTarget target)
	{
		ProcessSnapshot snapshot = target.Target.TrackProcess ? CaptureProcessSnapshot() : ProcessSnapshot.Empty;
		return BuildStatus(target, snapshot);
	}

	private ProcessSnapshot CaptureSnapshotFor(ScanTarget[] targets)
	{
		return targets.Any(target => target.Target.TrackProcess) ? CaptureProcessSnapshot() : ProcessSnapshot.Empty;
	}

	private IReadOnlyDictionary<Guid, ProcessStatus> BuildStatuses(ScanTarget[] targets, ProcessSnapshot snapshot)
	{
		Dictionary<Guid, ProcessStatus> statuses = new Dictionary<Guid, ProcessStatus>(targets.Length);
		foreach (ScanTarget target in targets)
		{
			statuses[target.Target.AppId] = BuildStatus(target, snapshot);
		}
		return statuses;
	}

	private bool IsCurrent(TrackingTarget target)
	{
		return _trackingTargets.TryGetValue(target.AppId, out TrackingTarget? current) && ReferenceEquals(current, target);
	}

	private ProcessStatus BuildStatus(ScanTarget scan, ProcessSnapshot snapshot)
	{
		TrackingTarget target = scan.Target;
		lock (_trackingSync)
		{
			if (!target.TrackProcess)
			{
				target.Processes.Clear();
				return new ProcessStatus();
			}
			// An edit or removal may have invalidated this target while the process scan ran.
			if (!IsCurrent(target))
			{
				return new ProcessStatus();
			}
			if (snapshot.ScanNumber < target.LastScanNumber)
			{
				return target.LastStatus;
			}
			List<ProcessIdentity> matched = new List<ProcessIdentity>();
			foreach (ProcessIdentity identity in scan.TrackedAtStart)
			{
				if (snapshot.LiveProcesses.Contains(identity))
				{
					matched.Add(identity);
				}
				else
				{
					target.Processes.Remove(identity);
				}
			}
			if (matched.Count == 0 && !string.IsNullOrWhiteSpace(target.TargetPath)
				&& snapshot.ProcessesByPath.TryGetValue(PathHelper.NormalizePath(target.TargetPath), out List<ProcessIdentity>? byPath))
			{
				matched.AddRange(byPath);
			}
			target.Processes.UnionWith(matched);
			target.LastScanNumber = snapshot.ScanNumber;
			target.LastStatus = new ProcessStatus
			{
				MatchedProcesses = matched,
				MatchedProcessIds = matched.Select(identity => identity.Pid).ToList(),
				IsRunning = matched.Count != 0,
				LastSeenTime = matched.Count != 0 ? DateTime.Now : null
			};
			return target.LastStatus;
		}
	}

	private ProcessSnapshot CaptureProcessSnapshot()
	{
		ProcessSnapshot snapshot = new ProcessSnapshot(Interlocked.Increment(ref _nextScanNumber));
		foreach (Process process in Process.GetProcesses())
		{
			using (process)
			{
				if (!ProcessIdentity.TryRead(process, out ProcessIdentity identity))
				{
					continue;
				}
				snapshot.LiveProcesses.Add(identity);
				try
				{
					string path = process.MainModule?.FileName ?? string.Empty;
					if (string.IsNullOrWhiteSpace(path))
					{
						continue;
					}
					string normalizedPath = PathHelper.NormalizePath(path);
					if (!snapshot.ProcessesByPath.TryGetValue(normalizedPath, out List<ProcessIdentity>? matches))
					{
						matches = new List<ProcessIdentity>();
						snapshot.ProcessesByPath[normalizedPath] = matches;
					}
					matches.Add(identity);
				}
				catch (Exception ex) when (IsExpectedPathReadFailure(ex))
				{
				}
				catch (Exception ex)
				{
					_logger.Debug($"Process path unavailable for {identity.Pid}: {ex.Message}");
				}
			}
		}
		return snapshot;
	}

	private static bool IsExpectedPathReadFailure(Exception ex)
	{
		return ex is UnauthorizedAccessException || ex is Win32Exception { NativeErrorCode: 5 } || ex is InvalidOperationException;
	}

	private static int NormalizeCloseGracePeriodMs(int value)
	{
		if (value <= 0)
		{
			return DefaultCloseGracePeriodMs;
		}
		return Math.Clamp(value, MinCloseGracePeriodMs, MaxCloseGracePeriodMs);
	}

	private sealed class ProcessSnapshot(long scanNumber)
	{
		public static ProcessSnapshot Empty { get; } = new ProcessSnapshot(0);

		public long ScanNumber { get; } = scanNumber;

		public HashSet<ProcessIdentity> LiveProcesses { get; } = new HashSet<ProcessIdentity>();

		public Dictionary<string, List<ProcessIdentity>> ProcessesByPath { get; } = new(StringComparer.OrdinalIgnoreCase);
	}

	private readonly record struct ScanTarget(TrackingTarget Target, ProcessIdentity[] TrackedAtStart);

	private sealed class TrackingTarget(Guid appId, string targetPath, bool trackProcess)
	{
		public Guid AppId { get; } = appId;

		public string TargetPath { get; } = targetPath;

		public bool TrackProcess { get; } = trackProcess;

		public HashSet<ProcessIdentity> Processes { get; } = new HashSet<ProcessIdentity>();

		public long LastScanNumber { get; set; }

		public ProcessStatus LastStatus { get; set; } = new ProcessStatus();
	}
}
