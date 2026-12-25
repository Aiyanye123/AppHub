using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using AppHub.Controls;
using AppHub.Infrastructure;
using AppHub.Models;
using AppHub.ViewModels;
using Group = AppHub.Infrastructure.TrayIconService.ApplicationGroupMenu;
using TrayAction = AppHub.Infrastructure.TrayIconService.TrayAppAction;
using FormsCursor = System.Windows.Forms.Cursor;

namespace AppHub.Views;

public partial class TrayMenuWindow : Window
{
	private const double ShadowMargin = 8;
	public static Thickness SurfaceMargin { get; } = new(ShadowMargin);
	private const double SurfaceHeight = 2 * ShadowMargin + 12; // Border and padding.
	private const double RuleHeight = 9;
	private readonly TrayIconService _tray;
	private readonly OverviewViewModel _overview;
	private readonly TrayPanelPlacement _placement = new();
	private readonly TrayPanelPlacement _sidePlacement = new();
	private readonly DispatcherTimer _hover = new() { Interval = TimeSpan.FromMilliseconds(175) };
	private readonly Window _side;
	private readonly TrayMenuRows _sideRows;
	private readonly Button _launchGroup;
	private Button? _pendingBranch;
	private Button? _openBranch;
	private System.Drawing.Point? _scrollPosition;
	private IReadOnlyList<ApplicationItem> _running = Array.Empty<ApplicationItem>();
	private bool _runningOnly;
	private bool _dialogOpen;
	private bool _released;

	internal bool IsDialogOpen => _dialogOpen;

	internal TrayMenuWindow(TrayIconService tray, OverviewViewModel overview)
	{
		_tray = tray;
		_overview = overview;
		InitializeComponent();
		_hover.Tick += OnHoverTick;

		_launchGroup = new Button { Style = (Style)Resources["MenuRow"] };
		_launchGroup.Click += OnLaunchGroup;
		_sideRows = new TrayMenuRows { ItemTemplate = (DataTemplate)Resources["AppRow"] };
		_side = new Window
		{
			Title = "AppHub 应用",
			WindowStyle = WindowStyle.None,
			ResizeMode = ResizeMode.NoResize,
			SizeToContent = SizeToContent.Height,
			WindowStartupLocation = WindowStartupLocation.Manual,
			ShowInTaskbar = false,
			ShowActivated = false,
			Topmost = true,
			AllowsTransparency = true,
			Background = System.Windows.Media.Brushes.Transparent,
			UseLayoutRounding = true,
			Content = new Border
			{
				Style = (Style)Resources["MenuSurface"],
				Child = new StackPanel { Children = { _launchGroup, _sideRows } }
			}
		};
		_side.MouseEnter += (_, _) => CancelHover();
		_side.MouseLeave += (_, _) => ScheduleBranch(null);
		_side.Deactivated += OnDeactivated;
		_side.PreviewKeyDown += OnMenuKeyDown;
		_side.Closing += OnSideClosing;
		SizeChanged += OnMenuSizeChanged;
		_side.SizeChanged += OnMenuSizeChanged;
	}

	private void OnMenuSizeChanged(object sender, SizeChangedEventArgs e)
	{
		// SizeToContent commits the HWND bounds after the layout pass.
		Dispatcher.InvokeAsync(() =>
		{
			if (!IsVisible || _released)
			{
				return;
			}
			_placement.Align();
			if (_side.IsVisible && _openBranch != null)
			{
				_sidePlacement.AlignSubmenu(_placement, _openBranch);
			}
		}, DispatcherPriority.Loaded);
	}

	internal void OpenMenu()
	{
		if (_released || _dialogOpen)
		{
			return;
		}
		Dismiss();
		_placement.Prepare(this, 248, ShadowMargin);
		RefreshRows(reset: true);
		_placement.Align();
		Show();
		_placement.Align();
		Activate();
		Focus();
		AppServices.StatusScheduler.RequestImmediateRefresh();
	}

	internal void RefreshIfVisible()
	{
		if (IsVisible && !_released)
		{
			RefreshRows(reset: false);
		}
	}

