using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using AppHub.Infrastructure;
using AppHub.Models.Updates;
using AppHub.Services.Updates;
using AppHub.ViewModels;

namespace AppHub.Views;

public partial class UpdateCenterWindow : Window
{
	private readonly UpdateCoordinator _updates = AppServices.Updates;
	private readonly OverviewViewModel _overview;
	private readonly ICollectionView _view;
	private Button? _tab;
	private UpdateJob? Selected => Entries.SelectedItem as UpdateJob;

	internal UpdateCenterWindow(OverviewViewModel overview)
	{
		_overview = overview;
		InitializeComponent();
		DataContext = _updates;
		ContentRendered += (_, _) => ThemeService.ApplyWindowChromeTheme(this, AppServices.Config.Settings.IsDarkMode);
		_view = new ListCollectionView(_updates.Jobs) { Filter = ShouldShow };
		Entries.ItemsSource = _view;
		_updates.Changed += Refresh;
		Closed += (_, _) => _updates.Changed -= Refresh;
		Button initial = _updates.HasAvailable ? Available : All;
		SetTab(_updates.Jobs.Any(j => j.Busy) ? Active : initial);
	}

	private bool ShouldShow(object item)
	{
		if (item is not UpdateJob job)
		{
			return false;
		}
		string query = Search.Text.Trim();
		bool matches = job.App.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
			job.Channel.Contains(query, StringComparison.CurrentCultureIgnoreCase);
		if (!matches)
		{
			return false;
		}
		return _tab == All || _tab == Available && job.HasUpdate ||
			_tab == Active && job.Busy || _tab == History && job.HasHistory;
	}

	private void SetTab(Button tab)
	{
		if (_tab != null)
		{
			_tab.Tag = false;
		}
		_tab = tab;
		_tab.Tag = true;
		Refresh();
	}

	internal void SelectJob(UpdateJob job)
	{
		Search.Clear();
		SetTab(All);
		Entries.SelectedItem = job;
		Entries.ScrollIntoView(job);
	}

	private void Refresh()
	{
		var current = Selected;
		_view.Refresh();
		if (current != null && _view.Contains(current))
		{
			Entries.SelectedItem = current;
		}
		else if (Entries.Items.Count > 0)
		{
			Entries.SelectedIndex = 0;
		}
		Empty.Text = _tab switch
		{
			_ when !_view.IsEmpty => "",
			_ when Search.Text.Length > 0 => "没有匹配的应用",
			_ when _tab == Active => "暂无进行中的任务",
			_ when _tab == History => "暂无更新记录",
			_ when _tab == Available => "暂未发现可用更新",
			_ => "尚未配置更新来源"
		};
		int waiting = _updates.Jobs.Count(j => j.RequiresDecision);
		Footer.Text = $"已配置 {_updates.Jobs.Count} 个应用   ·   进行中 {_updates.Jobs.Count(j => j.Busy)} 个   ·   等待确认 {waiting} 个";
		RefreshDetail();
	}

	private void RefreshDetail()
	{
		Detail.Visibility = Selected == null ? Visibility.Collapsed : Visibility.Visible;
		Welcome.Visibility = Selected == null ? Visibility.Visible : Visibility.Collapsed;
		if (Selected is { } job && !Version.IsKeyboardFocusWithin)
		{
			Version.Text = job.HasVersion ? job.State.RemoteVersion : job.State.LocalVersion;
		}
		if (Snapshots.Items.Count > 0 && Snapshots.SelectedIndex < 0)
		{
			Snapshots.SelectedIndex = 0;
		}
	}

	private void OnSelect(object sender, SelectionChangedEventArgs e)
	{
		if (e.OriginalSource != Entries || Detail == null)
		{
			return;
		}
		RestoreData.IsChecked = false;
		Detail.ScrollToTop();
		RefreshDetail();
	}

	private void OnSearch(object sender, TextChangedEventArgs e)
	{
		if (_tab != null)
		{
			Placeholder.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
			Refresh();
		}
	}

	private void OnTabClick(object sender, RoutedEventArgs e) => SetTab((Button)sender);

