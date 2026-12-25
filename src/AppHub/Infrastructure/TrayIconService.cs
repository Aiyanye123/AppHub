using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;
using System.Windows.Media;
using AppHub.Models;
using AppHub.Services;
using AppHub.ViewModels;
using AppHub.Views;
using AppHub.Views.Dialogs;
using DrawingColor = System.Drawing.Color;

namespace AppHub.Infrastructure;

public sealed class TrayIconService : IDisposable
{
	private const string UngroupedName = "\u672a\u5206\u7ec4";

	private const int MaxNotifyTextLength = 127;

	private TrayMenuWindow? _menu;
	private TrayQuickPanelWindow? _quickPanel;
	private readonly Icon _baseTrayIcon;
	private Icon? _statusTrayIcon;
	private int _statusTrayIconSize;
	private bool _statusTrayIconRunning;
	private bool _batchOperationPending;

	private readonly HashSet<Guid> _pendingAppOperations = new HashSet<Guid>();

	private IReadOnlyDictionary<Guid, ProcessStatus> _runningStatuses = new Dictionary<Guid, ProcessStatus>();

	private readonly MainWindow _window;
	private readonly OverviewViewModel _overview;

	private readonly NotifyIcon _notifyIcon;

	private Guid? _launchingAppId;

	private string? _launchingAppName;

	private int _launchingToken;

	private bool _isBackgroundMode;

	private bool _isWindowInForeground = true;

	private bool _disposed;

	public event EventHandler<bool>? BackgroundModeChanged;

	public TrayIconService(MainWindow window, OverviewViewModel overview)
	{
		_window = window;
		_overview = overview;
		_baseTrayIcon = GetAppIcon();
		_notifyIcon = new NotifyIcon
		{
			Text = "AppHub",
			Icon = _baseTrayIcon,
			Visible = false
		};
		_notifyIcon.MouseDown += OnNotifyIconMouseDown;
		_notifyIcon.MouseClick += OnNotifyIconMouseClick;
		AppServices.ProcessService.ProcessStatusesChanged += OnProcessStatusesChanged;
		AppServices.Catalog.Changed += OnCatalogChanged;
		AppServices.TraySettingsChanged += OnTraySettingsChanged;
		_window.StateChanged += OnWindowStateChanged;
		_window.Activated += OnWindowActivated;
		_window.Deactivated += OnWindowDeactivated;
		_window.Closed += delegate
		{
			Dispose();
		};
		UpdateNotifyIconText();
	}

	private void OnProcessStatusesChanged(object? sender, ProcessStatusesChangedEventArgs e)
	{
		if (_disposed)
		{
			return;
		}
		bool refreshMenu = _menu?.IsVisible == true && HaveRunningStatusesChanged(e.Statuses);
		_runningStatuses = e.Statuses;
		_quickPanel?.RefreshIfVisible();
		if (_launchingAppId.HasValue && IsAppRunning(_runningStatuses, _launchingAppId.Value))
		{
			_launchingAppId = null;
			_launchingAppName = null;
		}
		UpdateNotifyIconText();
		if (refreshMenu)
		{
			_menu?.RefreshIfVisible();
		}
	}

	private bool HaveRunningStatusesChanged(IReadOnlyDictionary<Guid, ProcessStatus> statuses)
	{
		if (statuses.Count != _runningStatuses.Count)
		{
			return true;
		}
		foreach (KeyValuePair<Guid, ProcessStatus> pair in statuses)
		{
			if (!_runningStatuses.TryGetValue(pair.Key, out ProcessStatus? previousStatus)
				|| pair.Value.IsRunning != previousStatus.IsRunning)
			{
				return true;
			}
		}
		return false;
	}

	private void OnCatalogChanged(object? sender, EventArgs e)
	{
		if (_disposed)
		{
			return;
		}
		if (_quickPanel?.IsVisible == true || _menu?.IsVisible == true)
		{
			_window.Dispatcher.InvokeAsync(() =>
			{
				_quickPanel?.RefreshIfVisible();
				_menu?.RefreshIfVisible();
			});
		}
	}

