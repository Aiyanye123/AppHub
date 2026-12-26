using System;
using System.Collections.Generic;
using System.Linq;

namespace AppHub.ViewModels;

internal sealed class TrayQuickPanelViewModel : ViewModelBase
{
	private readonly OverviewViewModel _overview;
	private IReadOnlyList<AppItemViewModel> _items = Array.Empty<AppItemViewModel>();
	private IReadOnlyList<string> _groups = Array.Empty<string>();
	private bool _isRunning;
	private int _runningCount;
	private string _query = string.Empty;
	private string _group = OverviewViewModel.AllGroupsOption;

	public TrayQuickPanelViewModel(OverviewViewModel overview)
	{
		_overview = overview;
	}

	public IReadOnlyList<AppItemViewModel> Items => _items;
	public IReadOnlyList<string> Groups => _groups;
	public int RunningCount => _runningCount;
	public bool IsAll => !IsRunning;

	public bool IsRunning
	{
		get => _isRunning;
		set
		{
			if (SetProperty(ref _isRunning, value))
			{
				OnPropertyChanged(nameof(IsAll));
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
		if (opening)
		{
			Query = string.Empty;
			Group = OverviewViewModel.AllGroupsOption;
			IsRunning = false;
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
		if (IsRunning)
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