	private void RefreshRows(bool reset)
	{
		CancelHover();
		var previous = _openBranch?.DataContext as Group;
		_running = _tray.GetRunningApps();
		bool hasRunning = _running.Count > 0;
		_runningOnly &= hasRunning;
		RunningSection.Visibility = hasRunning ? Visibility.Visible : Visibility.Collapsed;
		RunningTitle.Text = $"运行中 ({_running.Count})";
		Filter.Tag = _runningOnly ? "Selected" : null;
		Filter.ToolTip = _runningOnly ? "显示全部应用" : "仅显示运行中应用";

		var groups = _tray.GetGroupMenus();
		bool showGroups = !_runningOnly && groups.Count > 0;
		GroupSection.Visibility = showGroups ? Visibility.Visible : Visibility.Collapsed;
		GroupTitle.Text = $"分组 ({groups.Count})";
		Groups.SetItems(groups, 3, reset);

		// Reserve the fixed sections first on short/high-DPI displays.
		double reserved = SurfaceHeight + 2 * TrayMenuRows.RowHeight;
		if (hasRunning)
		{
			reserved += 2 * TrayMenuRows.RowHeight + RuleHeight;
		}
		if (showGroups)
		{
			reserved += 23 + Groups.Height + RuleHeight;
		}
		int limit = Math.Clamp((int)((MaxHeight - reserved - RuleHeight) / TrayMenuRows.RowHeight), 1, 5);
		var frequent = _tray.GetFrequentApps();
		bool showFrequent = !_runningOnly && frequent.Count > 0;
		FrequentSection.Visibility = showFrequent ? Visibility.Visible : Visibility.Collapsed;
		FrequentRows.SetItems(GetEntries(frequent), limit, reset);
		// Extremely short work areas may not fit even a single frequent row and all fixed commands.
		double height = reserved + (showFrequent ? FrequentRows.Height + RuleHeight : 0);
		double scale = (MaxHeight - SurfaceHeight - 2) / (height - SurfaceHeight);
		MenuBody.LayoutTransform = scale < 1 ? new System.Windows.Media.ScaleTransform(scale, scale) : null;

		if (!IsVisible)
		{
			return;
		}
		UpdateLayout();
		_placement.Align();
		if (_openBranch == null)
		{
			return;
		}

		// The group presenters have been regenerated. Resolve the anchor again by group identity.
		if (_openBranch == Running && hasRunning)
		{
			ShowBranch(Running, reset: false);
			return;
		}
		if (showGroups && previous != null)
		{
			var group = groups.FirstOrDefault(g => string.Equals(g.Name, previous.Name, StringComparison.OrdinalIgnoreCase));
			if (group != null && Groups.FindRow(group) is ContentPresenter row &&
				Groups.ItemTemplate.FindName("GroupButton", row) is Button button)
			{
				ShowBranch(button, reset: false);
				return;
			}
		}
		CloseBranch();
	}

	private Entry[] GetEntries(IReadOnlyList<ApplicationItem> apps) =>
		apps.Select(app => new Entry(app, _overview.FindApp(app.Id), _tray.IsRunning(app))).ToArray();

	private sealed record Entry(ApplicationItem App, AppItemViewModel? Item, bool Running)
	{
		public string Name => TrayIconService.ResolveTrayAppText(App);
		public bool CanForceClose => Running && AppServices.Config.Settings.AllowForceKill;
		public string Hint => Running ? $"切换到窗口\n{App.TargetPath}" : App.TargetPath;
	}

	private void OnBranchEnter(object sender, MouseEventArgs e)
	{
		if (_scrollPosition != FormsCursor.Position)
		{
			ScheduleBranch((Button)sender);
		}
	}

	private void OnBranchMove(object sender, MouseEventArgs e)
	{
		if (_scrollPosition.HasValue && _scrollPosition != FormsCursor.Position)
		{
			_scrollPosition = null;
			ScheduleBranch((Button)sender);
		}
	}

	private void OnBranchLeave(object sender, MouseEventArgs e) => ScheduleBranch(null);

	private void ScheduleBranch(Button? target)
	{
		CancelHover();
		if (_dialogOpen || !IsVisible || target == _openBranch)
		{
			return;
		}
		_pendingBranch = target;
		_hover.Start();
	}

	private void CancelHover()
	{
		_hover.Stop();
		_pendingBranch = null;
	}

	private void OnHoverTick(object? sender, EventArgs e)
	{
		Button? target = _pendingBranch;
		CancelHover();
		if (target?.IsMouseOver == true)
		{
			ShowBranch(target, reset: true);
		}
		else if (!_side.IsMouseOver && _openBranch?.IsMouseOver != true)
		{
			CloseBranch();
		}
	}

	private void OnGroupScroll(object? sender, EventArgs e)
	{
		_scrollPosition = FormsCursor.Position;
		CloseBranch();
	}

	private void OnBranchClick(object sender, RoutedEventArgs e) => ShowBranch((Button)sender, reset: true);

