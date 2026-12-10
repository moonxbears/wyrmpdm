using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.SolidWorks;
using HackPDM.Core.SolidWorks.Format;

namespace HackPDM.Core.Ops;

/// <summary>Reference to either an existing <c>hp.directory</c> or an atomically staged <c>hp.record.staged</c> directory row.</summary>
internal readonly record struct StagedDirectoryRef( int DirectoryId, bool IsStaged, bool IsSandboxed = false );

/// <summary>Structured outcome for SolidWorks metadata/relationship staging validation.</summary>
internal readonly record struct MetadataStageResult( bool Ok, HackResult FailureReason = HackResult.Clean, string? Error = null );

/// <summary>Builds and stages directory, entry, version, dependency relationship, and SolidWorks property records.</summary>
internal static class OpCommitStaging
{
	internal const string UploadSource = "__upload_source";
	internal const string UploadChecksum = "__upload_sha1";
	internal const string InternalDirStagedKey = "__internal__dir_staged";
	internal const string DirStagedIdKey = "dir_staged_id";
	internal const string InternalParentStagedKey = "__internal__parent_staged";
	internal const string InternalParentExistingKey = "__internal__parent_existing";
	internal const string ParentStagedIdKey = "parent_staged_id";

	internal static async Task<StagedDirectoryRef> StageMissingDirectoriesAsync(
		IReadOnlyList<string> segments,
		HpPDMCommit commit,
		Dictionary<string, StagedDirectoryRef>? cache = null,
		CancellationToken token = default,
		OperationPauseController? pause = null )
	{
		List<string> path = [ PwaPaths.Root, .. segments ];
		string fullKey = PrefixKey( path, path.Count - 1 );
		if( TryGetCachedDirectory( cache, fullKey, out StagedDirectoryRef cachedFull ) )
			return cachedFull;

		int startIndex = 0;
		StagedDirectoryRef parentRef = default;
		bool haveParent = false;

		if( cache is not null )
		{
			for( int i = path.Count - 2; i >= 0; i-- )
			{
				if( TryGetCachedDirectory( cache, PrefixKey( path, i ), out StagedDirectoryRef prefixRef ) && prefixRef.IsStaged )
				{
					parentRef = prefixRef;
					startIndex = i + 1;
					haveParent = true;
					break;
				}
			}
		}

		if( !haveParent )
		{
			LastAvailableDirectory last = ( await OperationPauseController.RunScopedAsync(
				pause, () => HpDirectory.LastAvailableDirectory( path, token ), token ).ConfigureAwait( false ) ).Unwrap();
			int existingIndex = Math.Clamp( last.Index, 0, path.Count - 1 );
			parentRef = new StagedDirectoryRef( last.DirectoryId, IsStaged: false );
			CacheDirectory( cache, PrefixKey( path, existingIndex ), parentRef );
			startIndex = existingIndex + 1;
		}

		if( startIndex >= path.Count )
			return parentRef;

		if( commit.id is not int commitId || commitId <= 0 )
		{
			HpDirectory[]? eager = await OperationPauseController.RunScopedAsync(
				pause, () => HpDirectory.CreateNew( segments, token ), token ).ConfigureAwait( false );
			HpDirectory lastDir = eager?.LastOrDefault()
				?? throw new InvalidOperationException( $"{HpDirectory.ModelName} didn't create any records" );
			StagedDirectoryRef eagerRef = new( lastDir.id ?? 0, IsStaged: false, IsSandboxed: lastDir.sandboxed is true );
			CacheDirectory( cache, fullKey, eagerRef );
			return eagerRef;
		}

		Many2One? defaultCategory = OdooDefaults.Instance.Lookups.HpCategories?.Any( static c => c.id == 1 ) is true ? 1 : null;
		for( int i = startIndex; i < path.Count; i++ )
		{
			token.ThrowIfCancellationRequested();
			string prefixKey = PrefixKey( path, i );
			if( TryGetCachedDirectory( cache, prefixKey, out StagedDirectoryRef alreadyStaged ) )
			{
				parentRef = alreadyStaged;
				continue;
			}

			HpDirectory missing = new()
			{
				name = path[ i ],
				parent_id = parentRef.DirectoryId,
				sandboxed = false,
				deleted = false,
				default_cat = defaultCategory,
				commit_id = new Many2One { id = commitId },
			};
			HpRecordStaged stagedDir = missing.PreStageRec( false )
				?? throw new InvalidOperationException( $"directory '{path[ i ]}' could not be prepared for staging" );
			stagedDir.payload ??= [];
			if( parentRef.IsStaged )
			{
				stagedDir.payload[ InternalParentStagedKey ] = true;
				stagedDir.payload[ ParentStagedIdKey ] = parentRef.DirectoryId;
			}
			else
			{
				stagedDir.payload[ InternalParentExistingKey ] = true;
			}

			int stagedId = await OperationPauseController.RunScopedAsync(
				pause, () => stagedDir.CreateAsync( token: token ), token ).ConfigureAwait( false );
			if( stagedId <= 0 )
				throw new InvalidOperationException( $"directory '{path[ i ]}' could not be staged: {stagedDir.LastError}" );

			parentRef = new StagedDirectoryRef( stagedId, IsStaged: true );
			CacheDirectory( cache, prefixKey, parentRef );
		}

		return parentRef;
	}

