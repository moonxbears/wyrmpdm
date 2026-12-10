using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Presentation.Contracts;

namespace HackPDM.Presentation.Pipelines;

/// <summary>Declarative display and icon metadata for a built-in or plugin file status.</summary>
public sealed record FileStatusDescriptor(
	string DescriptorId,
	FileStatus? BuiltInStatus,
	string Code,
	string DisplayName,
	string Tooltip,
	string IconKey,
	ArgbColor DarkAccent,
	ArgbColor LightAccent,
	int Priority = 0 );

/// <summary>Mutable registry of file-status badges, tooltips, icons, and accent colors.</summary>
public interface IFileStatusDescriptorRegistry
{
	event Action? Changed;
	void Add( FileStatusDescriptor descriptor, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId );
	void Modify( string descriptorId, Func<FileStatusDescriptor, FileStatusDescriptor> transform, int priority = 0 );
	void Replace( string descriptorId, FileStatusDescriptor replacement, bool strictTarget = true );
	bool Remove( string descriptorId );
	FileStatusDescriptor? GetByStatus( FileStatus status );
	FileStatusDescriptor? GetByCode( string code );
	IReadOnlyList<FileStatusDescriptor> GetAll();
}

/// <summary>Default owner-scoped <see cref="IFileStatusDescriptorRegistry"/> implementation.</summary>
public sealed class FileStatusDescriptorRegistry : IFileStatusDescriptorRegistry
{
	private readonly OrderedContributionLedger<FileStatusDescriptor> _ledger;
	private readonly string _ownerModuleId;

	public FileStatusDescriptorRegistry()
		: this( new OrderedContributionLedger<FileStatusDescriptor>( static d => d.DescriptorId, static d => d.Priority ), "host" )
	{
	}

	private FileStatusDescriptorRegistry( OrderedContributionLedger<FileStatusDescriptor> ledger, string ownerModuleId )
	{
		this._ledger = ledger;
		this._ownerModuleId = ownerModuleId;
	}

	public event Action? Changed
	{
		add => this._ledger.Changed += value;
		remove => this._ledger.Changed -= value;
	}

	public IFileStatusDescriptorRegistry CreateScoped( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new FileStatusDescriptorRegistry( this._ledger, ownerModuleId.Trim() );
	}

	public void Add( FileStatusDescriptor descriptor, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId )
	{
		this._ledger.Add( this._ownerModuleId, descriptor, policy );
	}

	public void Modify( string descriptorId, Func<FileStatusDescriptor, FileStatusDescriptor> transform, int priority = 0 )
	{
		this._ledger.Modify( this._ownerModuleId, descriptorId, transform, priority );
	}

	public void Replace( string descriptorId, FileStatusDescriptor replacement, bool strictTarget = true )
	{
		this._ledger.Replace( this._ownerModuleId, descriptorId, replacement, strictTarget );
	}

	public bool Remove( string descriptorId )
	{
		return this._ledger.Remove( this._ownerModuleId, descriptorId );
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		this._ledger.SetModuleActive( ownerModuleId, isActive );
	}

	public int RevokeOwner( string ownerModuleId )
	{
		return this._ledger.RevokeOwner( ownerModuleId );
	}

	public FileStatusDescriptor? GetByStatus( FileStatus status )
	{
		IReadOnlyList<FileStatusDescriptor> items = this._ledger.GetOrdered();
		for( int i = 0; i < items.Count; i++ ) {
			if( items[ i ].BuiltInStatus == status )
				return items[ i ];
		}
		return null;
	}

	public FileStatusDescriptor? GetByCode( string code )
	{
		if( string.IsNullOrWhiteSpace( code ) )
			return null;
		IReadOnlyList<FileStatusDescriptor> items = this._ledger.GetOrdered();
		for( int i = 0; i < items.Count; i++ ) {
			if( string.Equals( items[ i ].Code, code, StringComparison.OrdinalIgnoreCase ) )
				return items[ i ];
		}
		return null;
	}

	public IReadOnlyList<FileStatusDescriptor> GetAll()
	{
		return this._ledger.GetOrdered();
	}

