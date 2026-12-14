using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Primitives;
using HackPDM.Core.SolidWorks;

namespace HackPDM.Core.Pdm;

/// <summary>A dependency that prevented a SolidWorks file from being committed.</summary>
public sealed record BrokenDependency( string? FullPath, HackResult Reason )
{
	public ResolutionTier Tier { get; init; }
	public int SharedParentFolders { get; init; }
	public bool IsAmbiguous { get; init; }
	public bool RequiresConfirmation => Tier == ResolutionTier.VaultSearch && ( IsAmbiguous || SharedParentFolders < 1 );
	public IReadOnlyList<string>? AmbiguousCandidates { get; init; }
	public string? ParentPath { get; init; }
	public string? Detail { get; init; }
}

/// <summary>Recursively collects local files and all SolidWorks references needed for a commit.</summary>
public static class DependencyScanner
{
	public static async Task<(bool Success, List<HackFile> Files, List<BrokenDependency> Broken)> GetFileWithDependenciesAsync(
		IEntryFileSource entry, CancellationToken token = default, IDocumentParserRegistry? parserRegistry = null )
	{
		IDocumentParserRegistry parsers = parserRegistry ?? DocumentParserRegistry.Default;
		HackFile hack = new( entry );
		IReadOnlyList<string> sandboxedRoots = IsParsable( hack.FullPath, parsers )
			? await FetchSandboxedDirectoryPathsAsync( token ).ConfigureAwait( false )
			: [];
		Func<string, bool>? isSandboxed = BuildSandboxPredicate( sandboxedRoots );
		return await ScanSingleAsync( hack, sharedResolver: null, isSandboxed, token, parsers ).ConfigureAwait( false );
	}

	public static async Task<(bool Success, List<HackFile> Files, List<BrokenDependency> Broken)> GetFileWithDependenciesAsync(
		HackFile file, CancellationToken token = default, IDocumentParserRegistry? parserRegistry = null )
	{
		IDocumentParserRegistry parsers = parserRegistry ?? DocumentParserRegistry.Default;
		IReadOnlyList<string> sandboxedRoots = IsParsable( file.FullPath, parsers )
			? await FetchSandboxedDirectoryPathsAsync( token ).ConfigureAwait( false )
			: [];
		Func<string, bool>? isSandboxed = BuildSandboxPredicate( sandboxedRoots );
		return await ScanSingleAsync( file, sharedResolver: null, isSandboxed, token, parsers ).ConfigureAwait( false );
	}

	public static async Task<(List<HackFile> Files, List<BrokenDependency> Broken)> GetFolderWithDependenciesAsync(
		string folderPath, CancellationToken token = default, IDocumentParserRegistry? parserRegistry = null )
	{
		IDocumentParserRegistry parsers = parserRegistry ?? DocumentParserRegistry.Default;
		IReadOnlyList<string> sandboxedRoots = await FetchSandboxedDirectoryPathsAsync( token ).ConfigureAwait( false );
		Func<string, bool>? isSandboxed = BuildSandboxPredicate( sandboxedRoots );
		return await ScanFolderAsync( folderPath, sharedResolver: null, isSandboxed, token, parsers ).ConfigureAwait( false );
	}

