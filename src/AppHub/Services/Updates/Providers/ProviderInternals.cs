using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AppHub.Models.Updates;

[assembly: InternalsVisibleTo("AppHub.Tests")]

namespace AppHub.Services.Updates;

// A single CLI inventory serves every application from the same source in a check round.
internal sealed class PackageInventory
{
	private readonly ConcurrentDictionary<(Guid Round, string Source), Lazy<Task<IReadOnlyList<ParsedPackageRow>>>> _rounds = new();

	public Task<IReadOnlyList<ParsedPackageRow>> ReadAsync(Guid round, string source,
		Func<Task<IReadOnlyList<ParsedPackageRow>>> read, CancellationToken token)
	{
		if (_rounds.Count > 16)
		{
			foreach (var pair in _rounds)
			{
				if (pair.Key.Round != round && pair.Value.IsValueCreated && pair.Value.Value.IsCompleted)
				{
					_rounds.TryRemove(pair.Key, out _);
				}
			}
		}
		var request = _rounds.GetOrAdd((round, source), _ => new Lazy<Task<IReadOnlyList<ParsedPackageRow>>>(read));
		return request.Value.WaitAsync(token);
	}

	public static UpdateCheckResult Result(UpdateProfile profile, ParsedPackageRow row, string lastRelease, string notes = "")
	{
		string local = string.IsNullOrWhiteSpace(profile.ManualVersion) ? row.Version : profile.ManualVersion;
		string available = string.IsNullOrWhiteSpace(row.AvailableVersion) ? row.Version : row.AvailableVersion;
		var candidate = new UpdateCandidate
		{
			Version = available,
			ReleaseId = profile.PackageId + "@" + available,
			HomeUrl = profile.HomeUrl,
			Notes = notes
		};
		UpdateStatus status = UpdateVersionService.GetStatus(local, candidate.Version);
		if (status == UpdateStatus.Unknown && lastRelease.Length > 0)
		{
			status = lastRelease == candidate.ReleaseId ? UpdateStatus.Current : UpdateStatus.Different;
		}
		return new UpdateCheckResult(UpdateVersionService.CleanVersion(local), candidate, status);
	}
}
