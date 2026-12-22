using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;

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
	Task<IReadOnlyList<string>> OpenEntriesAsync( IEnumerable<EntryRow> entries, EntryOpenMode mode, CancellationToken token = default );
	IReadOnlyList<string> OpenContainingFolders( IEnumerable<EntryRow> entries );
	bool OpenFolder( string path );
	bool OpenFile( string path );
	Task<Result<bool>> OpenLatestRemoteAsync( int entryId, CancellationToken token = default );
	List<FileInfo> FindLocalFiles( string directory, IEnumerable<EntryRow> entries );
	void DeleteFiles( IEnumerable<FileInfo> files );
	int? CountFiles( string directory );
	void DeleteDirectory( string directory );
	Task<HpVersion?> GetVersionAsync( int versionId );
	bool HasConflictingLocalCopy( HpVersion version );
	Task<bool> HasConflictingLocalCopyAsync( HpVersion version, CancellationToken token = default )
		=> Task.Run( () => HasConflictingLocalCopy( version ), token );
	Task<Result<string>> DownloadVersionAsync( HpVersion version, bool toTemp, CancellationToken token = default );
	Result<VersionMovePlan> PlanMove( HpVersion version, bool toTemp );
	Task<Result<bool>> ExecuteMoveAsync( HpVersion version, VersionMovePlan plan, CancellationToken token = default );
}

public sealed class EntryFileService : IEntryFileService
{
	public string? ResolveLocalDirectory( string? nodePath ) => PwaPaths.ToAbsolute( nodePath );