	private void OnTraySettingsChanged(object? sender, EventArgs e)
	{
		if (AppServices.Config.Settings.TrayLeftClickAction != TrayLeftClickAction.ShowQuickPanel)
		{
			_quickPanel?.Hide();
		}
		_quickPanel?.RefreshIfVisible();
		_menu?.RefreshIfVisible();
	}

	internal void RefreshTheme()
	{
		_statusTrayIconSize = 0;
		UpdateNotifyIconText();
	}

	internal Task LaunchGroupAsync(IReadOnlyList<ApplicationItem> apps) => ExecuteBatchAsync(apps, close: false);

	public IReadOnlyList<ApplicationItem> GetFrequentApps()
	{
		IReadOnlyList<ApplicationItem> apps = AppServices.Catalog.GetAllApps();
		List<ApplicationItem> runningApps = apps.Where(app => IsAppRunning(_runningStatuses, app.Id)).ToList();
		int limit = Math.Clamp(AppServices.Config.Settings.TrayFrequentCount, 0, 15);
		return BuildFrequentApps(apps, runningApps, limit);
	}

	private static List<ApplicationItem> BuildFrequentApps(
		IReadOnlyList<ApplicationItem> allApps,
		IReadOnlyList<ApplicationItem> runningApps,
		int limit)
	{
		HashSet<Guid> excludedIds = runningApps.Select(app => app.Id).ToHashSet();
		List<ApplicationItem> result = new List<ApplicationItem>(limit);

		foreach (ApplicationItem pinnedApp in allApps
			.Where(app => !excludedIds.Contains(app.Id) && IsPinnedInScope(app, AppGroupScope.AllGroups))
			.OrderBy(app => app.SortIndex))
		{
			if (result.Count >= limit)
			{
				return result;
			}
			result.Add(pinnedApp);
			excludedIds.Add(pinnedApp.Id);
		}

		foreach (ApplicationItem recentApp in allApps
			.Where(app => !excludedIds.Contains(app.Id) && app.LastLaunchTime.HasValue)
			.OrderByDescending(app => app.LastLaunchTime!.Value)
			.ThenBy(app => app.SortIndex))
		{
			if (result.Count >= limit)
			{
				break;
			}
			result.Add(recentApp);
			excludedIds.Add(recentApp.Id);
		}

		return result;
	}

