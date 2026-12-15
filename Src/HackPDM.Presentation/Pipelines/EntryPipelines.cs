using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.FileManager;

namespace HackPDM.Presentation.Pipelines;

/// <summary>Read-only column registry resolving custom and built-in entry columns, sort keys, and group keys.</summary>
public interface IEntryColumnReader
{
	event Action<SlotChangeEvent>? ColumnsChanged;
	IReadOnlyList<EntryColumnContribution> GetAllColumns();
	EntryColumnContribution? GetColumn( string columnKey );
	bool TryGetSortKey( string? columnKey, out Func<EntryRow, IComparable?> key );
	bool TryGetGroupKey( string? columnKey, out Func<EntryRow, IComparable?> key );
}

/// <summary>Mutable entry-column registry backed by <see cref="UiSlotKeys.FileManagerEntryColumns"/>.</summary>
public interface IEntryColumnRegistry : IEntryColumnReader
{
	void Add( EntryColumnContribution column, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId );
	void Modify( string contributionId, Func<EntryColumnContribution, EntryColumnContribution> transform, int priority = 0 );
	void Replace( string contributionId, EntryColumnContribution replacement, bool strictTarget = true );
	void Remove( string contributionId, bool strictTarget = false );
}

/// <summary>Single-source-of-truth column registry delegating storage to the slot graph and falling back to <see cref="EntryRowKeys"/>.</summary>
public sealed class EntryColumnRegistry : IEntryColumnRegistry
{
	private readonly IUiSlotRegistry _registry;
	private readonly IUiSlotReader _reader;
	private readonly EntryColumnRegistry? _root;

	public EntryColumnRegistry( IUiSlotRegistry registry, IUiSlotReader reader )
		: this( registry, reader, root: null )
	{
		this._reader.SlotChanged += this.OnSlotChanged;
	}

	private EntryColumnRegistry( IUiSlotRegistry registry, IUiSlotReader reader, EntryColumnRegistry? root )
	{
		ArgumentNullException.ThrowIfNull( registry );
		ArgumentNullException.ThrowIfNull( reader );
		this._registry = registry;
		this._reader = reader;
		this._root = root;
	}

	public event Action<SlotChangeEvent>? ColumnsChanged
	{
		add
		{
			if( this._root is not null )
				this._root.ColumnsChanged += value;
			else
				this._columnsChanged += value;
		}
		remove
		{
			if( this._root is not null )
				this._root.ColumnsChanged -= value;
			else
				this._columnsChanged -= value;
		}
	}

	private event Action<SlotChangeEvent>? _columnsChanged;

	public IEntryColumnRegistry CreateScoped( IUiSlotRegistry scopedSlotRegistry )
	{
		ArgumentNullException.ThrowIfNull( scopedSlotRegistry );
		return new EntryColumnRegistry( scopedSlotRegistry, this._reader, this._root ?? this );
	}

	public void Add( EntryColumnContribution column, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId )
	{
		this._registry.Add( UiSlotKeys.FileManagerEntryColumns, column, policy );
	}

	public void Modify( string contributionId, Func<EntryColumnContribution, EntryColumnContribution> transform, int priority = 0 )
	{
		this._registry.Modify( UiSlotKeys.FileManagerEntryColumns, contributionId, transform, priority );
	}

	public void Replace( string contributionId, EntryColumnContribution replacement, bool strictTarget = true )
	{
		this._registry.Replace( UiSlotKeys.FileManagerEntryColumns, contributionId, replacement, strictTarget );
	}

	public void Remove( string contributionId, bool strictTarget = false )
	{
		this._registry.Remove( UiSlotKeys.FileManagerEntryColumns, contributionId, strictTarget );
	}

	public IReadOnlyList<EntryColumnContribution> GetAllColumns()
	{
		return this._reader.Get<EntryColumnContribution>( UiSlotKeys.FileManagerEntryColumns );
	}

	public EntryColumnContribution? GetColumn( string columnKey )
	{
		if( string.IsNullOrWhiteSpace( columnKey ) )
			return null;
		IReadOnlyList<EntryColumnContribution> columns = this.GetAllColumns();
		for( int i = 0; i < columns.Count; i++ ) {
			if( string.Equals( columns[ i ].ColumnKey, columnKey, StringComparison.OrdinalIgnoreCase ) )
				return columns[ i ];
		}
		return null;
	}

