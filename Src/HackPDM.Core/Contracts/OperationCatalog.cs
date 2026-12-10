using System.Collections.Frozen;
using System.Text.Json.Serialization;

namespace HackPDM.Core.Contracts;

public enum OperationKind { Query, Plan, Mutation }

[Flags]
public enum PdmOperationCapabilities
{
	None = 0,
	ReadOnly = 1 << 0,
	Idempotent = 1 << 1,
	Destructive = 1 << 2,
	OpenWorld = 1 << 3,
	RequiresAuth = 1 << 4,
	RequiresAdmin = 1 << 5,
	RequiresWorkspaceLock = 1 << 6,
	SupportsProgress = 1 << 7,
	SupportsPause = 1 << 8,
	RequiresPlanDigest = 1 << 9,
}

public sealed record OperationParameterDescriptor(
	string Name,
	string TypeName,
	string Description,
	bool Required = false,
	string? DefaultJson = null,
	IReadOnlyList<string>? AllowedValues = null,
	int? Minimum = null,
	int? Maximum = null );

public sealed record OperationDescriptor(
	string Name,
	string Category,
	string Title,
	string Description,
	OperationKind Kind,
	PdmOperationCapabilities Capabilities,
	IReadOnlyList<OperationParameterDescriptor> Parameters,
	[property: JsonIgnore] Type? RequestClrType = null,
	[property: JsonIgnore] Type? ResponseClrType = null );

public interface IOperationCatalog
{
	IReadOnlyList<OperationDescriptor> GetAll();
	bool TryGet( string name, out OperationDescriptor descriptor );
}

/// <summary>
/// Extensible operation catalog allowing registration, replacement, and removal of strictly read-only
/// <see cref="OperationKind.Query"/> descriptors while keeping all built-in <see cref="CoreOperationCatalog"/>
/// descriptors immutable and non-removable.
/// </summary>
public interface IExtensibleOperationCatalog : IOperationCatalog
{
	void AddQuery( OperationDescriptor descriptor );
	void ReplaceQuery( string operationName, OperationDescriptor replacement );
	bool RemoveQuery( string operationName );
	IReadOnlyList<OperationDescriptor> GetQueryExtensions();
	IReadOnlySet<string> GetMutationNames();
}

/// <summary>Zero-dependency AOT-safe operation catalog describing every canonical read query, plan, and mutation.</summary>
public sealed class CoreOperationCatalog : IOperationCatalog
{
	public static CoreOperationCatalog Instance { get; } = new();

