using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using AppHub.Infrastructure;
using AppHub.Models;
using AppHub.Services.Updates;
using AppHub.ViewModels;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace AppHub.Views;

public partial class SettingsView : UserControl
{
	private SettingsViewModel ViewModel => (SettingsViewModel)base.DataContext;
	private CancellationTokenSource? _connectionTest;

	public SettingsView()
	{
		InitializeComponent();
		ProxyAddress.Text = ViewModel.GitHubProxy;
		ProxyMode.SelectedIndex = string.IsNullOrEmpty(ProxyAddress.Text) ? 0 : 1;
		ProxyMode.SelectionChanged += (_, _) => ResetConnectionTest();
		ProxyAddress.TextChanged += (_, _) => ResetConnectionTest();
		Unloaded += (_, _) => ResetConnectionTest();
		ViewModel.PropertyChanged += OnPreviewSettingChanged;
		UpdateWallpaperPreview();
	}

	private void OnLoaded(object sender, RoutedEventArgs e)
	{
		ViewModel.SyncFromGlobalSettings();
	}

	private void OnLightThemeClick(object sender, RoutedEventArgs e)
	{
		ViewModel.IsDarkMode = false;
	}

	private void OnDarkThemeClick(object sender, RoutedEventArgs e)
	{
		ViewModel.IsDarkMode = true;
	}

	private void OnLogDirectoryLostFocus(object sender, RoutedEventArgs e)
	{
		TextBox textBox = (TextBox)sender;
		string? error = ViewModel.ApplyLogDirectory(textBox.Text);
		textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
		if (error != null)
		{
			ToastService.ShowWarning(error);
		}
	}