	internal static async Task<(HashSet<HackFile> Files, List<BrokenDependency>? Broken)> CollectEntryFilesAsync(
		IReadOnlyList<IEntryFileSource> snapshot, bool restrictTypes, CancellationToken token,
		bool skipBrokenDependencies = false, IDocumentParserRegistry? parserRegistry = null )
	{
		IDocumentParserRegistry parsers = parserRegistry ?? DocumentParserRegistry.Default;
		bool hasParsable = snapshot.Any( item =>
			SwDocumentTypes.IsSolidWorksExtension( item.Type )
			|| IsParsable( item.FullName, parsers )
			|| IsParsable( item.LocalPath, parsers ) );
		IReadOnlyList<string> sandboxedRoots = hasParsable
			? await FetchSandboxedDirectoryPathsAsync( token ).ConfigureAwait( false )
			: [];
		Func<string, bool>? isSandboxed = BuildSandboxPredicate( sandboxedRoots );

		OdooLookupCache lookups = OdooDefaults.Instance.Lookups;
		bool enforceRestrict = restrictTypes && !lookups.IsCurrentUserPdmAdmin;
		HashSet<HackFile> collected = [];
		List<BrokenDependency>? skippedBroken = null;
		ScanContext? scanContext = null;

		foreach( IEntryFileSource item in snapshot ) {
			token.ThrowIfCancellationRequested();
			if( string.IsNullOrEmpty( item.FullName ) )
				continue;
			if( enforceRestrict && string.IsNullOrEmpty( item.Type ) && !lookups.TryResolveType( item.FullName, out _ ) )
				continue;

			bool isParsable = SwDocumentTypes.IsSolidWorksExtension( item.Type )
				|| IsParsable( item.FullName, parsers )
				|| IsParsable( item.LocalPath, parsers );
			if( isParsable ) {
				scanContext ??= new ScanContext(
					new SwReferenceResolver( HackDefaults.Instance.PwaPathAbsolute ),
					parsers,
					useCaches: true, isSandboxed, token );
				(List<HackFile> files, List<BrokenDependency> broken) = await scanContext
					.WalkTreeAsync( new HackFile( item ) ).ConfigureAwait( false );
				if( broken.Count > 0 ) {
					if( !skipBrokenDependencies )
						return (collected, ( List<BrokenDependency>? )broken);
					( skippedBroken ??= [] ).AddRange( broken );
					continue;
				}
				collected.UnionWith( files );
				continue;
			}

			if( HackFile.GetFromPath( item.LocalPath ) is { Exists: true } hack )
				collected.Add( hack );
		}
		return (collected, skipBrokenDependencies ? ( List<BrokenDependency>? )null : skippedBroken);
	}

	internal static Task<(bool Success, List<HackFile> Files, List<BrokenDependency> Broken)> ScanSingleAsync(
		HackFile root, SwReferenceResolver? sharedResolver = null, CancellationToken token = default,
		IDocumentParserRegistry? parserRegistry = null )
		=> ScanSingleAsync( root, sharedResolver, isPathSandboxed: null, token, parserRegistry );

	internal static async Task<(bool Success, List<HackFile> Files, List<BrokenDependency> Broken)> ScanSingleAsync(
		HackFile root, SwReferenceResolver? sharedResolver, Func<string, bool>? isPathSandboxed,
		CancellationToken token = default, IDocumentParserRegistry? parserRegistry = null )
	{
		token.ThrowIfCancellationRequested();
		IDocumentParserRegistry parsers = parserRegistry ?? DocumentParserRegistry.Default;
		SwReferenceResolver resolver = sharedResolver ?? new( HackDefaults.Instance.PwaPathAbsolute );
		(List<HackFile> collected, List<BrokenDependency> broken) = await new ScanContext(
			resolver, parsers, useCaches: false, isPathSandboxed, token ).WalkTreeAsync( root ).ConfigureAwait( false );
		return broken.Count > 0 ? (false, [], broken) : (true, collected, []);
	}

	internal static async Task<(List<HackFile> Files, List<BrokenDependency> Broken)> ScanFolderAsync(
		string folderPath, SwReferenceResolver? sharedResolver, Func<string, bool>? isPathSandboxed,
		CancellationToken token = default, IDocumentParserRegistry? parserRegistry = null )
	{
		token.ThrowIfCancellationRequested();
		if( string.IsNullOrWhiteSpace( folderPath ) || !Directory.Exists( folderPath ) )
			return ([], []);

		IEnumerable<string> paths;
		try {
			paths = Directory.EnumerateFiles( folderPath, "*", FileOps.ShallowEnumOptions );
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException ) {
			HackLogger.Warn( nameof( DependencyScanner ), $"Could not enumerate '{folderPath}': {ex.Message}", ex );
			return ([], []);
		}

		IDocumentParserRegistry parsers = parserRegistry ?? DocumentParserRegistry.Default;
		HashSet<HackFile> files = [];
		List<BrokenDependency> broken = [];
		HashSet<(string? Path, HackResult Reason)> seenBroken = new( BrokenKeyComparer.Instance );
		SwReferenceResolver resolver = sharedResolver ?? new( HackDefaults.Instance.PwaPathAbsolute );
		ScanContext ctx = new( resolver, parsers, useCaches: true, isPathSandboxed, token );

		foreach( string path in paths ) {
			token.ThrowIfCancellationRequested();
			if( EntryStatusResolver.IsFilteredName( Path.GetFileName( path ) )
				|| ctx.LoadExistingFile( path ) is not { } hack )
				continue;
			if( !IsParsable( path, parsers ) ) {
				HackResult check = ValidateFile( hack );
				if( check == HackResult.Clean )
					files.Add( hack );
				else
					AddBroken( broken, seenBroken, new BrokenDependency( hack.FullPath, check ) );
				continue;
			}

			(List<HackFile> tree, List<BrokenDependency> treeBroken) = await ctx.WalkTreeAsync( hack ).ConfigureAwait( false );
			if( treeBroken.Count == 0 ) {
				files.UnionWith( tree );
			} else {
				foreach( BrokenDependency b in treeBroken )
					AddBroken( broken, seenBroken, b );
			}
		}
		return ([ .. files ], broken);
	}

