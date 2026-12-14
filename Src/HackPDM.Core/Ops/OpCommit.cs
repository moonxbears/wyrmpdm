using System.Collections.Concurrent;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.SolidWorks;
using HackPDM.Core.SolidWorks.Format;

namespace HackPDM.Core.Ops;

/// <summary>Typed request executed by <see cref="OpCommit"/>.</summary>
internal sealed record OpCommitRequest(
	IReadOnlyList<string> LocalPaths,
	bool SkipBrokenDependencies = false,
	bool IgnoreReadErrors = false,
	string? Comment = null,
	IDocumentParserRegistry? DocumentParsers = null );

/// <summary>Prepared commit state carried across Prep, Execute, Finish, and Rollback phases.</summary>
internal sealed class OpCommitPlan(
	SwReferenceResolver sharedResolver,
	IDocumentParserRegistry documentParsers,
	IReadOnlyList<string> sandboxedRoots,
	HackFile[] collectedFiles,
	List<PdmItemError> scanErrors,
	bool ignoreReadErrors,
	string? comment,
	OpCommitOutcome? shortCircuitOutcome = null )
{
	public SwReferenceResolver SharedResolver { get; } = sharedResolver;
	public IDocumentParserRegistry DocumentParsers { get; } = documentParsers;
	public IReadOnlyList<string> SandboxedRoots { get; } = sandboxedRoots;
	public HackFile[] CollectedFiles { get; } = collectedFiles;
	public List<PdmItemError> ScanErrors { get; } = scanErrors;
	public bool IgnoreReadErrors { get; } = ignoreReadErrors;
	public string? Comment { get; } = comment;
	public OpCommitOutcome? ShortCircuitOutcome { get; } = shortCircuitOutcome;
	public HpPDMCommit? ActiveCommit { get; set; }
	public bool Committed { get; set; }
	public bool Cleared { get; set; }
}

/// <summary>Intermediate server execution result finalized by <see cref="OpCommit.FinishAsync"/>.</summary>
internal sealed record OpCommitExecution(
	OpCommitPlan Plan,
	OpCommitOutcome? EarlyOutcome,
	(HackFile File, bool InOdoo)[] Staged,
	HpEntry[] Unchanged,
	List<int> ExistingEntryIds,
	ConcurrentBag<int> StagedEntryIds,
	ConcurrentBag<int> StagedVersionIds,
	List<PdmItemError> AllErrors );

/// <summary>Structured per-item outcome returned by <see cref="OpCommit"/>.</summary>
internal sealed record OpCommitOutcome(
	IReadOnlyList<int> CommittedEntryIds,
	IReadOnlyList<int> CreatedVersionIds,
	int FailedCount,
	IReadOnlyList<PdmItemError> ItemErrors,
	bool CompletedWithoutErrors );

/// <summary>Filters commit candidates, stages missing server directories atomically, stages records, and commits atomically.</summary>
internal sealed class OpCommit : IOp<OpCommitRequest, OpCommitPlan, OpCommitExecution, OpCommitOutcome>
{
	public static OpCommit Instance { get; } = new();

	private const int LookupChunkSize = 50;
	private const int VersionChunkSize = 200;
	private static readonly string[] EntryLookupFields =
	[
		nameof( HpEntry.id ), nameof( HpEntry.name ), nameof( HpEntry.dir_id ), nameof( HpEntry.deleted ),
		nameof( HpEntry.checkout_user ), nameof( HpEntry.checkout_node ), nameof( HpEntry.latest_version_id ),
		nameof( HpEntry.windows_complete_name ),
	];
	private static readonly string[] ChecksumOnlyFields = [ nameof( HpVersion.checksum ), nameof( HpVersion.file_size ) ];

	private readonly record struct SwCommitMetadata(
		byte[]? Preview, bool HasPreview, List<string[]>? Deps,
		List<SwFileReader.SwProperty>? Properties, string? Error );

	private sealed record SegmentCommitResult(
		HackFile[] LocalOnly,
		HackFile[] RemoteExisting,
		HpEntry[] UnchangedCheckedOut,
		Dictionary<string, HpEntry> RemoteByServerName,
		List<PdmItemError> ItemErrors );

	public static string[] DirectorySegments( HackFile hack )
	{
		return PdmPathHelpers.DirectorySegments( hack );
	}

	public static async Task<HpDirectory?> CreateDirectoriesAsync( HackFile? hack, CancellationToken token = default )
	{
		if( hack is null )
			return null;
		HpDirectory[]? dirs = await HpDirectory.CreateNew( PdmPathHelpers.DirectorySegments( hack ), token ).ConfigureAwait( false );
		return dirs?.LastOrDefault()
			?? throw new InvalidOperationException( $"{HpDirectory.ModelName} didn't create any records" );
	}

