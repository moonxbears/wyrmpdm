using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using HackPDM.Core.Primitives;

namespace HackPDM.Core.Contracts;

public enum DownloadTargetKind
{
	WorkingFolder,
	TempFolder,
}

public enum FileConflictResolution
{
	Fail,
	Skip,
	Overwrite,
}

public static class PdmPlanDigest
{
	public static string Compute(
		string operationName,
		IEnumerable<int>? targetIds = null,
		IEnumerable<int>? dependencyIds = null,
		IEnumerable<string>? pathsOrStates = null )
	{
		StringBuilder sb = new( 128 );
		sb.Append( operationName ).Append( '|' );
		if( targetIds is not null ) {
			foreach( int id in targetIds.Distinct().Order() )
				sb.Append( id.ToString( CultureInfo.InvariantCulture ) ).Append( ',' );
		}
		sb.Append( '|' );
		if( dependencyIds is not null ) {
			foreach( int id in dependencyIds.Distinct().Order() )
				sb.Append( id.ToString( CultureInfo.InvariantCulture ) ).Append( ',' );
		}
		sb.Append( '|' );
		if( pathsOrStates is not null ) {
			foreach( string item in pathsOrStates.Where( static s => !string.IsNullOrEmpty( s ) ).Distinct( StringComparer.OrdinalIgnoreCase ).Order( StringComparer.OrdinalIgnoreCase ) )
				sb.Append( item ).Append( ';' );
		}
		byte[] hash = SHA256.HashData( Encoding.UTF8.GetBytes( sb.ToString() ) );
		return Convert.ToHexStringLower( hash );
	}
}

// --- Server & Session Inspection ---

public sealed record ProbeServerQuery(
	string Url,
	bool AllowPlainHttp = false );

public sealed record ServerProbeDto(
	string Url,
	bool Reachable,
	string? ServerVersion,
	int? ProtocolVersion,
	string? ErrorMessage = null );

public sealed record SessionStatusDto(
	bool IsAuthenticated,
	int UserId,
	string? Username,
	string? Database,
	string? OdooUrl,
	int? NodeId,
	string? NodeName,
	int? RootDirectoryId,
	string VaultRootPath,
	string TempRootPath,
	string? VersionMismatchMessage = null,
	bool IsPdmAdmin = false,
	bool CredentialStoreDegraded = false );

public sealed record LookupTablesQuery( bool ForceReload = false );

public sealed record EntryFilterDto( int Id, string Name, string? Regex, bool Ignored, string? Description = null );
public sealed record FileTypeDto( int Id, string Name, string? Extension, string? IconName, int? CategoryId, bool Ignored, string? TypeRegex = null );
public sealed record PropertyDefDto( int Id, string Name, string PropType );
public sealed record CategoryDto( int Id, string Name );

public sealed record LookupTablesDto(
	IReadOnlyList<EntryFilterDto> EntryFilters,
	IReadOnlyList<FileTypeDto> FileTypes,
	IReadOnlyList<PropertyDefDto> Properties,
	IReadOnlyList<CategoryDto> Categories,
	bool? RestrictTypes = null,
	bool? RestrictProperties = null,
	bool IsComplete = true );

// --- Vault Tree & Directory Entries ---

public sealed record DirectoryTreeQuery( bool IncludeEntryCounts = false, bool IncludeDeleted = false );

public sealed record DirectoryTreeNodeDto(
	int Id,
	string Name,
	string CompleteName,
	int? ParentId,
	int EntryCount,
	IReadOnlyList<DirectoryTreeNodeDto> Children,
	bool IsDeleted = false );

public sealed record FindDirectoriesQuery(
	IReadOnlyList<int>? Ids = null,
	string? PathPrefix = null );

public sealed record DirectorySummaryDto(
	int Id,
	string Name,
	string CompleteName,
	int? ParentId,
	IReadOnlyList<string> PathSegments );

public sealed record DirectoryEntryIdsQuery(
	int DirectoryId,
	bool Recursive = false );

public sealed record ListEntriesQuery(
	int? DirectoryId,
	string? DirectoryCompleteName = null,
	string? LocalFolderPath = null,
	bool IncludeLocalOnly = true,
	bool IncludeDeleted = false,
	bool IncludeFiltered = true );