	public bool TryGetSortKey( string? columnKey, out Func<EntryRow, IComparable?> key )
	{
		if( !string.IsNullOrWhiteSpace( columnKey ) && this.GetColumn( columnKey ) is { } col ) {
			key = col.SortKeySelector is { } selector
				? row => AsComparable( selector( row ) )
				: row => col.FormatText( row );
			return true;
		}
		return EntryRowKeys.TryGetSortKey( columnKey, out key );
	}

	public bool TryGetGroupKey( string? columnKey, out Func<EntryRow, IComparable?> key )
	{
		if( !string.IsNullOrWhiteSpace( columnKey ) && this.GetColumn( columnKey ) is { } col ) {
			key = col.GroupKeySelector is { } groupSelector
				? row => groupSelector( row )
				: col.SortKeySelector is { } sortSelector
					? row => AsComparable( sortSelector( row ) )
					: row => col.FormatText( row );
			return true;
		}
		return EntryRowKeys.TryGetGroupKey( columnKey, out key );
	}

	private void OnSlotChanged( SlotChangeEvent change )
	{
		if( string.Equals( change.SlotKey, UiSlotKeys.FileManagerEntryColumns, StringComparison.Ordinal ) )
			this._columnsChanged?.Invoke( change );
	}

	private static IComparable? AsComparable( object? value )
	{
		return value switch {
			null => null,
			IComparable comparable => comparable,
			_ => value.ToString(),
		};
	}
}

/// <summary>Read-only inspector tab reader backed by <see cref="UiSlotKeys.FileManagerInspectorTabs"/>.</summary>
public interface IInspectorTabReader
{
	event Action<SlotChangeEvent>? TabsChanged;
	IReadOnlyList<InspectorTabContribution> GetTabs();
	InspectorTabContribution? GetTab( string tabId );
}

/// <summary>Mutable inspector tab registry backed by <see cref="UiSlotKeys.FileManagerInspectorTabs"/>.</summary>
public interface IInspectorTabRegistry : IInspectorTabReader
{
	void Add( InspectorTabContribution tab, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId );
	void Modify( string contributionId, Func<InspectorTabContribution, InspectorTabContribution> transform, int priority = 0 );
	void Replace( string contributionId, InspectorTabContribution replacement, bool strictTarget = true );
	void Remove( string contributionId, bool strictTarget = false );
}

/// <summary>Single-source-of-truth inspector tab registry backed by the slot graph.</summary>
public sealed class InspectorTabRegistry : IInspectorTabRegistry
{
	private readonly IUiSlotRegistry _registry;
	private readonly IUiSlotReader _reader;
	private readonly InspectorTabRegistry? _root;

	public InspectorTabRegistry( IUiSlotRegistry registry, IUiSlotReader reader )
		: this( registry, reader, root: null )
	{
		this._reader.SlotChanged += this.OnSlotChanged;
	}

	private InspectorTabRegistry( IUiSlotRegistry registry, IUiSlotReader reader, InspectorTabRegistry? root )
	{
		ArgumentNullException.ThrowIfNull( registry );
		ArgumentNullException.ThrowIfNull( reader );
		this._registry = registry;
		this._reader = reader;
		this._root = root;
	}

	public event Action<SlotChangeEvent>? TabsChanged
	{
		add
		{
			if( this._root is not null )
				this._root.TabsChanged += value;
			else
				this._tabsChanged += value;
		}
		remove
		{
			if( this._root is not null )
				this._root.TabsChanged -= value;
			else
				this._tabsChanged -= value;
		}
	}

	private event Action<SlotChangeEvent>? _tabsChanged;

	public IInspectorTabRegistry CreateScoped( IUiSlotRegistry scopedSlots )
	{
		ArgumentNullException.ThrowIfNull( scopedSlots );
		return new InspectorTabRegistry( scopedSlots, this._reader, this._root ?? this );
	}

	public void Add( InspectorTabContribution tab, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId )
	{
		this._registry.Add( UiSlotKeys.FileManagerInspectorTabs, tab, policy );
	}

	public void Modify( string contributionId, Func<InspectorTabContribution, InspectorTabContribution> transform, int priority = 0 )
	{
		this._registry.Modify( UiSlotKeys.FileManagerInspectorTabs, contributionId, transform, priority );
	}

	public void Replace( string contributionId, InspectorTabContribution replacement, bool strictTarget = true )
	{
		this._registry.Replace( UiSlotKeys.FileManagerInspectorTabs, contributionId, replacement, strictTarget );
	}

	public void Remove( string contributionId, bool strictTarget = false )
	{
		this._registry.Remove( UiSlotKeys.FileManagerInspectorTabs, contributionId, strictTarget );
	}