	public async ValueTask<OpCommitPlan> PrepAsync( OpCommitRequest request, OpContext context )
	{
		ArgumentNullException.ThrowIfNull( request );
		ArgumentNullException.ThrowIfNull( context );
		context.Token.ThrowIfCancellationRequested();

		IDocumentParserRegistry parsers = request.DocumentParsers ?? DocumentParserRegistry.Default;
		SwReferenceResolver sharedResolver = new( HackDefaults.Instance?.PwaPathAbsolute );
		sharedResolver.InvalidateIndex();

		if( request.LocalPaths.Count == 0 ) {
			return new OpCommitPlan(
				sharedResolver, parsers, [], [], [], request.IgnoreReadErrors, request.Comment,
				new OpCommitOutcome( [], [], 0, [], CompletedWithoutErrors: true ) );
		}

		bool mayContainParsable = request.LocalPaths.Any( p =>
			!string.IsNullOrWhiteSpace( p ) && ( Directory.Exists( p ) || DependencyScanner.IsParsable( p, parsers ) ) );
		IReadOnlyList<string> sandboxedRoots = mayContainParsable
			? await DependencyScanner.FetchSandboxedDirectoryPathsAsync( context.Token ).ConfigureAwait( false )
			: [];
		Func<string, bool>? isSandboxed = DependencyScanner.BuildSandboxPredicate( sandboxedRoots );

		HashSet<HackFile> collected = [];
		List<BrokenDependency> brokenDeps = [];
		List<PdmItemError> scanErrors = [];

		foreach( string rawPath in request.LocalPaths ) {
			context.Token.ThrowIfCancellationRequested();
			if( string.IsNullOrWhiteSpace( rawPath ) )
				continue;
			if( !PwaPaths.IsInside( rawPath ) ) {
				string msg = $"Path '{rawPath}' is outside the local workspace.";
				context.Log( StatusMessage.ERROR, msg );
				scanErrors.Add( new PdmItemError( rawPath, PdmErrorCode.ValidationFailed, msg, Path.GetFileName( rawPath ) ) );
				continue;
			}
			if( Directory.Exists( rawPath ) ) {
				(List<HackFile> folderFiles, List<BrokenDependency> folderBroken) =
					await DependencyScanner.ScanFolderAsync( rawPath, sharedResolver, isSandboxed, context.Token, parsers )
						.ConfigureAwait( false );
				foreach( HackFile f in folderFiles )
					collected.Add( f );
				brokenDeps.AddRange( folderBroken );
			} else if( HackFile.GetFromPath( rawPath, computeChecksum: false ) is { Exists: true } hf ) {
				if( EntryStatusResolver.IsFilteredName( hf.Name ) )
					continue;
				if( DependencyScanner.IsParsable( hf.FullPath, parsers ) ) {
					(bool ok, List<HackFile> depFiles, List<BrokenDependency> depBroken) =
						await DependencyScanner.ScanSingleAsync( hf, sharedResolver, isSandboxed, context.Token, parsers )
							.ConfigureAwait( false );
					if( ok ) {
						foreach( HackFile f in depFiles )
							collected.Add( f );
					} else {
						brokenDeps.AddRange( depBroken );
					}
				} else {
					collected.Add( hf );
				}
			} else {
				string msg = $"Local path '{rawPath}' does not exist.";
				context.Log( StatusMessage.ERROR, msg );
				scanErrors.Add( new PdmItemError( rawPath, PdmErrorCode.NotFound, msg, Path.GetFileName( rawPath ) ) );
			}
		}

		if( brokenDeps.Count > 0 ) {
			if( !request.SkipBrokenDependencies ) {
				foreach( BrokenDependency b in brokenDeps ) {
					string msg = DependencyScanner.FormatBrokenDependencyMessage( b );
					context.Log( StatusMessage.ERROR, msg );
					scanErrors.Add( new PdmItemError(
						b.FullPath ?? "",
						PdmErrorCode.ValidationFailed,
						msg,
						Path.GetFileName( b.FullPath ) ) );
				}
				return new OpCommitPlan(
					sharedResolver, parsers, sandboxedRoots, [], scanErrors, request.IgnoreReadErrors, request.Comment,
					new OpCommitOutcome( [], [], scanErrors.Count, scanErrors, CompletedWithoutErrors: false ) );
			}

			foreach( BrokenDependency b in brokenDeps ) {
				string msg = DependencyScanner.FormatBrokenDependencyMessage( b );
				context.Log( StatusMessage.WARNING, $"Skipping parent assembly with broken dependency: {msg}" );
			}
		}

		if( collected.Count == 0 ) {
			return new OpCommitPlan(
				sharedResolver, parsers, sandboxedRoots, [], scanErrors, request.IgnoreReadErrors, request.Comment,
				new OpCommitOutcome( [], [], scanErrors.Count, scanErrors, CompletedWithoutErrors: scanErrors.Count == 0 ) );
		}

		return new OpCommitPlan(
			sharedResolver, parsers, sandboxedRoots, [ .. collected ], scanErrors, request.IgnoreReadErrors, request.Comment );
	}

