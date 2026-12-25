using System;

namespace AppHub.Models.Updates;

public sealed class UpdateSnapshot
{
	public Guid Id { get; set; }
	public Guid AppId { get; set; }
	public string InstallRoot { get; set; } = string.Empty;
	public string Version { get; set; } = string.Empty;
	public DateTime CreatedUtc { get; set; }
}
