using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using AppHub.Helpers;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using AppHub.Infrastructure;
using AppHub.Models;
using AppHub.Models.Updates;
using AppHub.Services.Updates;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace AppHub.Views.Dialogs;

public partial class EditAppDialog : Window
{
	private readonly ObservableCollection<UpdateAsset> _updateAssets = new();

	private readonly ObservableCollection<string> _packageSearchResults = new();

	private readonly CancellationTokenSource _updateOperationsCancellation = new();

	private string _lastRepository = string.Empty;

	public ApplicationItem EditedItem { get; }

	public IReadOnlyList<string> AvailableGroupNames { get; }

	public EditAppDialog(ApplicationItem model, IReadOnlyList<string>? availableGroupNames = null, bool isAddingNew = false)
	{
		AvailableGroupNames = (availableGroupNames ?? Array.Empty<string>())
			.Where((string groupName) => !string.IsNullOrWhiteSpace(groupName))
			.Select((string groupName) => groupName.Trim())
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.OrderBy((string groupName) => groupName, StringComparer.CurrentCultureIgnoreCase)
			.ToList();
		InitializeComponent();
		base.SourceInitialized += OnSourceInitialized;
		EditedItem = model.Clone();
		EditedItem.Update ??= new UpdateProfile();
		EditedItem.Update.AssetRule ??= new AssetMatchRule();
		_lastRepository = EditedItem.Update.Repository;
		base.DataContext = EditedItem;
		UpdateAssetsComboBox.ItemsSource = _updateAssets;
		PackageSearchResultsComboBox.ItemsSource = _packageSearchResults;
		PersistPathsBox.Text = string.Join(Environment.NewLine, EditedItem.Update.PersistPaths ?? new List<string>());
		ImportedConfirmationBorder.Visibility = EditedItem.Update.NeedsConfirmation ? Visibility.Visible : Visibility.Collapsed;
		UpdateSourceComboBox.SelectedValue = EditedItem.Update.Source;
		RefreshUpdateSourcePanels();
		RefreshUpdateAvailability();
		Closed += OnDialogClosed;

		if (isAddingNew)
		{
			Title = "添加应用";
			DialogHeaderIcon.Text = "\uE710";
			DialogHeaderTitle.Text = "添加应用配置";
			SaveButton.Content = "完成添加";
		}

		if (!string.IsNullOrWhiteSpace(EditedItem.Arguments))
		{
			AdvancedExpander.IsExpanded = true;
		}

		UpdateIconPreview();
	}

	private void OnSourceInitialized(object? sender, EventArgs e)
	{
		ThemeService.ApplyWindowChromeTheme(this, AppServices.Config.Settings.IsDarkMode);
	}

	private void OnDialogClosed(object? sender, EventArgs e)
	{
		_updateOperationsCancellation.Cancel();
		_updateOperationsCancellation.Dispose();
	}

	private void OnDisplayNameTextChanged(object sender, TextChangedEventArgs e)
	{
		if (DisplayNameErrorText != null && !string.IsNullOrWhiteSpace(DisplayNameBox.Text))
		{
			DisplayNameErrorText.Visibility = Visibility.Collapsed;
		}
	}

	private void OnTargetPathTextChanged(object sender, TextChangedEventArgs e)
	{
		if (TargetPathErrorText != null && !string.IsNullOrWhiteSpace(TargetPathBox.Text))
		{
			TargetPathErrorText.Visibility = Visibility.Collapsed;
		}
	}

