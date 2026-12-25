using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using AppHub.Infrastructure;
using AppHub.Models;
using AppHub.ViewModels;
using AppHub.Views.Dialogs;
using Microsoft.Win32;
using FolderBrowserDialog = System.Windows.Forms.FolderBrowserDialog;
using DialogResult = System.Windows.Forms.DialogResult;

namespace AppHub.Views;

public partial class OverviewView : UserControl
{
	private readonly DropShadowEffect _inspectorShadow = new DropShadowEffect
	{
		BlurRadius = 18,
		ShadowDepth = 4,
		Direction = 180,
		Opacity = 0.18
	};

	private Point _dragStartPoint;

	private AppItemViewModel? _dragItem;

	private ListBoxItem? _dragSourceItem;

	private ListBoxItem? _dragOverItem;

	private bool _groupRefreshPending;

	private bool _isInspectorOverlay;

	internal OverviewViewModel ViewModel => (OverviewViewModel)DataContext;

	public OverviewView()
	{
		InitializeComponent();
		if (base.DataContext is OverviewViewModel vm)
		{
			vm.EditRequested += OnEditRequested;
			vm.RemoveRequested += OnRemoveRequested;
			vm.PropertyChanged += OnViewModelPropertyChanged;
			vm.GroupOptions.CollectionChanged += OnGroupsChanged;
		}
	}

	public void FocusSearch()
	{
		SearchBox.Focus();
		Keyboard.Focus(SearchBox);
		SearchBox.SelectAll();
	}

	private void OnLoaded(object sender, RoutedEventArgs e)
	{
		Window.GetWindow(this).PreviewMouseDown += OnWindowPreviewMouseDown;
		ViewModel.SyncPreferencesFromSettings();
		RebuildGroups();
		UpdateInspector();
		AppServices.StatusScheduler.RequestImmediateRefresh();
		ViewModel.RefreshSummary();
		Dispatcher.BeginInvoke(new Action(delegate
		{
			SearchBox.Focus();
			Keyboard.Focus(SearchBox);
		}), DispatcherPriority.Input);
	}

	private void OnUnloaded(object sender, RoutedEventArgs e)
	{
		if (Application.Current.MainWindow is { } window)
		{
			window.PreviewMouseDown -= OnWindowPreviewMouseDown;
		}
		DropHint.Visibility = Visibility.Collapsed;
	}

