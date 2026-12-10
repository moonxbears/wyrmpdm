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

/// <summary>
/// Shared observable backing store and loader for the five entry detail tables
/// (History, Where Used, Dependents, Properties, Info).
/// </summary>
public sealed class EntryDetailStore( IQueryEntryDetails details )
{
	public static readonly string[] TabNames =
	[
		PdmConstants.HistoryTab,
		PdmConstants.ParentTab,
		PdmConstants.ChildTab,
		PdmConstants.PropertiesTab,
		PdmConstants.InfoTab,
	];

	private readonly IQueryEntryDetails _details = details;
	private readonly HashSet<string> _loadedTabs = new( StringComparer.Ordinal );
	private (int? Id, int? LatestId, string? FullName, FileStatus Status)? _loadedEntryKey;

	public RangeObservableCollection<HistoryRow> History { get; } = [];
	public RangeObservableCollection<ParentRow> Parents { get; } = [];
	public RangeObservableCollection<ChildrenRow> Children { get; } = [];
	public RangeObservableCollection<PropertiesRow> Properties { get; } = [];
	public RangeObservableCollection<VersionRow> Versions { get; } = [];

	public bool WhereUsedAllVersions { get; private set; }

	public bool SetWhereUsedAllVersions( bool allVersions )
	{
		if( WhereUsedAllVersions == allVersions )
			return false;
		WhereUsedAllVersions = allVersions;
		_loadedTabs.Remove( PdmConstants.ParentTab );
		return true;
	}

	public void InvalidateTab( string tabName ) => _loadedTabs.Remove( tabName );

	public bool IsTabLoaded( string? tabName, EntryRow entry )
		=> tabName is not null && _loadedEntryKey == EntryKeyOf( entry ) && _loadedTabs.Contains( tabName );

	public void Clear()
	{
		_loadedEntryKey = null;
		_loadedTabs.Clear();
		History.ClearIfNonEmpty();
		Parents.ClearIfNonEmpty();
		Children.ClearIfNonEmpty();
		Properties.ClearIfNonEmpty();
		Versions.ClearIfNonEmpty();
	}

	public Task LoadTabAsync( string? tabName, EntryRow entry, CancellationToken token, Func<bool>? canApply = null )
	{
		if( IsTabLoaded( tabName, entry ) )
			return Task.CompletedTask;
		(int? Id, int? LatestId, string? FullName, FileStatus Status) key = EntryKeyOf( entry );
		switch( tabName )
		{
			case PdmConstants.HistoryTab:
				return LoadAsync( tabName, key, History, _details.GetHistoryAsync( entry, token ), token, canApply );
			case PdmConstants.ParentTab:
			{
				bool requestedAllVersions = WhereUsedAllVersions;
				return LoadAsync(
					tabName,
					key,
					Parents,
					_details.GetParentsAsync( entry, requestedAllVersions, token ),
					token,
					() => WhereUsedAllVersions == requestedAllVersions && ( canApply?.Invoke() ?? true ) );
			}
			case PdmConstants.ChildTab:
				return LoadAsync( tabName, key, Children, _details.GetChildrenAsync( entry, token ), token, canApply );
			case PdmConstants.PropertiesTab:
				return LoadAsync( tabName, key, Properties, _details.GetPropertiesAsync( entry, token ), token, canApply );
			case PdmConstants.InfoTab:
				return LoadAsync( tabName, key, Versions, _details.GetVersionInfoAsync( entry, token ), token, canApply );
			default:
				return Task.CompletedTask;
		}
	}

