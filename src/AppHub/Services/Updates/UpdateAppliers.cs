using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AppHub.Models;
using AppHub.Models.Updates;

namespace AppHub.Services.Updates;

internal sealed record UpdateOutcome(string Message, string? InstalledVersion = null, bool Refresh = false);

internal sealed record UpdateOperation(UpdateCoordinator Coordinator, UpdateJob Job, ApplicationItem App,
	string? File, UpdateSnapshot? Rollback, bool RestoreData, CancellationToken Token)
{
	public UpdateProfile Profile => App.Update!;
	public UpdateCandidate Candidate => Job.Candidate!;
	public Task<UpdateOutcome> InstallAsync(bool portable, Func<Task<UpdateOutcome>> execute) =>
		Coordinator.InstallAsync(this, portable, execute);
}

internal interface IUpdateApplier
{
	Task<UpdateOutcome> ApplyAsync(UpdateOperation operation);
}

internal sealed class DownloadOnlyApplier : IUpdateApplier
{
	public Task<UpdateOutcome> ApplyAsync(UpdateOperation operation)
	{
		operation.Token.ThrowIfCancellationRequested();
		string directory = Path.GetDirectoryName(operation.File!)!;
		using var process = Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
		operation.Job.WriteLog(directory);
		return Task.FromResult(new UpdateOutcome("已打开下载目录，未修改已安装的程序。"));
	}
}

internal abstract class PackageUpdateApplier(IPackageProvider provider) : IUpdateApplier
{
	public Task<UpdateOutcome> ApplyAsync(UpdateOperation op) => op.InstallAsync(false, async () =>
	{
		var job = op.Job;
		var output = new Progress<string>(line =>
		{
			if (!job.Busy || op.Token.IsCancellationRequested)
			{
				return;
			}
			job.WriteLog(line);
			var percent = Regex.Match(line, @"(?<!\d)(\d{1,3})\s*%");
			if (percent.Success && int.TryParse(percent.Groups[1].Value, out int value) && value <= 100)
			{
				job.SetProgress(value);
			}
		});
		job.Stage($"正在升级 {op.Profile.PackageId}");
		var current = await Task.Run(() => PackageProviderUtilities.ReadInstalledVersionAsync(op.Profile, op.Token), op.Token);
		if (string.IsNullOrWhiteSpace(current))
		{
			throw new InvalidOperationException("无法重新确认已安装的软件包，已停止升级。");
		}
		if (UpdateVersionService.TryCompareVersions(current, op.Candidate.Version, out int comparison) && comparison >= 0)
		{
			throw new InvalidOperationException("本机软件包已更新，请重新检查。");
		}
		await Task.Run(() => provider.UpgradeAsync(op.Profile, op.Candidate.Version, ((IProgress<string>)output).Report, op.Token), op.Token);
		job.Stage("正在复核已安装包");
		var probe = op.App.Clone();
		probe.Update!.ManualVersion = "";
		var result = await Task.Run(() => provider.CheckAsync(probe, false, "", Guid.NewGuid(), op.Token), op.Token);
		if (UpdateVersionService.CompareVersions(result.LocalVersion, op.Candidate.Version) == 0)
		{
			return new UpdateOutcome("升级成功 · " + result.LocalVersion, result.LocalVersion, true);
		}
		return new UpdateOutcome($"命令已结束，实际版本 {result.LocalVersion} 待确认。", Refresh: true);
	});
}

internal sealed class WinGetUpdateApplier(IPackageProvider provider) : PackageUpdateApplier(provider);
internal sealed class ScoopUpdateApplier(IPackageProvider provider) : PackageUpdateApplier(provider);

