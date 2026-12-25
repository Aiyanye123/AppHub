using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Media;
using AppHub.Infrastructure;
using AppHub.Models;
using AppHub.Services;
using CommunityToolkit.Mvvm.Input;

namespace AppHub.ViewModels;

public sealed class AppItemViewModel : ViewModelBase
{
	private readonly ApplicationItem _model;

	private readonly LaunchService _launchService;

	private readonly ProcessControlService _processService;

	private readonly IconService _iconService;

	private readonly Action<AppItemViewModel>? _editRequested;

	private readonly Action<AppItemViewModel>? _removeRequested;

	private readonly Action<AppItemViewModel>? _togglePinRequested;

	private readonly Action<AppItemViewModel>? _inspectRequested;

	private ImageSource? _icon;

	private bool _isRunning;

	private bool _isLaunching;

	private string _displayName;

	private string _groupName;

	private bool _isPinned;

	private bool _canTogglePin = true;

	private DateTime? _lastLaunchTime;

	private bool _isActionRunning;

	private string _activeGroupScope = AppGroupScope.AllGroups;

	public Guid Id => _model.Id;

	public ApplicationItem Model => _model;

	public Models.Updates.UpdateJob? UpdateJob => AppServices.Updates.Find(Id);

	public string DisplayName
	{
		get
		{
			return _displayName;
		}
		set
		{
			if (SetProperty(ref _displayName, value, "DisplayName"))
			{
				_model.DisplayName = value;
			}
		}
	}

	public ImageSource? Icon
	{
		get
		{
			return _icon;
		}
		private set
		{
			SetProperty(ref _icon, value, "Icon");
		}
	}

	public string GroupName => _groupName;

	public string GroupDisplayName => string.IsNullOrWhiteSpace(_groupName) ? "未分组" : _groupName;

	public string SourceTypeText
	{
		get
		{
			if (_model.SourceType == SourceType.Folder)
			{
				return "文件夹";
			}
			if (_model.SourceType == SourceType.Shortcut)
			{
				return "LNK";
			}
			string ext = Path.GetExtension(_model.TargetPath ?? string.Empty);
			if (string.Equals(ext, ".bat", StringComparison.OrdinalIgnoreCase))
			{
				return "BAT";
			}
			return "EXE";
		}
	}

	public string SourceBadgeGlyph
	{
		get
		{
			if (_model.SourceType == SourceType.Folder)
			{
				return "\uE8B7";
			}
			if (_model.SourceType == SourceType.Shortcut)
			{
				return "\uE71B";
			}
			string ext = Path.GetExtension(_model.TargetPath ?? string.Empty);
			if (string.Equals(ext, ".bat", StringComparison.OrdinalIgnoreCase))
			{
				return "\uE756";
			}
			return string.Empty;
		}
	}

	public bool ShowSourceBadge => !string.IsNullOrEmpty(SourceBadgeGlyph);

	public string TargetPath => _model.TargetPath;

	public bool IsFolder => _model.SourceType == SourceType.Folder;

	public string ArgumentsDisplay => IsFolder ? string.Empty : _model.Arguments;

	public bool ShowArguments => !string.IsNullOrWhiteSpace(ArgumentsDisplay);

	public string WorkingDirectoryDisplay => _model.WorkingDirectory;

	public bool ShowWorkingDirectory
	{
		get
		{
			if (IsFolder || string.IsNullOrWhiteSpace(WorkingDirectoryDisplay))
			{
				return false;
			}
			try
			{
				string? directory = Path.GetDirectoryName(Path.GetFullPath(TargetPath.Trim()));
				string working = Path.TrimEndingDirectorySeparator(Path.GetFullPath(WorkingDirectoryDisplay.Trim()));
				return !string.Equals(working, directory, StringComparison.OrdinalIgnoreCase);
			}
			catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
			{
				return true;
			}
		}
	}

	public string LaunchLabel
	{
		get
		{
			if (IsFolder)
			{
				return "打开文件夹";
			}
			if (IsLaunching)
			{
				return "启动中";
			}
			if (!IsRunning)
			{
				return "启动";
			}
			return AppServices.Config.Settings.LaunchBehavior == LaunchBehavior.FocusExisting ? "切换" : "新开";
		}
	}

	public bool CanForceClose => IsRunning && AppServices.Config.Settings.AllowForceKill;