	public IReadOnlyList<InspectorTabContribution> GetTabs()
	{
		return this._reader.Get<InspectorTabContribution>( UiSlotKeys.FileManagerInspectorTabs );
	}

	public InspectorTabContribution? GetTab( string tabId )
	{
		if( string.IsNullOrWhiteSpace( tabId ) )
			return null;
		IReadOnlyList<InspectorTabContribution> tabs = this.GetTabs();
		for( int i = 0; i < tabs.Count; i++ ) {
			if( string.Equals( tabs[ i ].TabId, tabId, StringComparison.OrdinalIgnoreCase ) )
				return tabs[ i ];
		}
		return null;
	}

	private void OnSlotChanged( SlotChangeEvent change )
	{
		if( string.Equals( change.SlotKey, UiSlotKeys.FileManagerInspectorTabs, StringComparison.Ordinal ) )
			this._tabsChanged?.Invoke( change );
	}
}

/// <summary>Context evaluated by <see cref="IEntryFilter"/> pipeline stages.</summary>
public sealed record EntryFilterContext( string? FolderPath, bool ShowInactive, string? SearchText );

/// <summary>Ordered predicate filtering File Manager entry rows.</summary>
public interface IEntryFilter
{
	string FilterId { get; }
	int Priority { get; }
	bool ShouldInclude( EntryRow entry, EntryFilterContext context );
}

/// <summary>Mutable priority-ordered pipeline of entry filters.</summary>
public interface IEntryFilterPipeline
{
	event Action? Changed;
	void Add( IEntryFilter filter, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId );
	void Replace( string filterId, IEntryFilter replacement, bool strictTarget = true );
	bool Remove( string filterId );
	IReadOnlyList<IEntryFilter> GetFilters();
	IReadOnlyList<EntryRow> Apply( IReadOnlyList<EntryRow> entries, EntryFilterContext context );
}

/// <summary>Default owner-scoped <see cref="IEntryFilterPipeline"/> implementation.</summary>
public sealed class EntryFilterPipeline : IEntryFilterPipeline
{
	private readonly OrderedContributionLedger<IEntryFilter> _ledger;
	private readonly string _ownerModuleId;

	public EntryFilterPipeline()
		: this( new OrderedContributionLedger<IEntryFilter>( static f => f.FilterId, static f => f.Priority ), "host" )
	{
	}

	private EntryFilterPipeline( OrderedContributionLedger<IEntryFilter> ledger, string ownerModuleId )
	{
		this._ledger = ledger;
		this._ownerModuleId = ownerModuleId;
	}

	public event Action? Changed
	{
		add => this._ledger.Changed += value;
		remove => this._ledger.Changed -= value;
	}

	public IEntryFilterPipeline CreateScoped( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new EntryFilterPipeline( this._ledger, ownerModuleId.Trim() );
	}

	public void Add( IEntryFilter filter, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId )
	{
		this._ledger.Add( this._ownerModuleId, filter, policy );
	}

	public void Replace( string filterId, IEntryFilter replacement, bool strictTarget = true )
	{
		this._ledger.Replace( this._ownerModuleId, filterId, replacement, strictTarget );
	}

	public bool Remove( string filterId )
	{
		return this._ledger.Remove( this._ownerModuleId, filterId );
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		this._ledger.SetModuleActive( ownerModuleId, isActive );
	}

	public int RevokeOwner( string ownerModuleId )
	{
		return this._ledger.RevokeOwner( ownerModuleId );
	}

	public IReadOnlyList<IEntryFilter> GetFilters()
	{
		return this._ledger.GetOrdered();
	}

	public IReadOnlyList<EntryRow> Apply( IReadOnlyList<EntryRow> entries, EntryFilterContext context )
	{
		ArgumentNullException.ThrowIfNull( entries );
		ArgumentNullException.ThrowIfNull( context );

		IReadOnlyList<IEntryFilter> filters = this._ledger.GetOrdered();
		if( filters.Count == 0 || entries.Count == 0 )
			return entries;

		List<EntryRow> result = new( entries.Count );
		for( int i = 0; i < entries.Count; i++ ) {
			EntryRow row = entries[ i ];
			bool keep = true;
			for( int f = 0; f < filters.Count; f++ ) {
				if( !filters[ f ].ShouldInclude( row, context ) ) {
					keep = false;
					break;
				}
			}
			if( keep )
				result.Add( row );
		}
		return result;
	}
}

/// <summary>Zero-allocation folder metadata view passed to <see cref="IFolderFilter"/> implementations.</summary>
public readonly record struct FolderFilterNode(
	string Name,
	int DirectoryId,
	FolderOriginKind Origin,
	bool IsDeleted,
	bool ExistsLocally,
	bool HasChildren );