	private static readonly IReadOnlyList<OperationDescriptor> Descriptors =
	[
		// Queries
		new( "pdm.probe_server", "session", "Probe Odoo Server",
			"Reachability and version probe for an Odoo server endpoint.",
			OperationKind.Query,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Idempotent | PdmOperationCapabilities.OpenWorld,
			[
				new( "url", "string", "Odoo base URL", Required: true ),
				new( "allowPlainHttp", "boolean", "Allow non-localhost http://", Required: false, DefaultJson: "false" ),
			],
			typeof( ProbeServerQuery ), typeof( ServerProbeDto ) ),

		new( "pdm.session_status", "session", "Get Session Status",
			"Returns the active authenticated session, workstation node, and vault root.",
			OperationKind.Query,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Idempotent,
			[],
			null, typeof( SessionStatusDto ) ),

		new( "pdm.lookup_tables", "vault", "Get Lookup Tables",
			"Returns read-only cached Odoo entry filters, file types, properties, and categories.",
			OperationKind.Query,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Idempotent | PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.OpenWorld,
			[ new( "forceReload", "boolean", "Refresh lookup cache from Odoo", Required: false, DefaultJson: "false" ) ],
			typeof( LookupTablesQuery ), typeof( LookupTablesDto ) ),

		new( "pdm.directory_tree", "vault", "Get Directory Tree",
			"Loads the Odoo directory tree.",
			OperationKind.Query,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Idempotent | PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.OpenWorld | PdmOperationCapabilities.SupportsProgress,
			[
				new( "includeEntryCounts", "boolean", "Include entry counts per node", Required: false, DefaultJson: "false" ),
				new( "includeDeleted", "boolean", "Include logically deleted directories", Required: false, DefaultJson: "false" ),
			],
			typeof( DirectoryTreeQuery ), typeof( DirectoryTreeNodeDto ) ),

		new( "pdm.find_directories", "vault", "Find Directories",
			"Resolves directory metadata by IDs or path prefix.",
			OperationKind.Query,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Idempotent | PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.OpenWorld,
			[
				new( "ids", "integer[]", "Optional directory IDs" ),
				new( "pathPrefix", "string", "Optional directory complete_name prefix" ),
			],
			typeof( FindDirectoriesQuery ), typeof( IReadOnlyList<DirectorySummaryDto> ) ),

		new( "pdm.list_entries", "entries", "List Directory Entries",
			"Lists remote and local entries in a directory.",
			OperationKind.Query,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Idempotent | PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.OpenWorld | PdmOperationCapabilities.SupportsProgress,
			[
				new( "directoryId", "integer", "Odoo directory ID" ),
				new( "directoryCompleteName", "string", "Server directory complete_name" ),
				new( "localFolderPath", "string", "Local working folder path" ),
				new( "includeLocalOnly", "boolean", "Include un-tracked local files", DefaultJson: "true" ),
				new( "includeDeleted", "boolean", "Include deleted entries", DefaultJson: "false" ),
			],
			typeof( ListEntriesQuery ), typeof( EntryListPageDto ) ),

		new( "pdm.entry_details", "entries", "Get Entry Details",
			"Fetches entry version history, parents, children, and properties.",
			OperationKind.Query,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Idempotent | PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.OpenWorld,
			[
				new( "entryId", "integer", "Odoo hp.entry ID", Required: true, Minimum: 1 ),
				new( "versionId", "integer", "Optional specific hp.version ID" ),
				new( "allVersions", "boolean", "Include properties across all versions instead of latest only", DefaultJson: "false" ),
			],
			typeof( EntryDetailQuery ), typeof( EntryDetailsBundleDto ) ),

		new( "pdm.search_entries", "search", "Search Entries",
			"Searches entries by name, path, extension, type, category, or property.",
			OperationKind.Query,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Idempotent | PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.OpenWorld,
			[
				new( "namePattern", "string", "File name pattern" ),
				new( "pathPattern", "string", "Server path pattern" ),
				new( "extension", "string", "File extension filter" ),
				new( "fileTypeId", "integer", "Optional hp.type ID" ),
				new( "categoryId", "integer", "Optional hp.category ID" ),
				new( "propertyName", "string", "Property name to filter on" ),
				new( "propertyValue", "string", "Property value to match" ),
				new( "propertyOperator", "string", "Odoo comparison operator", DefaultJson: "\"ilike\"" ),
				new( "latestOnly", "boolean", "Search latest versions only", DefaultJson: "true" ),
				new( "includeDeleted", "boolean", "Include logically deleted entries", DefaultJson: "false" ),
				new( "limit", "integer", "Maximum rows", DefaultJson: "500", Minimum: 1, Maximum: 5000 ),
				new( "offset", "integer", "Result offset", DefaultJson: "0", Minimum: 0 ),
				new( "presentLocally", "boolean", "Filter results to files present in the local vault", DefaultJson: "false" ),
				new( "allVersions", "boolean", "Match property predicates across all historical versions", DefaultJson: "false" ),
			],
			typeof( SearchEntriesQuery ), typeof( SearchResultsDto ) ),

		new( "pdm.get_preview", "entries", "Get Preview Image",
			"Fetches stored thumbnail/preview bytes for a version or entry.",
			OperationKind.Query,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Idempotent | PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.OpenWorld,
			[
				new( "versionId", "integer", "Target hp.version ID" ),
				new( "entryId", "integer", "Target hp.entry ID" ),
			],
			typeof( PreviewImageQuery ), typeof( PreviewImageDto ) ),

		new( "pdm.get_resumable_download", "transfer", "Get Resumable Download",
			"Inspects saved download resume state, if any.",
			OperationKind.Query,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Idempotent,
			[],
			null, typeof( DownloadResumeDto ) ),

		// Session lifecycle
		new( "pdm.sign_in", "session", "Sign In",
			"Authenticates against Odoo and initializes the session workspace.",
			OperationKind.Mutation,
			PdmOperationCapabilities.Idempotent | PdmOperationCapabilities.OpenWorld | PdmOperationCapabilities.SupportsProgress,
			[
				new( "profileId", "string", "Saved profile name or key" ),
				new( "odooUrl", "string", "Odoo URL" ),
				new( "database", "string", "Odoo database name" ),
				new( "username", "string", "Odoo login user" ),
			],
			typeof( SignInCommand ), typeof( SessionStatusDto ) ),

		new( "pdm.sign_out", "session", "Sign Out",
			"Clears the active authenticated session.",
			OperationKind.Mutation,
			PdmOperationCapabilities.Idempotent,
			[],
			null, typeof( PdmResult ) ),

		// Plans + Mutations
		new( "pdm.plan_get_latest", "workflow", "Plan Get Latest",
			"Computes affected versions and local modification conflicts before downloading latest.",
			OperationKind.Plan,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Idempotent | PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.OpenWorld,
			[
				new( "directoryId", "integer", "Directory ID" ),
				new( "entryIds", "integer[]", "Specific entry IDs" ),
				new( "recursive", "boolean", "Include child folders", DefaultJson: "false" ),
				new( "overwriteLocalModified", "boolean", "Overwrite locally modified files", DefaultJson: "false" ),
			],
			typeof( PlanGetLatestRequest ), typeof( GetLatestPlanDto ) ),

		new( "pdm.execute_get_latest", "workflow", "Execute Get Latest",
			"Downloads latest file versions into the working vault.",
			OperationKind.Mutation,
			PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.RequiresWorkspaceLock | PdmOperationCapabilities.SupportsProgress | PdmOperationCapabilities.SupportsPause | PdmOperationCapabilities.OpenWorld,
			[
				new( "directoryId", "integer", "Directory ID" ),
				new( "entryIds", "integer[]", "Specific entry IDs" ),
				new( "recursive", "boolean", "Include child folders", DefaultJson: "false" ),
				new( "overwriteLocalModified", "boolean", "Overwrite locally modified files", DefaultJson: "false" ),
				new( "expectedPlanDigest", "string", "Optional SHA-256 plan digest" ),
			],
			typeof( ExecuteGetLatestCommand ), typeof( DownloadOutcomeDto ) ),

		new( "pdm.plan_checkout", "workflow", "Plan Checkout",
			"Resolves dependencies and lock conflicts before checking out entries.",
			OperationKind.Plan,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Idempotent | PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.OpenWorld,
			[
				new( "entryIds", "integer[]", "Entry IDs to check out" ),
				new( "directoryId", "integer", "Directory ID to check out" ),
				new( "includeDependencies", "boolean", "Include recursive dependencies", DefaultJson: "true" ),
			],
			typeof( PlanCheckoutRequest ), typeof( CheckoutPlanDto ) ),

		new( "pdm.execute_checkout", "workflow", "Execute Checkout",
			"Checks out entries (and optional dependencies) to the current user.",
			OperationKind.Mutation,
			PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.RequiresWorkspaceLock | PdmOperationCapabilities.SupportsProgress | PdmOperationCapabilities.SupportsPause | PdmOperationCapabilities.OpenWorld,
			[
				new( "entryIds", "integer[]", "Entry IDs" ),
				new( "downloadLatestFirst", "boolean", "Download latest files before locking", DefaultJson: "true" ),
				new( "includeDependencies", "boolean", "Include recursive dependencies", DefaultJson: "true" ),
				new( "expectedPlanDigest", "string", "Optional SHA-256 plan digest" ),
			],
			typeof( ExecuteCheckoutCommand ), typeof( CheckoutOutcomeDto ) ),

		new( "pdm.plan_uncheckout", "workflow", "Plan Undo Checkout",
			"Finds dependencies and uncommitted local edits before releasing checkout locks.",
			OperationKind.Plan,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Idempotent | PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.OpenWorld,
			[
				new( "entryIds", "integer[]", "Entry IDs", Required: true ),
				new( "includeDependencies", "boolean", "Include dependencies", DefaultJson: "true" ),
				new( "forceOtherMachine", "boolean", "Allow releasing checkouts locked on another workstation node", DefaultJson: "false" ),
			],
			typeof( PlanUnCheckoutRequest ), typeof( UnCheckoutPlanDto ) ),

		new( "pdm.execute_uncheckout", "workflow", "Execute Undo Checkout",
			"Releases checkout locks and optionally reverts uncommitted local files.",
			OperationKind.Mutation,
			PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.RequiresWorkspaceLock | PdmOperationCapabilities.SupportsProgress | PdmOperationCapabilities.OpenWorld,
			[
				new( "entryIds", "integer[]", "Entry IDs", Required: true ),
				new( "includeDependencies", "boolean", "Include dependencies", DefaultJson: "true" ),
				new( "revertLocalChanges", "boolean", "Revert locally modified files", DefaultJson: "false" ),
				new( "expectedPlanDigest", "string", "Optional SHA-256 plan digest" ),
				new( "forceOtherMachine", "boolean", "Allow releasing checkouts locked on another workstation node", DefaultJson: "false" ),
			],
			typeof( ExecuteUnCheckoutCommand ), typeof( UnCheckoutOutcomeDto ) ),

		new( "pdm.plan_commit", "workflow", "Plan Commit",
			"Scans selected files/folders, validates restrictions and broken dependencies, and estimates upload size.",
			OperationKind.Plan,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Idempotent | PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.SupportsProgress | PdmOperationCapabilities.OpenWorld,
			[
				new( "localPaths", "string[]", "Local paths to commit" ),
				new( "entryIds", "integer[]", "Checked-out entry IDs" ),
				new( "directoryId", "integer", "Directory ID" ),
				new( "recursive", "boolean", "Include child folders", DefaultJson: "false" ),
				new( "comment", "string", "Optional commit comment" ),
			],
			typeof( PlanCommitRequest ), typeof( CommitPlanDto ) ),

		new( "pdm.execute_commit", "workflow", "Execute Commit",
			"Uploads new file versions, properties, and dependencies to Odoo.",
			OperationKind.Mutation,
			PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.RequiresWorkspaceLock | PdmOperationCapabilities.SupportsProgress | PdmOperationCapabilities.SupportsPause | PdmOperationCapabilities.OpenWorld,
			[
				new( "localPaths", "string[]", "Local paths to commit" ),
				new( "entryIds", "integer[]", "Checked-out entry IDs" ),
				new( "directoryId", "integer", "Directory ID" ),
				new( "recursive", "boolean", "Include child folders", DefaultJson: "false" ),
				new( "comment", "string", "Optional commit comment" ),
				new( "skipBrokenDependencies", "boolean", "Skip parent assemblies with broken dependencies instead of failing commit", DefaultJson: "false" ),
				new( "expectedPlanDigest", "string", "Optional SHA-256 plan digest" ),
			],
			typeof( ExecuteCommitCommand ), typeof( CommitOutcomeDto ) ),

		new( "pdm.plan_logical_delete", "workflow", "Plan Logical Delete",
			"Validates entries eligible for soft deletion.",
			OperationKind.Plan,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Idempotent | PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.OpenWorld,
			[
				new( "entryIds", "integer[]", "Entry IDs", Required: true ),
				new( "deleteUnmodifiedLocalFiles", "boolean", "Also delete unmodified local working copies", DefaultJson: "false" ),
			],
			typeof( PlanLogicalDeleteRequest ), typeof( DeletePlanDto ) ),

		new( "pdm.execute_logical_delete", "workflow", "Execute Logical Delete",
			"Marks entries as deleted in Odoo.",
			OperationKind.Mutation,
			PdmOperationCapabilities.Destructive | PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.RequiresWorkspaceLock | PdmOperationCapabilities.OpenWorld,
			[
				new( "entryIds", "integer[]", "Entry IDs", Required: true ),
				new( "expectedPlanDigest", "string", "Optional SHA-256 plan digest" ),
				new( "deleteUnmodifiedLocalFiles", "boolean", "Also delete unmodified local working copies", DefaultJson: "false" ),
			],
			typeof( ExecuteLogicalDeleteCommand ), typeof( DeleteOutcomeDto ) ),

		new( "pdm.plan_restore_deleted", "workflow", "Plan Restore Deleted",
			"Finds deleted entries and directories that can be restored.",
			OperationKind.Plan,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Idempotent | PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.OpenWorld,
			[
				new( "entryIds", "integer[]", "Entry IDs" ),
				new( "directoryId", "integer", "Directory ID" ),
				new( "recursive", "boolean", "Restore nested subdirectories and entries recursively", DefaultJson: "false" ),
				new( "directoryIds", "integer[]", "Deleted directory IDs to restore" ),
			],
			typeof( PlanRestoreRequest ), typeof( RestorePlanDto ) ),

		new( "pdm.execute_restore_deleted", "workflow", "Execute Restore Deleted",
			"Restores logically deleted entries and directories in Odoo.",
			OperationKind.Mutation,
			PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.RequiresWorkspaceLock | PdmOperationCapabilities.OpenWorld,
			[
				new( "entryIds", "integer[]", "Entry IDs" ),
				new( "directoryId", "integer", "Directory ID" ),
				new( "recursive", "boolean", "Restore nested subdirectories and entries recursively", DefaultJson: "false" ),
				new( "expectedPlanDigest", "string", "Optional SHA-256 plan digest" ),
				new( "directoryIds", "integer[]", "Deleted directory IDs to restore" ),
			],
			typeof( ExecuteRestoreCommand ), typeof( RestoreOutcomeDto ) ),

		new( "pdm.plan_permanent_delete", "workflow", "Plan Permanent Delete",
			"Verifies admin permission and target entries before permanent deletion.",
			OperationKind.Plan,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Idempotent | PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.RequiresAdmin | PdmOperationCapabilities.OpenWorld,
			[ new( "entryIds", "integer[]", "Entry IDs", Required: true ) ],
			typeof( PlanPermanentDeleteRequest ), typeof( PermanentDeletePlanDto ) ),

		new( "pdm.execute_permanent_delete", "workflow", "Execute Permanent Delete",
			"Permanently deletes entries from Odoo (admin-only, requires explicit confirmation).",
			OperationKind.Mutation,
			PdmOperationCapabilities.Destructive | PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.RequiresAdmin | PdmOperationCapabilities.RequiresWorkspaceLock | PdmOperationCapabilities.RequiresPlanDigest | PdmOperationCapabilities.OpenWorld,
			[
				new( "entryIds", "integer[]", "Entry IDs", Required: true ),
				new( "confirmPermanentDeletion", "boolean", "Must be true", Required: true ),
				new( "expectedPlanDigest", "string", "SHA-256 plan digest from PlanPermanentDelete" ),
			],
			typeof( ExecutePermanentDeleteCommand ), typeof( DeleteOutcomeDto ) ),

		new( "pdm.plan_version_download", "transfer", "Plan Version Download",
			"Resolves target paths and conflicts for downloading specific historical versions.",
			OperationKind.Plan,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Idempotent | PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.OpenWorld,
			[
				new( "versionIds", "integer[]", "Version IDs", Required: true ),
				new( "target", "string", "WorkingFolder or TempFolder", AllowedValues: [ "WorkingFolder", "TempFolder" ] ),
			],
			typeof( PlanVersionDownloadRequest ), typeof( VersionDownloadPlanDto ) ),

		new( "pdm.execute_download_versions", "transfer", "Execute Version Download",
			"Downloads specified historical versions.",
			OperationKind.Mutation,
			PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.SupportsProgress | PdmOperationCapabilities.SupportsPause | PdmOperationCapabilities.OpenWorld,
			[
				new( "versionIds", "integer[]", "Version IDs", Required: true ),
				new( "target", "string", "WorkingFolder or TempFolder", AllowedValues: [ "WorkingFolder", "TempFolder" ] ),
				new( "conflictResolution", "string", "Fail, Skip, or Overwrite", AllowedValues: [ "Fail", "Skip", "Overwrite" ] ),
				new( "expectedPlanDigest", "string", "Optional SHA-256 plan digest" ),
			],
			typeof( ExecuteDownloadVersionsCommand ), typeof( DownloadOutcomeDto ) ),

		new( "pdm.execute_resume_download", "transfer", "Resume Interrupted Download",
			"Resumes a saved interrupted download.",
			OperationKind.Mutation,
			PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.RequiresWorkspaceLock | PdmOperationCapabilities.SupportsProgress | PdmOperationCapabilities.SupportsPause | PdmOperationCapabilities.OpenWorld,
			[],
			null, typeof( DownloadOutcomeDto ) ),

		new( "pdm.clear_resumable_download", "transfer", "Clear Resumable Download",
			"Clears stored download resume state.",
			OperationKind.Mutation,
			PdmOperationCapabilities.Idempotent | PdmOperationCapabilities.RequiresWorkspaceLock,
			[],
			null, typeof( PdmResult ) ),

		new( "pdm.upload_preview", "entries", "Upload Preview Image",
			"Uploads a preview thumbnail image for an existing version.",
			OperationKind.Mutation,
			PdmOperationCapabilities.RequiresAuth | PdmOperationCapabilities.OpenWorld,
			[
				new( "versionId", "integer", "Target hp.version ID", Required: true, Minimum: 1 ),
				new( "localImagePath", "string", "Path to PNG/BMP/JPG preview image" ),
			],
			typeof( UploadPreviewImageCommand ), typeof( PreviewUploadOutcomeDto ) ),

		new( "pdm.plan_local_delete", "workspace", "Plan Local Delete",
			"Validates vault-contained local paths prior to deletion.",
			OperationKind.Plan,
			PdmOperationCapabilities.ReadOnly | PdmOperationCapabilities.Idempotent,
			[ new( "localPaths", "string[]", "Local paths inside vault", Required: true ) ],
			typeof( PlanLocalDeleteRequest ), typeof( LocalDeletePlanDto ) ),

		new( "pdm.execute_local_delete", "workspace", "Execute Local Delete",
			"Deletes validated local workspace files.",
			OperationKind.Mutation,
			PdmOperationCapabilities.Destructive | PdmOperationCapabilities.RequiresWorkspaceLock,
			[
				new( "localPaths", "string[]", "Validated vault paths", Required: true ),
				new( "expectedPlanDigest", "string", "Optional SHA-256 plan digest" ),
			],
			typeof( ExecuteLocalDeleteCommand ), typeof( LocalDeleteOutcomeDto ) ),
	];