	public static HpEntry? NewEntry( HackFile hack, int dirId, HpPDMCommit? commit = null, bool isStagedDirectory = false )
	{
		HpType? type = TypeOf( hack, out bool restricted );
		if( restricted )
			return null;

		HpEntry entry = new()
		{
			commit_id = new Many2One { id = commit?.id },
			name = hack.Name,
			deleted = false,
			dir_id = dirId,
			windows_complete_name = PdmPathHelpers.ServerWindowsName( hack ),
			returnType = EntryReturnType.Staged,
			cat_id = type?.cat_id?.id,
			type_id = type?.id,
		};
		if( isStagedDirectory )
		{
			entry.HashedValues[ InternalDirStagedKey ] = true;
			entry.HashedValues[ DirStagedIdKey ] = dirId;
		}
		return entry;
	}

	public static async Task<HpEntry?> FindRemoteEntryAsync( HpEntry entry, CancellationToken token = default )
	{
		OdooDomain domain = OdooDomain
			.Where( nameof( HpEntry.name ), Operators.ILikeEqual, PwaPaths.EscapeLikeLiteral( entry.name ?? "" ) )
			.And( nameof( HpEntry.dir_id ), entry.dir_id?.id );
		Result<HpEntry[]> res = await Repository<HpEntry>.SearchReadAsync( domain, token: token ).ConfigureAwait( false );
		if( !res.Ok )
			throw new OdooException( $"Could not look up remote entry '{entry.name}': {res.Error}" );

		HpEntry? found = res.Value?.FirstOrDefault( static e => e.deleted is not true ) ?? res.Value?.FirstOrDefault();
		if( found?.deleted is true )
			throw new InvalidOperationException( $"Entry '{entry.name}' already exists on the server as deleted (Dt)." );
		if( found is { id: not 0 } )
			found.returnType = EntryReturnType.GotExisting;
		return found;
	}

	public static async Task<HpRecordStaged?> StageEntryAsync( HpEntry entry, CancellationToken token = default )
	{
		HpRecordStaged? staged = entry.PreStageRec( false );
		if( staged is not null )
		{
			CopyStagedDirectoryMarkers( entry.HashedValues, staged.payload );
			await staged.CreateAsync( token: token ).ConfigureAwait( false );
			entry.LastError = staged.LastError;
		}
		entry.returnType = staged?.id is null or 0 ? EntryReturnType.Failed : EntryReturnType.Staged;
		return staged;
	}