	public bool SortTab( string tabName, string sortMemberPath, bool descending )
	{
		switch( tabName )
		{
			case PdmConstants.HistoryTab:
				return SortByKey( History, sortMemberPath, descending, static field => field switch
				{
					nameof( HistoryRow.Version ) => static r => r.Version,
					nameof( HistoryRow.ModUser ) => static r => r.ModUser?.name ?? string.Empty,
					nameof( HistoryRow.ModDate ) => static r => r.ModDate,
					nameof( HistoryRow.Size ) => static r => r.Size,
					nameof( HistoryRow.RelDate ) => static r => r.RelDate,
					_ => null,
				} );
			case PdmConstants.ParentTab:
				return SortByKey( Parents, sortMemberPath, descending, static field => field switch
				{
					nameof( ParentRow.Version ) => static r => r.Version,
					nameof( ParentRow.Name ) => static r => r.Name ?? string.Empty,
					nameof( ParentRow.BasePath ) => static r => r.BasePath ?? string.Empty,
					_ => null,
				} );
			case PdmConstants.ChildTab:
				return SortByKey( Children, sortMemberPath, descending, static field => field switch
				{
					nameof( ChildrenRow.Version ) => static r => r.Version,
					nameof( ChildrenRow.Name ) => static r => r.Name ?? string.Empty,
					nameof( ChildrenRow.BasePath ) => static r => r.BasePath ?? string.Empty,
					_ => null,
				} );
			case PdmConstants.PropertiesTab:
				return SortByKey( Properties, sortMemberPath, descending, static field => field switch
				{
					nameof( PropertiesRow.Version ) => static r => r.Version,
					nameof( PropertiesRow.Name ) => static r => r.Name ?? string.Empty,
					nameof( PropertiesRow.Configuration ) => static r => r.Configuration ?? string.Empty,
					nameof( PropertiesRow.Type ) => static r => r.Type?.ToString() ?? string.Empty,
					nameof( PropertiesRow.ValueData ) => static r => r.ValueData as IComparable ?? r.ValueData?.ToString(),
					_ => null,
				} );
			case PdmConstants.InfoTab:
				return SortByKey( Versions, sortMemberPath, descending, static field => field switch
				{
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
				} );
			default:
				return false;
		}
	}

	private static (int? Id, int? LatestId, string? FullName, FileStatus Status) EntryKeyOf( EntryRow entry )
		=> ( entry.Id, entry.LatestId, entry.FullName, entry.Status );

	private static bool SortByKey<TRow>(
		RangeObservableCollection<TRow> collection,
		string sortMemberPath,
		bool descending,
		Func<string, Func<TRow, IComparable?>?> resolveSelector )
	{
		Func<TRow, IComparable?>? keySelector = resolveSelector( sortMemberPath );
		if( keySelector is null )
			return false;
		if( collection.Count <= 1 )
			return true;
		List<TRow> sorted = descending
			? [ .. collection.OrderByDescending( keySelector, SafeComparableComparer.Instance ) ]
			: [ .. collection.OrderBy( keySelector, SafeComparableComparer.Instance ) ];
		collection.ReplaceAll( sorted );
		return true;
	}

	private async Task LoadAsync<TRow>(
		string tabName, (int? Id, int? LatestId, string? FullName, FileStatus Status) key,
		RangeObservableCollection<TRow> target, Task<List<TRow>> fetch, CancellationToken token, Func<bool>? canApply )
	{
		List<TRow> rows = await fetch;
		if( token.IsCancellationRequested || canApply?.Invoke() == false )
			return;
		target.ReplaceAll( rows );
		if( _loadedEntryKey != key )
		{
			_loadedEntryKey = key;
			_loadedTabs.Clear();
		}
		_loadedTabs.Add( tabName );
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
		foreach( TableColumnSpec spec in specs )
		{
			TableViewTemplateColumn column = new()
			{
				Header = spec.Header,
				Width = spec.Width > 0 ? new GridLength( spec.Width ) : new GridLength( 1, GridUnitType.Star ),
				CellTemplate = ResolveTemplate( localResources, spec.TemplateKey ),
				CanSort = spec.CanSort,
			};
			if( spec.MinWidth > 0 )
				column.MinWidth = spec.MinWidth;
			if( spec.SortMemberPath is not null )
				column.SortMemberPath = spec.SortMemberPath;
			table.Columns.Add( column );
		}
	}

	private static DataTemplate ResolveTemplate( ResourceDictionary? localResources, string key )
	{
		if( localResources is not null
			&& localResources.TryGetValue( key, out object? local )
			&& local is DataTemplate localTemplate )
		{
			return localTemplate;
		}
		if( Application.Current.Resources.TryGetValue( key, out object? app ) && app is DataTemplate appTemplate )
			return appTemplate;
		throw new KeyNotFoundException( $"DataTemplate resource '{key}' was not found." );
	}
}
