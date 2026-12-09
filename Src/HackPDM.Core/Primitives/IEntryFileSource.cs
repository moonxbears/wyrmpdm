namespace HackPDM.Core.Primitives;

/// <summary>
/// Minimal read-only projection of a file row consumed by <c>HackPDM.Core.Pdm</c>
/// without creating an upward dependency on <c>HackPDM.Core.Services</c>.
/// </summary>
public interface IEntryFileSource
{
	string? Name { get; }
	string? FullName { get; }
	string? LocalPath { get; }
	string? Extension { get; }
	string? Type { get; }
	string? Checksum { get; }
	int? EntryId { get; }
	int? DirectoryId { get; }
	int? LatestVersionId { get; }
	long? SizeBytes { get; }
	DateTime? EffectiveDate { get; }
	bool HasLocalFile { get; }
}