	private void OnSave(object sender, RoutedEventArgs e)
	{
		NormalizeEditedItem();
		if (EditedItem.Update?.NeedsConfirmation == true && ConfirmLocalPathsCheckBox.IsChecked != true
			&& EditedItem.Update.Enabled && EditedItem.SourceType != SourceType.Folder)
		{
			MessageBox.Show("请先检查并确认安装目录与保留数据目录，再启用此应用的更新。", "需要确认本机路径", MessageBoxButton.OK, MessageBoxImage.Information);
			return;
		}
		if (EditedItem.Update?.NeedsConfirmation == true && ConfirmLocalPathsCheckBox.IsChecked == true)
		{
			EditedItem.Update.NeedsConfirmation = false;
		}
		bool hasError = false;
		if (string.IsNullOrWhiteSpace(EditedItem.DisplayName))
		{
			DisplayNameErrorText.Visibility = Visibility.Visible;
			DisplayNameBox.Focus();
			hasError = true;
		}
		if (string.IsNullOrWhiteSpace(EditedItem.TargetPath))
		{
			TargetPathErrorText.Visibility = Visibility.Visible;
			if (!hasError)
			{
				TargetPathBox.Focus();
			}
			hasError = true;
		}
		if (hasError)
		{
			return;
		}
		string? updateError = ValidateUpdateSettings();
		if (updateError != null)
		{
			UpdateTab.IsSelected = true;
			ValidationError.Text = updateError;
			return;
		}
		base.DialogResult = true;
		Close();
	}

	private void OnCancel(object sender, RoutedEventArgs e)
	{
		base.DialogResult = false;
		Close();
	}

	private void OnBrowseTargetFile(object sender, RoutedEventArgs e)
	{
		OpenFileDialog dialog = new OpenFileDialog
		{
			Title = "选择目标程序",
			Filter = "应用程序 (*.exe;*.lnk;*.bat)|*.exe;*.lnk;*.bat|所有文件 (*.*)|*.*",
			Multiselect = false
		};
		if (!string.IsNullOrWhiteSpace(EditedItem.TargetPath))
		{
			string? dir = Path.GetDirectoryName(EditedItem.TargetPath);
			if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
			{
				dialog.InitialDirectory = dir;
			}
		}
		if (dialog.ShowDialog(this) == true)
		{
			EditedItem.TargetPath = dialog.FileName;
			if (EditedItem.SourceType == SourceType.Folder)
			{
				bool isShortcut = string.Equals(Path.GetExtension(dialog.FileName), ".lnk", StringComparison.OrdinalIgnoreCase);
				EditedItem.SourceType = isShortcut ? SourceType.Shortcut : SourceType.Exe;
				EditedItem.ShortcutPath = isShortcut ? dialog.FileName : null;
			}
			RefreshUpdateAvailability();
			TargetPathBox.Text = dialog.FileName;
			if (string.IsNullOrWhiteSpace(EditedItem.DisplayName))
			{
				string name = Path.GetFileNameWithoutExtension(dialog.FileName);
				EditedItem.DisplayName = name;
				DisplayNameBox.Text = name;
			}
			if (string.IsNullOrWhiteSpace(EditedItem.WorkingDirectory))
			{
				string workDir = Path.GetDirectoryName(dialog.FileName) ?? string.Empty;
				EditedItem.WorkingDirectory = workDir;
				WorkingDirectoryBox.Text = workDir;
			}
			UpdateIconPreview();
		}
	}