	internal static HpVersion? PrepareVersion(
		HackFile hack, HpEntry entry, int commitId, byte[]? preReadPreview = null, bool hasPreReadPreview = false )
		=> NewVersion( hack, entry.id, entry.dir_id, entry.windows_complete_name,
			(Many2One?)commitId, preReadPreview, hasPreReadPreview, stagedDirMarkers: null );

	internal static HpVersion? PrepareVersion(
		HackFile hack, HpRecordStaged stagedEntry, byte[]? preReadPreview = null, bool hasPreReadPreview = false )
		=> NewVersion(
			hack, stagedEntry.id,
			stagedEntry.payload?.GetValueOrDefault( nameof( HpEntry.dir_id ) ) as int?,
			stagedEntry.payload?.GetValueOrDefault( nameof( HpEntry.windows_complete_name ) ) as string,
			stagedEntry.commit_id, preReadPreview, hasPreReadPreview, stagedEntry.payload );

	internal static async Task<HpRecordStaged?> StageVersionAsync(
		HpVersion? version, bool existingEntry, Action<string>? reportError, Action<long>? onBytesUploaded,
		CancellationToken token = default, OperationPauseController? pause = null )
	{
		if( version is null )
			return null;
		await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );
		token.ThrowIfCancellationRequested();
		if( existingEntry )
			version.HashedValues[ "__internal__existing" ] = true;

		int? uploadId = null;
		if( version.HashedValues.GetValueOrDefault( UploadSource ) is string path )
		{
			string? precomputedSha1 = version.HashedValues.GetValueOrDefault( UploadChecksum ) as string;
			Result<int> uploaded = await ContentTransfer
				.UploadFileAsync( path, token, onBytesUploaded, precomputedSha1, pause ).ConfigureAwait( false );
			if( !uploaded.Ok )
			{
				version.LastError = uploaded.Error;
				reportError?.Invoke( $"upload of {Path.GetFileName( path )} failed: {uploaded.Error}" );
				return null;
			}
			uploadId = uploaded.Value;
		}

