using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.FileManager;

using Microsoft.UI.Xaml;

using WinUI.TableView;

namespace HackPDM.Controls;

/// <summary>Descriptor registering open load, sort, and clear handlers for an inspector detail tab.</summary>
public sealed record DetailTabStoreHandler(
	string TabId,
	Func<EntryRow, CancellationToken, Func<bool>?, Task> LoadAsync,
	Func<string, bool, bool> Sort,
	Action Clear,
	Func<int>? GetCount = null );

/// <summary>
/// Open, extensible observable backing store and loader for entry detail inspector tabs
/// (pre-populated with History, Where Used, Dependents, Properties, and Info handlers).
/// </summary>
public sealed class EntryDetailStore
{
	public static readonly string[] TabNames =
	[
		PdmConstants.HistoryTab,
		PdmConstants.ParentTab,
		PdmConstants.ChildTab,
		PdmConstants.PropertiesTab,
		PdmConstants.InfoTab,
	];

	private readonly IQueryEntryDetails _details;
	private readonly Dictionary<string, DetailTabStoreHandler> _handlers = new( StringComparer.Ordinal );
	private readonly HashSet<string> _loadedTabs = new( StringComparer.Ordinal );
	private (int? Id, int? LatestId, string? FullName, FileStatus Status)? _loadedEntryKey;

	public EntryDetailStore( IQueryEntryDetails details )
	{
		ArgumentNullException.ThrowIfNull( details );
		this._details = details;
		this.RegisterBuiltInTabs();
	}

	public RangeObservableCollection<HistoryRow> History { get; } = [];
	public RangeObservableCollection<ParentRow> Parents { get; } = [];
	public RangeObservableCollection<ChildrenRow> Children { get; } = [];
	public RangeObservableCollection<PropertiesRow> Properties { get; } = [];
	public RangeObservableCollection<VersionRow> Versions { get; } = [];

	public bool WhereUsedAllVersions { get; private set; }

	/// <summary>Registers or replaces a tab loader/sorter handler in this detail store.</summary>
	public void RegisterTab( DetailTabStoreHandler handler )
	{
		ArgumentNullException.ThrowIfNull( handler );
		ArgumentException.ThrowIfNullOrWhiteSpace( handler.TabId );
		this._handlers[ handler.TabId ] = handler;
	}

	public bool RemoveTab( string tabId )
	{
		if( string.IsNullOrWhiteSpace( tabId ) ) {
			return false;
		}
		this._loadedTabs.Remove( tabId );
		return this._handlers.Remove( tabId );
	}

	public bool SetWhereUsedAllVersions( bool allVersions )
	{
		if( this.WhereUsedAllVersions == allVersions ) {
			return false;
		}
		this.WhereUsedAllVersions = allVersions;
		this._loadedTabs.Remove( PdmConstants.ParentTab );
		return true;
	}

	public void InvalidateTab( string tabName )
	{
		this._loadedTabs.Remove( tabName );
	}

	public bool IsTabRegistered( string? tabName )
	{
		return !string.IsNullOrWhiteSpace( tabName ) && this._handlers.ContainsKey( tabName );
	}

	public int GetTabItemCount( string? tabName )
	{
		if( string.IsNullOrWhiteSpace( tabName )
			|| !this._handlers.TryGetValue( tabName, out DetailTabStoreHandler? handler )
			|| handler.GetCount is null ) {
			return -1;
		}
		return handler.GetCount();
	}

	public bool IsTabLoaded( string? tabName, EntryRow entry )
	{
		return tabName is not null && this._loadedEntryKey == EntryKeyOf( entry ) && this._loadedTabs.Contains( tabName );
	}

	public void Clear()
	{
		this._loadedEntryKey = null;
		this._loadedTabs.Clear();
		foreach( DetailTabStoreHandler handler in this._handlers.Values ) {
			handler.Clear();
		}
	}

	public Task LoadTabAsync( string? tabName, EntryRow entry, CancellationToken token, Func<bool>? canApply = null )
	{
		if( string.IsNullOrWhiteSpace( tabName ) || this.IsTabLoaded( tabName, entry ) ) {
			return Task.CompletedTask;
		}
		if( this._handlers.TryGetValue( tabName, out DetailTabStoreHandler? handler ) ) {
			return handler.LoadAsync( entry, token, canApply );
		}
		return Task.CompletedTask;
	}