	internal static bool IsParsable( string? filePath, IDocumentParserRegistry? parserRegistry = null )
	{
		if( string.IsNullOrWhiteSpace( filePath ) )
			return false;
		IDocumentParserRegistry parsers = parserRegistry ?? DocumentParserRegistry.Default;
		return parsers.Resolve( filePath ) is not null;
	}

	internal static async Task<IReadOnlyList<string>> FetchSandboxedDirectoryPathsAsync( CancellationToken token = default )
	{
		OdooDefaults defaults = OdooDefaults.Instance;
		if( !defaults.Lookups.IsSandboxIsolationEnforced
			|| defaults.OdooId <= 0
			|| string.IsNullOrWhiteSpace( defaults.OdooUrl ) )
			return [];

		try {
			Result<HpDirectory[]> res = await Repository<HpDirectory>.SearchReadAsync(
				OdooDomain.Where( nameof( HpDirectory.sandboxed ), true ),
				FieldSelection.Only(
					nameof( HpDirectory.id ), nameof( HpDirectory.name ),
					nameof( HpDirectory.parent_id ), nameof( HpDirectory.sandboxed ) ),
				token: token ).ConfigureAwait( false );
			if( !res.Ok || res.Value is not { Length: > 0 } dirs )
				return [];

			List<string> roots = new( dirs.Length );
			foreach( HpDirectory dir in dirs ) {
				if( dir.sandboxed is not true || string.IsNullOrWhiteSpace( dir.name ) )
					continue;
				string serverDir = dir.parent_id?.name is { Length: > 0 } parentName
					? $"{parentName}{PwaPaths.NameSeparator}{dir.name}"
					: dir.name;
				string? localDir = PwaPaths.ToAbsolute( serverDir );
				if( !string.IsNullOrWhiteSpace( localDir ) )
					roots.Add( Path.TrimEndingDirectorySeparator( PwaPaths.TryFullPath( localDir ) ) );
			}
			return roots;
		} catch( OperationCanceledException ) {
			throw;
		} catch( Exception ex ) {
			HackLogger.Debug( nameof( DependencyScanner ), $"Sandboxed directory lookup unavailable; deferring to server check: {ex.Message}" );
			return [];
		}
	}

	internal static Func<string, bool>? BuildSandboxPredicate( IReadOnlyList<string>? sandboxedRoots )
		=> sandboxedRoots is { Count: > 0 } roots
			? path => IsPathSandboxed( path, roots )
			: null;

	internal static bool IsPathSandboxed( string? localPath, IReadOnlyList<string>? sandboxedRoots )
	{
		if( string.IsNullOrWhiteSpace( localPath ) || sandboxedRoots is not { Count: > 0 } )
			return false;

		string candidate = Path.TrimEndingDirectorySeparator( PwaPaths.TryFullPath( localPath ) );
		for( int i = 0; i < sandboxedRoots.Count; i++ ) {
			string root = sandboxedRoots[ i ];
			if( string.IsNullOrEmpty( root ) )
				continue;
			if( string.Equals( candidate, root, PwaPaths.PathComparison ) )
				return true;
			string prefix = root.EndsWith( Path.DirectorySeparatorChar ) ? root : root + Path.DirectorySeparatorChar;
			if( candidate.StartsWith( prefix, PwaPaths.PathComparison ) )
				return true;
		}
		return false;
	}

	internal static bool IsSandboxedDependencyViolation(
		string? parentPath, string? childPath, IReadOnlyList<string>? sandboxedRoots )
		=> sandboxedRoots is { Count: > 0 }
			&& !IsPathSandboxed( parentPath, sandboxedRoots )
			&& IsPathSandboxed( childPath, sandboxedRoots );

	internal static bool IsSandboxedDependencyViolation(
		string? parentPath, string? childPath, Func<string, bool>? isPathSandboxed )
		=> isPathSandboxed is not null
			&& !string.IsNullOrWhiteSpace( parentPath )
			&& !string.IsNullOrWhiteSpace( childPath )
			&& !isPathSandboxed( parentPath )
			&& isPathSandboxed( childPath );

