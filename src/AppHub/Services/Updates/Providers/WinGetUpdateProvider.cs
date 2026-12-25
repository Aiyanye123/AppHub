using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AppHub.Models;
using AppHub.Models.Updates;

namespace AppHub.Services.Updates;

public sealed class WinGetUpdateProvider : IPackageProvider
{
	private readonly PackageInventory _inventory = new();

	public bool IsAvailable => PackageProviderUtilities.FindWinget() != null;

	public async Task<UpdateCheckResult> CheckAsync(ApplicationItem app, bool prerelease, string lastReleaseId, Guid round, CancellationToken token)
	{
		ArgumentNullException.ThrowIfNull(app);
		token.ThrowIfCancellationRequested();
		UpdateProfile profile = app.Update ?? throw new InvalidOperationException("应用未配置更新信息。");
		if (profile.Source != UpdateSource.WinGet)
		{
			throw new InvalidOperationException("应用的更新来源不是 WinGet。");
		}

		PackageProviderUtilities.ValidateCliValue(profile.PackageId, nameof(profile.PackageId), allowSlash: true);
		string source = GetSource(profile);
		string winget = PackageProviderUtilities.FindWinget() ?? throw new InvalidOperationException("未检测到 WinGet。");
		var rows = await _inventory.ReadAsync(round, source, async () =>
		{
			var result = await PackageProviderUtilities.RunAsync(winget,
				["list", "--source", source, "--disable-interactivity"], token).ConfigureAwait(false);
			if (result.ExitCode != 0)
			{
				throw new InvalidOperationException($"WinGet 查询失败 ({result.ExitCode})，请检查软件源与协议状态。");
			}
			return PackageProviderUtilities.ParseWingetRows(result.CombinedOutput);
		}, token).ConfigureAwait(false);
		var matches = rows.Where(row => string.Equals(row.Id, profile.PackageId, StringComparison.OrdinalIgnoreCase)
			&& (row.Source.Length == 0 || string.Equals(row.Source, source, StringComparison.OrdinalIgnoreCase))).ToList();
		if (matches.Count != 1)
		{
			throw new InvalidOperationException("无法唯一匹配已安装的 WinGet 包，请检查包 ID 与源。");
		}
		return PackageInventory.Result(profile, matches[0], lastReleaseId);
	}

	public async Task<IReadOnlyList<string>> SearchAsync(string query, CancellationToken token)
	{
		PackageProviderUtilities.ValidateSearchQuery(query);
		string winget = PackageProviderUtilities.FindWinget() ?? throw new InvalidOperationException("未检测到 WinGet。");
		PackageCommandResult result = await PackageProviderUtilities.RunAsync(winget, new[]
		{
			"search", "--query", query.Trim(), "--source", "winget", "--disable-interactivity"
		}, token).ConfigureAwait(false);
		if (result.ExitCode != 0)
		{
			throw new InvalidOperationException("WinGet 搜索失败，退出码 " + result.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture) + "。");
		}

		return PackageProviderUtilities.ParseWingetRows(result.CombinedOutput)
			.Select(row => row.Id)
			.Where(id => !string.IsNullOrWhiteSpace(id))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToArray();
	}

	public async Task UpgradeAsync(UpdateProfile profile, string version, Action<string> log, CancellationToken token)
	{
		ArgumentNullException.ThrowIfNull(profile);
		ArgumentNullException.ThrowIfNull(log);
		if (profile.Source != UpdateSource.WinGet)
		{
			throw new InvalidOperationException("应用的更新来源不是 WinGet。");
		}

		string winget = PackageProviderUtilities.FindWinget() ?? throw new InvalidOperationException("未检测到 WinGet。");
		PackageCommandResult result = await PackageProviderUtilities.RunAsync(
			winget,
			PackageProviderUtilities.WinGetUpgradeArguments(profile, version),
			token,
			log,
			keepRunningOnCancel: true).ConfigureAwait(false);
		if (result.ExitCode != 0)
		{
			throw new InvalidOperationException("WinGet 升级失败，退出码 " + result.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture) + "。");
		}
	}

	private static string GetSource(UpdateProfile profile)
	{
		string source = string.IsNullOrWhiteSpace(profile.PackageSource) ? "winget" : profile.PackageSource.Trim();
		PackageProviderUtilities.ValidateCliValue(source, nameof(profile.PackageSource), allowSlash: true);
		return source;
	}

}