	public async Task<OpCommitExecution> ExecuteAsync( OpCommitPlan plan, OpContext context )
	{
		ArgumentNullException.ThrowIfNull( plan );
		ArgumentNullException.ThrowIfNull( context );

		if( plan.ShortCircuitOutcome is { } shortCircuit ) {
			return new OpCommitExecution( plan, shortCircuit, [], [], [], [], [], plan.ScanErrors );
		}

		List<PdmItemError> allErrors = plan.ScanErrors.Count > 0 ? [ .. plan.ScanErrors ] : [];

		async Task<OpCommitExecution> FailExecutionAsync(
			string notifyMessage, string? logMessage = null, PdmErrorCode code = PdmErrorCode.UpstreamError )
		{
			if( logMessage is not null )
				context.Log( StatusMessage.ERROR, logMessage );
			if( allErrors.Count == 0 )
				allErrors.Add( new PdmItemError( "", code, logMessage ?? notifyMessage ) );
			await context.Reporter.NotifyAsync( notifyMessage, "Commit Files" ).ConfigureAwait( false );
			OpCommitOutcome failOutcome = new( [], [], allErrors.Count, allErrors, CompletedWithoutErrors: false );
			return new OpCommitExecution( plan, failOutcome, [], [], [], [], [], allErrors );
		}

		await context.WaitIfPausedAsync().ConfigureAwait( false );
		SegmentCommitResult segmented = await SegmentCommitFilesDetailedAsync(
			plan.CollectedFiles.Where( static h => !EntryStatusResolver.IsFilteredName( h.Name ) ),
			context.Log, context.Token, context.Pause ).ConfigureAwait( false );
		allErrors.AddRange( segmented.ItemErrors );

		HackFile[] localOnly = segmented.LocalOnly;
		HackFile[] remoteExisting = segmented.RemoteExisting;
		HpEntry[] unchanged = segmented.UnchangedCheckedOut;
		Dictionary<string, HpEntry> remoteByServerName = segmented.RemoteByServerName;

		if( localOnly.Length == 0 && remoteExisting.Length == 0 ) {
			if( unchanged.Length == 0 ) {
				return await FailExecutionAsync(
					"No eligible entries to commit (see the status log).", "--- No entries to commit ---",
					PdmErrorCode.ValidationFailed ).ConfigureAwait( false );
			}

			return new OpCommitExecution( plan, EarlyOutcome: null, [], unchanged, [], [], [], allErrors );
		}

		(HackFile File, bool InOdoo)[] staged =
			[ .. localOnly.Select( static f => ( f, false ) ), .. remoteExisting.Select( static f => ( f, true ) ) ];
		List<int> existingEntryIds = [];
		foreach( HackFile remoteFile in remoteExisting ) {
			string serverName = PdmPathHelpers.ServerWindowsName( remoteFile );
			if( remoteByServerName.TryGetValue( serverName, out HpEntry? existing ) && existing.id is int eid and > 0 )
				existingEntryIds.Add( eid );
		}
		foreach( HpEntry unchangedEntry in unchanged ) {
			if( unchangedEntry.id is int eid and > 0 )
				existingEntryIds.Add( eid );
		}

		ConcurrentBag<int> stagedEntryIds = [];
		ConcurrentBag<int> stagedVersionIds = [];
		HpPDMCommit commit = new()
		{
			node_by = OdooDefaults.Instance.Lookups.MyNode?.id,
			name = string.IsNullOrWhiteSpace( plan.Comment ) ? null : plan.Comment.Trim(),
		};
		plan.ActiveCommit = commit;

		try {
			int commitId = await context.RunScopedAsync(
				() => commit.CreateCommitAsync( context.Token, plan.Comment ) ).ConfigureAwait( false );
			if( commitId <= 0 ) {
				return await FailExecutionAsync(
					$"Commit failed: {commit.LastError ?? "could not create server commit record."}",
					$"Commit failed: {commit.LastError ?? "could not create server commit record."}" )
					.ConfigureAwait( false );
			}

			context.Reporter.SetTotal( staged.Length );
			context.Log( StatusMessage.PROCESSING, "--- Preparing to stage records ---" );
			Dictionary<string, StagedDirectoryRef> directoryCache = new( StringComparer.OrdinalIgnoreCase );
			await PreResolveDirectoriesAsync( localOnly, commit, directoryCache, context.Token, context.Pause )
				.ConfigureAwait( false );

			(string? stageError, List<PdmItemError> stageItemErrors) = await StageBatchAsync(
				plan, staged, commit, directoryCache, remoteByServerName, context, plan.SharedResolver,
				plan.IgnoreReadErrors, plan.SandboxedRoots, stagedEntryIds, stagedVersionIds, plan.DocumentParsers )
				.ConfigureAwait( false );
			if( stageError is not null ) {
				plan.Cleared = true;
				allErrors.AddRange( stageItemErrors );
				return await FailExecutionAsync( stageError ).ConfigureAwait( false );
			}

			await context.WaitIfPausedAsync().ConfigureAwait( false );

			(bool ok, string? error) serverCommit = await context
				.RunScopedAsync( () => commit.ServerCommit( context.Token ) ).ConfigureAwait( false );
			if( !serverCommit.ok ) {
				await SafeClearCommitAsync( commit ).ConfigureAwait( false );
				plan.Cleared = true;
				allErrors.Add( new PdmItemError( "", PdmErrorCode.UpstreamError, $"Commit failed on the server: {serverCommit.error}" ) );
				return await FailExecutionAsync(
					$"Commit failed: {serverCommit.error}", $"Commit failed on the server: {serverCommit.error}" )
					.ConfigureAwait( false );
			}
			plan.Committed = true;
		} catch( OperationCanceledException ) {
			throw;
		} catch( Exception ex ) {
			if( !plan.Committed && !plan.Cleared ) {
				plan.Cleared = true;
				await SafeClearCommitAsync( commit ).ConfigureAwait( false );
			}
			allErrors.Add( new PdmItemError( "", PdmErrorCode.UpstreamError, ex.Message ) );
			return await FailExecutionAsync( $"Commit failed: {ex.Message}", $"Commit failed: {ex.Message}" ).ConfigureAwait( false );
		}

		return new OpCommitExecution( plan, EarlyOutcome: null, staged, unchanged, existingEntryIds, stagedEntryIds, stagedVersionIds, allErrors );
	}

	public async ValueTask<OpCommitOutcome> FinishAsync( OpCommitExecution execution, OpContext context )
	{
		ArgumentNullException.ThrowIfNull( execution );
		ArgumentNullException.ThrowIfNull( context );

		try {
			if( execution.EarlyOutcome is { } early )
				return early;

			if( execution.Staged.Length == 0 ) {
				await FinalizeCommittedFilesAsync( [], execution.Unchanged, context ).ConfigureAwait( false );
				int[] checkedInIds = [ .. execution.Unchanged.Select( static e => e.id ).OfType<int>().Distinct() ];
				return new OpCommitOutcome(
					checkedInIds, [], execution.AllErrors.Count, execution.AllErrors,
					CompletedWithoutErrors: execution.AllErrors.Count == 0 );
			}

			(List<int> committedEntryIds, List<int> createdVersionIds) = await ResolveCommittedRecordIdsAsync(
				execution.ExistingEntryIds, execution.StagedEntryIds, execution.StagedVersionIds, context.Token )
				.ConfigureAwait( false );
			await FinalizeCommittedFilesAsync( execution.Staged, execution.Unchanged, context ).ConfigureAwait( false );
			return new OpCommitOutcome(
				committedEntryIds, createdVersionIds, execution.AllErrors.Count, execution.AllErrors,
				CompletedWithoutErrors: execution.AllErrors.Count == 0 );
		} finally {
			execution.Plan.SharedResolver.InvalidateIndex();
		}
	}