	public void RefreshActionPreferences()
	{
		OnPropertyChanged(nameof(LaunchLabel));
		OnPropertyChanged(nameof(CanForceClose));
	}

	public bool IsPinned
	{
		get
		{
			return _isPinned;
		}
		set
		{
			if (SetProperty(ref _isPinned, value, "IsPinned"))
			{
				OnPropertyChanged("PinMenuText");
				OnPropertyChanged("ShowPinBadge");
			}
		}
	}

	public bool CanTogglePin
	{
		get
		{
			return _canTogglePin;
		}
		set
		{
			if (SetProperty(ref _canTogglePin, value, "CanTogglePin"))
			{
				TogglePinCommand.NotifyCanExecuteChanged();
			}
		}
	}

	public DateTime? LastLaunchTime => _lastLaunchTime;

	public long LastLaunchTicks => _lastLaunchTime?.Ticks ?? long.MinValue;

	public string LastLaunchDisplay => _lastLaunchTime.HasValue ? _lastLaunchTime.Value.ToString("yyyy/MM/dd HH:mm") : "—";

	public string LastLaunchRelativeDisplay
	{
		get
		{
			if (!_lastLaunchTime.HasValue)
			{
				return "—";
			}
			TimeSpan span = DateTime.Now - _lastLaunchTime.Value;
			if (span.TotalSeconds < 60)
			{
				return "刚刚";
			}
			if (span.TotalMinutes < 60)
			{
				return $"{(int)span.TotalMinutes} 分钟前";
			}
			if (span.TotalHours < 24)
			{
				return $"{(int)span.TotalHours} 小时前";
			}
			if (span.TotalDays < 30)
			{
				return $"{(int)span.TotalDays} 天前";
			}
			if (span.TotalDays < 365)
			{
				return $"{Math.Max(1, (int)(span.TotalDays / 30))} 个月前";
			}
			return _lastLaunchTime.Value.ToString("yyyy/MM/dd");
		}
	}

	public string LastLaunchTooltip => _lastLaunchTime.HasValue
		? $"最近启动时间：{_lastLaunchTime.Value:yyyy/MM/dd HH:mm:ss}"
		: "尚无启动记录";

	public int SortIndex => _model.SortIndex;

	public string PinMenuText => IsPinned ? "取消置顶" : "置顶";

	public bool ShowPinBadge => IsPinned;

	public bool IsRunning
	{
		get
		{
			return _isRunning;
		}
		private set
		{
			if (SetProperty(ref _isRunning, value, "IsRunning"))
			{
				if (value)
				{
					IsLaunching = false;
				}
				RefreshActionPreferences();
				OnPropertyChanged("StatusText");
				OnPropertyChanged("ActiveStatusText");
				OnPropertyChanged("ShowStatusBadge");
			}
		}
	}

	public bool IsLaunching
	{
		get
		{
			return _isLaunching;
		}
		private set
		{
			if (SetProperty(ref _isLaunching, value, "IsLaunching"))
			{
				LaunchCommand.NotifyCanExecuteChanged();
				OnPropertyChanged(nameof(LaunchLabel));
				OnPropertyChanged("StatusText");
				OnPropertyChanged("ActiveStatusText");
				OnPropertyChanged("ShowStatusBadge");
			}
		}
	}

	public bool ShowStatusBadge => _model.SourceType != SourceType.Folder && (IsRunning || IsLaunching);

	public string StatusText => IsRunning ? "运行中" : (IsLaunching ? "启动中…" : "未运行");

	public string ActiveStatusText
	{
		get
		{
			if (!ShowStatusBadge)
			{
				return string.Empty;
			}
			return IsRunning ? "运行中" : "启动中";
		}
	}

	public bool IsActionRunning
	{
		get
		{
			return _isActionRunning;
		}
		private set
		{
			if (SetProperty(ref _isActionRunning, value, "IsActionRunning"))
			{
				NotifyCommandStateChanged();
			}
		}
	}

	public IRelayCommand LaunchCommand { get; }

	public IAsyncRelayCommand CloseCommand { get; }

	public IAsyncRelayCommand ForceCloseCommand { get; }

	public IRelayCommand OpenLocationCommand { get; }

	public IRelayCommand EditCommand { get; }

	public IRelayCommand RemoveCommand { get; }