	public bool SortTab( string tabName, string sortMemberPath, bool descending )
	{
		if( string.IsNullOrWhiteSpace( tabName ) || !this._handlers.TryGetValue( tabName, out DetailTabStoreHandler? handler ) ) {
			return false;
		}
		return handler.Sort( sortMemberPath, descending );
	}

	private void RegisterBuiltInTabs()
	{
		this.RegisterTab( new DetailTabStoreHandler(
			PdmConstants.HistoryTab,
			( entry, token, canApply ) => this.LoadCollectionAsync(
				PdmConstants.HistoryTab,
				EntryKeyOf( entry ),
				this.History,
				Task.Run( () => this._details.GetHistoryAsync( entry, token ), token ),
				token,
				canApply ),
			( field, desc ) => SortByKey( this.History, field, desc, static f => f switch {
				nameof( HistoryRow.Version ) => static r => r.Version,
				nameof( HistoryRow.ModUser ) => static r => r.ModUser?.name ?? string.Empty,
				nameof( HistoryRow.ModDate ) => static r => r.ModDate,
				nameof( HistoryRow.Size ) => static r => r.Size,
				nameof( HistoryRow.RelDate ) => static r => r.RelDate,
				_ => null,
			} ),
			() => this.History.ClearIfNonEmpty(),
			() => this.History.Count ) );

		this.RegisterTab( new DetailTabStoreHandler(
			PdmConstants.ParentTab,
			( entry, token, canApply ) => {
				bool requestedAllVersions = this.WhereUsedAllVersions;
				return this.LoadCollectionAsync(
					PdmConstants.ParentTab,
					EntryKeyOf( entry ),
					this.Parents,
					Task.Run( () => this._details.GetParentsAsync( entry, requestedAllVersions, token ), token ),
					token,
					() => this.WhereUsedAllVersions == requestedAllVersions && ( canApply?.Invoke() ?? true ) );
			},
			( field, desc ) => SortByKey( this.Parents, field, desc, static f => f switch {
				nameof( ParentRow.Version ) => static r => r.Version,
				nameof( ParentRow.Name ) => static r => r.Name ?? string.Empty,
				nameof( ParentRow.BasePath ) => static r => r.BasePath ?? string.Empty,
				_ => null,
			} ),
			() => this.Parents.ClearIfNonEmpty(),
			() => this.Parents.Count ) );

		this.RegisterTab( new DetailTabStoreHandler(
			PdmConstants.ChildTab,
			( entry, token, canApply ) => this.LoadCollectionAsync(
				PdmConstants.ChildTab,
				EntryKeyOf( entry ),
				this.Children,
				Task.Run( () => this._details.GetChildrenAsync( entry, token ), token ),
				token,
				canApply ),
			( field, desc ) => SortByKey( this.Children, field, desc, static f => f switch {
				nameof( ChildrenRow.Version ) => static r => r.Version,
				nameof( ChildrenRow.Name ) => static r => r.Name ?? string.Empty,
				nameof( ChildrenRow.BasePath ) => static r => r.BasePath ?? string.Empty,
				_ => null,
			} ),
			() => this.Children.ClearIfNonEmpty(),
			() => this.Children.Count ) );

		this.RegisterTab( new DetailTabStoreHandler(
			PdmConstants.PropertiesTab,
			( entry, token, canApply ) => this.LoadCollectionAsync(
				PdmConstants.PropertiesTab,
				EntryKeyOf( entry ),
				this.Properties,
				Task.Run( () => this._details.GetPropertiesAsync( entry, token ), token ),
				token,
				canApply ),
			( field, desc ) => SortByKey( this.Properties, field, desc, static f => f switch {
				nameof( PropertiesRow.Version ) => static r => r.Version,
				nameof( PropertiesRow.Name ) => static r => r.Name ?? string.Empty,
				nameof( PropertiesRow.Configuration ) => static r => r.Configuration ?? string.Empty,
				nameof( PropertiesRow.Type ) => static r => r.Type?.ToString() ?? string.Empty,
				nameof( PropertiesRow.ValueData ) => static r => r.ValueData as IComparable ?? r.ValueData?.ToString(),
				_ => null,
			} ),
			() => this.Properties.ClearIfNonEmpty(),
			() => this.Properties.Count ) );

		this.RegisterTab( new DetailTabStoreHandler(
			PdmConstants.InfoTab,
			( entry, token, canApply ) => this.LoadCollectionAsync(
				PdmConstants.InfoTab,
				EntryKeyOf( entry ),
				this.Versions,
				Task.Run( () => this._details.GetVersionInfoAsync( entry, token ), token ),
				token,
				canApply ),
			( field, desc ) => SortByKey( this.Versions, field, desc, static f => f switch {
				nameof( VersionRow.Id ) => static r => r.Id,
				nameof( VersionRow.FileSize ) => static r => r.FileSize,
				nameof( VersionRow.DirectoryId ) => static r => r.DirectoryId,
				nameof( VersionRow.NodeId ) => static r => r.NodeId,
				nameof( VersionRow.EntryId ) => static r => r.EntryId,
				nameof( VersionRow.AttachmentId ) => static r => r.AttachmentId,
				nameof( VersionRow.ModifyDate ) => static r => r.ModifyDate,
				nameof( VersionRow.Checksum ) => static r => r.Checksum ?? string.Empty,
				nameof( VersionRow.OdooCompletePath ) => static r => r.OdooCompletePath ?? string.Empty,
				_ => null,
			} ),
			() => this.Versions.ClearIfNonEmpty(),
			() => this.Versions.Count ) );
	}