	public async Task RollbackAsync( OpCommitPlan plan, OpContext context )
	{
		ArgumentNullException.ThrowIfNull( plan );
		_ = context;
		try {
			if( plan.ActiveCommit is { } commit && !plan.Committed && !plan.Cleared ) {
				plan.Cleared = true;
				await SafeClearCommitAsync( commit ).ConfigureAwait( false );
			}
		} finally {
			plan.SharedResolver.InvalidateIndex();
		}
	}

	internal static async Task<(
		HackFile[] LocalOnly, HackFile[] RemoteExisting, HpEntry[] UnchangedCheckedOut,
		Dictionary<string, HpEntry> RemoteByServerName)> SegmentCommitFilesAsync(
		IEnumerable<HackFile> hackFiles, Action<StatusMessage, string>? log = null,
		CancellationToken token = default, OperationPauseController? pause = null )
	{
		SegmentCommitResult res = await SegmentCommitFilesDetailedAsync( hackFiles, log, token, pause )
			.ConfigureAwait( false );
		return (res.LocalOnly, res.RemoteExisting, res.UnchangedCheckedOut, res.RemoteByServerName);
	}

	private static async Task<SegmentCommitResult> SegmentCommitFilesDetailedAsync(
		IEnumerable<HackFile> hackFiles, Action<StatusMessage, string>? log = null,
		CancellationToken token = default, OperationPauseController? pause = null )
	{
		List<(HackFile Hack, string FilePath, string ServerName)> allowed = [];
		List<PdmItemError> itemErrors = [];
		OdooDefaults defaults = OdooDefaults.Instance;
		OdooLookupCache lookups = defaults.Lookups;

		foreach( HackFile hack in hackFiles ) {
			token.ThrowIfCancellationRequested();
			_ = OpCommitStaging.TypeOf( hack, out bool restricted );
			if( restricted ) {
				log?.Invoke( StatusMessage.SKIP, $"not a file type the vault accepts, not committed: {hack.Name}" );
				continue;
			}
			string dirPath = PwaPaths.ToServerDirectory( hack.DirectoryName ) ?? hack.DirectoryName ?? "";
			allowed.Add( (hack, dirPath, PdmPathHelpers.ServerWindowsName( hack )) );
		}
		if( allowed.Count == 0 )
			return new SegmentCommitResult( [], [], [], new( StringComparer.OrdinalIgnoreCase ), itemErrors );

		Dictionary<string, HpEntry> entryByServerName = await FetchRemoteEntriesByNameAsync( allowed, pause, token )
			.ConfigureAwait( false );
		int[] latestIds = [ .. entryByServerName.Values
			.Where( static e => e.deleted is not true && e.latest_version_id?.id is not ( null or 0 ) )
			.Select( static e => e.latest_version_id!.id!.Value )
			.Distinct() ];
		Dictionary<int, HpVersion> versionsById = await OdooVersionQueries.FetchVersionsMapAsync(
			latestIds, ChecksumOnlyFields, VersionChunkSize, pause, OdooRpc.ChunkParallelism,
			"Could not look up latest version checksums", token ).ConfigureAwait( false );

		List<HackFile> toHash = [ .. allowed
			.Where( a => a.Hack.Checksum is null
				&& !( entryByServerName.TryGetValue( a.ServerName, out HpEntry? e ) && e.deleted is true ) )
			.Select( static a => a.Hack )
			.Distinct() ];
		if( toHash.Count > 1 )
			Parallel.ForEach( toHash, AsyncHelper.ParallelOptions( FileOps.DiskParallelism, token ),
				static h => _ = h.GetChecksum() );

		List<HackFile> localOnly = [];
		List<HackFile> remoteExisting = [];
		List<HpEntry> unchanged = [];
		int myId = defaults.OdooId;
		int? myNodeId = lookups.MyNode?.id;

		foreach( (HackFile hack, string filePath, string serverName) in allowed ) {
			if( entryByServerName.TryGetValue( serverName, out HpEntry? entry )
				&& string.Equals( entry.name, hack.Name, StringComparison.OrdinalIgnoreCase ) ) {
				if( entry.deleted is true ) {
					string msg = $"entry '{filePath}' already exists on the server as deleted (Dt); restore or permanently delete it before committing";
					log?.Invoke( StatusMessage.ERROR, msg );
					itemErrors.Add( new PdmItemError( hack.FullPath ?? filePath, PdmErrorCode.Conflict, msg, hack.Name ) );
					continue;
				}
				bool mine = entry.IsCheckedOutByUser( myId );
				bool otherNode = entry.IsCheckedOutByUserOnOtherNode( myId, myNodeId );
				if( mine && otherNode ) {
					string otherNodeName = entry.checkout_node?.name ?? $"workstation #{entry.checkout_node?.id}";
					string msg = $"entry '{filePath}' is checked out by you on another workstation ({otherNodeName}); commit from that workstation or force undo checkout first";
					log?.Invoke( StatusMessage.ERROR, msg );
					itemErrors.Add( new PdmItemError( hack.FullPath ?? filePath, PdmErrorCode.Conflict, msg, hack.Name ) );
					continue;
				}

				string? latest = entry.latest_version_id?.id is int vid and not 0
					&& versionsById.TryGetValue( vid, out HpVersion? ver )
					? VersionFileService.ExpectedChecksum( ver ) : null;
				if( latest is { Length: > 0 } && string.Equals( latest, hack.GetChecksum(), StringComparison.OrdinalIgnoreCase ) ) {
					log?.Invoke( StatusMessage.SKIP, mine
						? $"unchanged since the latest version, checked in without a new version: {filePath}"
						: $"unchanged since the latest version, nothing to commit: {filePath}" );
					if( mine )
						unchanged.Add( entry );
					continue;
				}
				if( mine ) {
					log?.Invoke( StatusMessage.FOUND, $"entry found remotely for: {filePath}" );
					remoteExisting.Add( hack );
				} else {
					string msg = $"entry found remotely but is not checked out to current user: {filePath}";
					log?.Invoke( StatusMessage.ERROR, msg );
					itemErrors.Add( new PdmItemError( hack.FullPath ?? filePath, PdmErrorCode.Conflict, msg, hack.Name ) );
				}
				continue;
			}

			log?.Invoke( StatusMessage.INFO,
				$"Queued commit for {hack.Name} (Checksum: {hack.GetChecksum()}) for: {filePath}" );
			localOnly.Add( hack );
		}
		return new SegmentCommitResult( [ .. localOnly ], [ .. remoteExisting ], [ .. unchanged ], entryByServerName, itemErrors );
	}