internal sealed class InstallerUpdateApplier : IUpdateApplier
{
	public async Task<UpdateOutcome> ApplyAsync(UpdateOperation op)
	{
		string path = op.File!;
		op.Job.Stage("正在验证安装包");
		// Keep the verified file protected from replacement until the installer exits.
		using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
		bool hasDigest = !string.IsNullOrWhiteSpace(op.Job.Selection?.Digest);
		if (!await Task.Run(() => InstallerTrust.Check(path, hasDigest), op.Token))
		{
			return new UpdateOutcome("安装包信任验证未通过，已阻止执行。请查看发布页。");
		}
		bool msi = Path.GetExtension(path).Equals(".msi", StringComparison.OrdinalIgnoreCase);
		return await op.InstallAsync(false, async () =>
		{
			var start = new ProcessStartInfo(msi ? Path.Combine(Environment.SystemDirectory, "msiexec.exe") : path)
			{
				UseShellExecute = true,
				WorkingDirectory = Path.GetDirectoryName(path)
			};
			if (msi)
			{
				start.ArgumentList.Add("/i");
				start.ArgumentList.Add(path);
				start.ArgumentList.Add("/norestart");
				if (op.Profile.Silent)
				{
					start.ArgumentList.Add("/quiet");
				}
			}
			op.Job.Stage("请完成系统安装向导或权限确认");
			using var process = Process.Start(start) ?? throw new IOException("安装程序未启动。");
			// Cancelling a wait must never kill an external installer.
			try
			{
				await process.WaitForExitAsync(op.Token);
			}
			catch (OperationCanceledException)
			{
				op.Job.Stage("已请求取消，请在安装向导中取消或完成安装。");
				await process.WaitForExitAsync();
				throw;
			}
			op.Job.WriteLog($"安装程序退出码 {process.ExitCode}");
			if (msi && process.ExitCode is 1641 or 3010)
			{
				return new UpdateOutcome("需要重启系统后重新检测。", Refresh: true);
			}
			if (process.ExitCode != 0)
			{
				throw new Win32Exception(process.ExitCode, $"安装程序返回 {process.ExitCode}，请检查安装结果。");
			}
			op.Job.Stage("正在核对目标文件版本");
			ApplicationItem probe = op.App.Clone();
			probe.Update!.ManualVersion = "";
			for (int attempt = 0; attempt < 10; attempt++)
			{
				string local = await Task.Run(() => UpdateVersionService.ReadLocal(probe), op.Token);
				if (!string.IsNullOrWhiteSpace(local) && File.Exists(probe.TargetPath) &&
					UpdateVersionService.CompareVersions(local, op.Candidate.Version) == 0)
				{
					return new UpdateOutcome("安装完成 · " + local, local, true);
				}
				await Task.Delay(1000, op.Token);
			}
			return new UpdateOutcome("安装已结束，版本待确认。请重新检测或标记已更新。", Refresh: true);
		});
	}
}

internal sealed class PortableUpdateApplier(PortableBackupService backups) : IUpdateApplier
{
	public async Task<UpdateOutcome> ApplyAsync(UpdateOperation op)
	{
		var job = op.Job;
		job.Stage("检查目录结构与保留路径");
		var apps = op.Coordinator.GetCatalogSnapshot();
		PortablePlan plan;
		try
		{
			plan = await Task.Run(() => op.Rollback == null
				? backups.Prepare(op.App, op.File!, job.State.LocalVersion, apps, op.Token)
				: backups.PrepareRollback(op.App, op.Rollback, op.RestoreData, apps, op.Token), op.Token);
		}
		catch (Exception ex) when (op.Rollback == null && ex is InvalidDataException or IOException or UnauthorizedAccessException)
		{
			job.WriteLog("无法安全替换：" + ex.Message);
			return await new DownloadOnlyApplier().ApplyAsync(op);
		}
		try
		{
			string note = op.Rollback == null && string.IsNullOrEmpty(job.Selection?.Digest)
				? "发布者未提供文件摘要。请确认仓库与文件来源可信。\n" : "";
			await job.AskAsync(UpdatePrompt.Preview, note + plan.Preview + op.Coordinator.BackupNotice, op.Token);
			return await op.InstallAsync(true, async () =>
			{
				job.Stage("正在切换目录，请勿退出");
				await op.Coordinator.CommitAsync(op, plan);
				if (op.Rollback != null)
				{
					return new UpdateOutcome("已恢复旧版 · " + op.Rollback.Version, op.Rollback.Version, true);
				}
				return new UpdateOutcome("绿色版更新完成 · " + op.Candidate.Version, op.Candidate.Version, true);
			});
		}
		finally
		{
			await Task.Run(() => backups.Discard(plan));
		}
	}
}
