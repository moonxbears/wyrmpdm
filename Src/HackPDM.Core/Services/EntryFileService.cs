using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.SolidWorks;

namespace HackPDM.Core.Services;

public enum EntryOpenMode
{
	Open,
	LatestLocal,
	LatestRemote,
}

public sealed record VersionMovePlan( FileInfo From, FileInfo To, bool ToTemp );

/// <summary>Local file-system actions for the file manager: opening files, deleting local copies, and historical version downloads/moves.</summary>
public interface IEntryFileService
{
	string? ResolveLocalDirectory( string? nodePath );
	Task<IReadOnlyList<string>> OpenEntriesAsync(
		IEnumerable<EntryRow> entries, EntryOpenMode mode, CancellationToken token = default );
	void OpenContainingFolders( IEnumerable<EntryRow> entries );
	bool OpenFolder( string path );
	bool OpenFile( string path );
	Task OpenLatestRemoteAsync( int entryId, CancellationToken token = default );
	List<FileInfo> FindLocalFiles( string directory, IEnumerable<EntryRow> entries );
	void DeleteFiles( IEnumerable<FileInfo> files );
	int? CountFiles( string directory );
	void DeleteDirectory( string directory );
	Task<HpVersion?> GetVersionAsync( int versionId );
	bool HasConflictingLocalCopy( HpVersion version );
	Task<bool> HasConflictingLocalCopyAsync( HpVersion version, CancellationToken token = default )
		=> token.IsCancellationRequested
			? Task.FromCanceled<bool>( token )
			: Task.FromResult( this.HasConflictingLocalCopy( version ) );
	Task<string> DownloadVersionAsync( HpVersion version, bool toTemp );
	Task<string> DownloadVersionAsync( HpVersion version, bool toTemp, CancellationToken token )
		=> DownloadVersionAsync( version, toTemp );
	VersionMovePlan PlanMove( HpVersion version, bool toTemp );
	Task ExecuteMoveAsync( HpVersion version, VersionMovePlan plan );
	Task ExecuteMoveAsync( HpVersion version, VersionMovePlan plan, bool overwriteConflict )
		=> ExecuteMoveAsync( version, plan );
}

public sealed class EntryFileService( IPdmOperationLock? operationLock = null ) : IEntryFileService
{
	private static readonly string[] DependencyVersionFields =
	[
		nameof( HpVersion.id ), nameof( HpVersion.name ), nameof( HpVersion.checksum ),
		nameof( HpVersion.file_size ), nameof( HpVersion.windows_complete_name ),
		nameof( HpVersion.dir_id ), nameof( HpVersion.entry_id ),
		nameof( HpVersion.checkout_user ), nameof( HpVersion.file_modify_stamp ),
	];

	public string? ResolveLocalDirectory( string? nodePath ) => PwaPaths.ToAbsolute( nodePath );

	public async Task<IReadOnlyList<string>> OpenEntriesAsync(
		IEnumerable<EntryRow> entries, EntryOpenMode mode, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		operationLock?.ThrowIfLockedByOther( mode == EntryOpenMode.LatestRemote ? "Preview Latest Remote" : "Open" );
		List<string> errors = [];
		List<string> localPaths = [];
		List<int> remoteIds = [];

		foreach( EntryRow entry in entries )
		{
			bool hasRemoteId = entry.Id is not ( null or 0 );
			EntryOpenTarget target = mode switch
			{
				EntryOpenMode.LatestLocal => FileStatusPolicy.ForLatestLocal( hasRemoteId, entry.Status ),
				EntryOpenMode.LatestRemote => FileStatusPolicy.ForLatestRemote( hasRemoteId, entry.Status ),
				_ => FileStatusPolicy.ForOpen( hasRemoteId, entry.Status ),
			};
			switch( target )
			{
				case EntryOpenTarget.Local when ResolveEntryLocalPath( entry ) is { } localTarget:
					localPaths.Add( localTarget );
					break;
				case EntryOpenTarget.Remote:
					remoteIds.Add( entry.Id ?? 0 );
					break;
				case EntryOpenTarget.None when mode is EntryOpenMode.LatestLocal:
					errors.Add( $"can't open remote only file locally {entry.Name}" );
					break;
				case EntryOpenTarget.None when mode is EntryOpenMode.LatestRemote:
					errors.Add( $"can't open local only file remotely {entry.Name}" );
					break;
			}
		}

		foreach( string path in localPaths )
			OpenFile( path );

		if( remoteIds.Count > 0 )
		{
			ParallelOptions options = AsyncHelper.ParallelOptions(
				remoteIds.Count == 1 ? 1 : OdooRpc.ChunkParallelism, token );
			await Parallel.ForEachAsync(
				remoteIds, options, async ( id, ct ) => await OpenLatestRemoteAsync( id, ct ).ConfigureAwait( false ) )
				.ConfigureAwait( false );
		}
		return errors;
	}