	private static readonly FrozenDictionary<string, OperationDescriptor> ByName =
		Descriptors.ToFrozenDictionary( static d => d.Name, StringComparer.OrdinalIgnoreCase );

	public IReadOnlyList<OperationDescriptor> GetAll() => Descriptors;

	public bool TryGet( string name, out OperationDescriptor descriptor )
		=> ByName.TryGetValue( name, out descriptor! );
}

/// <summary>
/// Thread-safe default implementation of <see cref="IExtensibleOperationCatalog"/> composing
/// immutable <see cref="CoreOperationCatalog"/> entries with read-only <see cref="OperationKind.Query"/> extensions.
/// </summary>
public sealed class ExtensibleOperationCatalog : IExtensibleOperationCatalog
{
	private readonly Lock _gate = new();
	private readonly IOperationCatalog _coreCatalog;
	private readonly FrozenSet<string> _coreNames;
	private readonly List<OperationDescriptor> _extensions = [];
	private IReadOnlyList<OperationDescriptor> _all;
	private FrozenDictionary<string, OperationDescriptor> _byName;

	public ExtensibleOperationCatalog( IOperationCatalog? coreCatalog = null )
	{
		this._coreCatalog = coreCatalog ?? CoreOperationCatalog.Instance;
		OperationDescriptor[] coreDescriptors = [ .. this._coreCatalog.GetAll() ];
		this._coreNames = coreDescriptors
			.Select( static d => d.Name )
			.ToFrozenSet( StringComparer.OrdinalIgnoreCase );
		this._all = coreDescriptors;
		this._byName = coreDescriptors.ToFrozenDictionary( static d => d.Name, StringComparer.OrdinalIgnoreCase );
	}