	private static (int? Id, int? LatestId, string? FullName, FileStatus Status) EntryKeyOf( EntryRow entry )
	{
		return (entry.Id, entry.LatestId, entry.FullName, entry.Status);
	}

	private static bool SortByKey<TRow>(
		RangeObservableCollection<TRow> collection,
		string sortMemberPath,
		bool descending,
		Func<string, Func<TRow, IComparable?>?> resolveSelector )
	{
		Func<TRow, IComparable?>? keySelector = resolveSelector( sortMemberPath );
		if( keySelector is null ) {
			return false;
		}
		if( collection.Count <= 1 ) {
			return true;
		}
		List<TRow> sorted = descending
			? [ .. collection.OrderByDescending( keySelector, SafeComparableComparer.Instance ) ]
			: [ .. collection.OrderBy( keySelector, SafeComparableComparer.Instance ) ];
		collection.ReplaceAll( sorted );
		return true;
	}

	private async Task LoadCollectionAsync<TRow>(
		string tabName,
		(int? Id, int? LatestId, string? FullName, FileStatus Status) key,
		RangeObservableCollection<TRow> target,
		Task<List<TRow>> fetch,
		CancellationToken token,
		Func<bool>? canApply )
	{
		List<TRow> rows = await fetch;
		if( token.IsCancellationRequested || canApply?.Invoke() == false ) {
			return;
		}
		target.ReplaceAll( rows );
		if( this._loadedEntryKey != key ) {
			this._loadedEntryKey = key;
			this._loadedTabs.Clear();
		}
		this._loadedTabs.Add( tabName );
	}
}

/// <summary>Declarative column definition for read-only <see cref="TableView"/> template tables.</summary>
internal readonly record struct TableColumnSpec(
	string Header,
	string TemplateKey,
	double Width = 0,
	double MinWidth = 0,
	string? SortMemberPath = null,
	bool CanSort = true );

/// <summary>Populates <see cref="TableView"/> template columns from compact <see cref="TableColumnSpec"/> tables.</summary>
internal static class TableColumns
{
	public static void Populate(
		TableView table,
		ResourceDictionary? localResources,
		params ReadOnlySpan<TableColumnSpec> specs )
	{
		table.Columns.Clear();
		foreach( TableColumnSpec spec in specs ) {
			TableViewTemplateColumn column = new()
			{
				Header = spec.Header,
				Width = spec.Width > 0 ? new GridLength( spec.Width ) : new GridLength( 1, GridUnitType.Star ),
				CellTemplate = ResolveTemplate( localResources, spec.TemplateKey ),
				CanSort = spec.CanSort,
			};
			if( spec.MinWidth > 0 ) {
				column.MinWidth = spec.MinWidth;
			}
			if( spec.SortMemberPath is not null ) {
				column.SortMemberPath = spec.SortMemberPath;
			}
			table.Columns.Add( column );
		}
	}

	private static DataTemplate ResolveTemplate( ResourceDictionary? localResources, string key )
	{
		if( localResources is not null
			&& localResources.TryGetValue( key, out object? local )
			&& local is DataTemplate localTemplate ) {
			return localTemplate;
		}
		if( Application.Current.Resources.TryGetValue( key, out object? app ) && app is DataTemplate appTemplate ) {
			return appTemplate;
		}
		throw new KeyNotFoundException( $"DataTemplate resource '{key}' was not found." );
	}
}