	internal static string FormatBrokenDependencyMessage( BrokenDependency broken )
	{
		if( !string.IsNullOrWhiteSpace( broken.Detail ) )
			return broken.Detail;
		if( broken.Reason == HackResult.SandboxedDependency )
			return $"Non-sandboxed document cannot reference sandboxed dependency '{Path.GetFileName( broken.FullPath )}'.";
		if( broken.IsAmbiguous || broken.RequiresConfirmation )
			return $"Ambiguous or unconfirmed Tier-4 SolidWorks reference '{broken.FullPath}'.";
		return $"Broken dependency ({broken.Reason}): {broken.FullPath}";
	}

	private sealed class ScanContext(
		SwReferenceResolver resolver, IDocumentParserRegistry parsers, bool useCaches, Func<string, bool>? isPathSandboxed, CancellationToken token )
	{
		private readonly Dictionary<string, List<SwDependencies.Reference>?>? _depCache =
			useCaches ? new( PwaPaths.PathComparer ) : null;
		private readonly Dictionary<string, HackFile>? _fileCache = useCaches ? new( PwaPaths.PathComparer ) : null;
		private readonly HashSet<string> _activeBranch = new( PwaPaths.PathComparer );
		private readonly HashSet<string> _visited = new( PwaPaths.PathComparer );

		public HackFile? LoadExistingFile( string path )
		{
			string canonical = PwaPaths.TryFullPath( path );
			if( this._fileCache is not null && this._fileCache.TryGetValue( canonical, out HackFile? cached ) )
				return cached;
			if( HackFile.GetFromPath( path, computeChecksum: false ) is not { Exists: true } hack )
				return null;
			if( this._fileCache is not null )
				this._fileCache[ canonical ] = hack;
			return hack;
		}

		public async Task<(List<HackFile> Collected, List<BrokenDependency> Broken)> WalkTreeAsync( HackFile root )
		{
			List<HackFile> collected = [];
			List<BrokenDependency> broken = [];
			HashSet<(string? Path, HackResult Reason)> seenBroken = new( BrokenKeyComparer.Instance );
			this._activeBranch.Clear();
			this._visited.Clear();
			await this.WalkAsync( root, parentPath: null, collected, broken, seenBroken ).ConfigureAwait( false );
			return (collected, broken);
		}

		private async Task WalkAsync(
			HackFile file, string? parentPath, List<HackFile> collected, List<BrokenDependency> broken,
			HashSet<(string? Path, HackResult Reason)> seenBroken )
		{
			token.ThrowIfCancellationRequested();
			HackResult check = ValidateFile( file );
			if( check != HackResult.Clean ) {
				AddBroken( broken, seenBroken, new BrokenDependency( file.FullPath, check ) { ParentPath = parentPath } );
				return;
			}

			string canonical = Path.GetFullPath( file.FullPath! );
			if( this._activeBranch.Contains( canonical ) || !this._visited.Add( canonical ) )
				return;
			collected.Add( file );
			IDocumentMetadataParser? parser = parsers.Resolve( canonical );
			if( parser is null )
				return;

			if( await this.ReadReferencesAsync( canonical, parser ).ConfigureAwait( false ) is not { } references ) {
				AddBroken( broken, seenBroken, new BrokenDependency( canonical, HackResult.CorruptDepFile ) { ParentPath = parentPath } );
				return;
			}

			this._activeBranch.Add( canonical );
			try {
				foreach( SwDependencies.Reference reference in references ) {
					token.ThrowIfCancellationRequested();
					if( reference.IsAmbiguous
						|| ( reference.Tier == ResolutionTier.VaultSearch && ( reference.Local is null || reference.SharedParentFolders < 1 ) ) ) {
						AddBroken( broken, seenBroken, new BrokenDependency( reference.Stored, HackResult.MissingDepFile ) {
							Tier = reference.Tier,
							SharedParentFolders = reference.SharedParentFolders,
							IsAmbiguous = reference.IsAmbiguous,
							AmbiguousCandidates = reference.AmbiguousCandidates,
							ParentPath = canonical,
							Detail = FormatTier4Failure( reference ),
						} );
						continue;
					}

					if( reference.Local is { Length: > 0 } resolvedChild
						&& IsSandboxedDependencyViolation( canonical, resolvedChild, isPathSandboxed ) ) {
						AddBroken( broken, seenBroken, new BrokenDependency( resolvedChild, HackResult.SandboxedDependency ) {
							Tier = reference.Tier,
							SharedParentFolders = reference.SharedParentFolders,
							ParentPath = canonical,
							Detail = $"Non-sandboxed '{Path.GetFileName( canonical )}' cannot reference sandboxed dependency '{Path.GetFileName( resolvedChild )}'.",
						} );
						continue;
					}

					string refPath = reference.Local ?? UnresolvedPath( reference.Stored, canonical );
					string refKey = PwaPaths.TryFullPath( refPath );
					if( this._activeBranch.Contains( refKey ) || this._visited.Contains( refKey ) )
						continue;
					HackFile child = this._fileCache?.GetValueOrDefault( refKey )
						?? ( HackFile.GetFromPath( refPath, computeChecksum: false ) ?? new HackFile { FullPath = refPath } );
					if( this._fileCache is not null )
						this._fileCache[ refKey ] = child;
					await this.WalkAsync( child, canonical, collected, broken, seenBroken ).ConfigureAwait( false );
				}
			} finally {
				this._activeBranch.Remove( canonical );
			}
		}

		private async Task<List<SwDependencies.Reference>?> ReadReferencesAsync( string canonical, IDocumentMetadataParser parser )
		{
			if( this._depCache is not null && this._depCache.TryGetValue( canonical, out List<SwDependencies.Reference>? cached ) )
				return cached;
			try {
				IReadOnlyList<string> storedRefs = await parser.ReadDependenciesAsync( canonical, token ).ConfigureAwait( false );
				List<SwDependencies.Reference> refs = new( storedRefs.Count );
				for( int i = 0; i < storedRefs.Count; i++ ) {
					token.ThrowIfCancellationRequested();
					string stored = storedRefs[ i ];
					refs.Add( new SwDependencies.Reference( stored, resolver.ResolveDetailed( stored, canonical, token ) ) );
				}
				if( this._depCache is not null )
					this._depCache[ canonical ] = refs;
				return refs;
			} catch( OperationCanceledException ) {
				throw;
			} catch( Exception e ) {
				HackLogger.Warn( "Dependencies", $"References of '{canonical}' could not be read: {e.Message}", e );
				if( this._depCache is not null )
					this._depCache[ canonical ] = null;
				return null;
			}
		}
	}