	private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		switch (e.PropertyName)
		{
		case nameof(OverviewViewModel.ShowInspector):
			UpdateInspector();
			break;
		case nameof(OverviewViewModel.SelectedGroup):
			LayoutGroups();
			break;
		case nameof(OverviewViewModel.IsGridView):
			Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
			{
				if (ViewModel.SelectedApp is { } selected)
				{
					AppsList.ScrollIntoView(selected);
				}
			}));
			break;
		}
	}

	private void OnSelectView(object sender, RoutedEventArgs e)
	{
		if (sender is Button { Tag: false })
		{
			ViewModel.ToggleViewModeCommand.Execute(null);
		}
	}

	private void OnToolbarSizeChanged(object sender, SizeChangedEventArgs e)
	{
		Visibility labels = e.NewSize.Width < 900 ? Visibility.Collapsed : Visibility.Visible;
		ListLabel.Visibility = labels;
		GridLabel.Visibility = labels;
	}

	private void OnGroupsChanged(object? sender, NotifyCollectionChangedEventArgs e)
	{
		if (!_groupRefreshPending)
		{
			_groupRefreshPending = true;
			Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(RebuildGroups));
		}
	}

	private void RebuildGroups()
	{
		_groupRefreshPending = false;
		GroupChoices.Children.Clear();
		foreach (string group in ViewModel.GroupOptions)
		{
			RadioButton choice = new RadioButton
			{
				Style = (Style)FindResource("GroupChoice"),
				Content = new TextBlock { Text = group, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 130 },
				ToolTip = group,
				Tag = group
			};
			choice.Click += OnSelectGroup;
			GroupChoices.Children.Add(choice);
		}
		LayoutGroups();
	}

	private void OnSelectGroup(object sender, RoutedEventArgs e)
	{
		ViewModel.SelectedGroup = (string)((FrameworkElement)sender).Tag;
	}

	private void OnGroupHostSizeChanged(object sender, SizeChangedEventArgs e)
	{
		LayoutGroups();
	}

	private void LayoutGroups()
	{
		double available = GroupHost.ActualWidth;
		double total = 0;
		double selectedWidth = 0;
		foreach (RadioButton choice in GroupChoices.Children)
		{
			choice.Visibility = Visibility.Visible;
			choice.IsChecked = (string)choice.Tag == ViewModel.SelectedGroup;
			choice.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
			total += choice.DesiredSize.Width;
			if (choice.IsChecked == true)
			{
				selectedWidth = choice.DesiredSize.Width;
			}
		}
		bool overflow = total > available;
		MoreGroups.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
		if (!overflow)
		{
			return;
		}
		available -= MoreGroups.Width + selectedWidth;
		foreach (RadioButton choice in GroupChoices.Children)
		{
			if (choice.IsChecked == true)
			{
				continue;
			}
			if (choice.DesiredSize.Width <= available)
			{
				available -= choice.DesiredSize.Width;
			}
			else
			{
				choice.Visibility = Visibility.Collapsed;
			}
		}
	}

	private void OnMoreGroupsClick(object sender, RoutedEventArgs e)
	{
		ContextMenu menu = MoreGroups.ContextMenu;
		menu.Items.Clear();
		foreach (RadioButton choice in GroupChoices.Children)
		{
			if (choice.Visibility == Visibility.Collapsed)
			{
				MenuItem item = new MenuItem { Header = choice.Tag, Tag = choice.Tag };
				item.Click += OnSelectGroup;
				menu.Items.Add(item);
			}
		}
		menu.PlacementTarget = MoreGroups;
		menu.IsOpen = true;
	}

	private void OnContentSizeChanged(object sender, SizeChangedEventArgs e)
	{
		UpdateInspector();
	}

	private void UpdateInspector()
	{
		bool visible = ViewModel.ShowInspector;
		const double dockWidth = 320;
		double dockedWidth = ContentArea.ActualWidth - dockWidth;
		_isInspectorOverlay = visible && dockedWidth < 560;
		bool docked = visible && !_isInspectorOverlay;
		InspectorPanel.Width = _isInspectorOverlay ? 340 : dockWidth;
		CatalogArea.Margin = new Thickness(0, 0, docked ? dockWidth : 0, 0);
		InspectorPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
		InspectorScrim.Visibility = _isInspectorOverlay ? Visibility.Visible : Visibility.Collapsed;
		InspectorPanel.Effect = _isInspectorOverlay ? _inspectorShadow : null;

		bool narrow = (docked ? dockedWidth : ContentArea.ActualWidth) < 700;
		AppsList.Tag = narrow ? "Narrow" : null;
		StatusColumn.Width = new GridLength(narrow ? 32 : 84);
		TimeColumn.Width = new GridLength(narrow ? 76 : 100);
	}

	private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
	{
		if (_isInspectorOverlay && !InspectorPanel.IsMouseOver && !InspectorToggle.IsMouseOver)
		{
			e.Handled = InspectorScrim.IsMouseOver;
			ViewModel.IsInspectorOpen = false;
		}
	}

	private void OnCopyField(object sender, RoutedEventArgs e)
	{
		if (sender is Button { Tag: string value } && value.Length != 0)
		{
			try
			{
				Clipboard.SetText(value);
				ToastService.ShowSuccess("已复制");
			}
			catch (System.Runtime.InteropServices.ExternalException)
			{
				ToastService.ShowWarning("剪贴板正被占用，请重试。");
			}
		}
	}

	private void OnLaunchWithArgs(object sender, RoutedEventArgs e)
	{
		if (ViewModel.SelectedApp is not { IsFolder: false } app || !app.LaunchCommand.CanExecute(null))
		{
			return;
		}
		var dialog = new LaunchArgumentsDialog(app.DisplayName, app.Model.Arguments) { Owner = Window.GetWindow(this) };
		if (dialog.ShowDialog() == true)
		{
			app.Launch(dialog.Arguments);
		}
	}

	private UpdateCenterWindow? _updateCenter;

	private void OnOpenUpdates(object sender, RoutedEventArgs e)
	{
		if (_updateCenter == null)
		{
			_updateCenter = new UpdateCenterWindow(ViewModel);
			_updateCenter.Closed += (_, _) => _updateCenter = null;
			_updateCenter.Show();
		}
		if (_updateCenter.WindowState == WindowState.Minimized)
		{
			_updateCenter.WindowState = WindowState.Normal;
		}
		if (sender is Button { DataContext: AppItemViewModel vm } && vm.UpdateJob != null)
		{
			_updateCenter.SelectJob(vm.UpdateJob);
		}
		_updateCenter.Activate();
	}

	private void OnPreviewKeyDown(object sender, KeyEventArgs e)
	{
		ModifierKeys modifiers = Keyboard.Modifiers;

		if (modifiers == ModifierKeys.Control && e.Key == Key.U)
		{
			OnOpenUpdates(this, e);
			e.Handled = true;
			return;
		}

		if (modifiers == ModifierKeys.Control && e.Key == Key.F)
		{
			SearchBox.Focus();
			Keyboard.Focus(SearchBox);
			SearchBox.SelectAll();
			e.Handled = true;
			return;
		}

		if (modifiers == ModifierKeys.Control && e.Key == Key.N)
		{
			OnAddClick(this, new RoutedEventArgs());
			e.Handled = true;
			return;
		}

		if (modifiers == ModifierKeys.None && e.Key == Key.F5)
		{
			if (ViewModel.RefreshCommand.CanExecute(null))
			{
				ViewModel.RefreshCommand.Execute(null);
			}
			e.Handled = true;
			return;
		}

		if (modifiers == ModifierKeys.None && e.Key == Key.Escape)
		{
			if (_isInspectorOverlay)
			{
				ViewModel.IsInspectorOpen = false;
				e.Handled = true;
				return;
			}
			if (!string.IsNullOrEmpty(ViewModel.SearchQuery))
			{
				ViewModel.SearchQuery = string.Empty;
				e.Handled = true;
				return;
			}
			if (ViewModel.IsInspectorOpen)
			{
				ViewModel.IsInspectorOpen = false;
				e.Handled = true;
				return;
			}
			if (ViewModel.SelectedApp != null)
			{
				ViewModel.ClearSelectionCommand.Execute(null);
				e.Handled = true;
			}
			return;
		}

		bool isSearchFocused = SearchBox.IsKeyboardFocusWithin;
		bool isAppListFocused = AppsList.IsKeyboardFocused
			|| (Keyboard.FocusedElement is ListBoxItem focusedItem
				&& ItemsControl.ItemsControlFromItemContainer(focusedItem) == AppsList);
		if (!isSearchFocused && !isAppListFocused)
		{
			return;
		}

		if (modifiers == ModifierKeys.None && (e.Key == Key.Down || e.Key == Key.Up))
		{
			MoveSelectionByOffset(e.Key == Key.Down ? 1 : -1);
			e.Handled = true;
			return;
		}

		AppItemViewModel? selected = ViewModel.SelectedApp;
		if (selected == null)
		{
			return;
		}

		if (modifiers == ModifierKeys.Control && e.Key == Key.Return)
		{
			if (selected.OpenLocationCommand.CanExecute(null))
			{
				selected.OpenLocationCommand.Execute(null);
				e.Handled = true;
			}
			return;
		}

		if (modifiers == ModifierKeys.None && e.Key == Key.Return)
		{
			if (selected.LaunchCommand.CanExecute(null))
			{
				selected.LaunchCommand.Execute(null);
				e.Handled = true;
			}
			return;
		}

		if (!isAppListFocused)
		{
			return;
		}

		if (modifiers == ModifierKeys.None && e.Key == Key.F2)
		{
			if (selected.EditCommand.CanExecute(null))
			{
				selected.EditCommand.Execute(null);
				e.Handled = true;
			}
			return;
		}

		if (modifiers == ModifierKeys.None && e.Key == Key.Space)
		{
			ViewModel.ToggleInspectorCommand.Execute(null);
			e.Handled = true;
			return;
		}

		if (modifiers == ModifierKeys.None && e.Key == Key.Delete)
		{
			if (selected.RemoveCommand.CanExecute(null))
			{
				selected.RemoveCommand.Execute(null);
				e.Handled = true;
			}
		}
	}

	private void MoveSelectionByOffset(int offset)
	{
		List<AppItemViewModel> items = ViewModel.CurrentView.ToList();
		if (items.Count == 0)
		{
			return;
		}
		int currentIndex = ViewModel.SelectedApp != null ? items.IndexOf(ViewModel.SelectedApp) : -1;
		int nextIndex = currentIndex < 0
			? (offset > 0 ? 0 : items.Count - 1)
			: Math.Clamp(currentIndex + offset, 0, items.Count - 1);
		AppItemViewModel nextItem = items[nextIndex];
		ViewModel.SelectedApp = nextItem;
		AppsList.ScrollIntoView(nextItem);
	}

	private void OnListMouseDoubleClick(object sender, MouseButtonEventArgs e)
	{
		if (e.ChangedButton != MouseButton.Left || IsInsideButton(e.OriginalSource as DependencyObject))
		{
			return;
		}
		AppItemViewModel? item = GetItemFromPoint(AppsList, e.GetPosition(AppsList));
		if (item != null && item.LaunchCommand.CanExecute(null))
		{
			item.LaunchCommand.Execute(null);
			e.Handled = true;
		}
	}

	private void OnOpenMenu(object sender, RoutedEventArgs e)
	{
		if (sender is Button button && button.ContextMenu != null)
		{
			button.ContextMenu.PlacementTarget = button;
			button.ContextMenu.IsOpen = true;
			e.Handled = true;
		}
	}

	private void OnAddClick(object sender, RoutedEventArgs e)
	{
		OpenFileDialog dialog = new OpenFileDialog
		{
			Title = "选择要添加的应用程序",
			Filter = "应用程序 (*.exe;*.lnk;*.bat)|*.exe;*.lnk;*.bat",
			Multiselect = false
		};
		if (dialog.ShowDialog() == true)
		{
			AddItemsWithEdit(new[]
			{
				dialog.FileName
			});
		}
	}

	private void OnSearchHostMouseDown(object sender, MouseButtonEventArgs e)
	{
		SearchBox.Focus();
		Keyboard.Focus(SearchBox);
	}

	private void OnAddFolderClick(object sender, RoutedEventArgs e)
	{
		using FolderBrowserDialog dialog = new FolderBrowserDialog
		{
			Description = "选择要添加的文件夹",
			UseDescriptionForTitle = true
		};
		if (dialog.ShowDialog() == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
		{
			AddItemsWithEdit(new[]
			{
				dialog.SelectedPath
			});
		}
	}

	private void OnEditRequested(AppItemViewModel vm)
	{
		EditApp(Window.GetWindow(this), vm);
	}

	internal static void EditApp(Window owner, AppItemViewModel vm)
	{
		if (vm.UpdateJob?.Busy == true)
		{
			ToastService.ShowWarning("请等待更新任务完成或取消后再编辑。");
			return;
		}
		EditAppDialog editDialog = new EditAppDialog(vm.Model, AppServices.Catalog.GetGroupNames(), isAddingNew: false)
		{
			Owner = owner
		};
		if (editDialog.ShowDialog() == true)
		{
			vm.UpdateJob?.Cancel();
			AppServices.Catalog.UpdateApp(editDialog.EditedItem);
			vm.SyncFromModel();
			AppServices.StatusScheduler.RequestImmediateRefresh();
			ToastService.ShowSuccess($"已更新“{vm.DisplayName}”的配置。");
		}
	}

	private void OnRemoveRequested(AppItemViewModel vm)
	{
		if (vm.UpdateJob?.Busy == true)
		{
			ToastService.ShowWarning("请等待更新任务完成或取消后再移除。");
			return;
		}
		ApplicationItem snapshot = vm.Model.Clone();
		string displayName = vm.DisplayName;
		AppServices.Catalog.RemoveApp(vm.Id);
		ViewModel.RemoveApp(vm.Id);
		AppServices.StatusScheduler.RequestImmediateRefresh();
		ToastService.ShowSuccess(
			$"已移除“{displayName}”",
			"撤销",
			delegate
			{
				ApplicationItem restored = AppServices.Catalog.RestoreApp(snapshot);
				int restoredIndex = AppServices.Catalog.GetAllApps().ToList().FindIndex(app => app.Id == restored.Id);
				ViewModel.RestoreApp(restored, restoredIndex);
				AppServices.StatusScheduler.RequestImmediateRefresh();
				ToastService.Show($"已恢复“{displayName}”");
			},
			durationMs: 5000);
	}

	private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
	{
		if (IsInsideButton(e.OriginalSource as DependencyObject))
		{
			_dragItem = null;
			_dragSourceItem = null;
			return;
		}
		_dragStartPoint = e.GetPosition(this);
		ListBox listBox = (ListBox)sender;
		Point point = e.GetPosition(listBox);
		_dragSourceItem = GetItemContainerFromPoint(listBox, point);
		_dragItem = _dragSourceItem?.DataContext as AppItemViewModel;
		if (_dragItem != null)
		{
			ViewModel.SelectedApp = _dragItem;
			listBox.SelectedItem = _dragItem;
		}
	}

	private static bool IsInsideButton(DependencyObject? element)
	{
		while (element != null && element is not Button)
		{
			element = VisualTreeHelper.GetParent(element);
		}
		return element is Button;
	}

	private void OnPreviewMouseMove(object sender, MouseEventArgs e)
	{
		if (e.LeftButton == MouseButtonState.Pressed && _dragItem != null && ViewModel.CanReorder)
		{
			Point position = e.GetPosition(this);
			if (Math.Abs(position.X - _dragStartPoint.X) >= SystemParameters.MinimumHorizontalDragDistance ||
				Math.Abs(position.Y - _dragStartPoint.Y) >= SystemParameters.MinimumVerticalDragDistance)
			{
				if (_dragSourceItem != null)
				{
					_dragSourceItem.Tag = "Dragging";
				}
				DataObject data = new DataObject(typeof(AppItemViewModel), _dragItem);
				try
				{
					DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Move);
				}
				finally
				{
					ClearDragVisualState();
				}
			}
		}
	}

	private void OnExternalDrag(object sender, DragEventArgs e)
	{
		if (!e.Data.GetDataPresent(DataFormats.FileDrop))
		{
			return;
		}
		if (DropHint.Visibility != Visibility.Visible &&
			e.Data.GetData(DataFormats.FileDrop) is string[] paths &&
			AppServices.Catalog.GetSupportedInputPaths(paths).Count > 0)
		{
			DropHint.Visibility = Visibility.Visible;
		}
		e.Effects = DropHint.Visibility == Visibility.Visible ? DragDropEffects.Copy : DragDropEffects.None;
		e.Handled = true;
	}

	private void OnExternalLeave(object sender, DragEventArgs e)
	{
		DropHint.Visibility = Visibility.Collapsed;
		ClearInsertIndicator();
	}

	private void OnExternalDrop(object sender, DragEventArgs e)
	{
		DropHint.Visibility = Visibility.Collapsed;
		if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
		{
			e.Handled = true;
			e.Effects = AddItemsWithEdit(paths) ? DragDropEffects.Copy : DragDropEffects.None;
		}
	}

	private void OnListDragOver(object sender, DragEventArgs e)
	{
		if (_dragItem == null || !ViewModel.CanReorder)
		{
			return;
		}
		ListBoxItem? target = GetItemContainerFromPoint(AppsList, e.GetPosition(AppsList));
		if (_dragOverItem != null && target != _dragOverItem)
		{
			ClearInsertIndicator();
		}
		if (target != null && target != _dragSourceItem)
		{
			_dragOverItem = target;
			bool after = IsAfterItem(target, e);
			if (ViewModel.IsGridView)
			{
				target.Tag = after ? "Right" : "Left";
			}
			else
			{
				target.Tag = after ? "Bottom" : "Top";
			}
		}
		e.Effects = DragDropEffects.Move;
		e.Handled = true;
	}

	private bool IsAfterItem(ListBoxItem item, DragEventArgs e)
	{
		Point point = e.GetPosition(item);
		return ViewModel.IsGridView ? point.X > item.ActualWidth / 2 : point.Y > item.ActualHeight / 2;
	}

	private void OnDrop(object sender, DragEventArgs e)
	{
		if (_dragItem == null || !ViewModel.CanReorder)
		{
			return;
		}
		ListBoxItem? target = GetItemContainerFromPoint(AppsList, e.GetPosition(AppsList));
		bool after = target != null && IsAfterItem(target, e);
		e.Handled = ViewModel.TryReorderApp(_dragItem, target?.DataContext as AppItemViewModel, after);
	}

	private static AppItemViewModel? GetItemFromPoint(ListBox listBox, Point point)
	{
		return GetItemContainerFromPoint(listBox, point)?.DataContext as AppItemViewModel;
	}

	private static ListBoxItem? GetItemContainerFromPoint(ListBox listBox, Point point)
	{
		IInputElement inputElement = listBox.InputHitTest(point);
		DependencyObject? element = inputElement as DependencyObject;
		while (element != null && element is not ListBoxItem)
		{
			element = VisualTreeHelper.GetParent(element);
		}
		return element as ListBoxItem;
	}

	private void ClearDragVisualState()
	{
		if (_dragSourceItem != null)
		{
			_dragSourceItem.Tag = string.Empty;
			_dragSourceItem = null;
		}
		ClearInsertIndicator();
		_dragItem = null;
	}

	private void ClearInsertIndicator()
	{
		if (_dragOverItem != null)
		{
			_dragOverItem.Tag = string.Empty;
			_dragOverItem = null;
		}
	}

	private bool AddItemsWithEdit(IEnumerable<string> rawPaths)
	{
		List<string> inputPaths = rawPaths.Where((string path) => !string.IsNullOrWhiteSpace(path)).Select((string path) => path.Trim()).ToList();
		IReadOnlyList<string> supportedPaths = AppServices.Catalog.GetSupportedInputPaths(inputPaths);
		if (supportedPaths.Count == 0)
		{
			ToastService.ShowWarning("仅支持添加 .exe、.lnk、.bat 或文件夹。");
			return false;
		}
		Window? owner = Window.GetWindow(this);
		List<ApplicationItem> addedItems = new List<ApplicationItem>();
		try
		{
			foreach (string path in supportedPaths)
			{
				ApplicationItem draft = AppServices.Catalog.CreateDraft(path);
				EditAppDialog editDialog = new EditAppDialog(draft, AppServices.Catalog.GetGroupNames(), isAddingNew: true)
				{
					Owner = owner
				};
				if (editDialog.ShowDialog() != true)
				{
					continue;
				}
				ApplicationItem addedItem = AppServices.Catalog.CommitNewApp(editDialog.EditedItem);
				addedItems.Add(addedItem);
			}
			if (addedItems.Count == 0)
			{
				return false;
			}
			ViewModel.AddApps(addedItems);
			AppServices.StatusScheduler.RequestImmediateRefresh();
			if (supportedPaths.Count != inputPaths.Count)
			{
				ToastService.ShowWarning($"已添加 {addedItems.Count} 项，部分不支持或重复的路径已忽略。");
			}
			else
			{
				ToastService.ShowSuccess(addedItems.Count == 1
					? $"已添加“{addedItems[0].DisplayName}”。"
					: $"已成功添加 {addedItems.Count} 个应用。");
			}
			return true;
		}
		catch (Exception ex)
		{
			string error = "添加失败：" + ex.Message;
			try
			{
				RollbackAddedItems(addedItems);
			}
			catch (Exception rollbackError)
			{
				error += "。回滚时发生错误：" + rollbackError.Message;
			}
			ToastService.ShowError(error);
			return false;
		}
	}

	private void RollbackAddedItems(IReadOnlyList<ApplicationItem> addedItems)
	{
		if (addedItems.Count == 0)
		{
			return;
		}
		try
		{
			AppServices.Catalog.RemoveApps(addedItems.Select(item => item.Id));
		}
		finally
		{
			foreach (ApplicationItem item in addedItems)
			{
				ViewModel.RemoveApp(item.Id);
			}
			AppServices.StatusScheduler.RequestImmediateRefresh();
		}
	}
}

