using System;
using System.Collections.Generic;

namespace AppHub.Models.Updates;

public enum UpdateTransactionPhase
{
	Prepared,
	Switching,
	Committed
}

public sealed class UpdateTransaction
{
	public Guid Id { get; set; }
	public Guid AppId { get; set; }
	public string InstallRoot { get; set; } = string.Empty;
	public string Version { get; set; } = string.Empty;
	public DateTime CreatedUtc { get; set; }
	public UpdateTransactionPhase Phase { get; set; }
	public List<string> ReusedPaths { get; set; } = new();
	public int KeepCount { get; set; }
}