	private void ShowBranch(Button branch, bool reset)
	{
		CancelHover();
		if (_openBranch != null)
		{
			_openBranch.Tag = null;
		}
		_openBranch = branch;
		branch.Tag = "Selected";
		Group? group = branch.DataContext as Group;
		if (!_side.IsVisible)
		{
			_sidePlacement.PrepareSubmenu(_side, _placement, 300, ShadowMargin);
		}
		_launchGroup.Visibility = group == null ? Visibility.Collapsed : Visibility.Visible;
		if (group != null)
		{
			int stopped = group.Apps.Count - group.RunningCount;
			_launchGroup.Content = $"启动整组 ({stopped})";
			_launchGroup.IsEnabled = stopped > 0;
		}
		double available = _side.MaxHeight - SurfaceHeight;
		int capacity = Math.Max(1, (int)(available / TrayMenuRows.RowHeight) - (group == null ? 0 : 1));
		_sideRows.SetItems(GetEntries(group?.Apps ?? _running), capacity, reset);
		if (!_side.IsVisible)
		{
			_sidePlacement.AlignSubmenu(_placement, branch);
			_side.Show();
		}
		_side.UpdateLayout();
		_sidePlacement.AlignSubmenu(_placement, branch);
	}

	private void CloseBranch()
	{
		CancelHover();
		if (_openBranch != null)
		{
			_openBranch.Tag = null;
			_openBranch = null;
		}
		if (_side.IsActive && IsVisible)
		{
			Activate();
		}
		_side.Hide();
	}

	private void OnMenuKeyDown(object sender, KeyEventArgs e)
	{
		if (e.Key != Key.Escape || _dialogOpen)
		{
			return;
		}
		e.Handled = true;
		if (_side.IsVisible)
		{
			CloseBranch();
		}
		else
		{
			Dismiss();
		}
	}

	private void OnDeactivated(object? sender, EventArgs e)
	{
		if (_released || _dialogOpen)
		{
			return;
		}
		// Allow activation to settle between the two independent HWNDs.
		Dispatcher.InvokeAsync(() =>
		{
			if (IsVisible && !_released && !_dialogOpen && !IsActive && !_side.IsActive)
			{
				Dismiss();
			}
		}, DispatcherPriority.Input);
	}

	private async void OnLaunch(object sender, RoutedEventArgs e)
	{
		var entry = (Entry)((Button)sender).DataContext;
		if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && entry.App.SourceType != SourceType.Folder)
		{
			_dialogOpen = true;
			try
			{
				CloseBranch();
				await _tray.ExecuteAppFromTrayAsync(entry.App, TrayAction.LaunchWithArgs, this);
			}
			finally
			{
				_dialogOpen = false;
			}
			return;
		}
		await ExecuteAsync(entry, entry.Running ? TrayAction.Activate : TrayAction.Launch);
	}

	private async void OnCloseApp(object sender, RoutedEventArgs e) =>
		await ExecuteAsync((Entry)((Button)sender).DataContext, TrayAction.Close);

	private async void OnForceClose(object sender, RoutedEventArgs e) =>
		await ExecuteAsync((Entry)((Button)sender).DataContext, TrayAction.ForceClose);

	private async void OnLocation(object sender, RoutedEventArgs e) =>
		await ExecuteAsync((Entry)((Button)sender).DataContext, TrayAction.OpenLocation);

	private Task ExecuteAsync(Entry entry, TrayAction action)
	{
		Dismiss();
		return _tray.ExecuteAppFromTrayAsync(entry.App, action);
	}

	private async void OnLaunchGroup(object sender, RoutedEventArgs e)
	{
		if (_openBranch?.DataContext is Group group)
		{
			Dismiss();
			await _tray.LaunchGroupAsync(group.Apps);
		}
	}

	private async void OnCloseAll(object sender, RoutedEventArgs e)
	{
		_dialogOpen = true;
		Task operation;
		try
		{
			CloseBranch();
			operation = _tray.ConfirmCloseAllAsync(this);
		}
		finally
		{
			_dialogOpen = false;
		}
		await operation;
	}

	private void OnFilter(object sender, RoutedEventArgs e)
	{
		CloseBranch();
		_runningOnly = !_runningOnly;
		RefreshRows(reset: false);
	}

	private void OnOpenMain(object sender, RoutedEventArgs e) => _tray.Restore();

	private void OnExit(object sender, RoutedEventArgs e)
	{
		Dismiss();
		_tray.ExitApp();
	}

	internal void Dismiss()
	{
		if (_released || _dialogOpen)
		{
			return;
		}
		CloseBranch();
		_scrollPosition = null;
		Hide();
	}

	private void OnSideClosing(object? sender, CancelEventArgs e)
	{
		if (!_released)
		{
			e.Cancel = true;
			CloseBranch();
		}
	}

	protected override void OnClosing(CancelEventArgs e)
	{
		if (!_released)
		{
			e.Cancel = true;
			Dismiss();
		}
		base.OnClosing(e);
	}

	internal void Release()
	{
		_released = true;
		CancelHover();
		_side.Close();
		Close();
	}
}
