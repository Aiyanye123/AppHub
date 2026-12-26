using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using AppHub.Infrastructure;
using AppHub.ViewModels;
using TrayAction = AppHub.Infrastructure.TrayIconService.TrayAppAction;

namespace AppHub.Views;

public partial class TrayQuickPanelWindow : Window
{
	public const double EntryHeight = 52;
	private const int VisibleRows = 5;
	public const double ListHeight = EntryHeight * VisibleRows;

	private readonly TrayIconService _tray;
	private readonly TrayQuickPanelViewModel _viewModel;
	private readonly TrayPanelPlacement _placement = new();
	private readonly TrayRowScroll _scroll = new();
	private AppItemViewModel? _menuApp;
	private bool _menuOpen;
	private bool _dialogOpen;
	private bool _released;
	private uint? _dismissedInput;

	internal bool IsDialogOpen => _dialogOpen;

	internal TrayQuickPanelWindow(TrayIconService tray, OverviewViewModel overview)
	{
		_tray = tray;
		_viewModel = new TrayQuickPanelViewModel(overview);
		InitializeComponent();
		DataContext = _viewModel;
	}

	internal void Toggle()
	{
		if (_dialogOpen || _released)
		{
			return;
		}
		// Explorer can take focus on the same mouse press that delivers the tray notification.
		if (IsVisible || (_dismissedInput.HasValue && _dismissedInput == LastInputTime()))
		{
			_dismissedInput = null;
			Hide();
			return;
		}
		_dismissedInput = null;
		_viewModel.Refresh(opening: true);
		_scroll.Seek(0);
		_placement.Prepare(this, 376, shadowMarginDip: 0);
		_placement.Align();
		Show();
		_placement.Align();
		Activate();
		Search.Focus();
		Keyboard.Focus(Search);
		SelectEntry(0);
		AppServices.StatusScheduler.RequestImmediateRefresh();
	}

	internal void RefreshIfVisible()
	{
		if (!IsVisible || _released)
		{
			return;
		}
		AppItemViewModel? selected = Entries.SelectedItem as AppItemViewModel;
		_viewModel.Refresh();
		if (selected != null && Entries.Items.Contains(selected))
		{
			Entries.SelectedItem = selected;
		}
		else if (Entries.SelectedIndex < 0)
		{
			SelectEntry(0);
		}
	}

	private void SelectEntry(int index)
	{
		if (Entries.Items.Count == 0)
		{
			return;
		}
		Entries.SelectedIndex = Math.Clamp(index, 0, Entries.Items.Count - 1);
		Entries.ScrollIntoView(Entries.SelectedItem);
	}

	private void OnEntriesWheel(object sender, MouseWheelEventArgs e)
	{
		e.Handled = true;
		if (_scroll.Maximum == 0)
		{
			return;
		}
		int previous = _scroll.Index;
		_scroll.Scroll(e.Delta);
		if (_scroll.Index != previous)
		{
			((ScrollViewer)sender).ScrollToVerticalOffset(_scroll.Index);
		}
	}

	private void OnEntriesScrollChanged(object sender, ScrollChangedEventArgs e)
	{
		// Keep wheel steps aligned with keyboard navigation and scrollbar drags.
		_scroll.SetRange((int)e.ExtentHeight, VisibleRows, reset: false);
		int index = (int)e.VerticalOffset;
		if (index != _scroll.Index)
		{
			_scroll.Seek(index);
		}
	}

	private void OnPanelSizeChanged(object sender, SizeChangedEventArgs e)
	{
		if (IsVisible)
		{
			// SizeToContent applies the new native bounds after layout.
			Dispatcher.InvokeAsync(() =>
			{
				if (IsVisible)
				{
					_placement.Align();
				}
			}, DispatcherPriority.Loaded);
		}
	}

	private void OnDeactivated(object? sender, EventArgs e)
	{
		if (_dialogOpen || _menuOpen || _released || !IsVisible)
		{
			return;
		}
		_dismissedInput = LastInputTime();
		Hide();
	}