	public IRelayCommand TogglePinCommand { get; }

	public IRelayCommand InspectCommand { get; }

	public AppItemViewModel(
		ApplicationItem model,
		LaunchService launchService,
		ProcessControlService processService,
		IconService iconService,
		Action<AppItemViewModel>? editRequested,
		Action<AppItemViewModel>? removeRequested,
		Action<AppItemViewModel>? togglePinRequested,
		Action<AppItemViewModel>? inspectRequested = null)
	{
		_model = model;
		_launchService = launchService;
		_processService = processService;
		_iconService = iconService;
		_editRequested = editRequested;
		_removeRequested = removeRequested;
		_togglePinRequested = togglePinRequested;
		_inspectRequested = inspectRequested;
		_displayName = _model.DisplayName;
		_groupName = NormalizeGroupName(_model.GroupName);
		_isPinned = IsPinnedInActiveGroup();
		_lastLaunchTime = _model.LastLaunchTime;

		LaunchCommand = new RelayCommand(OnLaunchRequested, CanLaunch);
		CloseCommand = new AsyncRelayCommand(() => ExecuteCloseAsync(force: false), CanClose);
		ForceCloseCommand = new AsyncRelayCommand(() => ExecuteCloseAsync(force: true), CanClose);
		OpenLocationCommand = new AsyncRelayCommand(ExecuteOpenLocationAsync, CanInteract);
		EditCommand = new RelayCommand(delegate
		{
			_editRequested?.Invoke(this);
		}, CanInteract);
		RemoveCommand = new RelayCommand(delegate
		{
			_removeRequested?.Invoke(this);
		}, CanInteract);
		TogglePinCommand = new RelayCommand(delegate
		{
			_togglePinRequested?.Invoke(this);
		}, CanTogglePinCommand);
		InspectCommand = new RelayCommand(delegate
		{
			_inspectRequested?.Invoke(this);
		});

		RefreshIcon();
		NotifyCommandStateChanged();
	}

	public void SetActiveGroupScope(string groupScope)
	{
		string normalized = AppGroupScope.Normalize(groupScope);
		if (!string.Equals(_activeGroupScope, normalized, StringComparison.Ordinal))
		{
			_activeGroupScope = normalized;
			IsPinned = IsPinnedInActiveGroup();
		}
	}

	public void UpdateStatus(ProcessStatus status)
	{
		if (_lastLaunchTime != _model.LastLaunchTime)
		{
			_lastLaunchTime = _model.LastLaunchTime;
			OnPropertyChanged("LastLaunchTime");
			OnPropertyChanged("LastLaunchTicks");
			OnPropertyChanged("LastLaunchDisplay");
			OnPropertyChanged("LastLaunchRelativeDisplay");
			OnPropertyChanged("LastLaunchTooltip");
		}
		if (status.IsRunning)
		{
			IsLaunching = false;
		}
		if (IsRunning == status.IsRunning)
		{
			return;
		}
		IsRunning = status.IsRunning;
		CloseCommand.NotifyCanExecuteChanged();
		ForceCloseCommand.NotifyCanExecuteChanged();
	}

	public void RefreshIcon()
	{
		Icon = _iconService.GetIcon(_model);
	}

	public void RefreshRelativeTime()
	{
		OnPropertyChanged("LastLaunchRelativeDisplay");
	}

	public void SyncFromModel()
	{
		OnPropertyChanged(nameof(UpdateJob));
		_displayName = _model.DisplayName;
		_groupName = NormalizeGroupName(_model.GroupName);
		_isPinned = IsPinnedInActiveGroup();
		_lastLaunchTime = _model.LastLaunchTime;
		OnPropertyChanged("DisplayName");
		OnPropertyChanged("GroupName");
		OnPropertyChanged("GroupDisplayName");
		OnPropertyChanged("SourceTypeText");
		OnPropertyChanged(nameof(ShowStatusBadge));
		OnPropertyChanged(nameof(ActiveStatusText));
		OnPropertyChanged("SourceBadgeGlyph");
		OnPropertyChanged("ShowSourceBadge");
		OnPropertyChanged("TargetPath");
		OnPropertyChanged("WorkingDirectoryDisplay");
		OnPropertyChanged("ArgumentsDisplay");
		OnPropertyChanged(nameof(IsFolder));
		OnPropertyChanged(nameof(ShowWorkingDirectory));
		OnPropertyChanged(nameof(ShowArguments));
		RefreshActionPreferences();
		OnPropertyChanged("IsPinned");
		OnPropertyChanged("LastLaunchTime");
		OnPropertyChanged("LastLaunchTicks");
		OnPropertyChanged("LastLaunchDisplay");
		OnPropertyChanged("LastLaunchRelativeDisplay");
		OnPropertyChanged("LastLaunchTooltip");
		OnPropertyChanged("SortIndex");
		OnPropertyChanged("PinMenuText");
		OnPropertyChanged("ShowPinBadge");
		RefreshIcon();
		NotifyCommandStateChanged();
	}