	private void OnBrowseLogDirectory(object sender, RoutedEventArgs e)
	{
		using WinForms.FolderBrowserDialog dialog = new WinForms.FolderBrowserDialog
		{
			Description = "选择日志目录",
			UseDescriptionForTitle = true
		};
		if (!string.IsNullOrWhiteSpace(ViewModel.LogDirectory) && Directory.Exists(ViewModel.LogDirectory))
		{
			dialog.InitialDirectory = ViewModel.LogDirectory;
		}
		if (dialog.ShowDialog() == WinForms.DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
		{
			string? error = ViewModel.ApplyLogDirectory(dialog.SelectedPath);
			if (error != null)
			{
				ToastService.ShowWarning(error);
			}
			else
			{
				ToastService.ShowSuccess("日志存储目录已更新。");
			}
		}
	}

	private void OnOpenLogs(object sender, RoutedEventArgs e)
	{
		if (!string.IsNullOrWhiteSpace(ViewModel.LogDirectory) && Directory.Exists(ViewModel.LogDirectory))
		{
			Process.Start(new ProcessStartInfo("explorer.exe", ViewModel.LogDirectory)
			{
				UseShellExecute = true
			});
		}
		else
		{
			ToastService.ShowWarning("日志目录当前不存在。");
		}
	}

	private void OnDeleteAllLogs(object sender, RoutedEventArgs e)
	{
		if (MessageBox.Show("确认删除所有日志文件吗？", "删除日志", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
		{
			return;
		}
		int deleted = AppServices.Logger.DeleteAllLogs();
		ToastService.ShowSuccess($"已清理 {deleted} 个日志文件。");
	}

	private void ResetConnectionTest()
	{
		_connectionTest?.Cancel();
		_connectionTest = null;
		TestProxyButton.Content = "测试连接";
		ConnectionResults.Visibility = Visibility.Collapsed;
	}

	private string? SelectedProxyAddress()
	{
		if (CustomProxy.IsSelected && string.IsNullOrWhiteSpace(ProxyAddress.Text))
		{
			throw new ArgumentException("请填写自定义代理地址。");
		}
		return CustomProxy.IsSelected ? ProxyAddress.Text : null;
	}

	private async void OnTestGitHubProxy(object sender, RoutedEventArgs e)
	{
		if (_connectionTest != null)
		{
			ResetConnectionTest();
			return;
		}
		using var cancel = new CancellationTokenSource();
		try
		{
			using var client = GitHubHttp.CreateClient(GitHubHttp.ParseProxy(SelectedProxyAddress()));
			_connectionTest = cancel;
			TestProxyButton.Content = "取消测试";
			ConnectionResults.Visibility = Visibility.Visible;
			await Task.WhenAll(
				MeasureConnectionAsync(ApiResult, client, GitHubConnectionTest.CheckApiAsync, cancel.Token),
				MeasureConnectionAsync(DownloadResult, client, GitHubConnectionTest.CheckDownloadAsync, cancel.Token));
		}
		catch (ArgumentException ex)
		{
			ToastService.ShowWarning(ex.Message);
		}
		finally
		{
			if (_connectionTest == cancel)
			{
				_connectionTest = null;
				TestProxyButton.Content = "测试连接";
			}
		}
	}

	private static async Task MeasureConnectionAsync(TextBlock output, HttpClient client,
		Func<HttpClient, CancellationToken, Task<string>> probe, CancellationToken cancel)
	{
		output.SetResourceReference(ForegroundProperty, "SecondaryTextBrush");
		output.Text = "测试中…";
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
		timeout.CancelAfter(TimeSpan.FromSeconds(15));
		var timer = Stopwatch.StartNew();
		string result;
		bool success = false;
		try
		{
			result = await probe(client, timeout.Token);
			success = true;
		}
		catch (Exception ex)
		{
			result = ex switch
			{
				OperationCanceledException => "连接或读取超时（15 秒）",
				JsonException => "未收到有效的 GitHub 数据，请检查代理拦截",
				EndOfStreamException => "连接提前断开，文件头不完整",
				UpdateRequestException or InvalidDataException => ex.Message,
				_ => UpdateRequestException.Describe(ex)
			};
		}
		if (!cancel.IsCancellationRequested)
		{
			output.SetResourceReference(ForegroundProperty, success ? "SuccessBrush" : "DangerBrush");
			output.Text = $"{(success ? "可用" : "失败")} · {timer.ElapsedMilliseconds} ms · {result}";
		}
	}

	private void OnApplyGitHubProxy(object sender, RoutedEventArgs e)
	{
		try
		{
			ViewModel.ApplyGitHubProxy(SelectedProxyAddress());
			ProxyAddress.Text = ViewModel.GitHubProxy;
			ToastService.ShowSuccess(CustomProxy.IsSelected ? "GitHub 更新已切换至自定义代理。" : "GitHub 更新已恢复系统代理。");
		}
		catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
		{
			ToastService.ShowWarning(ex.Message);
		}
	}

	private void OnSaveGitHubToken(object sender, RoutedEventArgs e)
	{
		if (string.IsNullOrWhiteSpace(GitHubTokenBox.Password))
		{
			ToastService.ShowWarning("请输入 GitHub Token。");
			return;
		}

		try
		{
			ViewModel.SaveGitHubToken(GitHubTokenBox.Password);
			GitHubTokenBox.Clear();
			ToastService.ShowSuccess("GitHub Token 已安全保存。");
		}
		catch (Exception ex)
		{
			ToastService.ShowError("保存 Token 失败：" + ex.Message);
		}
	}

	private void OnClearGitHubToken(object sender, RoutedEventArgs e)
	{
		try
		{
			ViewModel.ClearGitHubToken();
			GitHubTokenBox.Clear();
			ToastService.ShowSuccess("GitHub Token 已清除。");
		}
		catch (Exception ex)
		{
			ToastService.ShowError("清除 Token 失败：" + ex.Message);
		}
	}

	private async void OnClearUpdateCache(object sender, RoutedEventArgs e)
	{
		ClearUpdateCacheButton.IsEnabled = false;
		try
		{
			await AppServices.Updates.ClearCacheAsync();
			ToastService.ShowSuccess("更新缓存已清理。");
		}
		catch (Exception ex)
		{
			ToastService.ShowError("清理更新缓存失败：" + ex.Message);
		}
		finally
		{
			ClearUpdateCacheButton.IsEnabled = true;
		}
	}

	private void OnExportConfig(object sender, RoutedEventArgs e)
	{
		SaveFileDialog dialog = new SaveFileDialog
		{
			Title = "导出 AppHub 配置",
			FileName = $"AppHub-config-{DateTime.Now:yyyyMMdd-HHmmss}.json",
			DefaultExt = ".json",
			Filter = "JSON 配置文件 (*.json)|*.json"
		};
		if (dialog.ShowDialog() != true)
		{
			return;
		}

		try
		{
			AppServices.Storage.FlushNow();
			File.Copy(AppServices.Storage.GetPath("config.json"), dialog.FileName, overwrite: true);
			ToastService.ShowSuccess("配置文件已成功导出。");
		}
		catch (Exception ex)
		{
			ToastService.ShowError("导出失败：" + ex.Message);
		}
	}

	private void OnImportConfig(object sender, RoutedEventArgs e)
	{
		OpenFileDialog dialog = new OpenFileDialog
		{
			Title = "导入 AppHub 配置",
			Filter = "JSON 配置文件 (*.json)|*.json",
			Multiselect = false
		};
		if (dialog.ShowDialog() != true)
		{
			return;
		}

		try
		{
			string json = File.ReadAllText(dialog.FileName);
			using JsonDocument document = JsonDocument.Parse(json);
			if (!document.RootElement.TryGetProperty("settings", out _) || !document.RootElement.TryGetProperty("apps", out _))
			{
				throw new InvalidDataException("不是有效的 AppHub 配置文件。");
			}

			AppConfig? imported = JsonSerializer.Deserialize<AppConfig>(json, new JsonSerializerOptions
			{
				PropertyNameCaseInsensitive = true
			});
			if (imported?.Settings == null || imported.Apps == null || imported.SchemaVersion > AppConfig.CurrentSchemaVersion)
			{
				throw new InvalidDataException("配置文件无效或版本过新。");
			}

			if (AppServices.Updates.HasActiveJobs)
			{
				ToastService.ShowWarning("当前有更新任务正在运行。请等待任务完成后再导入配置。");
				return;
			}

			if (MessageBox.Show("导入将覆盖当前配置，是否继续？", "导入配置", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
			{
				return;
			}

			AppServices.Updates.PrepareImport(imported);
			AppServices.Storage.SaveForRestart(imported);
			MessageBox.Show("配置已导入。AppHub 将退出，请重新启动。", "导入完成", MessageBoxButton.OK, MessageBoxImage.Information);
			if (Application.Current.MainWindow is MainWindow mainWindow)
			{
				mainWindow.RequestClose();
			}
		}
		catch (Exception ex)
		{
			ToastService.ShowError("导入失败：" + ex.Message);
		}
	}

	private void OnPreviewSettingChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName is nameof(SettingsViewModel.EditingStyle) or nameof(SettingsViewModel.EditingStrength)
			or nameof(SettingsViewModel.EditingPreview))
		{
			UpdateWallpaperPreview();
		}
	}

	private void UpdateWallpaperPreview()
	{
		bool dark = ViewModel.IsEditingDarkBackground;
		int strength = (int)ViewModel.EditingStrength;
		PreviewImage.Effect = null;
		Color tint;
		switch (ViewModel.EditingStyle)
		{
		case BackgroundStyle.ImageOnly:
			tint = dark ? Color.FromArgb(40, 6, 16, 29) : Color.FromArgb(28, 255, 255, 255);
			break;
		case BackgroundStyle.FrostedGlass:
			// Scale the window blur to the thumbnail while retaining the full overlay opacity.
			PreviewImage.Effect = new BlurEffect { Radius = (2 + strength * 0.18) * 0.2 };
			byte alpha = (byte)(36 + strength);
			tint = dark ? Color.FromArgb(alpha, 8, 18, 32) : Color.FromArgb(alpha, 255, 255, 255);
			break;
		case BackgroundStyle.Dimmed:
			tint = Color.FromArgb((byte)(28 + strength), 10, 18, 30);
			break;
		default:
			tint = Colors.Transparent;
			break;
		}
		PreviewTint.Background = new SolidColorBrush(tint);
	}

	private void OnBrowseBackgroundImage(object sender, RoutedEventArgs e)
	{
		bool dark = ViewModel.IsEditingDarkBackground;
		string? selected = SelectBackgroundImage(dark ? "选择深色壁纸" : "选择浅色壁纸", ViewModel.EditingImagePath);
		if (string.IsNullOrWhiteSpace(selected))
		{
			return;
		}
		if (dark)
		{
			ViewModel.DarkBackgroundImagePath = selected;
		}
		else
		{
			ViewModel.LightBackgroundImagePath = selected;
		}
		if (ViewModel.EditingStyle == BackgroundStyle.None)
		{
			ViewModel.EditingStyle = BackgroundStyle.ImageOnly;
		}
	}

	private void OnResetBackgroundImage(object sender, RoutedEventArgs e)
	{
		if (ViewModel.IsEditingDarkBackground)
		{
			ViewModel.ResetDarkBackground();
		}
		else
		{
			ViewModel.ResetLightBackground();
		}
	}

	private void OnResetBackgroundStrength(object sender, RoutedEventArgs e)
	{
		if (ViewModel.IsEditingDarkBackground)
		{
			ViewModel.ResetDarkBackgroundStrength();
		}
		else
		{
			ViewModel.ResetLightBackgroundStrength();
		}
	}

	private void OnResetPanelOpacity(object sender, RoutedEventArgs e)
	{
		ViewModel.ResetPanelOpacity();
	}

	private static string? SelectBackgroundImage(string title, string currentPath)
	{
		OpenFileDialog dialog = new OpenFileDialog
		{
			Title = title,
			Filter = "Image files (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp",
			Multiselect = false
		};
		if (!string.IsNullOrWhiteSpace(currentPath))
		{
			string directory = Path.GetDirectoryName(currentPath) ?? string.Empty;
			if (Directory.Exists(directory))
			{
				dialog.InitialDirectory = directory;
			}
		}
		return dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FileName) ? dialog.FileName : null;
	}
}