public sealed record EntryDto(
	string Name,
	string FullName,
	string? Extension,
	string? FileTypeName,
	string? CategoryName,
	string? CheckoutUserName,
	string? LocalPath,
	int? EntryId,
	int? DirectoryId,
	int? LatestVersionId,
	int? Revision,
	long? SizeBytes,
	string? Checksum,
	DateTime? LocalDate,
	DateTime? RemoteDate,
	FileStatus Status,
	bool Deleted,
	bool LocalOnly,
	bool CheckedOutToCurrentUser,
	int? CheckoutNodeId = null,
	string? CheckoutNodeName = null );

public sealed record EntryListPageDto(
	IReadOnlyList<EntryDto> Entries,
	int RemoteCount,
	int LocalOnlyCount,
	int LocalAndRemoteCount );

public sealed record RefreshEntryQuery(
	int EntryId,
	string? DirectoryCompleteName = null );

// --- Entry Details (Single + Batched) ---

public sealed record EntryDetailQuery(
	int EntryId,
	int? VersionId = null,
	bool AllVersions = false );

public sealed record BatchEntryDetailsQuery(
	IReadOnlyList<int> EntryIds,
	bool IncludeHistory = true,
	bool IncludeParents = true,
	bool IncludeChildren = true,
	bool IncludeProperties = true );

public sealed record VersionHistoryDto(
	int VersionId,
	int EntryId,
	string Name,
	int Revision,
	int AttachmentId,
	long FileSize,
	string? Checksum,
	DateTime? FileModifyStamp,
	string? CreatedByName,
	DateTime? CreatedDate,
	string? FullName,
	string? DirectoryCompleteName,
	bool HasPreview );

public sealed record VersionRelationDto(
	int ChildVersionId,
	int ParentVersionId,
	int EntryId,
	string EntryName,
	int Revision,
	string? FullName,
	string? VersionName,
	string? FileTypeName,
	int Count,
	string? Checksum );

public sealed record VersionPropertyDto(
	int Id,
	string Name,
	string Value,
	PropertyType PropType );

public sealed record VersionDetailDto(
	int VersionId,
	int EntryId,
	string Name,
	int Revision,
	long FileSize,
	string? Checksum,
	DateTime? FileModifyStamp,
	string? WindowsCompleteName,
	string? DirectoryCompleteName,
	bool CheckedOutToCurrentUser,
	string? CheckoutUserName );

public sealed record EntryDetailsBundleDto(
	int EntryId,
	IReadOnlyList<VersionHistoryDto> History,
	IReadOnlyList<VersionRelationDto> Parents,
	IReadOnlyList<VersionRelationDto> Children,
	IReadOnlyList<VersionPropertyDto> Properties );

// --- Search ---

public sealed record SearchEntriesQuery(
	string? NamePattern = null,
	string? PathPattern = null,
	string? Extension = null,
	int? FileTypeId = null,
	int? CategoryId = null,
	string? PropertyName = null,
	string? PropertyValue = null,
	string PropertyOperator = "ilike",
	bool LatestOnly = true,
	bool IncludeDeleted = false,
	int Limit = 500,
	int Offset = 0,
	bool PresentLocally = false,
	bool AllVersions = false );

public sealed record SearchResultItemDto(
	int EntryId,
	int LatestVersionId,
	string Name,
	string FullName,
	int Revision,
	long FileSize,
	string? DirectoryCompleteName,
	string? FileTypeName,
	string? CheckoutUserName,
	bool Deleted );

public sealed record SearchResultsDto(
	IReadOnlyList<SearchResultItemDto> Items,
	int TotalCount,
	bool HasMore );

public sealed record SearchablePropertyDto(
	int Id,
	string Name,
	string PropType );

// --- Previews, Binary Streams & Saved Resume Inspection ---

public sealed record PreviewImageQuery(
	int? VersionId = null,
	int? EntryId = null );

public sealed record PreviewImageDto(
	int VersionId,
	byte[] ImageBytes,
	string MimeType = "image/png" );

public sealed record ReadVersionContentQuery( int VersionId );

public sealed record VersionContentStream(
	int VersionId,
	string FileName,
	long ContentLength,
	string? Checksum,
	Stream Stream ) : IAsyncDisposable, IDisposable
{
	public void Dispose() => Stream.Dispose();
	public ValueTask DisposeAsync() => Stream.DisposeAsync();
}

public sealed record DownloadResumeDto(
	string OperationName,
	DateTimeOffset SavedAtUtc,
	IReadOnlyList<int> RemainingVersionIds,
	IReadOnlyList<int> CompletedVersionIds,
	int TotalCount,
	long DownloadedBytes,
	bool IsValid,
	string? Summary = null );