	public IReadOnlyList<OperationDescriptor> GetAll()
	{
		lock( this._gate )
			return this._all;
	}

	public bool TryGet( string name, out OperationDescriptor descriptor )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( name );
		FrozenDictionary<string, OperationDescriptor> map;
		lock( this._gate )
			map = this._byName;
		return map.TryGetValue( name, out descriptor! );
	}

	public IReadOnlyList<OperationDescriptor> GetQueryExtensions()
	{
		lock( this._gate )
			return [ .. this._extensions ];
	}

	public IReadOnlySet<string> GetMutationNames()
	{
		lock( this._gate ) {
			return this._all
				.Where( static d => d.Kind == OperationKind.Mutation )
				.Select( static d => d.Name )
				.ToFrozenSet( StringComparer.OrdinalIgnoreCase );
		}
	}

	public void AddQuery( OperationDescriptor descriptor )
	{
		ValidateReadOnlyQueryDescriptor( descriptor );

		lock( this._gate ) {
			if( this._coreNames.Contains( descriptor.Name ) ) {
				throw new InvalidOperationException(
					$"Cannot shadow built-in Core operation '{descriptor.Name}'." );
			}
			if( this._byName.ContainsKey( descriptor.Name ) ) {
				throw new InvalidOperationException(
					$"Operation '{descriptor.Name}' is already registered in the catalog." );
			}

			this._extensions.Add( descriptor );
			this.RebuildLocked();
		}
	}

	public void ReplaceQuery( string operationName, OperationDescriptor replacement )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( operationName );
		ValidateReadOnlyQueryDescriptor( replacement );

		lock( this._gate ) {
			if( this._coreNames.Contains( operationName ) || this._coreNames.Contains( replacement.Name ) ) {
				throw new InvalidOperationException(
					$"Cannot replace built-in Core operation '{operationName}'." );
			}

			int idx = this.FindExtensionIndexLocked( operationName );
			if( idx < 0 ) {
				throw new InvalidOperationException(
					$"Query extension '{operationName}' is not registered in the catalog." );
			}

			if( !string.Equals( operationName, replacement.Name, StringComparison.OrdinalIgnoreCase )
				&& this._byName.ContainsKey( replacement.Name ) ) {
				throw new InvalidOperationException(
					$"Operation '{replacement.Name}' is already registered in the catalog." );
			}

			this._extensions[ idx ] = replacement;
			this.RebuildLocked();
		}
	}

	public bool RemoveQuery( string operationName )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( operationName );

		lock( this._gate ) {
			if( this._coreNames.Contains( operationName ) ) {
				throw new InvalidOperationException(
					$"Cannot remove built-in Core operation '{operationName}'." );
			}

			int idx = this.FindExtensionIndexLocked( operationName );
			if( idx < 0 )
				return false;

			this._extensions.RemoveAt( idx );
			this.RebuildLocked();
			return true;
		}
	}

	private int FindExtensionIndexLocked( string operationName )
	{
		for( int i = 0; i < this._extensions.Count; i++ ) {
			if( string.Equals( this._extensions[ i ].Name, operationName, StringComparison.OrdinalIgnoreCase ) )
				return i;
		}
		return -1;
	}

	private void RebuildLocked()
	{
		OperationDescriptor[] combined = [ .. this._coreCatalog.GetAll(), .. this._extensions ];
		this._all = combined;
		this._byName = combined.ToFrozenDictionary( static d => d.Name, StringComparer.OrdinalIgnoreCase );
	}

	private static void ValidateReadOnlyQueryDescriptor( OperationDescriptor descriptor )
	{
		ArgumentNullException.ThrowIfNull( descriptor );
		if( string.IsNullOrWhiteSpace( descriptor.Name ) )
			throw new ArgumentException( "Operation descriptor name cannot be empty.", nameof( descriptor ) );

		if( descriptor.Kind != OperationKind.Query ) {
			throw new InvalidOperationException(
				$"Server-mutation parity violation: extension '{descriptor.Name}' has Kind='{descriptor.Kind}', "
				+ "but only OperationKind.Query extensions are permitted." );
		}

		if( !descriptor.Capabilities.HasFlag( PdmOperationCapabilities.ReadOnly ) ) {
			throw new InvalidOperationException(
				$"Server-mutation parity violation: extension '{descriptor.Name}' must declare PdmOperationCapabilities.ReadOnly." );
		}

		if( descriptor.Capabilities.HasFlag( PdmOperationCapabilities.Destructive )
			|| descriptor.Capabilities.HasFlag( PdmOperationCapabilities.RequiresWorkspaceLock ) ) {
			throw new InvalidOperationException(
				$"Server-mutation parity violation: read extension '{descriptor.Name}' cannot declare Destructive or RequiresWorkspaceLock." );
		}
	}
}