	private static string FormatTier4Failure( SwDependencies.Reference reference )
	{
		string fileName = SwReferenceResolver.FileName( reference.Stored );
		if( reference.AmbiguousCandidates is { Count: > 1 } candidates )
			return $"AmbiguousReference: Tier-4 lookup for '{fileName}' matched {candidates.Count} candidates ({string.Join( ", ", candidates )}).";
		return $"AmbiguousReference: Tier-4 lookup for '{fileName}' matched with {reference.SharedParentFolders} shared parent folder(s) and requires confirmation.";
	}

	private static void AddBroken(
		List<BrokenDependency> broken, HashSet<(string? Path, HackResult Reason)> seen, BrokenDependency entry )
	{
		if( seen.Add( (entry.FullPath, entry.Reason) ) )
			broken.Add( entry );
	}

	private static HackResult ValidateFile( HackFile file )
	{
		if( string.IsNullOrEmpty( file.FullPath ) )
			return HackResult.MissingFile;
		HackResult result = HackResult.NotTested;
		if( !PwaPaths.IsInside( file.FullPath ) )
			result |= HackResult.OutOfPWA;
		if( file.Exists is not true && !File.Exists( file.FullPath ) )
			result |= HackResult.MissingFile;
		return result == HackResult.NotTested ? HackResult.Clean : result;
	}

	private static string UnresolvedPath( string stored, string referencing )
		=> OperatingSystem.IsWindows() || Path.GetDirectoryName( referencing ) is not { Length: > 0 } dir
			? stored : Path.Combine( dir, SwReferenceResolver.FileName( stored ) );

	private sealed class BrokenKeyComparer : IEqualityComparer<(string? Path, HackResult Reason)>
	{
		public static readonly BrokenKeyComparer Instance = new();
		public bool Equals( (string? Path, HackResult Reason) x, (string? Path, HackResult Reason) y )
			=> x.Reason == y.Reason && PwaPaths.PathComparer.Equals( x.Path, y.Path );
		public int GetHashCode( (string? Path, HackResult Reason) obj )
			=> HashCode.Combine( obj.Path is null ? 0 : PwaPaths.PathComparer.GetHashCode( obj.Path ), obj.Reason );
	}
}