	private void OnBrowseTargetFolder(object sender, RoutedEventArgs e)
	{
		using WinForms.FolderBrowserDialog dialog = new WinForms.FolderBrowserDialog
		{
			Description = "选择目标文件夹",
			UseDescriptionForTitle = true
		};
		if (!string.IsNullOrWhiteSpace(EditedItem.TargetPath) && Directory.Exists(EditedItem.TargetPath))
		{
			dialog.InitialDirectory = EditedItem.TargetPath;
		}
		if (dialog.ShowDialog() == WinForms.DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
		{
			EditedItem.TargetPath = dialog.SelectedPath;
			EditedItem.SourceType = SourceType.Folder;
			EditedItem.ShortcutPath = null;
			EditedItem.TrackProcess = false;
			TrackProcessCheckBox.GetBindingExpression(CheckBox.IsCheckedProperty)?.UpdateTarget();
			RefreshUpdateAvailability();
			TargetPathBox.Text = dialog.SelectedPath;
			if (string.IsNullOrWhiteSpace(EditedItem.DisplayName))
			{
				string name = new DirectoryInfo(dialog.SelectedPath).Name;
				EditedItem.DisplayName = name;
				DisplayNameBox.Text = name;
			}
			UpdateIconPreview();
		}
	}

	private void OnBrowseWorkingDirectory(object sender, RoutedEventArgs e)
	{
		using WinForms.FolderBrowserDialog dialog = new WinForms.FolderBrowserDialog
		{
			Description = "选择工作目录",
			UseDescriptionForTitle = true
		};
		if (!string.IsNullOrWhiteSpace(EditedItem.WorkingDirectory) && Directory.Exists(EditedItem.WorkingDirectory))
		{
			dialog.InitialDirectory = EditedItem.WorkingDirectory;
		}
		if (dialog.ShowDialog() == WinForms.DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
		{
			EditedItem.WorkingDirectory = dialog.SelectedPath;
			WorkingDirectoryBox.Text = dialog.SelectedPath;
		}
	}

	private void OnBrowseCustomIcon(object sender, RoutedEventArgs e)
	{
		OpenFileDialog dialog = new OpenFileDialog
		{
			Title = "选择自定义图标",
			Filter = "图标文件 (*.png;*.ico;*.jpg;*.jpeg;*.bmp)|*.png;*.ico;*.jpg;*.jpeg;*.bmp",
			Multiselect = false
		};
		if (!string.IsNullOrWhiteSpace(EditedItem.CustomIconPath))
		{
			string? directory = Path.GetDirectoryName(EditedItem.CustomIconPath);
			if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
			{
				dialog.InitialDirectory = directory;
			}
		}
		if (dialog.ShowDialog(this) == true)
		{
			EditedItem.IconSource = IconSource.Custom;
			EditedItem.CustomIconPath = dialog.FileName;
			UpdateIconPreview();
		}
	}

	private void OnResetIcon(object sender, RoutedEventArgs e)
	{
		EditedItem.IconSource = IconSource.Auto;
		EditedItem.CustomIconPath = null;
		UpdateIconPreview();
	}

	private void NormalizeEditedItem()
	{
		EditedItem.DisplayName = EditedItem.DisplayName?.Trim() ?? string.Empty;
		EditedItem.TargetPath = EditedItem.TargetPath?.Trim() ?? string.Empty;
		EditedItem.Arguments = EditedItem.Arguments?.Trim() ?? string.Empty;
		EditedItem.WorkingDirectory = EditedItem.WorkingDirectory?.Trim() ?? string.Empty;
		EditedItem.GroupName = EditedItem.GroupName?.Trim() ?? string.Empty;
		if (EditedItem.Update != null)
		{
			EditedItem.Update.Repository = EditedItem.Update.Repository?.Trim() ?? string.Empty;
			EditedItem.Update.HomeUrl = EditedItem.Update.HomeUrl?.Trim() ?? string.Empty;
			EditedItem.Update.PackageId = EditedItem.Update.PackageId?.Trim() ?? string.Empty;
			EditedItem.Update.PackageSource = EditedItem.Update.PackageSource?.Trim() ?? string.Empty;
			EditedItem.Update.VersionProbePath = EditedItem.Update.VersionProbePath?.Trim() ?? string.Empty;
			EditedItem.Update.ManualVersion = EditedItem.Update.ManualVersion?.Trim() ?? string.Empty;
			EditedItem.Update.InstallRoot = EditedItem.Update.InstallRoot?.Trim() ?? string.Empty;
			EditedItem.Update.PersistPaths = ParsePaths(PersistPathsBox.Text);
			if (EditedItem.SourceType == SourceType.Folder)
			{
				EditedItem.Update.Enabled = false;
			}
		}
		if (EditedItem.IconSource == IconSource.Custom && string.IsNullOrWhiteSpace(EditedItem.CustomIconPath))
		{
			EditedItem.IconSource = IconSource.Auto;
			EditedItem.CustomIconPath = null;
		}
	}

	private static List<string> ParsePaths(string? text)
	{
		return (text ?? string.Empty)
			.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
			.Select((string path) => path.Trim())
			.Where((string path) => !string.IsNullOrWhiteSpace(path))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToList();
	}

	private void OnUpdateSourceChanged(object sender, SelectionChangedEventArgs e)
	{
		if (EditedItem != null && UpdateSourceComboBox.SelectedValue is UpdateSource source)
		{
			if (EditedItem.Update != null)
			{
				if (source == UpdateSource.Scoop && string.Equals(EditedItem.Update.PackageSource, "winget", StringComparison.OrdinalIgnoreCase))
				{
					EditedItem.Update.PackageSource = string.Empty;
					PackageSourceBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
				}
				else if (source == UpdateSource.WinGet && string.IsNullOrWhiteSpace(EditedItem.Update.PackageSource))
				{
					EditedItem.Update.PackageSource = "winget";
					PackageSourceBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
				}
			}
			_packageSearchResults.Clear();
			RefreshUpdateSourcePanels(source);
		}
	}

	private void OnRepositoryTextChanged(object sender, TextChangedEventArgs e)
	{
		string repository = RepositoryBox.Text.Trim();
		if (string.Equals(repository, _lastRepository, StringComparison.OrdinalIgnoreCase))
		{
			return;
		}

		_lastRepository = repository;
		if (EditedItem?.Update == null)
		{
			return;
		}

		string pattern = EditedItem.Update.AssetRule.Pattern;
		EditedItem.Update.AssetRule = new AssetMatchRule { Pattern = pattern };
		AssetPatternBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
		_updateAssets.Clear();
		UpdateAssetsComboBox.SelectedItem = null;
		UpdateProbeStatusText.Text = "仓库已更改，请重新探测并确认资产。";
	}

	private void RefreshUpdateSourcePanels(UpdateSource? source = null)
	{
		if (source == null)
		{
			source = EditedItem.Update?.Source ?? UpdateSource.GitHub;
		}
		GitHubSourcePanel.Visibility = source == UpdateSource.GitHub ? Visibility.Visible : Visibility.Collapsed;
		PackageSourcePanel.Visibility = source is UpdateSource.WinGet or UpdateSource.Scoop ? Visibility.Visible : Visibility.Collapsed;
		ManualSourcePanel.Visibility = source == UpdateSource.Manual ? Visibility.Visible : Visibility.Collapsed;
		PackageSourceLabel.Text = source == UpdateSource.Scoop ? "Scoop bucket（可留空）" : "WinGet 源（可留空）";
		GitHubOptions.Visibility = GitHubSourcePanel.Visibility;
		ProbePanel.Visibility = PackageSourcePanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
		SilentOption.Visibility = source is UpdateSource.WinGet or UpdateSource.GitHub ? Visibility.Visible : Visibility.Collapsed;
		if (EditedItem.Update != null)
		{
			if (source is UpdateSource.WinGet or UpdateSource.Scoop)
			{
				EditedItem.Update.Mode = UpdateMode.PackageManager;
			}
			else if (source == UpdateSource.Manual || EditedItem.Update.Mode == UpdateMode.PackageManager)
			{
				EditedItem.Update.Mode = UpdateMode.DownloadOnly;
			}
			UpdateModeComboBox.GetBindingExpression(ComboBox.SelectedValueProperty)?.UpdateTarget();
		}
	}

	private void RefreshUpdateAvailability()
	{
		bool isFolder = EditedItem.SourceType == SourceType.Folder;
		UpdateEnabledCheckBox.IsEnabled = !isFolder;
		UpdateSettingsPanel.IsEnabled = !isFolder;
		FolderUpdateHint.Visibility = isFolder ? Visibility.Visible : Visibility.Collapsed;
		if (isFolder && EditedItem.Update != null)
		{
			EditedItem.Update.Enabled = false;
			UpdateEnabledCheckBox.GetBindingExpression(CheckBox.IsCheckedProperty)?.UpdateTarget();
		}
	}

	private async void OnProbeUpdates(object sender, RoutedEventArgs e)
	{
		if (EditedItem.Update == null || string.IsNullOrWhiteSpace(EditedItem.Update.Repository))
		{
			UpdateProbeStatusText.Text = "请输入 GitHub 仓库 owner/repository。";
			return;
		}

		ProbeUpdatesButton.IsEnabled = false;
		UpdateProbeStatusText.Text = "正在检查最新发布…";
		try
		{
			ApplicationItem probeItem = EditedItem.Clone();
			if (probeItem.Update != null)
			{
				probeItem.Update.Enabled = true;
				probeItem.Update.NeedsConfirmation = false;
			}
			UpdateCheckResult result = await AppServices.Updates.ProbeAsync(probeItem, _updateOperationsCancellation.Token);
			if (EditedItem.Update.Repository != probeItem.Update!.Repository || EditedItem.Update.Source != UpdateSource.GitHub)
			{
				return;
			}
			_updateAssets.Clear();
			foreach (UpdateAsset asset in result.Candidate.Assets)
			{
				_updateAssets.Add(asset);
			}
			if (result.Candidate.Recommended != null)
			{
				UpdateAssetsComboBox.SelectedItem = _updateAssets.FirstOrDefault(asset => asset == result.Candidate.Recommended);
			}
			UpdateProbeStatusText.Text = $"本地 {(!string.IsNullOrEmpty(result.LocalVersion) ? result.LocalVersion : "未知")} · 最新发布 {result.Candidate.Version}";
		}
		catch (OperationCanceledException)
		{
			UpdateProbeStatusText.Text = "探测已取消。";
		}
		catch (Exception ex)
		{
			UpdateProbeStatusText.Text = "探测失败：" + ex.Message;
		}
		finally
		{
			ProbeUpdatesButton.IsEnabled = EditedItem.SourceType != SourceType.Folder;
		}
	}

	private void OnRememberUpdateAsset(object sender, RoutedEventArgs e)
	{
		if (UpdateAssetsComboBox.SelectedItem is not UpdateAsset asset || EditedItem.Update == null)
		{
			UpdateProbeStatusText.Text = "请先探测并选择一个发布资产。";
			return;
		}

		string pattern = EditedItem.Update.AssetRule.Pattern;
		EditedItem.Update.AssetRule = GitHubUpdateProvider.Remember(asset);
		EditedItem.Update.AssetRule.Pattern = pattern;
		AssetPatternBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
		UpdateProbeStatusText.Text = "已记住所选资产的匹配规则。";
	}

	private async void OnSearchPackages(object sender, RoutedEventArgs e)
	{
		if (EditedItem.Update == null || string.IsNullOrWhiteSpace(PackageSearchBox.Text))
		{
			return;
		}

		SearchPackagesButton.IsEnabled = false;
		_packageSearchResults.Clear();
		PackageSearchResultsComboBox.SelectedItem = null;
		PackageSearchStatusText.Text = "正在搜索包…";
		try
		{
			var source = EditedItem.Update.Source;
			IReadOnlyList<string> results = await AppServices.Updates.SearchAsync(
				source,
				PackageSearchBox.Text.Trim(),
				_updateOperationsCancellation.Token);
			if (source != EditedItem.Update.Source)
			{
				return;
			}
			foreach (string package in results)
			{
				_packageSearchResults.Add(package);
			}
			if (_packageSearchResults.Count == 0)
			{
				PackageSearchStatusText.Text = "没有找到匹配的包。";
			}
			else
			{
				PackageSearchStatusText.Text = $"找到 {_packageSearchResults.Count} 个结果，请手动选择目标包。";
			}
		}
		catch (OperationCanceledException)
		{
			PackageSearchStatusText.Text = "搜索已取消。";
		}
		catch (Exception ex)
		{
			PackageSearchStatusText.Text = "搜索失败：" + ex.Message;
		}
		finally
		{
			SearchPackagesButton.IsEnabled = EditedItem.SourceType != SourceType.Folder;
		}
	}

	private void OnPackageSearchResultSelected(object sender, SelectionChangedEventArgs e)
	{
		if (PackageSearchResultsComboBox.SelectedItem is string package && EditedItem.Update != null)
		{
			EditedItem.Update.PackageId = package;
			PackageIdBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
		}
	}

	private void OnBrowseVersionProbeFile(object sender, RoutedEventArgs e)
	{
		var dialog = new OpenFileDialog { Title = "选择版本检测文件", Filter = "应用程序 (*.exe)|*.exe" };
		if (Directory.Exists(InstallRootBox.Text))
		{
			dialog.InitialDirectory = InstallRootBox.Text;
		}
		if (dialog.ShowDialog(this) == true)
		{
			VersionProbePathBox.Text = dialog.FileName;
		}
	}

	private void OnBrowseInstallRoot(object sender, RoutedEventArgs e)
	{
		var dialog = new OpenFolderDialog { Title = "选择应用独占的安装目录" };
		if (Directory.Exists(InstallRootBox.Text))
		{
			dialog.InitialDirectory = InstallRootBox.Text;
		}
		if (dialog.ShowDialog(this) == true)
		{
			InstallRootBox.Text = dialog.FolderName;
		}
	}

	private string ValidateRoot(string path)
	{
		var app = EditedItem.Clone();
		app.Update!.InstallRoot = path;
		string root = PortablePaths.InstallRoot(app, AppServices.Catalog.GetAllApps(), PathHelper.GetAppDataDirectory());
		PortablePaths.RequireDirectory(root);
		return root;
	}

	private void OnRecommendInstallRoot(object sender, RoutedEventArgs e)
	{
		try
		{
			string candidate = Path.GetDirectoryName(EditedItem.TargetPath) ?? "";
			if (Path.GetFileName(candidate).Equals("bin", StringComparison.OrdinalIgnoreCase))
			{
				candidate = Path.GetDirectoryName(candidate) ?? "";
			}
			InstallRootBox.Text = ValidateRoot(candidate);
			PortableHint.Text = "请确认该目录只属于此应用。";
		}
		catch (Exception ex)
		{
			PortableHint.Text = ex.Message;
		}
	}

	private void OnBrowsePersistPath(object sender, RoutedEventArgs e)
	{
		try
		{
			string root = ValidateRoot(InstallRootBox.Text);
			var dialog = new OpenFolderDialog { Title = "选择要保留的数据目录", InitialDirectory = root };
			if (dialog.ShowDialog(this) == true)
			{
				string relative = PortablePaths.RelativePath(Path.GetRelativePath(root, dialog.FolderName));
				var paths = PortablePaths.PersistPaths(ParsePaths(PersistPathsBox.Text).Append(relative));
				PersistPathsBox.Text = string.Join(Environment.NewLine, paths);
				PortableHint.Text = "";
			}
		}
		catch (Exception ex)
		{
			PortableHint.Text = ex.Message;
		}
	}

	private void OnRecommendPersistPaths(object sender, RoutedEventArgs e)
	{
		try
		{
			string root = ValidateRoot(InstallRootBox.Text);
			var paths = PortablePaths.PersistPaths(ParsePaths(PersistPathsBox.Text));
			int existing = paths.Count;
			foreach (string path in Directory.EnumerateFileSystemEntries(root).Take(3000))
			{
				string name = Path.GetFileName(path);
				var attributes = File.GetAttributes(path);
				if (attributes.HasFlag(FileAttributes.ReparsePoint) || paths.Any(p => PortablePaths.Overlaps(p, name)))
				{
					continue;
				}
				string lower = name.ToLowerInvariant();
				bool preserve = attributes.HasFlag(FileAttributes.Directory)
					? lower is "config" or "userdata" or "models" or "profiles" or "settings" or "weights"
					: lower is ".env" or "settings.json" or "config.json" || lower.StartsWith(".env.", StringComparison.Ordinal)
						|| lower.EndsWith(".ini", StringComparison.Ordinal) || IsCustomScript(lower);
				if (preserve)
				{
					paths.Add(name);
				}
			}
			PersistPathsBox.Text = string.Join(Environment.NewLine, paths);
			PortableHint.Text = $"新增 {paths.Count - existing} 个保留项。请检查子目录中的个人数据。";
		}
		catch (Exception ex)
		{
			PortableHint.Text = ex.Message;
		}
	}

	private static bool IsCustomScript(string name) =>
		Path.GetExtension(name) is ".bat" or ".cmd" &&
		Path.GetFileNameWithoutExtension(name) is not ("install" or "uninstall" or "setup" or "update" or "remove");

	private string? ValidateUpdateSettings()
	{
		var profile = EditedItem.Update!;
		if (EditedItem.SourceType == SourceType.Folder || (!profile.Enabled && profile.Repository.Length == 0 &&
			profile.PackageId.Length == 0 && profile.HomeUrl.Length == 0))
		{
			EditedItem.Update = null;
			return null;
		}
		if (!profile.Enabled)
		{
			return null;
		}
		try
		{
			switch (profile.Source)
			{
			case UpdateSource.Manual:
				profile.Mode = UpdateMode.DownloadOnly;
				return Uri.TryCreate(profile.HomeUrl, UriKind.Absolute, out var page) &&
					page.Scheme is "http" or "https" && page.UserInfo.Length == 0 ? null : "请输入有效的更新页面链接。";
			case UpdateSource.Scoop:
			case UpdateSource.WinGet:
				profile.Mode = UpdateMode.PackageManager;
				PackageProviderUtilities.ValidateCliValue(profile.PackageId, "包名", profile.Source == UpdateSource.Scoop);
				if (profile.PackageSource.Length > 0)
				{
					PackageProviderUtilities.ValidateCliValue(profile.PackageSource, "包源", false);
				}
				return null;
			case UpdateSource.GitHub:
				if (!GitHubUpdateProvider.TryParseRepository(profile.Repository, out string owner, out string repo))
				{
					return "请输入 GitHub 仓库地址或 owner/repository。";
				}
				profile.Repository = owner + "/" + repo;
				profile.AssetRule.Pattern = AssetPatternBox.Text.Trim();
				_ = new Regex(profile.AssetRule.Pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
				break;
			}
			if (profile.Mode == UpdateMode.Portable)
			{
				string root = ValidateRoot(profile.InstallRoot);
				profile.InstallRoot = root;
				profile.PersistPaths = PortablePaths.PersistPaths(profile.PersistPaths);
				if (profile.VersionProbePath.Length > 0)
				{
					string probe = Path.GetFullPath(profile.VersionProbePath, root);
					profile.VersionProbePath = PortablePaths.RelativePath(Path.GetRelativePath(root, probe));
					if (!File.Exists(probe) || !Path.GetExtension(probe).Equals(".exe", StringComparison.OrdinalIgnoreCase))
					{
						return "请选择安装目录内的有效 EXE 作为版本检测文件。";
					}
				}
				string entry = PortablePaths.EntryPath(EditedItem, root);
				if (profile.PersistPaths.Contains(entry, PortablePaths.Comparer) && profile.VersionProbePath.Length == 0)
				{
					return "保留自定义启动脚本时，请选择安装包内的 EXE 作为版本检测文件。";
				}
			}
			return null;
		}
		catch (Exception ex)
		{
			return ex.Message;
		}
	}

	private void UpdateIconPreview()
	{
		bool hasCustomIcon = EditedItem.IconSource == IconSource.Custom && !string.IsNullOrWhiteSpace(EditedItem.CustomIconPath);
		IconModeText.Text = hasCustomIcon ? "当前：使用自定义图标" : "当前：自动提取应用图标";
		IconPathHintText.Text = hasCustomIcon
			? EditedItem.CustomIconPath
			: "支持 PNG / ICO / JPG 自定义图标";
		ResetIconButton.Visibility = hasCustomIcon ? Visibility.Visible : Visibility.Collapsed;
		try
		{
			IconPreviewImage.Source = AppServices.IconService.GetIcon(EditedItem);
		}
		catch
		{
			IconPreviewImage.Source = null;
		}
	}
}