	/// <summary>Registers the 9 built-in Kernel file-status descriptors matching the lockstep status SVG set.</summary>
	public static void RegisterKernelDefaults( IFileStatusDescriptorRegistry registry )
	{
		ArgumentNullException.ThrowIfNull( registry );
		registry.Add( new FileStatusDescriptor( "kernel.status.if", FileStatus.If, "if", "In Sync", "Up to date with server", "if", ArgbColor.FromPacked( 0xFF_6DCA8D ), ArgbColor.FromPacked( 0xFF_1F7C45 ), 10 ) );
		registry.Add( new FileStatusDescriptor( "kernel.status.cm", FileStatus.Cm, "cm", "Checked Out & Modified", "Checked out by you with local modifications", "cm", ArgbColor.FromPacked( 0xFF_F5A623 ), ArgbColor.FromPacked( 0xFF_B4690E ), 20 ) );
		registry.Add( new FileStatusDescriptor( "kernel.status.lm", FileStatus.Lm, "lm", "Locally Modified", "Local file differs from server version", "lm", ArgbColor.FromPacked( 0xFF_E09775 ), ArgbColor.FromPacked( 0xFF_A65632 ), 30 ) );
		registry.Add( new FileStatusDescriptor( "kernel.status.lo", FileStatus.Lo, "lo", "Local Only", "Exists only in your local vault", "lo", ArgbColor.FromPacked( 0xFF_66C4C8 ), ArgbColor.FromPacked( 0xFF_157880 ), 40 ) );
		registry.Add( new FileStatusDescriptor( "kernel.status.ro", FileStatus.Ro, "ro", "Remote Only", "Exists only on the server", "ro", ArgbColor.FromPacked( 0xFF_7EB2F0 ), ArgbColor.FromPacked( 0xFF_255FA8 ), 50 ) );
		registry.Add( new FileStatusDescriptor( "kernel.status.nv", FileStatus.Nv, "nv", "Newer Version", "A newer version is available on the server", "nv", ArgbColor.FromPacked( 0xFF_B59EE8 ), ArgbColor.FromPacked( 0xFF_674DA6 ), 60 ) );
		registry.Add( new FileStatusDescriptor( "kernel.status.co", FileStatus.Co, "co", "Checked Out (Other)", "Checked out by another user or workstation", "co", ArgbColor.FromPacked( 0xFF_DFB45E ), ArgbColor.FromPacked( 0xFF_9A6910 ), 70 ) );
		registry.Add( new FileStatusDescriptor( "kernel.status.dt", FileStatus.Dt, "dt", "Deleted", "Marked as deleted on the server", "dt", ArgbColor.FromPacked( 0xFF_E07070 ), ArgbColor.FromPacked( 0xFF_A82A2A ), 80 ) );
		registry.Add( new FileStatusDescriptor( "kernel.status.ft", FileStatus.Ft, "ft", "Filtered", "Excluded by vault file-type filter", "ft", ArgbColor.FromPacked( 0xFF_9AA4B2 ), ArgbColor.FromPacked( 0xFF_5C6674 ), 90 ) );
	}
}

/// <summary>Context passed to ordered <see cref="IFileOpenHandler"/> implementations.</summary>
public sealed record FileOpenContext(
	EntryRow Entry,
	string LocalFilePath,
	bool IsReadOnlyPreview,
	IEditionServiceProvider Services );

/// <summary>Priority-ordered file-open handler allowing plugins to handle or intercept file launch behavior.</summary>
public interface IFileOpenHandler
{
	string HandlerId { get; }
	int Priority { get; }
	bool CanHandle( FileOpenContext context );
	Task<bool> OpenAsync( FileOpenContext context, CancellationToken ct = default );
}

/// <summary>Mutable priority-ordered registry of file-open handlers.</summary>
public interface IFileOpenHandlerRegistry
{
	event Action? Changed;
	void Add( IFileOpenHandler handler, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId );
	void Replace( string handlerId, IFileOpenHandler replacement, bool strictTarget = true );
	bool Remove( string handlerId );
	IReadOnlyList<IFileOpenHandler> GetHandlers();
	Task<bool> TryOpenAsync( FileOpenContext context, CancellationToken ct = default );
}

/// <summary>Default owner-scoped <see cref="IFileOpenHandlerRegistry"/> implementation.</summary>
public sealed class FileOpenHandlerRegistry : IFileOpenHandlerRegistry
{
	private readonly OrderedContributionLedger<IFileOpenHandler> _ledger;
	private readonly string _ownerModuleId;

	public FileOpenHandlerRegistry()
		: this( new OrderedContributionLedger<IFileOpenHandler>( static h => h.HandlerId, static h => h.Priority ), "host" )
	{
	}

