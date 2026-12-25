using System;
using System.Threading;
using System.Threading.Tasks;
using AppHub.Models;
using AppHub.Models.Updates;

namespace AppHub.Services.Updates;

public sealed class ManualUpdateProvider : IUpdateProvider
{
	public Task<UpdateCheckResult> CheckAsync(ApplicationItem app, bool prerelease, string lastReleaseId, Guid round, CancellationToken token)
	{
		ArgumentNullException.ThrowIfNull(app);
		token.ThrowIfCancellationRequested();

		UpdateProfile? profile = app.Update;
		UpdateCandidate candidate = new UpdateCandidate
		{
			HomeUrl = profile?.HomeUrl ?? string.Empty
		};
		return Task.FromResult(new UpdateCheckResult(
			UpdateVersionService.ReadLocal(app),
			candidate,
			UpdateStatus.Manual));
	}
}