// The ListBox reserves the scrollbar gutter even when the last row fits.
public sealed class AppGridPanel : Panel
{
	private const double Gap = 12;
	private const double RowHeight = 138 + Gap;
	private const double MinimumCellWidth = 160 + Gap;
	private const double MaximumCellWidth = 210 + Gap;

	private static (int Columns, double CellWidth) GetLayout(double width)
	{
		int columns = Math.Max(1, (int)Math.Floor(width / MinimumCellWidth));
		return (columns, Math.Min(width / columns, MaximumCellWidth));
	}

	protected override Size MeasureOverride(Size availableSize)
	{
		var (columns, width) = GetLayout(availableSize.Width);
		foreach (UIElement item in InternalChildren)
		{
			item.Measure(new Size(width, RowHeight));
		}
		int rows = (InternalChildren.Count + columns - 1) / columns;
		return new Size(columns * width, rows * RowHeight);
	}

	protected override Size ArrangeOverride(Size finalSize)
	{
		var (columns, width) = GetLayout(finalSize.Width);
		double offset = (finalSize.Width - columns * width) / 2;
		for (int i = 0; i < InternalChildren.Count; i++)
		{
			InternalChildren[i].Arrange(new Rect(offset + i % columns * width, i / columns * RowHeight, width, RowHeight));
		}
		return finalSize;
	}
}
