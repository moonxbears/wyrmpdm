using HackPDM.Core.Contracts;

namespace HackPDM.Core.Application;

/// <summary>
/// Sealed read-only PDM query port. Never mutates Odoo or local workspace files.
/// Safe for concurrent execution and GraphQL DataLoader batching.
/// </summary>
public interface IPdmReadClient
{
	// --- Server & Session Inspection ---
	Task<PdmResult<ServerProbeDto>> ProbeServerAsync(
		ProbeServerQuery query, CancellationToken ct = default );
	Task<PdmResult<SessionStatusDto>> GetSessionStatusAsync(
		CancellationToken ct = default );
	Task<PdmResult<LookupTablesDto>> GetLookupTablesAsync(
		LookupTablesQuery query, CancellationToken ct = default );
	Task<PdmResult<bool>> IsCurrentUserPdmAdminAsync(
		CancellationToken ct = default );

	// --- Vault Tree & Directory Entries ---
	Task<PdmResult<DirectoryTreeNodeDto>> GetDirectoryTreeAsync(
		DirectoryTreeQuery query, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default );
	Task<PdmResult<IReadOnlyList<DirectorySummaryDto>>> FindDirectoriesAsync(
		FindDirectoriesQuery query, CancellationToken ct = default );
	Task<PdmResult<IReadOnlyList<int>>> GetDirectoryEntryIdsAsync(
		DirectoryEntryIdsQuery query, CancellationToken ct = default );
	Task<PdmResult<EntryListPageDto>> ListDirectoryEntriesAsync(
		ListEntriesQuery query, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default );
	Task<PdmResult<EntryDto?>> RefreshEntryStatusAsync(
		RefreshEntryQuery query, CancellationToken ct = default );

	// --- Entry Details (Single + Batched for DataLoaders) ---
	Task<PdmResult<IReadOnlyList<VersionHistoryDto>>> GetEntryHistoryAsync(
		EntryDetailQuery query, CancellationToken ct = default );
	Task<PdmResult<IReadOnlyList<VersionRelationDto>>> GetEntryParentsAsync(
		EntryDetailQuery query, CancellationToken ct = default );
	Task<PdmResult<IReadOnlyList<VersionRelationDto>>> GetEntryChildrenAsync(
		EntryDetailQuery query, CancellationToken ct = default );
	Task<PdmResult<IReadOnlyList<VersionPropertyDto>>> GetEntryPropertiesAsync(
		EntryDetailQuery query, CancellationToken ct = default );
	Task<PdmResult<IReadOnlyDictionary<int, VersionDetailDto>>> GetVersionsBatchAsync(
		IReadOnlyList<int> versionIds, CancellationToken ct = default );
	Task<PdmResult<IReadOnlyDictionary<int, EntryDetailsBundleDto>>> GetEntryDetailsBatchAsync(
		BatchEntryDetailsQuery query, CancellationToken ct = default );

	// --- Search ---
	Task<PdmResult<SearchResultsDto>> SearchEntriesAsync(
		SearchEntriesQuery query, CancellationToken ct = default );
	Task<PdmResult<IReadOnlyList<SearchablePropertyDto>>> GetSearchablePropertiesAsync(
		CancellationToken ct = default );

	// --- Previews, Binary Streams & Saved Resume Inspection ---
	Task<PdmResult<PreviewImageDto?>> GetPreviewImageAsync(
		PreviewImageQuery query, CancellationToken ct = default );
	Task<PdmResult<VersionContentStream>> OpenVersionContentStreamAsync(
		ReadVersionContentQuery query, CancellationToken ct = default );
	Task<PdmResult<DownloadResumeDto?>> GetResumableDownloadAsync(
		CancellationToken ct = default );

	/// <summary>Allowlisted read-only RPC gateway for read projections without exposing writes.</summary>
	IOdooReadOnlyGateway ReadOnlyGateway { get; }
}