	public async Task OpenLatestRemoteAsync( int entryId, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		operationLock?.ThrowIfLockedByOther( "Preview Latest Remote" );
		HpVersion? version = ( await HpEntry.GetRelatedRecordByIdsAsync<HpVersion>(
			[ entryId ], nameof( HpEntry.latest_version_id ),
			excludedFields: HpVersion.UsualExcludedFields, token: token ).ConfigureAwait( false ) )?.FirstOrDefault();
		if( version is null || !LocalFileWriter.IsSingleSafeFileName( version.name ) )
			return;

		string? stagedPath = await StageVersionToTempAsync( version, token ).ConfigureAwait( false );
		if( stagedPath is not null )
			OpenFile( stagedPath );
	}

	public void OpenContainingFolders( IEnumerable<EntryRow> entries )
	{
		operationLock?.ThrowIfLockedByOther( "Open Containing Folder" );
		HashSet<string> opened = new( PwaPaths.PathComparer );
		foreach( EntryRow entry in entries )
		{
			try
			{
				if( ResolveEntryLocalPath( entry ) is { } path && File.Exists( path )
					&& Path.GetDirectoryName( path ) is { Length: > 0 } dir && opened.Add( dir ) )
					ShellLauncher.OpenFolder( dir );
			}
			catch( Exception ex ) when( ex is not OperationCanceledException )
			{
				HackLogger.Warn( nameof( EntryFileService ),
					$"Could not open containing folder for '{entry.Name}': {ex.Message}", ex );
			}
		}
	}

	public bool OpenFolder( string path )
	{
		operationLock?.ThrowIfLockedByOther( "Open Folder" );
		return Directory.Exists( path ) && ShellLauncher.OpenFolder( path );
	}

	public bool OpenFile( string path )
	{
		operationLock?.ThrowIfLockedByOther( "Open File" );
		return ShellLauncher.OpenFile( path );
	}

	public List<FileInfo> FindLocalFiles( string directory, IEnumerable<EntryRow> entries )
		=> [ .. entries.Select( e => new FileInfo( Path.Combine( directory, e.Name ?? "" ) ) ).Where( static f => f.Exists ) ];

	public void DeleteFiles( IEnumerable<FileInfo> files )
	{
		operationLock?.ThrowIfLockedByOther( "Delete Local Files" );
		foreach( FileInfo file in files )
		{
			TryIo( $"delete '{file.FullName}'", () =>
			{
				FileOps.ClearReadOnlyIfPresent( file.FullName );
				file.Delete();
			} );
		}
	}

	public int? CountFiles( string directory )
	{
		if( string.IsNullOrWhiteSpace( directory )
			|| PwaPaths.IsReparsePointOrSymlink( directory )
			|| !Directory.Exists( directory ) )
			return null;
		int? count = null;
		TryIo( $"count files in '{directory}'",
			() => count = Directory.EnumerateFiles( directory, "*", FileOps.RecursiveEnumOptions ).Count() );
		return count;
	}

	public void DeleteDirectory( string directory )
	{
		operationLock?.ThrowIfLockedByOther( "Delete Local Directory" );
		if( string.IsNullOrWhiteSpace( directory ) || PwaPaths.IsReparsePointOrSymlink( directory ) )
			return;
		TryIo( $"delete directory '{directory}'", () =>
		{
			FileOps.ClearReadOnlyRecursive( directory );
			Directory.Delete( directory, true );
		} );
	}

	public async Task<HpVersion?> GetVersionAsync( int versionId )
	{
		if( versionId is 0
			|| await HpVersion.GetRecordByIdAsync( versionId, HpVersion.UsualExcludedFields )
				.ConfigureAwait( false ) is not { } version )
			return null;
		await OdooVersionQueries.PopulateEntryCheckoutOwnershipAsync( [ version ], CancellationToken.None )
			.ConfigureAwait( false );
		if( ResolveWorkingDirectory( version ) is not { } resolvedDir )
			return null;
		version.WinPathway = resolvedDir;
		return version;
	}

	public bool HasConflictingLocalCopy( HpVersion version )
	{
		if( !LocalFileWriter.IsSingleSafeFileName( version.name )
			|| ResolveWorkingDirectory( version ) is not { } workingDir
			|| PwaPaths.ResolveInsideRoot( workingDir, version.name, allowRoot: false ) is not { } targetPath
			|| !File.Exists( targetPath ) )
			return false;
		string? expectedChecksum = VersionFileService.ExpectedChecksum( version );
		return expectedChecksum is null || !Checksums.Matches( targetPath, expectedChecksum );
	}