	public async Task<IReadOnlyList<string>> OpenEntriesAsync( IEnumerable<EntryRow> entries, EntryOpenMode mode, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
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
				case EntryOpenTarget.Local when entry.FullName is not null:
					string? localTarget = hasRemoteId ? PwaPaths.ToAbsolute( entry.FullName ) : entry.FullName;
					if( localTarget is null || ( !hasRemoteId && !PwaPaths.IsInside( localTarget ) ) )
						errors.Add( $"refused opening file outside vault: {entry.Name ?? entry.FullName}" );
					else if( !SafeOpenPolicy.CanOpenFile( localTarget, out string safeLocal, out string openErr ) )
						errors.Add( $"can't open {entry.Name ?? localTarget}: {openErr}" );
					else
						localPaths.Add( safeLocal );
					break;
				case EntryOpenTarget.Local:
					errors.Add( $"can't open {entry.Name}: missing local path" );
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
				case EntryOpenTarget.None:
					errors.Add( $"can't open {entry.Name}" );
					break;
			}
		}

		for( int i = 0; i < localPaths.Count; i++ )
		{
			if( !OpenFile( localPaths[ i ] ) )
				errors.Add( $"could not open {Path.GetFileName( localPaths[ i ] )}" );
		}

		if( remoteIds.Count == 1 )
		{
			Result<bool> res = await OpenLatestRemoteAsync( remoteIds[ 0 ], token ).ConfigureAwait( false );
			if( !res.Ok || !res.Value )
				errors.Add( res.Error ?? $"could not open entry {remoteIds[ 0 ]}" );
		}
		else if( remoteIds.Count > 1 )
		{
			int parallelism = Math.Clamp( OdooDefaults.Instance?.ConcurrencySize ?? OdooLookupCache.DefaultConcurrency, 2, 4 );
			string?[] remoteErrors = new string?[ remoteIds.Count ];
			await Parallel.ForEachAsync(
				Enumerable.Range( 0, remoteIds.Count ),
				new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = token },
				async ( idx, ct ) =>
				{
					int id = remoteIds[ idx ];
					Result<bool> res = await OpenLatestRemoteAsync( id, ct ).ConfigureAwait( false );
					if( !res.Ok || !res.Value )
						remoteErrors[ idx ] = res.Error ?? $"could not open entry {id}";
				} ).ConfigureAwait( false );
			for( int i = 0; i < remoteErrors.Length; i++ )
			{
				if( remoteErrors[ i ] is { } err )
					errors.Add( err );
			}
		}
		return errors;
	}

	public async Task<Result<bool>> OpenLatestRemoteAsync( int entryId, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		HpVersion? version = ( await HpEntry.GetRelatedRecordByIdsAsync<HpVersion>(
			[ entryId ], nameof( HpEntry.latest_version_id ), excludedFields: HpVersion.UsualExcludedFields, token: token ).ConfigureAwait( false ) )?.FirstOrDefault();
		if( version is null )
			return Result<bool>.Fail( $"No latest version found for entry {entryId}." );
		if( !LocalFileWriter.IsSingleSafeFileName( version.name ) )
			return Result<bool>.Fail( $"Refused opening unsafe remote file name for entry {entryId}." );

		string tempDir = PdmConstants.TemporaryPath;
		if( !await version.DownloadFileAsync( tempDir, token ).ConfigureAwait( false ) )
			return Result<bool>.Fail( $"Could not download latest version of '{version.name}'." );

		string? targetPath = PwaPaths.ResolveInsideRoot( tempDir, version.name, allowRoot: false );
		if( targetPath is null )
			return Result<bool>.Fail( $"Refused opening '{version.name}' outside temporary folder." );
		if( !SafeOpenPolicy.CanOpenFile( targetPath, out string safePath, out string openError ) )
			return Result<bool>.Fail( $"Refused opening '{version.name}': {openError}" );
		return OpenFile( safePath )
			? Result<bool>.Success( true )
			: Result<bool>.Fail( $"Could not open '{version.name}'." );
	}

	public IReadOnlyList<string> OpenContainingFolders( IEnumerable<EntryRow> entries )
	{
		List<string> errors = [];
		HashSet<string> opened = new( PwaPaths.PathComparer );
		foreach( EntryRow entry in entries )
		{
			try
			{
				bool hasRemoteId = entry.Id is not ( null or 0 );
				string? path = hasRemoteId
					? PwaPaths.ToAbsolute( entry.FullName )
					: entry.FullName;
				if( path is null )
				{
					errors.Add( $"could not resolve folder for {entry.Name ?? "(unknown)"}" );
					continue;
				}
				if( !hasRemoteId && ( !PwaPaths.IsInside( path ) || PwaPaths.IsReparsePointOrSymlink( path ) ) )
				{
					errors.Add( $"refused opening folder outside vault for {entry.Name ?? path}" );
					continue;
				}

				if( File.Exists( path ) && Path.GetDirectoryName( path ) is { Length: > 0 } dir && opened.Add( dir ) )
				{
					if( !OpenFolder( dir ) )
						errors.Add( $"could not open folder '{dir}'" );
				}
			}
			catch( Exception ex )
			{
				HackLogger.Warn( nameof( EntryFileService ), $"Could not open containing folder for '{entry.Name ?? entry.FullName}': {ex.Message}", ex );
				errors.Add( $"could not open folder for {entry.Name ?? entry.FullName}: {ex.Message}" );
			}
		}
		return errors;
	}

	public bool OpenFolder( string path )
	{
		if( !SafeOpenPolicy.CanOpenFolder( path, out string safePath, out string error ) )
		{
			HackLogger.Warn( nameof( EntryFileService ), $"Refused opening folder '{path}': {error}" );
			return false;
		}
		return Directory.Exists( safePath ) && ShellLauncher.OpenFolder( safePath );
	}

	public bool OpenFile( string path )
	{
		if( !SafeOpenPolicy.CanOpenFile( path, out string safePath, out string error ) )
		{
			HackLogger.Warn( nameof( EntryFileService ), $"Refused opening file '{path}': {error}" );
			return false;
		}
		return ShellLauncher.OpenFile( safePath );
	}

	public List<FileInfo> FindLocalFiles( string directory, IEnumerable<EntryRow> entries )
	{
		if( string.IsNullOrWhiteSpace( directory ) || !PwaPaths.IsInsideDirectory( directory, PwaPaths.Vault, allowRoot: true ) )
		{
			HackLogger.Warn( nameof( EntryFileService ), $"Refused enumerating local files outside vault: '{directory}'" );
			return [];
		}
		List<FileInfo> result = entries is ICollection<EntryRow> col ? new( col.Count ) : [];
		foreach( EntryRow entry in entries )
		{
			if( !LocalFileWriter.IsSingleSafeFileName( entry.Name ) )
			{
				HackLogger.Warn( nameof( EntryFileService ), $"Refused unsafe local file name '{entry.Name}'" );
				continue;
			}
			string? resolved = PwaPaths.ResolveInsideRoot( directory, entry.Name, allowRoot: false );
			if( resolved is null || PwaPaths.IsReparsePointOrSymlink( resolved ) )
			{
				HackLogger.Warn( nameof( EntryFileService ), $"Refused local file outside vault or symlink '{entry.Name}' in '{directory}'" );
				continue;
			}
			FileInfo file = new( resolved );
			if( file.Exists )
				result.Add( file );
		}
		return result;
	}

	private static readonly EnumerationOptions RecursiveFileOptions = new()
	{
		RecurseSubdirectories = true,
		IgnoreInaccessible = true,
		AttributesToSkip = FileAttributes.ReparsePoint,
	};

	public void DeleteFiles( IEnumerable<FileInfo> files )
	{
		foreach( FileInfo file in files )
		{
			try
			{
				if( PwaPaths.IsReparsePointOrSymlink( file.FullName ) )
				{
					HackLogger.Warn( nameof( EntryFileService ), $"Refused deleting symlink or reparse point '{file.FullName}'" );
					continue;
				}
				FileOps.ClearReadOnlyIfPresent( file.FullName );
				file.Delete();
			}
			catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException )
			{
				HackLogger.Warn( nameof( EntryFileService ), $"Could not delete '{file.FullName}': {ex.Message}", ex );
			}
		}
	}

	public int? CountFiles( string directory )
	{
		if( string.IsNullOrWhiteSpace( directory ) || PwaPaths.IsReparsePointOrSymlink( directory ) || !Directory.Exists( directory ) )
			return null;
		try
		{
			int count = 0;
			foreach( string _ in Directory.EnumerateFiles( directory, "*", RecursiveFileOptions ) )
				count++;
			return count;
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException )
		{
			HackLogger.Warn( nameof( EntryFileService ), $"Could not count files in '{directory}': {ex.Message}", ex );
			return null;
		}
	}

	public void DeleteDirectory( string directory )
	{
		if( string.IsNullOrWhiteSpace( directory ) || PwaPaths.IsReparsePointOrSymlink( directory ) )
			return;
		try
		{
			FileOps.ClearReadOnlyRecursive( directory );
			Directory.Delete( directory, true );
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException )
		{
			HackLogger.Warn( nameof( EntryFileService ), $"Could not delete directory '{directory}': {ex.Message}", ex );
		}
	}

	private static string? ResolveWorkingDirectory( HpVersion version )
	{
		if( version.windows_complete_name is { Length: > 0 } full )
		{
			string? abs = PwaPaths.ToAbsolute( full );
			return abs is not null && Path.GetDirectoryName( abs ) is { Length: > 0 } dir ? dir : null;
		}
		string vault = PwaPaths.Vault;
		if( string.IsNullOrWhiteSpace( vault ) )
			return null;
		if( version.WinPathway is { Length: > 0 } wp )
		{
			if( Path.IsPathFullyQualified( wp ) )
				return PwaPaths.IsInsideDirectory( wp, vault, allowRoot: true )
					? Path.TrimEndingDirectorySeparator( Path.GetFullPath( wp ) )
					: null;
			string rel = wp
				.Replace( '\\', Path.DirectorySeparatorChar )
				.Replace( '/', Path.DirectorySeparatorChar )
				.TrimStart( Path.DirectorySeparatorChar );
			if( Path.IsPathRooted( rel ) || PwaPaths.ContainsTraversalSegment( rel ) )
				return null;
			return PwaPaths.ResolveRelativeInRoot( vault, rel, matchExistingCase: true, allowRoot: true );
		}
		return PwaPaths.ResolveRelativeInRoot( vault, "", matchExistingCase: true, allowRoot: true );
	}

	public async Task<HpVersion?> GetVersionAsync( int versionId )
	{
		if( versionId is 0 )
			return null;

		HpVersion? version = await HpVersion.GetRecordByIdAsync( versionId, HpVersion.UsualExcludedFields ).ConfigureAwait( false );
		if( version is null )
			return null;

		if( version.checkout_user?.id is null && version.entry_id?.id is int entryId and > 0 )
		{
			HpEntry? parentEntry = await HpEntry.GetRecordByIdAsync(
				entryId,
				includedFields: [ nameof( HpEntry.id ), nameof( HpEntry.checkout_user ) ] ).ConfigureAwait( false );
			if( parentEntry is not null )
				version.IsEntryCheckedOutToCurrentUser = parentEntry.checkout_user?.id is int holder && holder == OdooDefaults.Instance?.OdooId;
		}

		string? resolvedDir = ResolveWorkingDirectory( version );
		if( resolvedDir is null )
			return null;
		version.WinPathway = resolvedDir;
		return version;
	}

	public bool HasConflictingLocalCopy( HpVersion version )
	{
		if( !LocalFileWriter.IsSingleSafeFileName( version.name ) )
			return false;
		string? workingDir = ResolveWorkingDirectory( version );
		if( workingDir is null )
			return false;
		string? targetPath = PwaPaths.ResolveInsideRoot( workingDir, version.name, allowRoot: false );
		if( targetPath is null )
			return false;
		FileInfo file = new( targetPath );
		if( !file.Exists )
			return false;
		string? expectedChecksum = DownloadOperations.ExpectedChecksum( version );
		return expectedChecksum is null || !Checksums.Matches( file.FullName, expectedChecksum );
	}

	public Task<bool> HasConflictingLocalCopyAsync( HpVersion version, CancellationToken token = default )
		=> Task.Run( () => HasConflictingLocalCopy( version ), token );

	internal static string TempDirectoryFor( HpVersion version )
	{
		string relative;
		if( !string.IsNullOrEmpty( version.dir_id?.name ) )
		{
			relative = PwaPaths.ToRelative( version.dir_id.name );
		}
		else if( !string.IsNullOrEmpty( version.windows_complete_name ) )
		{
			relative = PwaPaths.FolderOf( version.windows_complete_name );
		}
		else if( !string.IsNullOrEmpty( version.WinPathway ) )
		{
			string? serverDir = Path.IsPathFullyQualified( version.WinPathway )
				? PwaPaths.ToServerDirectory( version.WinPathway )
				: version.WinPathway;
			relative = PwaPaths.ToRelative( serverDir );
		}
		else
		{
			relative = "";
		}

		if( string.IsNullOrEmpty( relative ) || PwaPaths.ContainsTraversalSegment( relative ) )
			return PdmConstants.TemporaryPath;
		return PwaPaths.ResolveInsideRoot( PdmConstants.TemporaryPath, relative, allowRoot: true )
			?? PdmConstants.TemporaryPath;
	}

	public async Task<Result<string>> DownloadVersionAsync( HpVersion version, bool toTemp, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( !LocalFileWriter.IsSingleSafeFileName( version.name ) )
			return Result<string>.Fail( "Refused downloading version with unsafe file name." );
		if( !toTemp )
		{
			string? workingDir = ResolveWorkingDirectory( version );
			if( workingDir is null )
				return Result<string>.Fail( $"Could not resolve a safe working folder for '{version.name}'." );
			return await version.DownloadFileAsync( workingDir, token ).ConfigureAwait( false )
				? Result<string>.Success( workingDir )
				: Result<string>.Fail( $"Could not download '{version.name}' to working folder." );
		}

		string tempPath = TempDirectoryFor( version );
		if( string.IsNullOrWhiteSpace( tempPath ) || !PwaPaths.IsInsideDirectory( tempPath, PdmConstants.TemporaryPath, allowRoot: true ) )
			return Result<string>.Fail( $"Could not resolve a safe temporary folder for '{version.name}'." );
		return await version.DownloadFileAsync( tempPath, token ).ConfigureAwait( false )
			? Result<string>.Success( tempPath )
			: Result<string>.Fail( $"Could not download '{version.name}' to temporary folder." );
	}

	public Result<VersionMovePlan> PlanMove( HpVersion version, bool toTemp )
	{
		if( !LocalFileWriter.IsSingleSafeFileName( version.name ) )
			return Result<VersionMovePlan>.Fail( "Refused moving version with unsafe file name." );
		string tempDir = TempDirectoryFor( version );
		string? workingDir = ResolveWorkingDirectory( version );
		if( workingDir is null )
			return Result<VersionMovePlan>.Fail( $"Could not resolve a safe working folder for '{version.name}'." );
		string? tempTarget = PwaPaths.ResolveInsideRoot( tempDir, version.name, allowRoot: false );
		if( tempTarget is null || !PwaPaths.IsInsideDirectory( tempTarget, PdmConstants.TemporaryPath, allowRoot: false ) )
			return Result<VersionMovePlan>.Fail( $"Could not resolve a safe temporary path for '{version.name}'." );
		string? workingTarget = PwaPaths.ResolveInsideRoot( workingDir, version.name, allowRoot: false );
		if( workingTarget is null || !PwaPaths.IsInsideDirectory( workingTarget, PwaPaths.Vault, allowRoot: false ) )
			return Result<VersionMovePlan>.Fail( $"Could not resolve a safe working path for '{version.name}'." );
		FileInfo temp = new( tempTarget );
		FileInfo working = new( workingTarget );
		return Result<VersionMovePlan>.Success( toTemp ? new( working, temp, true ) : new( temp, working, false ) );
	}

	public async Task<Result<bool>> ExecuteMoveAsync( HpVersion version, VersionMovePlan plan, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( !LocalFileWriter.IsSingleSafeFileName( version.name ) )
			return Result<bool>.Fail( "Refused moving version with unsafe file name." );
		if( version.windows_complete_name is { Length: > 0 } full && PwaPaths.ToAbsolute( full ) is null )
			return Result<bool>.Fail( $"Refused moving '{version.name}': invalid server path." );
		if( !plan.ToTemp && ResolveWorkingDirectory( version ) is null )
			return Result<bool>.Fail( $"Refused moving '{version.name}': could not resolve a safe working folder." );

		string allowedSourceRoot = plan.ToTemp ? PwaPaths.Vault : PdmConstants.TemporaryPath;
		string allowedDestRoot = plan.ToTemp ? PdmConstants.TemporaryPath : PwaPaths.Vault;
		string destinationDir = plan.To.DirectoryName ?? "";
		if( !PwaPaths.IsInsideDirectory( plan.To.FullName, allowedDestRoot, allowRoot: false )
			|| PwaPaths.IsReparsePointOrSymlink( plan.To.FullName ) )
			return Result<bool>.Fail( $"Refused moving '{version.name}' to unsafe or symlinked destination." );

		if( plan.From.Exists )
		{
			if( plan.ToTemp && ResolveWorkingDirectory( version ) is null )
				return Result<bool>.Fail( $"Refused moving '{version.name}': could not resolve a safe working folder." );
			Result<bool> moved = MoveFile( plan.From, destinationDir, allowedSourceRoot, allowedDestRoot );
			if( !moved.Ok || !moved.Value )
				return moved;
			if( !plan.ToTemp )
			{
				bool isOwner = version.IsEntryCheckedOutToCurrentUser
					?? ( version.checkout_user?.id is int holder && holder == OdooDefaults.Instance?.OdooId );
				if( !isOwner )
					CheckoutOperations.SetLocalReadOnly( plan.To.FullName, true );
			}
			return Result<bool>.Success( true );
		}

		return await version.DownloadFileAsync( destinationDir, token ).ConfigureAwait( false )
			? Result<bool>.Success( true )
			: Result<bool>.Fail( $"Could not download '{version.name}' to destination folder." );
	}

	private static Result<bool> MoveFile( FileInfo source, string destinationDir, string allowedSourceRoot, string allowedDestRoot )
	{
		try
		{
			if( !LocalFileWriter.IsSingleSafeFileName( source.Name )
				|| string.IsNullOrWhiteSpace( destinationDir )
				|| !PwaPaths.IsInsideDirectory( source.FullName, allowedSourceRoot, allowRoot: false )
				|| PwaPaths.IsReparsePointOrSymlink( source.FullName )
				|| !PwaPaths.IsInsideDirectory( destinationDir, allowedDestRoot, allowRoot: true )
				|| PwaPaths.IsReparsePointOrSymlink( destinationDir ) )
			{
				HackLogger.Warn( nameof( EntryFileService ), $"Refused moving '{source.FullName}' to unsafe or symlinked destination '{destinationDir}'" );
				return Result<bool>.Fail( $"Refused moving '{source.Name}' to unsafe or symlinked destination." );
			}
			string rawTarget = Path.Combine( destinationDir, source.Name );
			if( !PwaPaths.IsInsideDirectory( rawTarget, allowedDestRoot, allowRoot: false )
				|| PwaPaths.IsReparsePointOrSymlink( rawTarget ) )
			{
				HackLogger.Warn( nameof( EntryFileService ), $"Refused moving '{source.FullName}' outside allowed root '{allowedDestRoot}'" );
				return Result<bool>.Fail( $"Refused moving '{source.Name}' outside allowed directory." );
			}
			if( !Directory.Exists( destinationDir ) && !Directory.CreateDirectory( destinationDir ).Exists )
				return Result<bool>.Fail( $"Could not create destination directory '{destinationDir}'." );
			string target = Path.GetFullPath( rawTarget );
			FileOps.ClearReadOnlyIfPresent( target );
			File.Move( source.FullName, target, overwrite: true );
			return Result<bool>.Success( true );
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or ArgumentException )
		{
			HackLogger.Warn( nameof( EntryFileService ), $"Could not move '{source.FullName}' to '{destinationDir}': {ex.Message}", ex );
			return Result<bool>.Fail( $"Could not move '{source.Name}': {ex.Message}" );
		}
	}
}