	internal static async Task<bool> CommitRecordInternalAsync(
		HackFile? hack, HpPDMCommit commit, bool inOdoo, Action<StatusMessage, string>? log,
		Action? onRecordStaged, Action<long>? onBytesUploaded,
		Dictionary<string, HpDirectory>? directoryCache, IReadOnlyDictionary<string, HpEntry>? remoteEntryCache,
		bool clearOnFailure, CancellationToken token, OperationPauseController? pause = null,
		SwReferenceResolver? sharedResolver = null,
		bool ignoreReadErrors = false,
		IReadOnlyList<string>? sandboxedDirectoryPaths = null,
		Dictionary<string, StagedDirectoryRef>? stagedDirectoryCache = null,
		Action<int>? onEntryStaged = null,
		Action<int>? onVersionStaged = null,
		IDocumentParserRegistry? documentParsers = null )
	{
		async Task<bool> FailStageAsync( string message )
		{
			if( clearOnFailure )
				await SafeClearCommitAsync( commit ).ConfigureAwait( false );
			log?.Invoke( StatusMessage.ERROR, message );
			return false;
		}

		if( hack is null )
			return false;
		if( hack.FullPath is null || !File.Exists( hack.FullPath ) )
			return await FailStageAsync(
				$"{hack.Name}: the file is no longer there ({hack.FullPath}); nothing was committed" )
				.ConfigureAwait( false );

		await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );
		SwCommitMetadata swMeta = await ReadCommitMetadataAsync(
			hack, documentParsers ?? DocumentParserRegistry.Default, token ).ConfigureAwait( false );
		MetadataStageResult preReadCheck = OpCommitStaging.ValidateSwMetadataRead( hack.Name, swMeta.Error, ignoreReadErrors );
		if( !preReadCheck.Ok )
			return await FailStageAsync( preReadCheck.Error! ).ConfigureAwait( false );