// --- Session Commands ---

public sealed record SignInCommand(
	string? ProfileId = null,
	string? OdooUrl = null,
	string? Database = null,
	string? Username = null,
	string? Password = null,
	bool UseHttps = true,
	bool VerifyClientVersion = true );

// --- Workflow Plan / Execute Contracts ---

public sealed record PlanGetLatestRequest(
	int? DirectoryId = null,
	IReadOnlyList<int>? EntryIds = null,
	bool Recursive = false,
	bool OverwriteLocalModified = false );

public sealed record GetLatestPlanDto(
	string PlanDigest,
	int? DirectoryId,
	bool Recursive,
	IReadOnlyList<int> TargetEntryIds,
	IReadOnlyList<int> ResolvedVersionIds,
	IReadOnlyList<string> ModifiedLocalPaths,
	IReadOnlyList<string> BlockedPaths,
	long EstimatedBytes );

public sealed record ExecuteGetLatestCommand(
	int? DirectoryId = null,
	IReadOnlyList<int>? EntryIds = null,
	bool Recursive = false,
	bool OverwriteLocalModified = false,
	string? ExpectedPlanDigest = null );

public sealed record DownloadOutcomeDto(
	int DownloadedCount,
	int SkippedCount,
	int FailedCount,
	long BytesDownloaded,
	bool ResumeSaved,
	IReadOnlyList<int> FailedVersionIds,
	IReadOnlyList<PdmItemError>? ItemErrors = null );

public sealed record PlanCheckoutRequest(
	IReadOnlyList<int>? EntryIds = null,
	int? DirectoryId = null,
	bool Recursive = false,
	bool IncludeDependencies = true );

public sealed record CheckoutPlanDto(
	string PlanDigest,
	IReadOnlyList<int> RequestedEntryIds,
	IReadOnlyList<int> TargetEntryIds,
	IReadOnlyList<int> DependencyEntryIds,
	IReadOnlyList<int> AlreadyCheckedOutToOtherIds,
	IReadOnlyList<string> LocalModifiedPaths );

public sealed record ExecuteCheckoutCommand(
	IReadOnlyList<int>? EntryIds = null,
	int? DirectoryId = null,
	bool Recursive = false,
	bool DownloadLatestFirst = true,
	bool IncludeDependencies = true,
	string? ExpectedPlanDigest = null );

public sealed record CheckoutOutcomeDto(
	IReadOnlyList<int> CheckedOutEntryIds,
	int DownloadedCount,
	int SkippedCount,
	int FailedCount,
	IReadOnlyList<PdmItemError>? ItemErrors = null );

public sealed record PlanUnCheckoutRequest(
	IReadOnlyList<int> EntryIds,
	bool IncludeDependencies = true,
	bool ForceOtherMachine = false );

public sealed record UnCheckoutPlanDto(
	string PlanDigest,
	IReadOnlyList<int> TargetEntryIds,
	IReadOnlyList<int> DependencyEntryIds,
	IReadOnlyList<string> ModifiedLocalPaths );

public sealed record ExecuteUnCheckoutCommand(
	IReadOnlyList<int> EntryIds,
	bool IncludeDependencies = true,
	bool RevertLocalChanges = false,
	string? ExpectedPlanDigest = null,
	bool ForceOtherMachine = false );

public sealed record UnCheckoutOutcomeDto(
	IReadOnlyList<int> ReleasedEntryIds,
	int RevertedFileCount,
	int KeptModifiedCount,
	IReadOnlyList<PdmItemError>? ItemErrors = null,
	int FailedCount = 0 );

public sealed record PlanCommitRequest(
	IReadOnlyList<string>? LocalPaths = null,
	IReadOnlyList<int>? EntryIds = null,
	int? DirectoryId = null,
	bool Recursive = false,
	string? Comment = null );

public sealed record CommitPlanDto(
	string PlanDigest,
	IReadOnlyList<string> LocalPaths,
	IReadOnlyList<int> EntryIds,
	IReadOnlyList<string> BrokenDependencies,
	IReadOnlyList<string> IgnoredOrRestrictedPaths,
	long EstimatedUploadBytes );