	public Task<bool> HasConflictingLocalCopyAsync( HpVersion version, CancellationToken token = default )
		=> token.IsCancellationRequested
			? Task.FromCanceled<bool>( token )
			: Task.FromResult( this.HasConflictingLocalCopy( version ) );

	public Task<string> DownloadVersionAsync( HpVersion version, bool toTemp )
		=> DownloadVersionAsync( version, toTemp, CancellationToken.None );

	public async Task<string> DownloadVersionAsync( HpVersion version, bool toTemp, CancellationToken token )
	{
		using IDisposable? operationLease = operationLock?.AcquireOrThrow( "Download Version" );
		if( toTemp )
		{
			string? stagedPath = await StageVersionToTempAsync( version, token ).ConfigureAwait( false );
			return stagedPath is not null ? Path.GetDirectoryName( stagedPath ) ?? "" : "";
		}
		string? targetDir = ResolveWorkingDirectory( version );
		return targetDir is not null && await version.DownloadFileAsync( targetDir, token ).ConfigureAwait( false )
			? targetDir
			: "";
	}

	public VersionMovePlan PlanMove( HpVersion version, bool toTemp )
	{
		string safeName = LocalFileWriter.IsSingleSafeFileName( version.name ) ? version.name : "__invalid__";
		FileInfo temp = new( Path.Combine( TempDirectoryFor( version ), safeName ) );
		string workingDir = ResolveWorkingDirectory( version ) ?? Path.Combine( PdmConstants.TemporaryPath, "__invalid__" );
		FileInfo working = new( Path.Combine( workingDir, safeName ) );
		return toTemp ? new( working, temp, true ) : new( temp, working, false );
	}

	public Task ExecuteMoveAsync( HpVersion version, VersionMovePlan plan )
		=> ExecuteMoveAsync( version, plan, overwriteConflict: false );

	public async Task ExecuteMoveAsync( HpVersion version, VersionMovePlan plan, bool overwriteConflict )
	{
		using IDisposable? operationLease = operationLock?.AcquireOrThrow( "Move Version" );
		if( !LocalFileWriter.IsSingleSafeFileName( version.name )
			|| VersionFileService.HasUnsafeServerPath( version )
			|| ( !plan.ToTemp && ResolveWorkingDirectory( version ) is null ) )
			return;

		string allowedSourceRoot = plan.ToTemp ? PwaPaths.Vault : PdmConstants.TemporaryPath;
		string allowedDestRoot = plan.ToTemp ? PdmConstants.TemporaryPath : PwaPaths.Vault;
		string destinationDir = plan.To.DirectoryName ?? "";
		if( !IsSafePathInRoot( plan.To.FullName, allowedDestRoot, allowRoot: false ) )
			return;

		if( !plan.ToTemp && !overwriteConflict && File.Exists( plan.To.FullName ) && HasConflictingLocalCopy( version ) )
		{
			HackLogger.Warn( nameof( EntryFileService ),
				$"Refused overwriting conflicting local copy '{plan.To.FullName}' while staging version {version.id}." );
			return;
		}

		if( !plan.From.Exists )
		{
			await version.DownloadFileAsync( destinationDir ).ConfigureAwait( false );
			return;
		}
		if( plan.ToTemp && ResolveWorkingDirectory( version ) is null )
			return;

		TryIo( $"copy '{plan.From.FullName}' to '{destinationDir}'", () =>
		{
			string target = !string.IsNullOrWhiteSpace( destinationDir ) && LocalFileWriter.IsSingleSafeFileName( plan.From.Name )
				? Path.Combine( destinationDir, plan.From.Name )
				: "";
			if( target.Length == 0
				|| !IsSafePathInRoot( plan.From.FullName, allowedSourceRoot, allowRoot: false )
				|| !IsSafePathInRoot( destinationDir, allowedDestRoot, allowRoot: true )
				|| !IsSafePathInRoot( target, allowedDestRoot, allowRoot: false ) )
			{
				HackLogger.Warn( nameof( EntryFileService ),
					$"Refused copying '{plan.From.FullName}' to unsafe or symlinked destination '{destinationDir}'" );
				return;
			}
			if( !Directory.Exists( destinationDir ) && !Directory.CreateDirectory( destinationDir ).Exists )
				return;
			string fullTarget = Path.GetFullPath( target );
			string staging = $"{fullTarget}.{Guid.NewGuid():N}.tmp";
			try
			{
				File.Copy( plan.From.FullName, staging, overwrite: true );
				FileOps.ClearReadOnlyIfPresent( fullTarget );
				File.Move( staging, fullTarget, overwrite: true );
			}
			finally
			{
				AtomicFileStore.TryDelete( staging );
			}
		} );

		if( !plan.ToTemp && VersionFileService.ResolveOwnerFlag( version ) is not true )
			FileOps.SetReadOnly( plan.To.FullName, true );
	}