/// <summary>Ordered predicate filtering folder tree nodes.</summary>
public interface IFolderFilter
{
	string FilterId { get; }
	int Priority { get; }
	bool ShouldInclude( DirectoryNode node, string? query );

	bool ShouldInclude( in FolderFilterNode node, string? query )
	{
		DirectoryNode legacy = new( node.Name, node.DirectoryId )
		{
			ExistsLocally = node.ExistsLocally,
			IsDeleted = node.IsDeleted,
		};
		return this.ShouldInclude( legacy, query );
	}
}

/// <summary>Mutable priority-ordered pipeline of folder filters.</summary>
public interface IFolderFilterPipeline
{
	event Action? Changed;
	void Add( IFolderFilter filter, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId );
	void Replace( string filterId, IFolderFilter replacement, bool strictTarget = true );
	bool Remove( string filterId );
	IReadOnlyList<IFolderFilter> GetFilters();
	bool ShouldInclude( DirectoryNode node, string? query );
	bool ShouldInclude( in FolderFilterNode node, string? query );
}

/// <summary>Default owner-scoped <see cref="IFolderFilterPipeline"/> implementation.</summary>
public sealed class FolderFilterPipeline : IFolderFilterPipeline
{
	private readonly OrderedContributionLedger<IFolderFilter> _ledger;
	private readonly string _ownerModuleId;

	public FolderFilterPipeline()
		: this( new OrderedContributionLedger<IFolderFilter>( static f => f.FilterId, static f => f.Priority ), "host" )
	{
	}

	private FolderFilterPipeline( OrderedContributionLedger<IFolderFilter> ledger, string ownerModuleId )
	{
		this._ledger = ledger;
		this._ownerModuleId = ownerModuleId;
	}

	public event Action? Changed
	{
		add => this._ledger.Changed += value;
		remove => this._ledger.Changed -= value;
	}

	public IFolderFilterPipeline CreateScoped( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new FolderFilterPipeline( this._ledger, ownerModuleId.Trim() );
	}

	public void Add( IFolderFilter filter, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId )
	{
		this._ledger.Add( this._ownerModuleId, filter, policy );
	}

	public void Replace( string filterId, IFolderFilter replacement, bool strictTarget = true )
	{
		this._ledger.Replace( this._ownerModuleId, filterId, replacement, strictTarget );
	}

	public bool Remove( string filterId )
	{
		return this._ledger.Remove( this._ownerModuleId, filterId );
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		this._ledger.SetModuleActive( ownerModuleId, isActive );
	}

	public int RevokeOwner( string ownerModuleId )
	{
		return this._ledger.RevokeOwner( ownerModuleId );
	}

	public IReadOnlyList<IFolderFilter> GetFilters()
	{
		return this._ledger.GetOrdered();
	}

	public bool ShouldInclude( DirectoryNode node, string? query )
	{
		ArgumentNullException.ThrowIfNull( node );
		IReadOnlyList<IFolderFilter> filters = this._ledger.GetOrdered();
		for( int i = 0; i < filters.Count; i++ ) {
			if( !filters[ i ].ShouldInclude( node, query ) )
				return false;
		}
		return true;
	}

	public bool ShouldInclude( in FolderFilterNode node, string? query )
	{
		IReadOnlyList<IFolderFilter> filters = this._ledger.GetOrdered();
		if( filters.Count == 0 ) {
			return true;
		}
		for( int i = 0; i < filters.Count; i++ ) {
			if( !filters[ i ].ShouldInclude( in node, query ) ) {
				return false;
			}
		}
		return true;
	}
}

/// <summary>Weakly-keyed per-row extension metadata store used by <see cref="IEntryRowEnricher"/> and custom columns.</summary>
public interface IEntryRowMetadataBag
{
	void Set<T>( EntryRow row, string key, T value );
	bool TryGet<T>( EntryRow row, string key, out T? value );
	bool Remove( EntryRow row, string key );
}

/// <summary>Memory-safe <see cref="ConditionalWeakTable{TKey, TValue}"/>-backed entry metadata store.</summary>
public sealed class EntryRowMetadataBag : IEntryRowMetadataBag
{
	private readonly ConditionalWeakTable<EntryRow, ConcurrentDictionary<string, object?>> _table = new();

	public void Set<T>( EntryRow row, string key, T value )
	{
		ArgumentNullException.ThrowIfNull( row );
		ArgumentException.ThrowIfNullOrWhiteSpace( key );
		this._table.GetOrCreateValue( row )[ key ] = value;
	}