	internal Task ConfirmCloseAllAsync(Window? owner)
	{
		if (_disposed || _batchOperationPending)
		{
			return Task.CompletedTask;
		}
		const string message = "关闭所有运行中的应用？";
		MessageBoxResult answer = owner == null
			? System.Windows.MessageBox.Show(message, "全部关闭", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
			: System.Windows.MessageBox.Show(owner, message, "全部关闭", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
		return answer == MessageBoxResult.Yes
			? ExecuteBatchAsync(AppServices.Catalog.GetAllApps(), close: true)
			: Task.CompletedTask;
	}

	private async Task ExecuteBatchAsync(IReadOnlyList<ApplicationItem> apps, bool close)
	{
		if (_disposed || _batchOperationPending)
		{
			return;
		}
		_batchOperationPending = true;
		int succeeded = 0;
		int skipped = 0;
		List<string> failures = new List<string>();
		try
		{
			foreach (ApplicationItem app in apps)
			{
				if (_disposed)
				{
					return;
				}
				if (!_pendingAppOperations.Add(app.Id))
				{
					skipped++;
					continue;
				}
				try
				{
					ProcessStatus status = await Task.Run(() => AppServices.ProcessService.GetRunningStatus(app.Id));
					if (_disposed)
					{
						return;
					}
					if (status.IsRunning != close)
					{
						skipped++;
						continue;
					}
					bool success;
					string? error;
					if (close)
					{
						CloseResult result = await AppServices.ProcessService.CloseAppAsync(app.Id, force: false);
						success = result.Success;
						error = result.ErrorMessage;
					}
					else
					{
						LaunchResult result = AppServices.LaunchService.Launch(app.Id);
						success = result.Success;
						error = result.ErrorMessage;
					}
					if (success)
					{
						succeeded++;
					}
					else
					{
						failures.Add($"{ResolveTrayAppText(app)}：{error}");
					}
				}
				catch (Exception ex)
				{
					AppServices.Logger.Error("Tray batch operation failed", ex);
					failures.Add($"{ResolveTrayAppText(app)}：{ex.Message}");
				}
				finally
				{
					_pendingAppOperations.Remove(app.Id);
				}
			}
			string message = $"成功 {succeeded}，跳过 {skipped}，失败 {failures.Count}";
			if (failures.Count > 0)
			{
				message += $"。{string.Join("；", failures)}";
			}
			ShowMenuOperationResult(close ? "全部关闭完成" : "整组启动完成", message, null,
				failures.Count > 0 ? ToolTipIcon.Warning : ToolTipIcon.Info);
			AppServices.StatusScheduler.RequestImmediateRefresh();
		}
		finally
		{
			_batchOperationPending = false;
		}
	}

	internal void ExitApp()
	{
		_window.RequestClose();
	}

	internal void OpenSettings()
	{
		Restore();
		_window.NavigateToSettings();
	}

	private static bool IsAppRunning(IReadOnlyDictionary<Guid, ProcessStatus> statuses, Guid appId)
	{
		return statuses.TryGetValue(appId, out ProcessStatus? status) && status.IsRunning;
	}

	internal List<ApplicationGroupMenu> GetGroupMenus()
	{
		Dictionary<string, List<ApplicationItem>> map = new Dictionary<string, List<ApplicationItem>>(StringComparer.OrdinalIgnoreCase);
		foreach (ApplicationItem app in AppServices.Catalog.GetAllApps())
		{
			string groupName = NormalizeGroupName(app.GroupName);
			if (!map.TryGetValue(groupName, out List<ApplicationItem>? list))
			{
				list = new List<ApplicationItem>();
				map[groupName] = list;
			}
			list.Add(app);
		}

		// Match main window Chip bar order: named groups sorted alphabetically, with "未分组" placed last.
		IEnumerable<string> orderedGroupNames = map.Keys
			.OrderBy(name => string.Equals(name, UngroupedName, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
			.ThenBy(name => name, StringComparer.CurrentCultureIgnoreCase);

		bool singleGroup = map.Count == 1;
		List<ApplicationGroupMenu> result = new List<ApplicationGroupMenu>(map.Count);
		foreach (string groupName in orderedGroupNames)
		{
			string groupScope = singleGroup || string.Equals(groupName, UngroupedName, StringComparison.OrdinalIgnoreCase)
				? AppGroupScope.AllGroups
				: groupName;
			List<ApplicationItem> orderedApps = OrderAppsByPinAndSortIndex(map[groupName], groupScope);
			result.Add(new ApplicationGroupMenu(groupName, orderedApps, orderedApps.Count(IsRunning)));
		}
		return result;
	}

	internal sealed record ApplicationGroupMenu(string Name, IReadOnlyList<ApplicationItem> Apps, int RunningCount);

	internal bool IsRunning(ApplicationItem app) => IsAppRunning(_runningStatuses, app.Id);

	internal List<ApplicationItem> GetRunningApps() =>
		OrderAppsByPinAndSortIndex(AppServices.Catalog.GetAllApps().Where(IsRunning), AppGroupScope.AllGroups);

	private static List<ApplicationItem> OrderAppsByPinAndSortIndex(IEnumerable<ApplicationItem> apps, string scope)
	{
		return apps
			.OrderByDescending(app => IsPinnedInScope(app, scope))
			.ThenBy(app => app.SortIndex)
			.ToList();
	}

	private static bool IsPinnedInScope(ApplicationItem app, string scope)
	{
		if (app.GetPinned(scope))
		{
			return true;
		}
		return app.IsPinned && string.Equals(scope, AppGroupScope.AllGroups, StringComparison.OrdinalIgnoreCase);
	}

	private static string NormalizeGroupName(string? groupName)
	{
		return string.IsNullOrWhiteSpace(groupName) ? UngroupedName : groupName.Trim();
	}

	public static string ResolveTrayAppText(ApplicationItem app)
	{
		if (!string.IsNullOrWhiteSpace(app.DisplayName))
		{
			return app.DisplayName.Trim();
		}
		if (!string.IsNullOrWhiteSpace(app.TargetPath))
		{
			try
			{
				if (app.SourceType == SourceType.Folder)
				{
					string directoryName = new DirectoryInfo(app.TargetPath).Name;
					if (!string.IsNullOrWhiteSpace(directoryName))
					{
						return directoryName;
					}
				}
				else
				{
					string fileName = Path.GetFileNameWithoutExtension(app.TargetPath);
					if (!string.IsNullOrWhiteSpace(fileName))
					{
						return fileName;
					}
				}
			}
			catch
			{
			}
		}
		return "\u672a\u547d\u540d\u5e94\u7528";
	}

	public Task LaunchAppAsync(Guid appId)
	{
		return ExecuteOnUiThreadAsync(() =>
		{
			ApplicationItem? app = AppServices.Catalog.GetAppById(appId);
			if (app == null)
			{
				ShowMenuOperationResult("启动失败", "应用不存在", null, ToolTipIcon.Warning);
				return Task.CompletedTask;
			}
			return ExecuteAppFromTrayAsync(app, TrayAppAction.Launch);
		});
	}

	internal async Task ExecuteAppFromTrayAsync(ApplicationItem app, TrayAppAction action, Window? panel = null)
	{
		if (_disposed)
		{
			return;
		}
		if (!_pendingAppOperations.Add(app.Id))
		{
			return;
		}
		string appName = ResolveTrayAppText(app);
		try
		{
			switch (action)
			{
			case TrayAppAction.Activate:
				await ActivateAppFromTrayAsync(app, appName);
				break;
			case TrayAppAction.Close:
				await CloseAppFromTrayAsync(app, appName, force: false);
				break;
			case TrayAppAction.ForceClose:
				await CloseAppFromTrayAsync(app, appName, force: true);
				break;
			case TrayAppAction.OpenLocation:
				await AppServices.LaunchService.OpenFileLocationAsync(app.Id);
				break;
			case TrayAppAction.LaunchWithArgs:
				LaunchWithArguments(app, appName, panel);
				break;
			default:
				await LaunchAppIfStoppedAsync(app, appName);
				break;
			}
		}
		catch (Exception ex)
		{
			AppServices.Logger.Error("Tray app operation failed", ex);
			string failureTitle = action switch
			{
				TrayAppAction.Activate => "切换窗口失败",
				TrayAppAction.Close => "关闭失败",
				TrayAppAction.ForceClose => "强制结束失败",
				TrayAppAction.OpenLocation => "打开所在位置失败",
				_ => "启动失败"
			};
			ShowMenuOperationResult(failureTitle, appName, ex.Message, ToolTipIcon.Error);
		}
		finally
		{
			_pendingAppOperations.Remove(app.Id);
		}
	}

	private async Task ActivateAppFromTrayAsync(ApplicationItem app, string appName)
	{
		LaunchResult result = await Task.Run(() => AppServices.LaunchService.ActivateRunningWindow(app.Id));
		if (_disposed)
		{
			return;
		}
		if (!result.Success)
		{
			AppServices.StatusScheduler.RequestImmediateRefresh();
			ShowMenuOperationResult("无法切换窗口", appName, result.ErrorMessage, ToolTipIcon.Warning);
		}
	}

	private async Task LaunchAppIfStoppedAsync(ApplicationItem app, string appName)
	{
		ProcessStatus status = await Task.Run(() => AppServices.ProcessService.GetRunningStatus(app.Id));
		if (_disposed)
		{
			return;
		}
		if (status.IsRunning)
		{
			AppServices.StatusScheduler.RequestImmediateRefresh();
			await ActivateAppFromTrayAsync(app, appName);
			return;
		}
		LaunchAppFromTray(app, appName);
	}

	private void LaunchWithArguments(ApplicationItem app, string appName, Window? panel)
	{
		var dialog = new LaunchArgumentsDialog(appName, app.Arguments);
		if (panel != null)
		{
			dialog.Owner = panel;
			dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
		}
		else if (_window.IsVisible)
		{
			dialog.Owner = _window;
		}
		if (dialog.ShowDialog() == true && !_disposed)
		{
			panel?.Hide();
			LaunchAppFromTray(app, appName, dialog.Arguments);
		}
	}

	private void LaunchAppFromTray(ApplicationItem app, string appName, string? arguments = null)
	{
		try
		{
			LaunchResult result = arguments == null
				? AppServices.LaunchService.Launch(app.Id)
				: AppServices.LaunchService.LaunchWithArgs(app.Id, arguments);
			if (!result.Success)
			{
				ShowMenuOperationResult("启动失败", appName, result.ErrorMessage, ToolTipIcon.Warning);
				return;
			}
			if (app.TrackProcess && app.SourceType != SourceType.Folder)
			{
				BeginLaunchingFeedback(app.Id, appName);
			}
		}
		catch (Exception ex)
		{
			AppServices.Logger.Error("Launch from tray failed", ex);
			ShowMenuOperationResult("启动失败", appName, ex.Message, ToolTipIcon.Error);
		}
	}

	private void BeginLaunchingFeedback(Guid appId, string appName)
	{
		_launchingAppId = appId;
		_launchingAppName = appName;
		int token = ++_launchingToken;
		UpdateNotifyIconText();
		_ = ClearLaunchingFeedbackAfterTimeoutAsync(token);
	}

	private async Task ClearLaunchingFeedbackAfterTimeoutAsync(int token)
	{
		await Task.Delay(3500);
		if (_disposed || token != _launchingToken)
		{
			return;
		}
		_launchingAppId = null;
		_launchingAppName = null;
		UpdateNotifyIconText();
	}

	private async Task CloseAppFromTrayAsync(ApplicationItem app, string appName, bool force)
	{
		try
		{
			CloseResult result = await AppServices.ProcessService.CloseAppAsync(app.Id, force);
			if (!result.Success)
			{
				ShowMenuOperationResult(force ? "强制结束失败" : "关闭失败", appName, result.ErrorMessage, ToolTipIcon.Warning);
			}
		}
		catch (Exception ex)
		{
			AppServices.Logger.Error("Close from tray failed", ex);
			ShowMenuOperationResult(force ? "强制结束失败" : "关闭失败", appName, ex.Message, ToolTipIcon.Error);
		}
	}

	private void ShowMenuOperationResult(string title, string appName, string? detail, ToolTipIcon icon)
	{
		if (_disposed)
		{
			return;
		}
		string message = string.IsNullOrWhiteSpace(detail) ? appName : $"{appName}\uff1a{detail}";
		if (_window.IsVisible && _window.WindowState != WindowState.Minimized)
		{
			string toastText = $"{title}（{message}）";
			switch (icon)
			{
			case ToolTipIcon.Error:
				ToastService.ShowError(toastText);
				break;
			case ToolTipIcon.Warning:
				ToastService.ShowWarning(toastText);
				break;
			default:
				ToastService.Show(toastText);
				break;
			}
			return;
		}
		_notifyIcon.ShowBalloonTip(1200, title, message, icon);
	}

	private void UpdateNotifyIconText()
	{
		if (_disposed)
		{
			return;
		}
		string text;
		if (!string.IsNullOrWhiteSpace(_launchingAppName))
		{
			text = $"AppHub \u00b7 正在启动 {_launchingAppName}\u2026";
		}
		else
		{
			int runningCount = _runningStatuses.Values.Count(status => status.IsRunning);
			text = runningCount > 0 ? $"AppHub \u00b7 {runningCount} 个运行中" : "AppHub";
		}
		if (text.Length > MaxNotifyTextLength)
		{
			text = text.Substring(0, MaxNotifyTextLength - 1) + "\u2026";
		}
		try
		{
			_notifyIcon.Text = text;
			UpdateTrayStatusIcon();
		}
		catch
		{
		}
	}

	private Task ExecuteOnUiThreadAsync(Func<Task> action)
	{
		if (_window.Dispatcher.CheckAccess())
		{
			return action();
		}
		return _window.Dispatcher.InvokeAsync(action).Task.Unwrap();
	}

	private void UpdateTrayStatusIcon()
	{
		bool running = _runningStatuses.Values.Any(status => status.IsRunning);
		float dpiScale = (float)VisualTreeHelper.GetDpi(_window).DpiScaleX;
		int size = ScaleByDpi(16, dpiScale);
		if (_statusTrayIconRunning == running && _statusTrayIconSize == size)
		{
			return;
		}
		Icon? previousIcon = _statusTrayIcon;
		_statusTrayIcon = null;
		if (running)
		{
			using Bitmap bitmap = new Bitmap(size, size);
			using (Graphics graphics = Graphics.FromImage(bitmap))
			{
				graphics.SmoothingMode = SmoothingMode.AntiAlias;
				graphics.Clear(DrawingColor.Transparent);
				graphics.DrawIcon(_baseTrayIcon, new Rectangle(0, 0, size, size));
				int diameter = ScaleByDpi(6, dpiScale);
				var color = (System.Windows.Media.Color)_window.FindResource("SuccessColor");
				using SolidBrush brush = new SolidBrush(DrawingColor.FromArgb(color.A, color.R, color.G, color.B));
				graphics.FillEllipse(brush, size - diameter - 0.5f, size - diameter - 0.5f, diameter, diameter);
			}
			nint hIcon = bitmap.GetHicon();
			try
			{
				using Icon borrowedIcon = Icon.FromHandle(hIcon);
				_statusTrayIcon = (Icon)borrowedIcon.Clone();
			}
			finally
			{
				DestroyIcon(hIcon);
			}
		}
		_notifyIcon.Icon = _statusTrayIcon ?? _baseTrayIcon;
		_statusTrayIconRunning = running;
		_statusTrayIconSize = size;
		previousIcon?.Dispose();
	}

	private static int ScaleByDpi(int basePixels, float dpiScale)
	{
		return Math.Max(1, (int)Math.Round(basePixels * dpiScale));
	}

	private void OnWindowActivated(object? sender, EventArgs e)
	{
		_isWindowInForeground = true;
	}

	private void OnWindowDeactivated(object? sender, EventArgs e)
	{
		if (!IsTaskbarOrTrayForeground())
		{
			_isWindowInForeground = false;
		}
	}

	private static bool IsTaskbarOrTrayForeground()
	{
		nint fgHwnd = GetForegroundWindow();
		if (fgHwnd == IntPtr.Zero)
		{
			return false;
		}
		StringBuilder classNameBuilder = new StringBuilder(64);
		if (GetClassName(fgHwnd, classNameBuilder, classNameBuilder.Capacity) <= 0)
		{
			return false;
		}
		string className = classNameBuilder.ToString();
		return string.Equals(className, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(className, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(className, "NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(className, "TopLevelWindowForOverflowXamlIsland", StringComparison.OrdinalIgnoreCase);
	}

	private void OnWindowStateChanged(object? sender, EventArgs e)
	{
		if (_window.WindowState == WindowState.Minimized)
		{
			_isWindowInForeground = false;
			_notifyIcon.Visible = true;
		}
		else if (_window.IsVisible)
		{
			_notifyIcon.Visible = true;
			SetBackgroundMode(isBackground: false);
		}
	}

	private void OnNotifyIconMouseDown(object? sender, MouseEventArgs e)
	{
		if (e.Button != MouseButtons.Left || _menu?.IsDialogOpen == true ||
			AppServices.Config.Settings.TrayLeftClickAction != TrayLeftClickAction.ShowQuickPanel)
		{
			return;
		}
		_menu?.Dismiss();
		_quickPanel ??= new TrayQuickPanelWindow(this, _overview);
		_quickPanel.Toggle();
	}

	private void OnNotifyIconMouseClick(object? sender, MouseEventArgs e)
	{
		if (_menu?.IsDialogOpen == true || _quickPanel?.IsDialogOpen == true)
		{
			return;
		}
		TrayLeftClickAction action = AppServices.Config.Settings.TrayLeftClickAction;
		if (e.Button == MouseButtons.Right || (e.Button == MouseButtons.Left && action == TrayLeftClickAction.ShowMenu))
		{
			_quickPanel?.Hide();
			_menu ??= new TrayMenuWindow(this, _overview);
			_menu.OpenMenu();
			return;
		}
		if (e.Button != MouseButtons.Left || action != TrayLeftClickAction.OpenWindow)
		{
			return;
		}
		bool isVisibleAndActive = _window.IsVisible
			&& _window.WindowState != WindowState.Minimized
			&& (_window.IsActive || _isWindowInForeground);

		if (isVisibleAndActive)
		{
			HideToTray();
		}
		else
		{
			Restore();
		}
	}

	public void HideToTray(bool showHint = false)
	{
		_isWindowInForeground = false;
		_window.Hide();
		_notifyIcon.Visible = true;
		SetBackgroundMode(isBackground: true);
		if (showHint && !AppServices.Config.Settings.TrayHintShown)
		{
			_notifyIcon.ShowBalloonTip(1000, "AppHub", "AppHub \u6b63\u5728\u6258\u76d8\u4e2d\u8fd0\u884c\u3002", ToolTipIcon.Info);
			AppServices.Config.Settings.TrayHintShown = true;
			AppServices.Storage.ScheduleSave(AppServices.Config);
		}
	}

	public void Restore()
	{
		_menu?.Dismiss();
		_quickPanel?.Hide();
		_window.Show();
		if (_window.WindowState == WindowState.Minimized)
		{
			_window.WindowState = WindowState.Normal;
		}
		nint handle = new WindowInteropHelper(_window).Handle;
		if (handle != IntPtr.Zero)
		{
			SetForegroundWindow(handle);
		}
		_window.Activate();
		_isWindowInForeground = true;
		_notifyIcon.Visible = true;
		SetBackgroundMode(isBackground: false);
	}

	private static Icon GetAppIcon()
	{
		try
		{
			string? exePath = Process.GetCurrentProcess().MainModule?.FileName;
			if (!string.IsNullOrWhiteSpace(exePath))
			{
				Icon? icon = Icon.ExtractAssociatedIcon(exePath);
				if (icon != null)
				{
					return icon;
				}
			}
		}
		catch
		{
		}
		return (Icon)SystemIcons.Application.Clone();
	}

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}
		_disposed = true;
		_launchingToken++;
		SetBackgroundMode(isBackground: false);
		AppServices.ProcessService.ProcessStatusesChanged -= OnProcessStatusesChanged;
		AppServices.Catalog.Changed -= OnCatalogChanged;
		AppServices.TraySettingsChanged -= OnTraySettingsChanged;
		_window.StateChanged -= OnWindowStateChanged;
		_window.Activated -= OnWindowActivated;
		_window.Deactivated -= OnWindowDeactivated;
		_notifyIcon.Visible = false;
		_notifyIcon.MouseDown -= OnNotifyIconMouseDown;
		_notifyIcon.MouseClick -= OnNotifyIconMouseClick;
		_quickPanel?.Release();
		_quickPanel = null;
		_menu?.Release();
		_menu = null;
		_notifyIcon.Dispose();
		_statusTrayIcon?.Dispose();
		_baseTrayIcon.Dispose();
	}

	private void SetBackgroundMode(bool isBackground)
	{
		if (_isBackgroundMode != isBackground)
		{
			_isBackgroundMode = isBackground;
			this.BackgroundModeChanged?.Invoke(this, isBackground);
		}
	}

	[DllImport("user32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool DestroyIcon(nint hIcon);

	[DllImport("user32.dll")]
	private static extern nint GetForegroundWindow();

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int GetClassName(nint hWnd, StringBuilder lpClassName, int nMaxCount);

	[DllImport("user32.dll")]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool SetForegroundWindow(nint hWnd);

	internal enum TrayAppAction
	{
		Launch,
		LaunchWithArgs,
		Activate,
		Close,
		ForceClose,
		OpenLocation
	}
}
