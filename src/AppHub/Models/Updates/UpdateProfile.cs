using System.Collections.Generic;

namespace AppHub.Models.Updates;

public enum UpdateSource { GitHub, WinGet, Scoop, Manual }
public enum UpdateMode { DownloadOnly, Installer, Portable, PackageManager }
public enum UpdateStatus { Unknown, Current, Available, Different, Manual, NewerLocal }

public sealed class UpdateSettings
{
	public bool AutoCheck { get; set; } = true;
	public int IntervalHours { get; set; } = 24;
	public bool CheckOnStartup { get; set; } = true;
	public bool IncludePrerelease { get; set; }
	public int BackupCount { get; set; } = 1;
	public string GitHubProxy { get; set; } = "";
}

public sealed class AssetMatchRule
{
	public string Architecture { get; set; } = "";
	public string Extension { get; set; } = "";
	public string Pattern { get; set; } = "";
	public List<string> IncludeKeywords { get; set; } = new();
	public List<string> ExcludeKeywords { get; set; } = new();
	public bool Confirmed { get; set; }

	public AssetMatchRule Clone()
	{
		var copy = (AssetMatchRule)MemberwiseClone();
		copy.IncludeKeywords = new(IncludeKeywords);
		copy.ExcludeKeywords = new(ExcludeKeywords);
		return copy;
	}
}

public sealed class UpdateProfile
{
	public bool Enabled { get; set; }
	public bool NeedsConfirmation { get; set; }
	public UpdateSource Source { get; set; }
	public string Repository { get; set; } = "";
	public string HomeUrl { get; set; } = "";
	public string PackageId { get; set; } = "";
	public string PackageSource { get; set; } = "winget";
	public bool? IncludePrerelease { get; set; }
	public UpdateMode Mode { get; set; }
	public string VersionProbePath { get; set; } = "";
	public string ManualVersion { get; set; } = "";
	public string InstallRoot { get; set; } = "";
	public List<string> PersistPaths { get; set; } = new();
	public AssetMatchRule AssetRule { get; set; } = new();
	public bool Silent { get; set; }
	public string IgnoredVersion { get; set; } = "";

	public UpdateProfile Clone()
	{
		var copy = (UpdateProfile)MemberwiseClone();
		copy.PersistPaths = new(PersistPaths);
		copy.AssetRule = AssetRule.Clone();
		return copy;
	}
}

public sealed record UpdateAsset(string Name, string Url, long Size, string? Digest = null, long Id = 0)
{
	public string SizeText => Size switch
	{
		<= 0 => "大小未知",
		< 1024 => $"{Size} B",
		< 1048576 => $"{Size / 1024d:0.#} KB",
		< 1073741824 => $"{Size / 1048576d:0.#} MB",
		_ => $"{Size / 1073741824d:0.##} GB"
	};

	public override string ToString() => $"{Name} ({SizeText})";
}

public sealed class UpdateCandidate
{
	public string Version { get; set; } = "";
	public string ReleaseId { get; set; } = "";
	public string HomeUrl { get; set; } = "";
	public string Notes { get; set; } = "";
	public List<UpdateAsset> Assets { get; set; } = new();
	public UpdateAsset? Recommended { get; set; }
}

public sealed record UpdateCheckResult(string LocalVersion, UpdateCandidate Candidate, UpdateStatus Status);
