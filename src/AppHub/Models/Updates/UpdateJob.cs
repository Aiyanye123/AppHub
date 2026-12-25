using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AppHub.Models.Updates;

public enum UpdatePrompt { None, Preview, Occupied }
public enum UpdateDecision { Continue, CloseNormally }

public sealed class UpdateState
{
	public string Binding { get; set; } = "";
	public DateTime? CheckedUtc { get; set; }
	public string InstalledRelease { get; set; } = "";
	public string LocalVersion { get; set; } = "";
	public string RemoteVersion { get; set; } = "";
	public UpdateStatus Status { get; set; }
	public List<string> History { get; set; } = new();
}

// The persisted summary never authorizes an install. Assets and decisions live only for this session.
public sealed class UpdateJob : ObservableObject
{
	public ApplicationItem App { get; }
	internal UpdateProfile BoundProfile { get; private set; } = null!;
	internal string BoundTarget { get; private set; } = "";
	internal bool Prerelease { get; private set; }
	public UpdateState State { get; internal set; }
	public UpdateProfile Profile => App.Update!;
	public UpdateCandidate? Candidate { get; internal set; }
	private UpdateAsset? _selection;
	public UpdateAsset? Selection
	{
		get => _selection;
		set
		{
			if (SetProperty(ref _selection, value))
			{
				OnPropertyChanged(nameof(CanInstall));
				OnPropertyChanged(nameof(ActionText));
			}
		}
	}
	public UpdateAsset? ConfirmedAsset { get; internal set; }
	public bool Busy => Cancellation != null;
	public bool Critical { get; internal set; }
	public bool CanCancel => Busy && !Critical && Cancellation?.IsCancellationRequested == false;
	public bool Editable => !Busy && !Profile.NeedsConfirmation;
	public string Channel => Profile.Source switch
	{
		UpdateSource.GitHub => "GitHub · " + Profile.Repository,
		UpdateSource.Manual => "手动更新",
		_ => Profile.Source + " · " + Profile.PackageId
	};
	public string Method => Profile.Mode switch
	{
		UpdateMode.Installer => "安装程序",
		UpdateMode.Portable => "绿色版",
		UpdateMode.PackageManager => "包管理器",
		_ => IsManual ? "更新页面" : "仅下载"
	};
	public bool HasVersion => !string.IsNullOrEmpty(State.RemoteVersion);
	public bool HasSnapshots => Snapshots.Count != 0;
	public bool HasNotes => !string.IsNullOrWhiteSpace(Candidate?.Notes);
	public bool HasLog => Log.Length > 0;
	public bool NeedsConfirmation => Profile.NeedsConfirmation;
	public bool HasUpdate => !NeedsConfirmation && !Ignored && State.Status is UpdateStatus.Available or UpdateStatus.Different;
	public bool Ignored => State.RemoteVersion.Length > 0 && Profile.IgnoredVersion == State.RemoteVersion;
	public bool HasHistory => State.History.Count > 0 || Snapshots.Count > 0;
	public bool HasAssets => Candidate?.Assets.Count > 0;
	public bool CanInstall => Editable && Candidate != null && HasVersion && !Ignored && !IsManual &&
		State.Status is UpdateStatus.Available or UpdateStatus.Different or UpdateStatus.Unknown &&
		(Profile.Source != UpdateSource.GitHub || Selection != null && Selection == ConfirmedAsset);
	public bool IsManual => Profile.Source == UpdateSource.Manual;
	public string Versions => State switch
	{
		{ RemoteVersion.Length: 0 } => State.LocalVersion,
		{ LocalVersion.Length: 0 } => $"本地版本未知  ·  最新发布 {State.RemoteVersion}",
		_ => $"{State.LocalVersion}  →  {State.RemoteVersion}"
	};
	public string Summary => State.Status switch
		{
			_ when NeedsConfirmation => "请重新确认本机更新设置",
			_ when Message.Length > 0 => Message,
			_ when Ignored => "已忽略此版本",
			UpdateStatus.Available => "有更新 · " + State.RemoteVersion,
			UpdateStatus.Different => "发现不同版本 · " + State.RemoteVersion,
			UpdateStatus.Current => "已是最新版本",
			UpdateStatus.NewerLocal => "本地版本较新",
			UpdateStatus.Manual => "手动更新",
			_ => State.CheckedUtc == null ? "检查更新" : "版本待确认"
		};
	public string CheckedText => State.CheckedUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "尚未检查";
	public string IgnoreText => Ignored ? "取消忽略" : "忽略此版本";
	public string ActionText => Profile.Source == UpdateSource.GitHub && (Profile.Mode == UpdateMode.DownloadOnly ||
		Selection?.Name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) == true)
		? "下载并打开目录" : "立即更新";
	public IReadOnlyList<UpdateSnapshot> Snapshots { get; internal set; } = Array.Empty<UpdateSnapshot>();
	public string HistoryText => string.Join(Environment.NewLine, State.History);
	public string Message { get; internal set; } = "";
	public string Log { get; private set; } = "";
	public double Progress { get; private set; } = -1;
	public bool Indeterminate => Progress < 0;
	public string PromptText { get; private set; } = "";
	public UpdatePrompt Prompt { get; private set; }
	public bool IsOccupied => Prompt == UpdatePrompt.Occupied;
	public bool RequiresDecision => Prompt != UpdatePrompt.None;
	public string ConfirmLabel => IsOccupied ? "重新检测" : "确认变更";
	public string CancelLabel => IsOccupied ? "稍后更新" : "取消";
	internal CancellationTokenSource? Cancellation { get; set; }
	private TaskCompletionSource<UpdateDecision>? _answer;

	internal UpdateJob(ApplicationItem app, UpdateState state)
	{
		App = app;
		State = state;
	}

	internal void CaptureBinding(bool prerelease)
	{
		BoundProfile = Profile;
		BoundTarget = App.TargetPath;
		Prerelease = Profile.IncludePrerelease ?? prerelease;
	}

	internal void Notify() => OnPropertyChanged(string.Empty);

	internal void Stage(string message)
	{
		Message = message;
		SetProgress(-1);
		if (message.Length > 0)
		{
			WriteLog(message);
		}
		Notify();
	}

	internal void WriteLog(string line)
	{
		Log += line + Environment.NewLine;
		if (Log.Length > 24000)
		{
			Log = Log[^20000..];
		}
		OnPropertyChanged(nameof(Log));
		OnPropertyChanged(nameof(HasLog));
	}

	internal void SetProgress(double percent)
	{
		if (Progress == percent)
		{
			return;
		}
		Progress = percent;
		OnPropertyChanged(nameof(Progress));
		OnPropertyChanged(nameof(Indeterminate));
	}

	internal async Task<UpdateDecision> AskAsync(UpdatePrompt prompt, string text, CancellationToken token)
	{
		_answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
		Prompt = prompt;
		PromptText = text;
		Stage(IsOccupied ? "等待应用退出" : "等待确认变更");
		try
		{
			return await _answer.Task.WaitAsync(token);
		}
		finally
		{
			_answer = null;
			Prompt = UpdatePrompt.None;
			PromptText = "";
			Notify();
		}
	}

	public void Answer(UpdateDecision decision) => _answer?.TrySetResult(decision);

	public void Cancel()
	{
		if (CanCancel)
		{
			Cancellation?.Cancel();
			Stage("已请求取消，等待当前步骤安全结束");
		}
	}
}