public sealed record ExecuteCommitCommand(
	IReadOnlyList<string>? LocalPaths = null,
	IReadOnlyList<int>? EntryIds = null,
	int? DirectoryId = null,
	bool Recursive = false,
	string? Comment = null,
	bool SkipBrokenDependencies = false,
	string? ExpectedPlanDigest = null );

public sealed record CommitOutcomeDto(
	int CommitId,
	int CommittedCount,
	int SkippedCount,
	int FailedCount,
	long BytesUploaded,
	IReadOnlyList<string> CommittedPaths,
	IReadOnlyList<PdmItemError>? ItemErrors = null );

public sealed record PlanLogicalDeleteRequest(
	IReadOnlyList<int> EntryIds,
	bool DeleteUnmodifiedLocalFiles = false );

public sealed record DeletePlanDto(
	string PlanDigest,
	IReadOnlyList<int> TargetEntryIds,
	IReadOnlyList<int> BlockedEntryIds,
	bool IsPermanent = false );

public sealed record ExecuteLogicalDeleteCommand(
	IReadOnlyList<int> EntryIds,
	string? ExpectedPlanDigest = null,
	bool DeleteUnmodifiedLocalFiles = false );

public sealed record DeleteOutcomeDto(
	IReadOnlyList<int> DeletedEntryIds,
	int FailedCount,
	bool IsPermanent = false,
	IReadOnlyList<PdmItemError>? ItemErrors = null );

public sealed record PlanRestoreRequest(
	IReadOnlyList<int>? EntryIds = null,
	int? DirectoryId = null,
	bool Recursive = false,
	IReadOnlyList<int>? DirectoryIds = null );

public sealed record RestorePlanDto(
	string PlanDigest,
	IReadOnlyList<int> RestorableEntryIds,
	int? DirectoryId,
	bool Recursive );

public sealed record ExecuteRestoreCommand(
	IReadOnlyList<int>? EntryIds = null,
	int? DirectoryId = null,
	bool Recursive = false,
	string? ExpectedPlanDigest = null,
	IReadOnlyList<int>? DirectoryIds = null );

public sealed record RestoreOutcomeDto(
	IReadOnlyList<int> RestoredEntryIds,
	int FailedCount,
	IReadOnlyList<PdmItemError>? ItemErrors = null,
	IReadOnlyList<int>? RestoredDirectoryIds = null,
	int RestoredDirectoryCount = 0 );

public sealed record PlanPermanentDeleteRequest( IReadOnlyList<int> EntryIds );

public sealed record PermanentDeletePlanDto(
	string PlanDigest,
	IReadOnlyList<int> TargetEntryIds,
	bool RequiresAdmin,
	bool CurrentUserIsAdmin );

public sealed record ExecutePermanentDeleteCommand(
	IReadOnlyList<int> EntryIds,
	bool ConfirmPermanentDeletion = false,
	string? ExpectedPlanDigest = null );

public sealed record PlanVersionDownloadRequest(
	IReadOnlyList<int> VersionIds,
	DownloadTargetKind Target = DownloadTargetKind.TempFolder );

public sealed record VersionDownloadPlanDto(
	string PlanDigest,
	IReadOnlyList<int> VersionIds,
	DownloadTargetKind Target,
	IReadOnlyList<string> TargetPaths,
	IReadOnlyList<string> ExistingConflicts,
	long EstimatedBytes );

public sealed record ExecuteDownloadVersionsCommand(
	IReadOnlyList<int> VersionIds,
	DownloadTargetKind Target = DownloadTargetKind.TempFolder,
	FileConflictResolution ConflictResolution = FileConflictResolution.Overwrite,
	string? ExpectedPlanDigest = null );

public sealed record UploadPreviewImageCommand(
	int VersionId,
	string? LocalImagePath = null,
	byte[]? ImageBytes = null );

public sealed record PreviewUploadOutcomeDto(
	int VersionId,
	bool Uploaded,
	int ByteLength = 0 );

public sealed record PlanLocalDeleteRequest( IReadOnlyList<string> LocalPaths );

public sealed record LocalDeletePlanDto(
	string PlanDigest,
	IReadOnlyList<string> ValidVaultPaths,
	IReadOnlyList<string> RejectedPaths );

public sealed record ExecuteLocalDeleteCommand(
	IReadOnlyList<string> LocalPaths,
	string? ExpectedPlanDigest = null );

public sealed record LocalDeleteOutcomeDto(
	IReadOnlyList<string> DeletedPaths,
	int FailedCount,
	IReadOnlyList<PdmItemError>? ItemErrors = null );