	public bool TryGet<T>( EntryRow row, string key, out T? value )
	{
		ArgumentNullException.ThrowIfNull( row );
		if( !string.IsNullOrWhiteSpace( key )
			&& this._table.TryGetValue( row, out ConcurrentDictionary<string, object?>? bag )
			&& bag.TryGetValue( key, out object? raw )
			&& raw is T typed ) {
			value = typed;
			return true;
		}
		value = default;
		return false;
	}

	public bool Remove( EntryRow row, string key )
	{
		ArgumentNullException.ThrowIfNull( row );
		return !string.IsNullOrWhiteSpace( key )
			&& this._table.TryGetValue( row, out ConcurrentDictionary<string, object?>? bag )
			&& bag.TryRemove( key, out _ );
	}
}

/// <summary>Attaches derived or external metadata onto loaded <see cref="EntryRow"/> snapshots without modifying Core models.</summary>
public interface IEntryRowEnricher
{
	string EnricherId { get; }
	int Priority { get; }
	ValueTask EnrichAsync( IReadOnlyList<EntryRow> rows, IEntryRowMetadataBag metadata, CancellationToken ct = default );
}

/// <summary>Mutable priority-ordered pipeline of entry row enrichers.</summary>
public interface IEntryRowEnricherPipeline
{
	event Action? Changed;
	IEntryRowMetadataBag Metadata { get; }
	void Add( IEntryRowEnricher enricher, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId );
	void Replace( string enricherId, IEntryRowEnricher replacement, bool strictTarget = true );
	bool Remove( string enricherId );
	IReadOnlyList<IEntryRowEnricher> GetEnrichers();
	Task EnrichAsync( IReadOnlyList<EntryRow> rows, CancellationToken ct = default );
}

/// <summary>Default owner-scoped <see cref="IEntryRowEnricherPipeline"/> implementation.</summary>
public sealed class EntryRowEnricherPipeline : IEntryRowEnricherPipeline
{
	private readonly OrderedContributionLedger<IEntryRowEnricher> _ledger;
	private readonly string _ownerModuleId;

	public EntryRowEnricherPipeline()
		: this(
			new OrderedContributionLedger<IEntryRowEnricher>( static e => e.EnricherId, static e => e.Priority ),
			new EntryRowMetadataBag(),
			"host" )
	{
	}

	private EntryRowEnricherPipeline(
		OrderedContributionLedger<IEntryRowEnricher> ledger,
		IEntryRowMetadataBag metadata,
		string ownerModuleId )
	{
		this._ledger = ledger;
		this.Metadata = metadata;
		this._ownerModuleId = ownerModuleId;
	}

	public IEntryRowMetadataBag Metadata { get; }

	public event Action? Changed
	{
		add => this._ledger.Changed += value;
		remove => this._ledger.Changed -= value;
	}

	public IEntryRowEnricherPipeline CreateScoped( string ownerModuleId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( ownerModuleId );
		return new EntryRowEnricherPipeline( this._ledger, this.Metadata, ownerModuleId.Trim() );
	}

	public void Add( IEntryRowEnricher enricher, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId )
	{
		this._ledger.Add( this._ownerModuleId, enricher, policy );
	}

	public void Replace( string enricherId, IEntryRowEnricher replacement, bool strictTarget = true )
	{
		this._ledger.Replace( this._ownerModuleId, enricherId, replacement, strictTarget );
	}

	public bool Remove( string enricherId )
	{
		return this._ledger.Remove( this._ownerModuleId, enricherId );
	}

	public void SetModuleActive( string ownerModuleId, bool isActive )
	{
		this._ledger.SetModuleActive( ownerModuleId, isActive );
	}

	public int RevokeOwner( string ownerModuleId )
	{
		return this._ledger.RevokeOwner( ownerModuleId );
	}

	public IReadOnlyList<IEntryRowEnricher> GetEnrichers()
	{
		return this._ledger.GetOrdered();
	}

	public async Task EnrichAsync( IReadOnlyList<EntryRow> rows, CancellationToken ct = default )
	{
		ArgumentNullException.ThrowIfNull( rows );
		if( rows.Count == 0 )
			return;
		IReadOnlyList<IEntryRowEnricher> enrichers = this._ledger.GetOrdered();
		for( int i = 0; i < enrichers.Count; i++ ) {
			await enrichers[ i ].EnrichAsync( rows, this.Metadata, ct ).ConfigureAwait( false );
		}
	}
}