	private void OnLaunchRequested()
	{
		Launch(null);
	}

	internal void Launch(string? arguments)
	{
		if (!CanLaunch())
		{
			return;
		}
		IsActionRunning = true;
		try
		{
			LaunchResult result = arguments == null
				? _launchService.Launch(_model.Id)
				: _launchService.LaunchWithArgs(_model.Id, arguments);
			if (result.Success)
			{
				_lastLaunchTime = _model.LastLaunchTime;
				OnPropertyChanged("LastLaunchTime");
				OnPropertyChanged("LastLaunchTicks");
				OnPropertyChanged("LastLaunchDisplay");
				OnPropertyChanged("LastLaunchRelativeDisplay");
				OnPropertyChanged("LastLaunchTooltip");
				if (_model.TrackProcess && !IsRunning && _model.SourceType != SourceType.Folder)
				{
					IsLaunching = true;
					_ = ClearLaunchingAfterDelayAsync();
				}
				return;
			}
			ShowActionError("启动失败", result.ErrorMessage);
		}
		finally
		{
			IsActionRunning = false;
		}
	}

	private async Task ClearLaunchingAfterDelayAsync()
	{
		await Task.Delay(3500);
		if (IsLaunching)
		{
			IsLaunching = false;
		}
	}

	private async Task ExecuteOpenLocationAsync()
	{
		IsActionRunning = true;
		try
		{
			await _launchService.OpenFileLocationAsync(_model.Id);
		}
		catch (Exception ex)
		{
			AppServices.Logger.Error("Open file location failed", ex);
			ShowActionError("打开所在位置失败", ex.Message);
		}
		finally
		{
			IsActionRunning = false;
		}
	}

	private async Task ExecuteCloseAsync(bool force)
	{
		if (IsActionRunning)
		{
			return;
		}
		IsActionRunning = true;
		try
		{
			CloseResult result = await _processService.CloseAppAsync(_model.Id, force);
			if (!result.Success)
			{
				ShowActionError(force ? "强制结束失败" : "关闭失败", result.ErrorMessage);
			}
		}
		finally
		{
			IsActionRunning = false;
		}
	}

	private bool CanLaunch()
	{
		return CanInteract() && !IsLaunching;
	}

	private bool CanClose()
	{
		return CanInteract() && IsRunning;
	}

	private bool CanInteract()
	{
		return !IsActionRunning;
	}

	private bool CanTogglePinCommand()
	{
		return CanInteract() && CanTogglePin;
	}

	private void NotifyCommandStateChanged()
	{
		LaunchCommand.NotifyCanExecuteChanged();
		CloseCommand.NotifyCanExecuteChanged();
		ForceCloseCommand.NotifyCanExecuteChanged();
		OpenLocationCommand.NotifyCanExecuteChanged();
		EditCommand.NotifyCanExecuteChanged();
		RemoveCommand.NotifyCanExecuteChanged();
		TogglePinCommand.NotifyCanExecuteChanged();
	}

	private static void ShowActionError(string title, string? message)
	{
		string text = string.IsNullOrWhiteSpace(message) ? "操作失败，请稍后重试。" : message;
		ToastService.ShowError($"{title}：{text}");
	}

	private static string NormalizeGroupName(string? groupName)
	{
		return string.IsNullOrWhiteSpace(groupName) ? string.Empty : groupName.Trim();
	}

	private bool IsPinnedInActiveGroup()
	{
		if (_model.GetPinned(_activeGroupScope))
		{
			return true;
		}
		return _model.IsPinned && string.Equals(_activeGroupScope, AppGroupScope.AllGroups, StringComparison.OrdinalIgnoreCase);
	}
}
