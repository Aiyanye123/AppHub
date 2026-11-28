using System;
using System.Collections.Generic;

namespace AppHub.Models;

public sealed class ProcessStatus
{
	public bool IsRunning { get; set; }

	public List<int> MatchedProcessIds { get; set; } = new List<int>();

	internal IReadOnlyList<ProcessIdentity> MatchedProcesses { get; init; } = Array.Empty<ProcessIdentity>();

	public DateTime? LastSeenTime { get; set; }
}
