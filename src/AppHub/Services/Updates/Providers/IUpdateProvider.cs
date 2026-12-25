using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AppHub.Models;
using AppHub.Models.Updates;

namespace AppHub.Services.Updates;

public interface IUpdateProvider
{
	Task<UpdateCheckResult> CheckAsync(ApplicationItem app, bool prerelease, string lastReleaseId, Guid round, CancellationToken token);
}

public interface IPackageProvider : IUpdateProvider
{
	Task<IReadOnlyList<string>> SearchAsync(string query, CancellationToken token);

	Task UpgradeAsync(UpdateProfile profile, string version, Action<string> log, CancellationToken token);
}
