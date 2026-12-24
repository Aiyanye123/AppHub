using System;
using System.Collections.Generic;
using System.Linq;
using AppHub.Infrastructure;

namespace AppHub.ViewModels;

internal enum QuickSection
{
	Frequent,
	Running,
	All
}

internal sealed class TrayQuickPanelViewModel : ViewModelBase
{
	private readonly OverviewViewModel _overview;
	private readonly TrayIconService _tray;
	private IReadOnlyList<AppItemViewModel> _frequent = Array.Empty<AppItemViewModel>();
	private IReadOnlyList<AppItemViewModel> _items = Array.Empty<AppItemViewModel>();
	private IReadOnlyList<string> _groups = Array.Empty<string>();
	private QuickSection _section;
	private int _runningCount;
	private string _query = string.Empty;
	private string _group = OverviewViewModel.AllGroupsOption;

	public TrayQuickPanelViewModel(OverviewViewModel overview, TrayIconService tray)
	{
		_overview = overview;
		_tray = tray;
	}

	public IReadOnlyList<AppItemViewModel> Items => _items;
	public IReadOnlyList<string> Groups => _groups;
	public int RunningCount => _runningCount;
	public bool ShowFrequent => AppServices.Config.Settings.TrayFrequentCount > 0;
	public bool IsAll => Section == QuickSection.All;
	public bool IsRunning => Section == QuickSection.Running;
	public bool IsFrequent => Section == QuickSection.Frequent;

	public QuickSection Section
	{
		get => _section;
		set
		{
			if (SetProperty(ref _section, value))
			{
				OnPropertyChanged(nameof(IsAll));
				OnPropertyChanged(nameof(IsRunning));
				OnPropertyChanged(nameof(IsFrequent));
				Filter();
			}
		}
	}

	public string Query
	{
		get => _query;
		set
		{
			if (SetProperty(ref _query, value))
			{
				Filter();
			}
		}
	}

	public string Group
	{
		get => _group;
		set
		{
			if (value != null && SetProperty(ref _group, value))
			{
				Filter();
			}
		}
	}

	public void Refresh(bool opening = false)
	{
		var apps = _overview.Apps;
		SetProperty(ref _runningCount, apps.Count(app => app.IsRunning), nameof(RunningCount));
		OnPropertyChanged(nameof(ShowFrequent));
		_frequent = _tray.GetFrequentApps()
			.Select(app => _overview.FindApp(app.Id))
			.OfType<AppItemViewModel>()
			.ToList();
		if (opening)
		{
			Query = string.Empty;
			Group = OverviewViewModel.AllGroupsOption;
			Section = _frequent.Count > 0 ? QuickSection.Frequent : QuickSection.All;
		}
		else if (!ShowFrequent && IsFrequent)
		{
			Section = QuickSection.All;
		}

		List<string> groups = _overview.GroupOptions.ToList();
		if (apps.Any(app => string.IsNullOrWhiteSpace(app.GroupName)) && !groups.Contains("未分组"))
		{
			groups.Add("未分组");
		}
		if (!_groups.SequenceEqual(groups))
		{
			_groups = groups;
			if (!groups.Contains(Group))
			{
				_group = OverviewViewModel.AllGroupsOption;
			}
			OnPropertyChanged(nameof(Groups));
			OnPropertyChanged(nameof(Group));
		}
		Filter();
	}

	private void Filter()
	{
		IEnumerable<AppItemViewModel> source = _overview.Apps;
		if (IsFrequent)
		{
			source = _frequent;
		}
		else if (IsRunning)
		{
			source = source.Where(app => app.IsRunning);
		}
		else if (Group != OverviewViewModel.AllGroupsOption)
		{
			source = source.Where(app => app.GroupDisplayName.Equals(Group, StringComparison.OrdinalIgnoreCase));
		}

		string query = Query.Trim();
		if (query.Length > 0)
		{
			source = source.Where(app => app.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
				|| app.GroupDisplayName.Contains(query, StringComparison.OrdinalIgnoreCase));
		}
		var filtered = source.ToList();
		if (!_items.SequenceEqual(filtered))
		{
			_items = filtered;
			OnPropertyChanged(nameof(Items));
		}
	}
}