	private async void OnCheckAll(object sender, RoutedEventArgs e)
	{
		await _updates.CheckAllAsync();
		SetTab(_updates.HasAvailable ? Available : All);
	}

	private async void OnApplyAll(object sender, RoutedEventArgs e)
	{
		Search.Clear();
		Task work = _updates.ApplyAllAsync();
		SetTab(Active);
		await work;
		SetTab(_updates.HasAvailable ? Available : History);
		if (_updates.Jobs.Any(j => j.HasUpdate && !j.CanInstall))
		{
			Footer.Text = "部分应用需要选择资源或重新检查，请在左侧选择应用查看详情。";
		}
	}

	private async void OnCheck(object sender, RoutedEventArgs e)
	{
		if (Selected is { } job)
		{
			await _updates.CheckAsync(job);
		}
	}

	private async void OnApply(object sender, RoutedEventArgs e)
	{
		if (Selected is { } job)
		{
			SelectJob(job);
			await _updates.ApplyAsync(job);
		}
	}

	private async void OnRollback(object sender, RoutedEventArgs e)
	{
		if (Selected is { } job && Snapshots.SelectedItem is UpdateSnapshot snapshot)
		{
			bool restore = RestoreData.IsChecked == true;
			SelectJob(job);
			await _updates.ApplyAsync(job, snapshot, restore);
		}
	}

	private void OnConfigure(object sender, RoutedEventArgs e)
	{
		if (Selected is { Busy: false } job && _overview.FindApp(job.App.Id) is { } vm)
		{
			OverviewView.EditApp(this, vm);
			Refresh();
		}
	}

	private void OnAsset(object sender, SelectionChangedEventArgs e)
	{
		if (sender is ComboBox { SelectedItem: UpdateAsset asset, DataContext: UpdateJob job } &&
			job.Candidate?.Assets.Contains(asset) == true)
		{
			job.Selection = asset;
		}
	}

	private void OnConfirmAsset(object sender, RoutedEventArgs e)
	{
		if (Selected is { Selection: not null } job)
		{
			_updates.ConfirmAsset(job);
		}
	}

	private void OnIgnore(object sender, RoutedEventArgs e)
	{
		if (Selected != null)
		{
			_updates.Ignore(Selected);
		}
	}

	private async void OnMark(object sender, RoutedEventArgs e)
	{
		if (Selected != null && !string.IsNullOrWhiteSpace(Version.Text))
		{
			await _updates.MarkInstalledAsync(Selected, Version.Text);
		}
		else
		{
			Footer.Text = "请输入实际安装的版本。";
		}
	}

	private void OnHome(object sender, RoutedEventArgs e)
	{
		if (Selected is not { Editable: true } job)
		{
			return;
		}
		string? url = job.Candidate?.HomeUrl;
		if (string.IsNullOrWhiteSpace(url))
		{
			url = job.Profile.HomeUrl;
			if (job.Profile.Source == UpdateSource.GitHub &&
				GitHubUpdateProvider.TryParseRepository(job.Profile.Repository, out string owner, out string repo))
			{
				url = $"https://github.com/{owner}/{repo}/releases";
			}
		}
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
			!string.IsNullOrEmpty(uri.UserInfo))
		{
			Footer.Text = "当前来源没有可用主页。";
			return;
		}
		try
		{
			using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
		}
		catch (Exception ex)
		{
			Footer.Text = ex.Message;
		}
	}

	private void OnCancel(object sender, RoutedEventArgs e) => Selected?.Cancel();
	private void OnProceed(object sender, RoutedEventArgs e) => Selected?.Answer(UpdateDecision.Continue);
	private void OnCloseApp(object sender, RoutedEventArgs e) => Selected?.Answer(UpdateDecision.CloseNormally);
	private void OnLogChanged(object sender, TextChangedEventArgs e) => ((TextBox)sender).ScrollToEnd();

	private void OnKeyDown(object sender, KeyEventArgs e)
	{
		if (e.Key == Key.Escape && Search.Text.Length > 0)
		{
			Search.Clear();
			e.Handled = true;
		}
	}
}