		try {
			token.ThrowIfCancellationRequested();
			(HpEntry entry, HpRecordStaged? entryStaged) = await ResolveAndStageEntryAsync(
				hack, commit, inOdoo, directoryCache, stagedDirectoryCache, remoteEntryCache, token, pause )
				.ConfigureAwait( false );
			if( entry.returnType is EntryReturnType.Failed )
				return await FailStageAsync( $"Error creating entry {entry.name}. Rolling back records..." )
					.ConfigureAwait( false );
			if( entryStaged?.id is int stagedEntryId and > 0 )
				onEntryStaged?.Invoke( stagedEntryId );

			log?.Invoke( StatusMessage.PROCESSING, $"Staging {hack.Name}..." );
			string? stageError = null;
			byte[]? preview = swMeta.HasPreview ? swMeta.Preview : null;
			HpVersion? prepared = entry.returnType switch
			{
				EntryReturnType.GotExisting =>
					OpCommitStaging.PrepareVersion( hack, entry, commit.id ?? 0, preview, swMeta.HasPreview ),
				EntryReturnType.Staged when entryStaged is not null =>
					OpCommitStaging.PrepareVersion( hack, entryStaged, preview, swMeta.HasPreview ),
				_ => null,
			};
			HpRecordStaged? versionStaged = await OpCommitStaging.StageVersionAsync(
				prepared, entry.returnType is EntryReturnType.GotExisting,
				e => stageError = e, onBytesUploaded, token, pause ).ConfigureAwait( false );
			swMeta = swMeta with { Preview = null };

			if( versionStaged is not { id: not 0 } )
				throw new ArgumentException(
					$"Could not stage {hack.Name}: {stageError ?? "the version was not created"}" );
			if( versionStaged.id is int stagedVersionId and > 0 )
				onVersionStaged?.Invoke( stagedVersionId );

			if( !TryResolveReferences( hack, swMeta.Deps, swMeta.Error, out List<string[]>? dependencies, out string? refError ) ) {
				MetadataStageResult refCheck = OpCommitStaging.ValidateSwMetadataRead( hack.Name, refError, ignoreReadErrors );
				if( !refCheck.Ok )
					throw new InvalidOperationException( refCheck.Error! );
				log?.Invoke( StatusMessage.WARNING,
					$"{hack.Name}: references and properties can't be read ({refError}); committing the file without them because ignoreReadErrors is enabled" );
				onRecordStaged?.Invoke();
				return true;
			}

			await OperationPauseController.RunScopedAsync( pause, async () => {
				object? stagedName = versionStaged.payload?.GetValueOrDefault( nameof( HpVersion.name ) );
				MetadataStageResult metaStage = await OpCommitStaging.StageMetadataDetailedAsync(
					versionStaged, dependencies, swMeta.Properties, sharedResolver, sandboxedDirectoryPaths, token )
					.ConfigureAwait( false );
				if( !metaStage.Ok )
					throw new InvalidOperationException(
						metaStage.Error ?? $"Failed to stage version relationships/properties for {stagedName}" );
			}, token ).ConfigureAwait( false );
			onRecordStaged?.Invoke();
			return true;
		} catch( Exception e ) {
			if( e is OperationCanceledException ) {
				if( clearOnFailure )
					await SafeClearCommitAsync( commit ).ConfigureAwait( false );
				throw;
			}
			HackLogger.Error( "PdmCommit", $"Staging failed for commit {commit.id}: {e.Message}", e );
			return await FailStageAsync( e.Message ).ConfigureAwait( false );
		}
	}

	private static async Task PreResolveDirectoriesAsync(
		IEnumerable<HackFile> files,
		HpPDMCommit commit,
		Dictionary<string, StagedDirectoryRef> directoryCache,
		CancellationToken token,
		OperationPauseController? pause )
	{
		foreach( HackFile hack in files ) {
			token.ThrowIfCancellationRequested();
			if( hack.FullPath is not null && File.Exists( hack.FullPath ) ) {
				_ = await OpCommitStaging.StageMissingDirectoriesAsync(
					PdmPathHelpers.DirectorySegments( hack ), commit, directoryCache, token, pause )
					.ConfigureAwait( false );
			}
		}
	}

	private static async Task<(string? Error, List<PdmItemError> ItemErrors)> StageBatchAsync(
		OpCommitPlan plan,
		(HackFile File, bool InOdoo)[] staged,
		HpPDMCommit commit,
		Dictionary<string, StagedDirectoryRef> directoryCache,
		IReadOnlyDictionary<string, HpEntry> remoteByServerName,
		OpContext context,
		SwReferenceResolver sharedResolver,
		bool ignoreReadErrors,
		IReadOnlyList<string> sandboxedRoots,
		ConcurrentBag<int> stagedEntryIds,
		ConcurrentBag<int> stagedVersionIds,
		IDocumentParserRegistry documentParsers )
	{
		string? lastStageError = null;
		ConcurrentQueue<PdmItemError> stageErrors = new();

		int stageFailed = 0;
		using DisposeAction _ = context.TrackTransfer( upload: true );
		using CancellationTokenSource batchCts = CancellationTokenSource.CreateLinkedTokenSource( context.Token );
		try {
			ParallelOptions parallelOptions = AsyncHelper.ParallelOptions(
				staged.Length == 1 ? 1 : OdooRpc.ChunkParallelism, batchCts.Token );
			await Parallel.ForEachAsync( staged, parallelOptions, async ( item, ct ) => {
				await OperationPauseController.WaitIfPausedAsync( context.Pause, ct ).ConfigureAwait( false );
				string? itemError = null;
				void LogItem( StatusMessage status, string message )
				{
					if( status == StatusMessage.ERROR ) {
						itemError = message;
						Volatile.Write( ref lastStageError, message );
					}
					context.Log( status, message );
				}

				bool ok = await CommitRecordInternalAsync(
					item.File, commit, item.InOdoo, LogItem,
					() => context.Reporter.Advance( 1 ), bytes => context.Reporter.AddUploadedBytes( bytes ),
					directoryCache: null, remoteEntryCache: remoteByServerName, clearOnFailure: false, ct, context.Pause,
					sharedResolver, ignoreReadErrors, sandboxedRoots, directoryCache,
					onEntryStaged: stagedEntryIds.Add, onVersionStaged: stagedVersionIds.Add,
					documentParsers: documentParsers )
					.ConfigureAwait( false );
				if( !ok ) {
					stageErrors.Enqueue( new PdmItemError(
						item.File.FullPath ?? item.File.Name ?? "",
						PdmErrorCode.ValidationFailed,
						itemError ?? $"Failed to stage {item.File.Name}.",
						item.File.Name ) );
					Interlocked.Exchange( ref stageFailed, 1 );
					batchCts.Cancel();
				}
			} ).ConfigureAwait( false );
		} catch( OperationCanceledException ) when(
			  !context.Token.IsCancellationRequested && Volatile.Read( ref stageFailed ) != 0 ) {
		} catch( OperationCanceledException ) {
			plan.Cleared = true;
			await SafeClearCommitAsync( commit ).ConfigureAwait( false );
			throw;
		}

		if( Volatile.Read( ref stageFailed ) != 0 ) {
			plan.Cleared = true;
			await SafeClearCommitAsync( commit ).ConfigureAwait( false );
			return ($"Commit failed: {Volatile.Read( ref lastStageError ) ?? "staging failed; changes rolled back."}", [ .. stageErrors ]);
		}
		return (null, []);
	}

	private static async Task<(List<int> EntryIds, List<int> VersionIds)> ResolveCommittedRecordIdsAsync(
		List<int> existingEntryIds,
		ConcurrentBag<int> stagedEntryIds,
		ConcurrentBag<int> stagedVersionIds,
		CancellationToken token )
	{
		HashSet<int> entryIds = [ .. existingEntryIds ];
		HashSet<int> versionIds = [];
		int[] allStagedIds = [ .. stagedEntryIds.Concat( stagedVersionIds ).Where( static id => id > 0 ).Distinct() ];
		if( allStagedIds.Length > 0 ) {
			try {
				Result<IReadOnlyList<OdooRow>> rows = await OdooRpc.ReadAsync(
					HpRecordStaged.ModelName,
					allStagedIds,
					[ nameof( HpRecordStaged.target_model ), nameof( HpRecordStaged.target_id ) ],
					OdooRpc.LongTimeout,
					token ).ConfigureAwait( false );
				if( rows.Ok && rows.Value is { Count: > 0 } loaded ) {
					foreach( OdooRow row in loaded ) {
						string? targetModel = row.Text( nameof( HpRecordStaged.target_model ) );
						int targetId = row.Int( nameof( HpRecordStaged.target_id ) ) ?? 0;
						if( targetId <= 0 )
							continue;
						if( string.Equals( targetModel, HpEntry.ModelName, StringComparison.Ordinal ) )
							entryIds.Add( targetId );
						else if( string.Equals( targetModel, HpVersion.ModelName, StringComparison.Ordinal ) )
							versionIds.Add( targetId );
					}
				}
			} catch( OperationCanceledException ) {
				throw;
			} catch( Exception ex ) {
				HackLogger.Debug( "PdmCommit", $"Could not read committed target_ids from staged records: {ex.Message}" );
			}
		}
		return ([ .. entryIds ], [ .. versionIds ]);
	}

	private static async Task SafeClearCommitAsync( HpPDMCommit commit )
	{
		if( commit.id is not int commitId || commitId <= 0 )
			return;
		try {
			await commit.ServerClear( CancellationToken.None ).ConfigureAwait( false );
		} catch( Exception ex ) {
			HackLogger.Warn( "PdmCommit", $"Best-effort rollback (ServerClear) for commit {commitId} failed: {ex.Message}", ex );
		}
	}

	private static async Task FinalizeCommittedFilesAsync(
		(HackFile File, bool InOdoo)[] stagedFiles, HpEntry[] unchangedCheckedOut, OpContext context )
	{
		foreach( (HackFile committedFile, bool _) in stagedFiles ) {
			if( committedFile.FullPath is { Length: > 0 } localPath ) {
				FileOps.SetReadOnly( localPath, true );
				committedFile.Info = null;
			}
		}

		if( unchangedCheckedOut.Length > 0 ) {
			await context.WaitIfPausedAsync().ConfigureAwait( false );
			context.Log( StatusMessage.INFO,
				$"{unchangedCheckedOut.Length} unchanged file(s): checked in without a new version" );
			await VersionFileService.ReleaseCheckoutsAsync(
				unchangedCheckedOut, OdooDefaults.Instance.OdooId, context.Log,
				progress: null, verifyLocalChanges: false, revertLocalChanges: false, context.Token )
				.ConfigureAwait( false );
		}

		context.Reporter.Complete();
		await context.Reporter.NotifyAsync( "Completed!" ).ConfigureAwait( false );
	}

	private static async Task<Dictionary<string, HpEntry>> FetchRemoteEntriesByNameAsync(
		List<(HackFile Hack, string FilePath, string ServerName)> allowed,
		OperationPauseController? pause, CancellationToken token )
	{
		List<string> distinctNames =
			[ .. allowed.Select( static a => a.ServerName ).Distinct( StringComparer.OrdinalIgnoreCase ) ];
		HpEntry[] foundEntries = await Repository<HpEntry>.SearchReadChunksOrThrowAsync(
			distinctNames, LookupChunkSize,
			static chunk => OdooVersionQueries.BuildILikeOrDomain( nameof( HpEntry.windows_complete_name ), chunk ),
			FieldSelection.Only( EntryLookupFields ),
			"Could not look up existing remote entries",
			pause: pause, parallelism: OdooRpc.ChunkParallelism, token: token ).ConfigureAwait( false );

		Dictionary<string, HpEntry> map = new( StringComparer.OrdinalIgnoreCase );
		foreach( HpEntry found in foundEntries ) {
			if( found.id is not null and not 0 && found.windows_complete_name is { Length: > 0 } wcn
				&& ( !map.TryGetValue( wcn, out HpEntry? existing )
					|| ( existing.deleted is true && found.deleted is not true ) ) )
				map[ wcn ] = found;
		}
		return map;
	}

	private static async Task<(HpEntry Entry, HpRecordStaged? Staged)> ResolveAndStageEntryAsync(
		HackFile hack, HpPDMCommit commit, bool inOdoo,
		Dictionary<string, HpDirectory>? legacyDirectoryCache,
		Dictionary<string, StagedDirectoryRef>? stagedDirectoryCache,
		IReadOnlyDictionary<string, HpEntry>? remoteEntryCache,
		CancellationToken token, OperationPauseController? pause )
	{
		using OperationPauseController.WorkScope _ = OperationPauseController.EnterScope( pause );
		HpEntry? entry;
		if( inOdoo ) {
			string serverName = PdmPathHelpers.ServerWindowsName( hack );
			if( remoteEntryCache is not null && remoteEntryCache.TryGetValue( serverName, out HpEntry? cached )
				&& cached.id is not null and not 0 ) {
				cached.returnType = EntryReturnType.GotExisting;
				cached.commit_id = new Many2One { id = commit.id };
				cached.windows_complete_name ??= serverName;
				entry = cached;
			} else {
				StagedDirectoryRef dirRef = await ResolveDirectoryRefAsync(
					hack, commit, legacyDirectoryCache, stagedDirectoryCache, token, pause ).ConfigureAwait( false );
				HpEntry probe = OpCommitStaging.NewEntry( hack, dirRef.DirectoryId, commit, dirRef.IsStaged ) ?? new();
				entry = await OpCommitStaging.FindRemoteEntryAsync( probe, token ).ConfigureAwait( false );
			}
			if( entry is null )
				throw new InvalidOperationException(
					$"Could not find existing remote entry for {hack.Name}; aborting commit to prevent duplicate records." );
		} else {
			StagedDirectoryRef dirRef = await ResolveDirectoryRefAsync(
				hack, commit, legacyDirectoryCache, stagedDirectoryCache, token, pause ).ConfigureAwait( false );
			entry = OpCommitStaging.NewEntry( hack, dirRef.DirectoryId, commit, dirRef.IsStaged )
				?? throw new InvalidOperationException(
					$"Could not create entry metadata for {hack.Name} (restricted file type)." );
		}

		HpRecordStaged? staged = entry.returnType is EntryReturnType.Staged
			? await OpCommitStaging.StageEntryAsync( entry, token ).ConfigureAwait( false ) : null;
		return (entry, staged);
	}

	private static async ValueTask<StagedDirectoryRef> ResolveDirectoryRefAsync(
		HackFile hack, HpPDMCommit commit,
		Dictionary<string, HpDirectory>? legacyCache,
		Dictionary<string, StagedDirectoryRef>? stagedCache,
		CancellationToken token, OperationPauseController? pause )
	{
		if( legacyCache is not null ) {
			HpDirectory? legacyDir = await ResolveLegacyDirectoryCachedAsync( hack, legacyCache, token, pause )
				.ConfigureAwait( false );
			return new StagedDirectoryRef( legacyDir?.id ?? 0, IsStaged: false, IsSandboxed: legacyDir?.sandboxed is true );
		}
		return await OpCommitStaging.StageMissingDirectoriesAsync(
			PdmPathHelpers.DirectorySegments( hack ), commit, stagedCache, token, pause ).ConfigureAwait( false );
	}

	private static async ValueTask<HpDirectory?> ResolveLegacyDirectoryCachedAsync(
		HackFile hack, Dictionary<string, HpDirectory> cache, CancellationToken token,
		OperationPauseController? pause = null )
	{
		string key = string.Join( PwaPaths.NameSeparator, PdmPathHelpers.DirectorySegments( hack ) );
		lock( cache ) {
			if( cache.TryGetValue( key, out HpDirectory? existing ) )
				return existing;
		}
		HpDirectory? created = await OperationPauseController.RunScopedAsync(
			pause, () => CreateDirectoriesAsync( hack, token ), token ).ConfigureAwait( false );
		if( created is not null ) {
			lock( cache )
				cache[ key ] = created;
		}
		return created;
	}

	private static async Task<SwCommitMetadata> ReadCommitMetadataAsync(
		HackFile hack,
		IDocumentParserRegistry parsers,
		CancellationToken token )
	{
		if( hack.FullPath is null )
			return default;

		IDocumentMetadataParser? parser = parsers.Resolve( hack.FullPath );
		if( parser is null )
			return default;

		if( DocumentParserRegistry.IsBuiltInSolidWorksParser( parser ) ) {
			if( SolidWorksUtil.DocMgr is not SwFileReader )
				return default;
			try {
				SwStreamStore? opened = SwFileReader.OpenStore( hack.FullPath, noInterrupt: false );
				if( opened is null )
					return default;
				bool includeConfigs = SwDocumentTypes.Of( hack.FullPath ) != SwDocumentKind.Drawing;
				return new SwCommitMetadata(
					SwFileReader.GetPreviewPng( opened ), HasPreview: true,
					SwFileReader.FormatDependencyPairs( opened, hack.FullPath ),
					SwFileReader.ReadProperties( opened, includeConfigs ), Error: null );
			} catch( Exception ex ) {
				return new SwCommitMetadata( null, HasPreview: false, null, null, ex.Message );
			}
		}

		try {
			byte[]? preview = await parser.ExtractPreviewBytesAsync( hack.FullPath, token ).ConfigureAwait( false );
			IReadOnlyList<string> rawDeps = await parser.ReadDependenciesAsync( hack.FullPath, token ).ConfigureAwait( false );
			IReadOnlyDictionary<string, string> rawProps = await parser.ReadPropertiesAsync( hack.FullPath, token ).ConfigureAwait( false );

			List<string[]> deps = [ .. rawDeps.Select( static path => new[] { SwReferenceResolver.FileName( path ), path } ) ];
			List<SwFileReader.SwProperty> props = [ .. rawProps.Select( static kv => new SwFileReader.SwProperty( "", kv.Key, "text", kv.Value ) ) ];
			return new SwCommitMetadata( preview, HasPreview: preview is { Length: > 0 }, deps, props, Error: null );
		} catch( OperationCanceledException ) {
			throw;
		} catch( Exception ex ) {
			return new SwCommitMetadata( null, HasPreview: false, null, null, ex.Message );
		}
	}

	private static bool TryResolveReferences(
		HackFile hack, List<string[]>? preReadDeps, string? preReadError,
		out List<string[]>? dependencies, out string? error )
	{
		dependencies = preReadDeps;
		error = preReadError;
		if( error is not null )
			return false;
		if( dependencies is not null || !SwDocumentTypes.IsSolidWorksExtension( hack.TypeExt ) || hack.FullPath is null )
			return true;
		try {
			dependencies = SolidWorksUtil.DocMgr?.GetDependencies( hack.FullPath );
			return true;
		} catch( Exception e ) {
			error = e.Message;
			return false;
		}
	}
}