	private static uint? LastInputTime()
	{
		LastInput input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
		return GetLastInputInfo(ref input) ? input.Time : null;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct LastInput
	{
		public uint Size;
		public uint Time;
	}

	[DllImport("user32.dll")]
	private static extern bool GetLastInputInfo(ref LastInput input);

	private void OnMenuOpening(object sender, ContextMenuEventArgs e)
	{
		_menuOpen = true;
	}

	private void OnMenuOpened(object sender, RoutedEventArgs e)
	{
		_menuApp = ((ContextMenu)sender).DataContext as AppItemViewModel;
		_menuApp?.RefreshActionPreferences();
	}

	private void OnMenuClosed(object sender, RoutedEventArgs e)
	{
		_menuOpen = false;
		Dispatcher.InvokeAsync(() =>
		{
			if (!_menuOpen && !IsActive && !_dialogOpen && IsVisible)
			{
				Hide();
			}
		}, DispatcherPriority.ContextIdle);
	}

	private void OnEntryRightClick(object sender, MouseButtonEventArgs e)
	{
		Entries.SelectedItem = ((ListBoxItem)sender).DataContext;
	}

	private void OnSectionClick(object sender, RoutedEventArgs e)
	{
		_viewModel.IsRunning = sender == Running;
		SelectEntry(0);
		Search.Focus();
	}

	private async void OnPreviewKeyDown(object sender, KeyEventArgs e)
	{
		if (_dialogOpen || _menuOpen)
		{
			return;
		}
		switch (e.Key)
		{
		case Key.Escape:
			e.Handled = true;
			if (_viewModel.Query.Length > 0)
			{
				OnClearSearch(this, e);
			}
			else
			{
				Hide();
			}
			break;
		case Key.F5:
			e.Handled = true;
			OnRefresh(this, e);
			break;
		case Key.Up:
		case Key.Down:
			e.Handled = true;
			SelectEntry(Entries.SelectedIndex + (e.Key == Key.Up ? -1 : 1));
			Search.Focus();
			break;
		case Key.Enter when e.OriginalSource is not Button:
			e.Handled = true;
			if (!e.IsRepeat && Entries.SelectedItem is AppItemViewModel app)
			{
				await LaunchAsync(app, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
			}
			break;
		}
	}

	private async void OnEntryClick(object sender, MouseButtonEventArgs e)
	{
		e.Handled = true;
		await LaunchAsync((AppItemViewModel)((ListBoxItem)sender).DataContext, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
	}

	private AppItemViewModel GetEntry(object sender)
	{
		if (sender is MenuItem && _menuApp != null)
		{
			return _menuApp;
		}
		return (AppItemViewModel)((FrameworkElement)sender).DataContext;
	}

	private async void OnLaunch(object sender, RoutedEventArgs e)
	{
		await LaunchAsync(GetEntry(sender), Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
	}

	private async void OnLaunchWithArgs(object sender, RoutedEventArgs e)
	{
		await LaunchAsync(GetEntry(sender), withArguments: true);
	}

	private async Task LaunchAsync(AppItemViewModel app, bool withArguments)
	{
		if (!app.LaunchCommand.CanExecute(null) || _dialogOpen)
		{
			return;
		}
		if (withArguments && !app.IsFolder)
		{
			_dialogOpen = true;
			try
			{
				await _tray.ExecuteAppFromTrayAsync(app.Model, TrayAction.LaunchWithArgs, this);
			}
			finally
			{
				_dialogOpen = false;
			}
			return;
		}
		Hide();
		await _tray.ExecuteAppFromTrayAsync(app.Model, app.IsRunning ? TrayAction.Activate : TrayAction.Launch);
	}

	private async void OnCloseApp(object sender, RoutedEventArgs e)
	{
		await _tray.ExecuteAppFromTrayAsync(GetEntry(sender).Model, TrayAction.Close);
	}

	private async void OnForceClose(object sender, RoutedEventArgs e)
	{
		await _tray.ExecuteAppFromTrayAsync(GetEntry(sender).Model, TrayAction.ForceClose);
	}

	private async void OnOpenLocation(object sender, RoutedEventArgs e)
	{
		await _tray.ExecuteAppFromTrayAsync(GetEntry(sender).Model, TrayAction.OpenLocation);
	}

	private void OnEdit(object sender, RoutedEventArgs e)
	{
		_dialogOpen = true;
		try
		{
			OverviewView.EditApp(this, GetEntry(sender));
			RefreshIfVisible();
		}
		finally
		{
			_dialogOpen = false;
		}
	}

	private async void OnCloseAll(object sender, RoutedEventArgs e)
	{
		_dialogOpen = true;
		Task operation;
		try
		{
			operation = _tray.ConfirmCloseAllAsync(this);
		}
		finally
		{
			_dialogOpen = false;
		}
		await operation;
	}

	private void OnClearSearch(object sender, RoutedEventArgs e)
	{
		_viewModel.Query = string.Empty;
		Search.Focus();
	}

	private void OnRefresh(object sender, RoutedEventArgs e) => AppServices.StatusScheduler.RequestImmediateRefresh();

	private void OnOpenMain(object sender, RoutedEventArgs e) => _tray.Restore();

	private void OnSettings(object sender, RoutedEventArgs e) => _tray.OpenSettings();

	private void OnExit(object sender, RoutedEventArgs e) => _tray.ExitApp();

	protected override void OnClosing(CancelEventArgs e)
	{
		if (!_released)
		{
			e.Cancel = true;
			Hide();
		}
		base.OnClosing(e);
	}

	internal void Release()
	{
		_released = true;
		Close();
	}
}