		await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );
		HpRecordStaged? staged = version.PreStageRec();
		int inlineBytes = version.file_contents?.Length ?? 0;
		version.file_contents = null;
		if( staged is null )
			return null;
		if( uploadId is { } id )
			staged.payload![ "upload_id" ] = id;
		CopyStagedDirectoryMarkers( version.HashedValues, staged.payload );

		staged.CreateTimeoutMs = ContentTransfer.TimeoutMs( inlineBytes );
		await OperationPauseController.RunScopedAsync( pause, () => staged.CreateAsync( token: token ), token )
			.ConfigureAwait( false );
		staged.payload?.Remove( nameof( HpVersion.file_contents ) );
		version.LastError = staged.LastError;
		if( staged.id is not null and not 0 )
		{
			if( uploadId is null && inlineBytes > 0 )
				onBytesUploaded?.Invoke( inlineBytes );
			return staged;
		}
		reportError?.Invoke( $"the server refused the version: {staged.LastError}" );
		return null;
	}

	internal static MetadataStageResult ValidateSwMetadataRead( string? fileName, string? readError, bool ignoreReadErrors )
	{
		if( string.IsNullOrEmpty( readError ) )
			return new MetadataStageResult( Ok: true );
		if( ignoreReadErrors )
			return new MetadataStageResult( Ok: true, Error: readError );
		return new MetadataStageResult(
			Ok: false,
			FailureReason: HackResult.CorruptDepFile,
			Error: $"{fileName}: SolidWorks metadata read failed ({readError}); aborting commit (pass ignoreReadErrors to override)." );
	}

	internal static async Task<bool> StageMetadataAsync(
		HpRecordStaged version, List<string[]>? preReadDependencies, List<SwFileReader.SwProperty>? preReadProperties,
		SwReferenceResolver? sharedResolver = null, CancellationToken token = default )
		=> ( await StageMetadataDetailedAsync(
			version, preReadDependencies, preReadProperties, sharedResolver, sandboxedDirectoryPaths: null, token )
			.ConfigureAwait( false ) ).Ok;

	internal static async Task<MetadataStageResult> StageMetadataDetailedAsync(
		HpRecordStaged version,
		List<string[]>? preReadDependencies,
		List<SwFileReader.SwProperty>? preReadProperties,
		SwReferenceResolver? sharedResolver = null,
		IReadOnlyList<string>? sandboxedDirectoryPaths = null,
		CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( SolidWorksFileOf( version ) is not { } file )
			return new MetadataStageResult( Ok: true );

		(List<HpRecordStaged>? rels, MetadataStageResult relCheck) = BuildRelationshipRows(
			version, file, preReadDependencies, sharedResolver, sandboxedDirectoryPaths, token );
		if( !relCheck.Ok || rels is null )
			return relCheck;

		List<HpRecordStaged>? props = BuildPropertyRows( version, file, preReadProperties );
		if( props is null )
			return new MetadataStageResult( Ok: false, HackResult.CorruptDepFile, $"Unable to stage properties for '{Path.GetFileName( file )}'." );

		if( rels.Count == 0 && props.Count == 0 )
			return new MetadataStageResult( Ok: true );
		List<HpRecordStaged> combined = rels.Count == 0 ? props : props.Count == 0 ? rels : [ .. rels, .. props ];
		if( await HpRecordStaged.MultiCreateAsync( combined, token: token ).ConfigureAwait( false ) is { Ok: false } failed )
		{
			HackLogger.Error( nameof( OpCommitStaging ), $"Unable to stage relationships/properties: {failed.Error}" );
			return new MetadataStageResult( Ok: false, HackResult.PropogatedFailure, $"Unable to stage relationships/properties: {failed.Error}" );
		}
		return new MetadataStageResult( Ok: true );
	}

	private static (List<HpRecordStaged>? Rows, MetadataStageResult Status) BuildRelationshipRows(
		HpRecordStaged version, string file, List<string[]>? preReadDependencies,
		SwReferenceResolver? sharedResolver, IReadOnlyList<string>? sandboxedDirectoryPaths, CancellationToken token )
	{
		try
		{
			SwReferenceResolver resolver = sharedResolver ?? new( HackDefaults.Instance?.PwaPathAbsolute );
			List<SwDependencies.Reference> references;
			if( preReadDependencies is not null )
			{
				references = new List<SwDependencies.Reference>( preReadDependencies.Count );
				for( int i = 0; i < preReadDependencies.Count; i++ )
				{
					token.ThrowIfCancellationRequested();
					string stored = preReadDependencies[ i ][ 1 ];
					SwReferenceResolution resolved = resolver.ResolveDetailed( stored, file, token );
					references.Add( new SwDependencies.Reference( stored, resolved ) );
				}
			}
			else
			{
				references = SwDependencies.Of( file, resolver, token );
			}

			bool enforceSandbox = OdooDefaults.Instance.Lookups.IsSandboxIsolationEnforced
				&& sandboxedDirectoryPaths is { Count: > 0 };
			List<HpRecordStaged> rows = new( references.Count );
			foreach( SwDependencies.Reference reference in references )
			{
				token.ThrowIfCancellationRequested();
				if( reference.IsAmbiguous
					|| ( reference.Tier == ResolutionTier.VaultSearch && ( reference.Local is null || reference.SharedParentFolders < 1 ) ) )
				{
					string candidates = reference.AmbiguousCandidates is { Count: > 0 } c
						? string.Join( ", ", c )
						: "no shared parent folders";
					string msg = $"AmbiguousReference: cannot stage unconfirmed Tier-4 reference '{reference.Stored}' in '{Path.GetFileName( file )}' ({candidates}).";
					HackLogger.Warn( nameof( OpCommitStaging ), msg );
					return ( null, new MetadataStageResult( Ok: false, HackResult.MissingDepFile, msg ) );
				}

				if( enforceSandbox
					&& reference.Local is { Length: > 0 } localChild
					&& DependencyScanner.IsSandboxedDependencyViolation( file, localChild, sandboxedDirectoryPaths ) )
				{
					string msg = $"SandboxedDependency: non-sandboxed '{Path.GetFileName( file )}' cannot reference sandboxed dependency '{Path.GetFileName( localChild )}'.";
					HackLogger.Warn( nameof( OpCommitStaging ), msg );
					return ( null, new MetadataStageResult( Ok: false, HackResult.SandboxedDependency, msg ) );
				}

				string path = reference.Local ?? reference.Stored;
				rows.Add( new HpRecordStaged
				{
					commit_id = version.commit_id,
					committing_id = version.commit_id,
					target_model = HpVersionRelationship.ModelName,
					payload = new Dictionary<string, object?>
					{
						[ "path" ] = path,
						[ nameof( HpVersion.windows_complete_name ) ] = PwaPaths.ToServerName( path ),
						[ "version" ] = new Dictionary<string, object?>
						{
							[ nameof( HpVersion.name ) ] = version.payload?.GetValueOrDefault( nameof( HpVersion.name ) ),
							[ nameof( HpVersion.entry_id ) ] = version.payload?.GetValueOrDefault( nameof( HpVersion.entry_id ) ),
							[ "version_staged_id" ] = version.id,
						},
					},
				} );
			}
			return ( rows, new MetadataStageResult( Ok: true ) );
		}
		catch( OperationCanceledException )
		{
			throw;
		}
		catch( Exception e )
		{
			HackLogger.Error( nameof( OpCommitStaging ), $"Unable to create relationships: {e.Message}", e );
			return ( null, new MetadataStageResult( Ok: false, HackResult.CorruptDepFile, $"Unable to create relationships: {e.Message}" ) );
		}
	}

	private static List<HpRecordStaged>? BuildPropertyRows(
		HpRecordStaged version, string file, List<SwFileReader.SwProperty>? preReadProperties )
	{
		List<HpRecordStaged> rows = [];
		try
		{
			int versionId = version.id is int id and not 0 ? id : throw new ArgumentException( "version id not defined" );
			IEnumerable<(string Config, string Name, string Type, object? Value)> source = preReadProperties is not null
				? preReadProperties.Select( static p => ( p.Configuration, p.Name, p.Type, (object?)p.Value ) )
				: ( SolidWorksUtil.DocMgr?.GetProperties( file ) ?? [] )
					.Select( static p => ( p.Item1, p.Item2, p.Item3, (object?)p.Item4 ) );

			foreach( (string config, string name, string type, object? value) in source )
			{
				if( HpVersionProperty.FromSwProperty( config, name, type, value, versionId, version.commit_id )
					?.PreStageRec( false ) is { } staged )
					rows.Add( staged );
			}
			return rows;
		}
		catch( Exception e )
		{
			HackLogger.Error( nameof( OpCommitStaging ),
				$"Unable to create properties for staged version {version.id}: {e.Message}", e );
			return null;
		}
	}

	private static HpVersion? NewVersion(
		HackFile hack, Many2One? entryId, Many2One? dirId, string? serverName,
		Many2One? commit, byte[]? preReadPreview, bool hasPreReadPreview,
		Dictionary<string, object?>? stagedDirMarkers )
	{
		TypeOf( hack, out bool restricted );
		if( restricted )
			return null;

		string? uploadFrom = hack.FileContents is null && LargeFileOnDisk( hack ) ? hack.FullPath : null;
		byte[]? contents = uploadFrom is null ? hack.FileContents ?? ReadContents( hack ) : null;
		if( contents is null && uploadFrom is null )
			return null;

		HpVersion version = new()
		{
			name = hack.Name,
			dir_id = dirId,
			entry_id = entryId,
			file_ext = hack.TypeExt is { Length: > 1 } ext ? ext[ 1.. ].ToLowerInvariant() : "",
			WinPathway = serverName,
			node_id = OdooDefaults.Instance.Lookups.MyNode?.id,
			file_contents = contents,
			preview_image = hasPreReadPreview ? preReadPreview : PreviewOf( hack ),
			commit_id = commit,
			HashedValues = { [ nameof( HpVersion.windows_complete_name ) ] = serverName },
		};
		CopyStagedDirectoryMarkers( stagedDirMarkers, version.HashedValues );
		if( uploadFrom is not null )
		{
			version.HashedValues[ UploadSource ] = uploadFrom;
			if( hack.Checksum is { Length: 40 } sha1 )
				version.HashedValues[ UploadChecksum ] = sha1;
		}
		return version;
	}

	private static void CopyStagedDirectoryMarkers(
		Dictionary<string, object?>? source, Dictionary<string, object?>? target )
	{
		if( source is null || target is null )
			return;
		if( source.TryGetValue( InternalDirStagedKey, out object? isStaged ) && isStaged is true )
		{
			target[ InternalDirStagedKey ] = true;
			if( source.TryGetValue( DirStagedIdKey, out object? stagedId ) && stagedId is not null )
				target[ DirStagedIdKey ] = stagedId;
		}
	}

	private static string PrefixKey( List<string> path, int inclusiveEnd )
		=> inclusiveEnd == 0 ? path[ 0 ] : string.Join( PwaPaths.NameSeparator, path.GetRange( 0, inclusiveEnd + 1 ) );

	private static bool TryGetCachedDirectory(
		Dictionary<string, StagedDirectoryRef>? cache, string key, out StagedDirectoryRef value )
	{
		if( cache is null )
		{
			value = default;
			return false;
		}
		lock( cache )
			return cache.TryGetValue( key, out value );
	}

	private static void CacheDirectory(
		Dictionary<string, StagedDirectoryRef>? cache, string key, StagedDirectoryRef value )
	{
		if( cache is null )
			return;
		lock( cache )
			cache[ key ] = value;
	}

	private static bool LargeFileOnDisk( HackFile hack )
	{
		try
		{
			return hack.FullPath is { Length: > 0 } path
				&& new FileInfo( path ) is { Exists: true } info && ContentTransfer.IsLarge( info.Length );
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException )
		{
			return false;
		}
	}

	private static byte[]? ReadContents( HackFile hack )
	{
		try
		{
			return File.ReadAllBytes( hack.FullPath ?? "" );
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException )
		{
			HackLogger.Error( nameof( OpCommitStaging ), $"Failed reading '{hack.FullPath}': {ex.Message}", ex );
			return null;
		}
	}

	private static byte[]? PreviewOf( HackFile hack )
	{
		if( hack.FullPath is not { } path || !SwDocumentTypes.IsSolidWorks( path ) )
			return null;
		try
		{
			return SolidWorksUtil.DocMgr?.GetPreviewPng( path );
		}
		catch( Exception ex )
		{
			HackLogger.Debug( nameof( OpCommitStaging ), $"No preview extracted for '{path}': {ex.Message}", ex );
			return null;
		}
	}

	internal static HpType? TypeOf( HackFile hack, out bool restricted )
	{
		OdooLookupCache lookups = OdooDefaults.Instance.Lookups;
		string? fileName = !string.IsNullOrEmpty( hack.Name ) ? hack.Name : hack.FullPath;
		bool known = lookups.TryResolveType( fileName, out HpType? type );
		restricted = lookups.RestrictTypes is true && !lookups.IsCurrentUserPdmAdmin && !known;
		return type;
	}

	private static string? SolidWorksFileOf( HpRecordStaged? version )
	{
		string? ext = version?.payload?.GetValueOrDefault( nameof( HpVersion.file_ext ) )?.ToString();
		if( version is null || !SwDocumentTypes.IsSolidWorksExtension( ext ) )
			return null;
		string serverName = version.HashedValues.GetValueOrDefault( nameof( HpVersion.windows_complete_name ) ) as string
			?? throw new ArgumentException( $"staged version {version.id} has no path" );
		return PwaPaths.ToAbsolute( serverName );
	}
}
