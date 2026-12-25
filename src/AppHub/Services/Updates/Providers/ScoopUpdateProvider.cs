using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AppHub.Models;
using AppHub.Models.Updates;

namespace AppHub.Services.Updates;

public sealed class ScoopUpdateProvider : IPackageProvider
{
	private readonly PackageInventory _inventory = new();

	public bool IsAvailable => PackageProviderUtilities.FindScoopScript() != null;

	public async Task<UpdateCheckResult> CheckAsync(ApplicationItem app, bool prerelease, string lastReleaseId, Guid round, CancellationToken token)
	{
		ArgumentNullException.ThrowIfNull(app);
		token.ThrowIfCancellationRequested();
		UpdateProfile profile = app.Update ?? throw new InvalidOperationException("应用未配置更新信息。");
		if (profile.Source != UpdateSource.Scoop)
		{
			throw new InvalidOperationException("应用的更新来源不是 Scoop。");
		}

		PackageProviderUtilities.ValidateCliValue(profile.PackageId, nameof(profile.PackageId), allowSlash: true);
		var rows = await _inventory.ReadAsync(round, "scoop", async () =>
		{
			var installed = await PackageProviderUtilities.RunScoopAsync(["list"], token).ConfigureAwait(false);
			var status = await PackageProviderUtilities.RunScoopAsync(["status"], token).ConfigureAwait(false);
			if (installed.ExitCode != 0 || status.ExitCode != 0)
			{
				throw new InvalidOperationException("Scoop 检查失败，请检查本机 Bucket 和网络状态。");
			}
			var available = PackageProviderUtilities.ParseScoopRows(status.CombinedOutput);
			return PackageProviderUtilities.ParseScoopRows(installed.CombinedOutput).Select(item =>
			{
				var update = available.FirstOrDefault(r => string.Equals(r.Name, item.Name, StringComparison.OrdinalIgnoreCase));
				return item with { AvailableVersion = update.AvailableVersion ?? "" };
			}).ToList();
		}, token).ConfigureAwait(false);
		string name = PackageProviderUtilities.GetScoopName(profile.PackageId);
		string bucket = PackageProviderUtilities.GetScoopBucket(profile.PackageId);
		if (bucket.Length == 0 && profile.PackageSource != "winget")
		{
			bucket = profile.PackageSource;
		}
		var matches = rows.Where(row => string.Equals(row.Name, name, StringComparison.OrdinalIgnoreCase)
			&& (string.IsNullOrEmpty(bucket) || string.Equals(row.Source, bucket, StringComparison.OrdinalIgnoreCase))).ToList();
		if (matches.Count != 1)
		{
			throw new InvalidOperationException("无法唯一匹配已安装的 Scoop 包，请检查包名及 Bucket。");
		}
		return PackageInventory.Result(profile, matches[0], lastReleaseId, "Scoop 使用本机 Bucket 的版本信息。");
	}

	public async Task<IReadOnlyList<string>> SearchAsync(string query, CancellationToken token)
	{
		PackageProviderUtilities.ValidateSearchQuery(query);
		PackageCommandResult result = await PackageProviderUtilities.RunScoopAsync(new[] { "search", query.Trim() }, token).ConfigureAwait(false);
		if (result.ExitCode != 0)
		{
			throw new InvalidOperationException("Scoop 搜索失败，退出码 " + result.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture) + "。");
		}

		return PackageProviderUtilities.ParseScoopSearchResults(result.CombinedOutput);
	}

	public async Task UpgradeAsync(UpdateProfile profile, string version, Action<string> log, CancellationToken token)
	{
		ArgumentNullException.ThrowIfNull(profile);
		ArgumentNullException.ThrowIfNull(log);
		if (profile.Source != UpdateSource.Scoop)
		{
			throw new InvalidOperationException("应用的更新来源不是 Scoop。");
		}

		PackageProviderUtilities.ValidateCliValue(profile.PackageId, nameof(profile.PackageId), allowSlash: true);
		if (!string.IsNullOrWhiteSpace(version))
		{
			PackageProviderUtilities.ValidateCliValue(version, nameof(version), allowSlash: true);
		}

		PackageCommandResult result = await PackageProviderUtilities.RunScoopAsync(
			new[] { "update", PackageProviderUtilities.GetScoopName(profile.PackageId) }, token, log, keepRunningOnCancel: true).ConfigureAwait(false);
		if (result.ExitCode != 0)
		{
			throw new InvalidOperationException("Scoop 更新失败，退出码 " + result.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture) + "。");
		}
	}
}