	internal static string TempDirectoryFor( HpVersion version )
		=> PdmPathHelpers.VersionTempDirectory( version );

	internal async Task<string?> StageVersionToTempAsync( HpVersion version, CancellationToken token = default )
	{
		if( !LocalFileWriter.IsSingleSafeFileName( version.name ) || VersionFileService.HasUnsafeServerPath( version ) )
			return null;

		int rootVersionId = version.id ?? 0;
		string targetDir = PdmPathHelpers.VersionTempDirectory( version, rootVersionId );
		string? rootFilePath = PdmPathHelpers.VersionTempFilePath( version, rootVersionId );
		if( rootFilePath is null )
			return null;

		if( rootVersionId > 0 && SwDocumentTypes.IsSolidWorks( version.name ) )
			await StageSolidWorksDependenciesToTempAsync( version, rootVersionId, token ).ConfigureAwait( false );

		if( version.file_contents is null && IsCachedTempCopyUpToDate( version, rootFilePath ) )
			return rootFilePath;

		return await version.DownloadFileAsync( targetDir, token ).ConfigureAwait( false )
			? rootFilePath
			: null;
	}

	private static async Task StageSolidWorksDependenciesToTempAsync(
		HpVersion rootVersion, int rootVersionId, CancellationToken token )
	{
		Result<IReadOnlyList<int>> depsResult = await OdooDependencyQueries
			.GetVersionListAsync( [ rootVersionId ], token ).ConfigureAwait( false );
		if( !depsResult.Ok )
		{
			HackLogger.Warn( nameof( EntryFileService ),
				$"Could not resolve CAD dependencies for version {rootVersionId} ({rootVersion.name}): {depsResult.Error}" );
			return;
		}

		int[] depVersionIds = [ .. depsResult.ValueOr( [] )
			.Where( id => id > 0 && id != rootVersionId )
			.Distinct() ];
		if( depVersionIds.Length == 0 )
			return;

		HpVersion[] depVersions = await OdooVersionQueries.FetchVersionsChunkedAsync(
			depVersionIds, DependencyVersionFields, token: token ).ConfigureAwait( false );
		if( depVersions.Length == 0 )
			return;

		ParallelOptions options = AsyncHelper.ParallelOptions(
			Math.Min( depVersions.Length, OdooRpc.ChunkParallelism ), token );
		await Parallel.ForEachAsync( depVersions, options, async ( dep, ct ) =>
		{
			ct.ThrowIfCancellationRequested();
			if( !LocalFileWriter.IsSingleSafeFileName( dep.name ) || VersionFileService.HasUnsafeServerPath( dep ) )
				return;
			string depDir = PdmPathHelpers.VersionTempDirectory( dep, rootVersionId );
			string? depPath = PdmPathHelpers.VersionTempFilePath( dep, rootVersionId );
			if( depPath is null || IsCachedTempCopyUpToDate( dep, depPath ) )
				return;
			if( !await dep.DownloadFileAsync( depDir, ct ).ConfigureAwait( false ) )
			{
				HackLogger.Warn( nameof( EntryFileService ),
					$"Could not stage CAD dependency version {dep.id} ({dep.name}) into '{depDir}'." );
			}
		} ).ConfigureAwait( false );
	}

	private static bool IsCachedTempCopyUpToDate( HpVersion version, string filePath )
		=> File.Exists( filePath )
			&& VersionFileService.ExpectedChecksum( version ) is { Length: > 0 } expected
			&& Checksums.Matches( filePath, expected );

	private static string? ResolveEntryLocalPath( EntryRow entry )
		=> entry.FullName is null ? null : entry.Id is not ( null or 0 ) ? PwaPaths.ToAbsolute( entry.FullName ) : entry.FullName;

	private static string? ResolveWorkingDirectory( HpVersion version )
	{
		if( version.windows_complete_name is not { Length: > 0 }
			&& version.WinPathway is { Length: > 0 } wp && Path.IsPathFullyQualified( wp ) )
			return !string.IsNullOrWhiteSpace( PwaPaths.Vault )
				&& PwaPaths.IsInsideDirectory( wp, PwaPaths.Vault, allowRoot: true )
				? PwaPaths.NormalizeFull( wp ) : null;
		return version.LocalDirectory();
	}

	private static bool IsSafePathInRoot( string path, string root, bool allowRoot )
		=> PwaPaths.IsInsideDirectory( path, root, allowRoot ) && !PwaPaths.IsReparsePointOrSymlink( path );

	private static void TryIo( string action, Action work )
	{
		try
		{
			work();
		}
		catch( Exception ex ) when(
			ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException or ArgumentException )
		{
			HackLogger.Warn( nameof( EntryFileService ), $"Could not {action}: {ex.Message}", ex );
		}
	}
}