	private FileOpenHandlerRegistry( OrderedContributionLedger<IFileOpenHandler> ledger, string ownerModuleId )
	{
		this._ledger = ledger;
		this._ownerModuleId = ownerModuleId;
	}

	public event Action? Changed
	{
		add => this._ledger.Changed += value;
		remove => this._ledger.Changed -= value;
	}

	public IFileOpenHandlerRegistry CreateScoped( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new FileOpenHandlerRegistry( this._ledger, ownerModuleId.Trim() );
	}

	public void Add( IFileOpenHandler handler, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId )
	{
		this._ledger.Add( this._ownerModuleId, handler, policy );
	}

	public void Replace( string handlerId, IFileOpenHandler replacement, bool strictTarget = true )
	{
		this._ledger.Replace( this._ownerModuleId, handlerId, replacement, strictTarget );
	}

	public bool Remove( string handlerId )
	{
		return this._ledger.Remove( this._ownerModuleId, handlerId );
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		this._ledger.SetModuleActive( ownerModuleId, isActive );
	}

	public int RevokeOwner( string ownerModuleId )
	{
		return this._ledger.RevokeOwner( ownerModuleId );
	}

	public IReadOnlyList<IFileOpenHandler> GetHandlers()
	{
		return this._ledger.GetOrdered();
	}

	public async Task<bool> TryOpenAsync( FileOpenContext context, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( context );
		IReadOnlyList<IFileOpenHandler> handlers = this._ledger.GetOrdered();
		for( int i = 0; i < handlers.Count; i++ ) {
			if( handlers[ i ].CanHandle( context ) && await handlers[ i ].OpenAsync( context, ct ).ConfigureAwait( false ) )
				return true;
		}
		return false;
	}
}

/// <summary>Target change-tab bucket for an entry row.</summary>
public enum ChangeBucketKind
{
	None,
	LocalPending,
	RemotePending,
}

/// <summary>Classification result placing an entry row into a pending-changes bucket.</summary>
public readonly record struct ChangeBucketClassification( ChangeBucketKind Bucket, bool CountAsModified = false );

/// <summary>Priority-ordered classifier customizing how entry rows partition into pending change buckets.</summary>
public interface IChangeBucketClassifier
{
	string ClassifierId { get; }
	int Priority { get; }
	ChangeBucketClassification? Classify( EntryRow entry );
}

/// <summary>Mutable priority-ordered registry of change-bucket classifiers.</summary>
public interface IChangeBucketClassifierRegistry
{
	event Action? Changed;
	void Add( IChangeBucketClassifier classifier, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId );
	void Replace( string classifierId, IChangeBucketClassifier replacement, bool strictTarget = true );
	bool Remove( string classifierId );
	IReadOnlyList<IChangeBucketClassifier> GetClassifiers();
	ChangeBucketClassification Classify( EntryRow entry );
}

/// <summary>Default owner-scoped <see cref="IChangeBucketClassifierRegistry"/> implementation.</summary>
public sealed class ChangeBucketClassifierRegistry : IChangeBucketClassifierRegistry
{
	private readonly OrderedContributionLedger<IChangeBucketClassifier> _ledger;
	private readonly string _ownerModuleId;

	public ChangeBucketClassifierRegistry()
		: this( new OrderedContributionLedger<IChangeBucketClassifier>( static c => c.ClassifierId, static c => c.Priority ), "host" )
	{
	}

	private ChangeBucketClassifierRegistry( OrderedContributionLedger<IChangeBucketClassifier> ledger, string ownerModuleId )
	{
		this._ledger = ledger;
		this._ownerModuleId = ownerModuleId;
	}

	public event Action? Changed
	{
		add => this._ledger.Changed += value;
		remove => this._ledger.Changed -= value;
	}

	public IChangeBucketClassifierRegistry CreateScoped( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new ChangeBucketClassifierRegistry( this._ledger, ownerModuleId.Trim() );
	}

	public void Add( IChangeBucketClassifier classifier, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId )
	{
		this._ledger.Add( this._ownerModuleId, classifier, policy );
	}

	public void Replace( string classifierId, IChangeBucketClassifier replacement, bool strictTarget = true )
	{
		this._ledger.Replace( this._ownerModuleId, classifierId, replacement, strictTarget );
	}

	public bool Remove( string classifierId )
	{
		return this._ledger.Remove( this._ownerModuleId, classifierId );
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		this._ledger.SetModuleActive( ownerModuleId, isActive );
	}

	public int RevokeOwner( string ownerModuleId )
	{
		return this._ledger.RevokeOwner( ownerModuleId );
	}

	public IReadOnlyList<IChangeBucketClassifier> GetClassifiers()
	{
		return this._ledger.GetOrdered();
	}

	public ChangeBucketClassification Classify( EntryRow entry )
	{
		ArgumentNullException.ThrowIfNull( entry );
		IReadOnlyList<IChangeBucketClassifier> classifiers = this._ledger.GetOrdered();
		for( int i = 0; i < classifiers.Count; i++ ) {
			if( classifiers[ i ].Classify( entry ) is { } custom )
				return custom;
		}

		return entry.Status switch {
			FileStatus.Lo => new ChangeBucketClassification( ChangeBucketKind.LocalPending, CountAsModified: false ),
			FileStatus.Lm or FileStatus.Cm => new ChangeBucketClassification( ChangeBucketKind.LocalPending, CountAsModified: true ),
			FileStatus.Ro or FileStatus.Nv or FileStatus.Co => new ChangeBucketClassification( ChangeBucketKind.RemotePending, CountAsModified: false ),
			_ => new ChangeBucketClassification( ChangeBucketKind.None, CountAsModified: false ),
		};
	}
}

/// <summary>Mutable search query builder context exposed to <see cref="ISearchFilterContributor"/> extensions.</summary>
public sealed record SearchQueryContributionContext(
	string? FileName,
	bool LocalOnly,
	IList<SearchPropertiesRow> ActiveProperties,
	IDictionary<string, object?> ExtraParameters );

/// <summary>Contributes custom operators, validation rules, or query clauses to Search Vault queries.</summary>
public interface ISearchFilterContributor
{
	string ContributorId { get; }
	int Priority { get; }

	IReadOnlyList<Operators>? GetAdditionalOperators( string? propertyType )
	{
		return null;
	}

	(bool IsValid, string? ErrorMessage)? ValidateFilter(
		SearchPropertiesRow property,
		Operators op,
		string? rawValue,
		string? propertyType )
	{
		return null;
	}

	void ContributeToQuery( SearchQueryContributionContext context )
	{
	}
}

/// <summary>Mutable priority-ordered registry of search filter contributors.</summary>
public interface ISearchFilterRegistry
{
	event Action? Changed;
	void Add( ISearchFilterContributor contributor, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId );
	void Replace( string contributorId, ISearchFilterContributor replacement, bool strictTarget = true );
	bool Remove( string contributorId );
	IReadOnlyList<ISearchFilterContributor> GetContributors();
}

/// <summary>Default owner-scoped <see cref="ISearchFilterRegistry"/> implementation.</summary>
public sealed class SearchFilterRegistry : ISearchFilterRegistry
{
	private readonly OrderedContributionLedger<ISearchFilterContributor> _ledger;
	private readonly string _ownerModuleId;

	public SearchFilterRegistry()
		: this( new OrderedContributionLedger<ISearchFilterContributor>( static c => c.ContributorId, static c => c.Priority ), "host" )
	{
	}

	private SearchFilterRegistry( OrderedContributionLedger<ISearchFilterContributor> ledger, string ownerModuleId )
	{
		this._ledger = ledger;
		this._ownerModuleId = ownerModuleId;
	}

	public event Action? Changed
	{
		add => this._ledger.Changed += value;
		remove => this._ledger.Changed -= value;
	}

	public ISearchFilterRegistry CreateScoped( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new SearchFilterRegistry( this._ledger, ownerModuleId.Trim() );
	}

	public void Add( ISearchFilterContributor contributor, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId )
	{
		this._ledger.Add( this._ownerModuleId, contributor, policy );
	}

	public void Replace( string contributorId, ISearchFilterContributor replacement, bool strictTarget = true )
	{
		this._ledger.Replace( this._ownerModuleId, contributorId, replacement, strictTarget );
	}

	public bool Remove( string contributorId )
	{
		return this._ledger.Remove( this._ownerModuleId, contributorId );
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		this._ledger.SetModuleActive( ownerModuleId, isActive );
	}

	public int RevokeOwner( string ownerModuleId )
	{
		return this._ledger.RevokeOwner( ownerModuleId );
	}

	public IReadOnlyList<ISearchFilterContributor> GetContributors()
	{
		return this._ledger.GetOrdered();
	}
}