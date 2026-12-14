using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Pipelines;
using HackPDM.Presentation.Search;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Search;

[Bindable]
public sealed partial class SearchOdooViewModel : OperationViewModel
{
	private const string DefaultMaxResults = "100";
	private const string LogCategory = "Search";

	private readonly record struct ActionAlert( string? Message, string? Title = "Error", MessageBoxIcon Icon = MessageBoxIcon.Error );

	private readonly IQuerySearch _search;
	private readonly IPdmWorkflowService _workflow;
	private readonly IEntryFileService _files;
	private readonly Func<IReadOnlyList<string>, string?, Task> _locate;
	private readonly Func<Func<Task>, Task<bool>>? _runTracked;
	private readonly ISearchFilterRegistry? _searchFilters;
	private readonly IPdmSessionContext? _session;

	private bool _disposed;
	private OdooLookupCache? _loadedLookups;
	private string? _loadedAccountKey;
	private IReadOnlyList<OperatorsRow>? _currentPropertyOperators;
	private CancellationTokenSource? _searchCts;
	private CancellationTokenSource? _actionCts;

	public SearchOdooViewModel(
		IQuerySearch search,
		IPdmWorkflowService workflow,
		IEntryFileService files,
		IDialogService dialogs,
		IOperationReporter reporter,
		Func<IReadOnlyList<string>, string?, Task> locate,
		Func<Func<Task>, Task<bool>>? runTracked = null,
		ISearchFilterRegistry? searchFilters = null,
		IPdmSessionContext? session = null )
		: base( dialogs, reporter, workflow.OperationLock )
	{
		ArgumentNullException.ThrowIfNull( search );
		ArgumentNullException.ThrowIfNull( workflow );
		ArgumentNullException.ThrowIfNull( files );
		ArgumentNullException.ThrowIfNull( locate );
		this._search = search;
		this._workflow = workflow;
		this._files = files;
		this._locate = locate;
		this._runTracked = runTracked;
		this._searchFilters = searchFilters;
		this._session = session;
		if( this._searchFilters is not null ) {
			this._searchFilters.Changed += this.OnSearchFiltersChanged;
		}
		this.EnsureDefaultOperators( overwrite: true );
	}

	public event Action<int>? SearchCompleted;

	public RangeObservableCollection<SearchRow> SearchResultsList { get; } = [];
	public RangeObservableCollection<SearchPropertiesRow> PropertiesActive { get; } = [];
	public RangeObservableCollection<SearchPropertiesRow> PropertiesSearchable { get; } = [];
	public IReadOnlyList<OperatorsRow> FileNameOperatorList { get; } = SearchRules.GetFileNameOperatorRows();
	public RangeObservableCollection<OperatorsRow> PropertyOperatorList { get; } = [];
	public IReadOnlyList<OperatorsRow> OperatorList => this.FileNameOperatorList;

	public IReadOnlyList<SearchRow> SelectedResults { get; set; } = [];
	public IReadOnlyList<SearchPropertiesRow> SelectedActiveProperties { get; set; } = [];

	[ObservableProperty] public partial string FileName { get; set; } = string.Empty;
	[ObservableProperty] public partial string MaxResults { get; set; } = DefaultMaxResults;
	[ObservableProperty] public partial OperatorsRow? SelectedComparer { get; set; }
	[ObservableProperty] public partial bool IsSearching { get; set; }
	[ObservableProperty] public partial string SearchStatusText { get; set; } = string.Empty;
	[ObservableProperty] public partial SearchPropertiesRow? SelectedProperty { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsPropertyValueEnabled ) )]
	[NotifyPropertyChangedFor( nameof( PropertyValuePlaceholder ) )]
	public partial OperatorsRow? SelectedPropertyOperator { get; set; }

	[ObservableProperty] public partial string PropertyValue { get; set; } = string.Empty;

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsLocalOnlyEnabled ) )]
	public partial bool CheckedOutMe { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsLocalOnlyEnabled ) )]
	public partial bool DeletedRemotely { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsLocalOnlyEnabled ) )]
	public partial bool AllVersions { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsLocalOnlyEnabled ) )]
	public partial bool PresentLocally { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( AreRemoteFiltersEnabled ) )]
	[NotifyPropertyChangedFor( nameof( IsPropertyValueEnabled ) )]
	public partial bool LocalOnly { get; set; }

	public bool AreRemoteFiltersEnabled => SearchRules.AreRemoteFiltersEnabled( this.LocalOnly );
	public bool IsLocalOnlyEnabled => SearchRules.IsLocalOnlyEnabled( this.CheckedOutMe, this.DeletedRemotely, this.AllVersions, this.PresentLocally );
	public bool IsPropertyValueEnabled
		=> this.AreRemoteFiltersEnabled
			&& ( this.SelectedPropertyOperator is null || SearchRules.OperatorRequiresValue( this.SelectedPropertyOperator.Operator ) );
	public string PropertyValuePlaceholder => this.SelectedPropertyOperator?.Operator switch {
		Operators.Unset => "No value needed",
		Operators.In or Operators.NotIn => "Comma-separated values…",
		_ => "Property value…",
	};
	public string QuickResultsPlaceholder => this.SearchResultsList.Count == 0
		? "Jump to result…"
		: $"Jump to result ({this.SearchResultsList.Count})…";

	private string? SelectedPropertyType
		=> this.SelectedProperty is { } sel && OdooDefaults.Instance.IdToProp.TryGetValue( sel.ID, out HpProperty? hpProp )
			? hpProp.prop_type
			: null;

	public bool GetScopeFlag( string filterKey )
	{
		return filterKey switch {
			"checkedOutToMe" => this.CheckedOutMe,
			"localOnly" => this.LocalOnly,
			"deletedOnServer" => this.DeletedRemotely,
			"allVersions" => this.AllVersions,
			"presentLocally" => this.PresentLocally,
			_ => false,
		};
	}

	public void SetScopeFlag( string filterKey, bool value )
	{
		switch( filterKey ) {
			case "checkedOutToMe":
			this.CheckedOutMe = value;
			break;
			case "localOnly":
			this.LocalOnly = value;
			break;
			case "deletedOnServer":
			this.DeletedRemotely = value;
			break;
			case "allVersions":
			this.AllVersions = value;
			break;
			case "presentLocally":
			this.PresentLocally = value;
			break;
		}
	}

	public bool IsScopeFlagEnabled( string filterKey, bool requiresRemoteSession )
	{
		return string.Equals( filterKey, "localOnly", StringComparison.OrdinalIgnoreCase )
			? this.IsLocalOnlyEnabled
			: ( !requiresRemoteSession || this.AreRemoteFiltersEnabled );
	}

	partial void OnLocalOnlyChanged( bool value )
	{
		if( !value ) {
			return;
		}
		this.CheckedOutMe = false;
		this.DeletedRemotely = false;
		this.AllVersions = false;
		this.PresentLocally = false;
	}

	partial void OnSelectedPropertyChanged( SearchPropertiesRow? value )
	{
		this.RefreshPropertyOperators( overwriteSelection: false );
	}

	partial void OnSelectedPropertyOperatorChanged( OperatorsRow? value )
	{
		if( value is { } op && !SearchRules.OperatorRequiresValue( op.Operator ) ) {
			this.PropertyValue = string.Empty;
		}
	}

	protected override void OnOperationLockChanged()
	{
		if( this._disposed ) {
			return;
		}
		this.CheckoutCommand.NotifyCanExecuteChanged();
		this.UndoCheckoutCommand.NotifyCanExecuteChanged();
		this.CheckoutAndOpenCommand.NotifyCanExecuteChanged();
		this.OpenCommand.NotifyCanExecuteChanged();
	}

	public void LoadLookups()
	{
		OdooLookupCache currentLookups = OdooDefaults.Instance.Lookups;
		string accountKey = this.CurrentAccountKey();
		bool accountChanged = this._loadedAccountKey is not null
			&& !string.Equals( this._loadedAccountKey, accountKey, StringComparison.OrdinalIgnoreCase );

		if( SearchRules.HasSessionOrLookupsChanged( this._loadedAccountKey, accountKey, this._loadedLookups, currentLookups ) ) {
			this._loadedLookups = currentLookups;
			this._loadedAccountKey = accountKey;
			UiDispatcher.RunOrPost( () => {
				this.PropertiesSearchable.ReplaceAll( this._search.GetSearchableProperties() );
				this.ClearActivePropertyFilters();
				if( accountChanged || ReferenceEquals( currentLookups, OdooLookupCache.Empty ) ) {
					this.ClearSearchResults();
				}
			} );
		}
		this.EnsureDefaultOperators( overwrite: false );
	}

	public void ResetForSessionChange()
	{
		this.CancelPendingOperations();
		this._loadedLookups = null;
		this._loadedAccountKey = null;
		UiDispatcher.RunOrPost( () => {
			this.ClearSearchResults();
			this.ClearActivePropertyFilters();
			this.PropertiesSearchable.ClearIfNonEmpty();
		} );
	}

	public void CancelPendingOperations()
	{
		CtsHelper.CancelAndDispose( ref this._searchCts );
		CtsHelper.CancelAndDispose( ref this._actionCts );
	}

	public override void Dispose()
	{
		if( this._disposed ) {
			return;
		}
		this._disposed = true;
		if( this._searchFilters is not null ) {
			this._searchFilters.Changed -= this.OnSearchFiltersChanged;
		}
		this.CancelPendingOperations();
		base.Dispose();
	}

	// ------------------------------------------------------------------ search & property filters

	[RelayCommand( AllowConcurrentExecutions = true )]
	private async Task SearchAsync()
	{
		if( !SearchRules.TryParseMaxResults( this.MaxResults, out int maxResults ) ) {
			await this.Dialogs.ShowMessageAsync(
				"Max Results must be a positive whole number.", "Invalid Limit", MessageBoxButtons.OK, MessageBoxIcon.Warning );
			return;
		}

		CancellationTokenSource localCts = CtsHelper.Replace( ref this._searchCts );
		CancellationToken token = localCts.Token;
		this.IsSearching = true;
		this.SearchStatusText = "Searching…";
		try {
			string? comparerRepr = this.SelectedComparer is { } cmp ? OperatorNames.ToOdoo( cmp.Operator ) : null;
			EntrySearchQuery query = SearchRules.BuildQuery(
				this.FileName,
				comparerRepr,
				this.CheckedOutMe,
				this.DeletedRemotely,
				this.LocalOnly,
				maxResults,
				this.PropertiesActive,
				this.AllVersions,
				this.PresentLocally,
				this._searchFilters );
			Result<List<SearchRow>> result = await Task.Run( () => this._search.SearchWithStatusAsync( query, token ), token );
			if( token.IsCancellationRequested || !ReferenceEquals( Volatile.Read( ref this._searchCts ), localCts ) ) {
				return;
			}

			bool hasRows = result.Ok && result.Value is not null;
			if( hasRows ) {
				this.SearchResultsList.ReplaceAll( result.Value! );
			} else {
				this.SearchResultsList.ClearIfNonEmpty();
				this.SelectedResults = [];
			}
			this.SearchStatusText = SearchRules.FormatSearchStatusText( result );
			this.OnPropertyChanged( nameof( this.QuickResultsPlaceholder ) );
			this.SearchCompleted?.Invoke( hasRows ? result.Value!.Count : 0 );
		} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
			if( ReferenceEquals( Volatile.Read( ref this._searchCts ), localCts ) && this.SearchStatusText == "Searching…" ) {
				this.SearchStatusText = string.Empty;
			}
		} catch( Exception ex ) {
			HackLogger.Error( LogCategory, $"Search failed: {ex.Message}", ex );
			if( ReferenceEquals( Volatile.Read( ref this._searchCts ), localCts ) ) {
				this.SearchStatusText = $"Search failed: {ex.Message}";
			}
		} finally {
			CancellationTokenSource? current = Volatile.Read( ref this._searchCts );
			if( ReferenceEquals( current, localCts ) || current is null ) {
				this.IsSearching = false;
			}
		}
	}

	[RelayCommand]
	private void Reset()
	{
		CtsHelper.CancelAndDispose( ref this._searchCts );
		this.FileName = string.Empty;
		this.SelectedProperty = null;
		this.PropertyValue = string.Empty;
		this.CheckedOutMe = false;
		this.DeletedRemotely = false;
		this.AllVersions = false;
		this.PresentLocally = false;
		this.LocalOnly = false;
		this.MaxResults = DefaultMaxResults;
		this.SearchResultsList.ClearIfNonEmpty();
		this.OnPropertyChanged( nameof( this.QuickResultsPlaceholder ) );
		this.PropertiesActive.ClearIfNonEmpty();
		this.SearchStatusText = string.Empty;
		this.EnsureDefaultOperators( overwrite: true );
	}

	[RelayCommand]
	private async Task AddPropertyAsync()
	{
		try {
			string? propType = this.SelectedPropertyType;
			(bool isValid, string? errorMessage) = SearchRules.ValidatePropertyFilter(
				this.SelectedProperty, this.SelectedPropertyOperator, this.PropertyValue, propType, this._searchFilters );
			if( !isValid ) {
				bool missingField = this.SelectedProperty is null || this.SelectedPropertyOperator is null;
				await this.Dialogs.ShowMessageAsync(
					errorMessage ?? "Select both a Property and a Comparer before adding a filter.",
					missingField ? "Missing Filter Field" : "Invalid Filter Value",
					MessageBoxButtons.OK,
					missingField ? MessageBoxIcon.Information : MessageBoxIcon.Warning );
				return;
			}

			SearchPropertiesRow prop = this.SelectedProperty!;
			Operators selectedOp = this.SelectedPropertyOperator!.Operator;
			this.PropertiesActive.Add( new SearchPropertiesRow {
				ID = prop.ID,
				Comparer = selectedOp,
				Value = SearchRules.NormalizePropertyFilterValue( selectedOp, this.PropertyValue ),
				Name = prop.Name,
				Text = prop.Text,
				IsTextOrDate = prop.IsTextOrDate,
			} );
			this.PropertyValue = string.Empty;
		} catch( Exception ex ) {
			HackLogger.Warn( LogCategory, $"Adding property filter failed: {ex.Message}", ex );
		}
	}

	[RelayCommand]
	private void DeleteProperties()
	{
		foreach( SearchPropertiesRow row in this.SelectedActiveProperties.ToList() ) {
			this.PropertiesActive.Remove( row );
		}
	}

	[RelayCommand]
	private void ResetProperties()
	{
		this.PropertiesActive.ClearIfNonEmpty();
	}

	// ------------------------------------------------------------------ PDM actions & locate

	private bool CanRunPdmAction()
	{
		return !this.IsOperationLocked;
	}

	[RelayCommand( CanExecute = nameof( CanRunPdmAction ) )]
	private Task CheckoutAsync()
	{
		return this.RunCheckoutActionAsync( checkout: true, openAfter: false );
	}

	[RelayCommand( CanExecute = nameof( CanRunPdmAction ) )]
	private Task UndoCheckoutAsync()
	{
		return this.RunCheckoutActionAsync( checkout: false, openAfter: false );
	}

	[RelayCommand( CanExecute = nameof( CanRunPdmAction ) )]
	private Task CheckoutAndOpenAsync()
	{
		return this.RunCheckoutActionAsync( checkout: true, openAfter: true );
	}

	[RelayCommand( CanExecute = nameof( CanRunPdmAction ) )]
	private Task OpenAsync()
	{
		return this.RunSelectedActionAsync(
			"Open",
			warnIfEmpty: false,
			selected => this.ExecuteOpenCoreAsync( selected, CtsHelper.Replace( ref this._actionCts ).Token ) );
	}

	[RelayCommand]
	private async Task LocateAsync( SearchRow? row )
	{
		if( row is null ) {
			return;
		}
		try {
			await this._locate( this._search.TreeSegmentsBelowRoot( row ), row.Name );
		} catch( OperationCanceledException ) {
		} catch( Exception ex ) {
			HackLogger.Error( LogCategory, $"Locating '{row.Name}' failed: {ex.Message}", ex );
		}
	}

	private Task RunCheckoutActionAsync( bool checkout, bool openAfter )
	{
		string opName = checkout ? "Checkout" : "Undo Checkout";
		return this.RunSelectedActionAsync( opName, warnIfEmpty: true, async selected => {
			int[] ids = RemoteIds( selected.Select( static r => r.Id ) );
			if( ids.Length == 0 ) {
				return new ActionAlert(
					checkout ? "Can't checkout local only entries" : "Can't uncheckout local only entries",
					Title: null,
					Icon: MessageBoxIcon.Information );
			}

			CancellationToken token = CtsHelper.Replace( ref this._actionCts ).Token;
			(bool ok, ActionAlert checkoutAlert) = await this.ExecuteCheckoutCoreAsync( ids, checkout, token );
			return ok && openAfter ? await this.ExecuteOpenCoreAsync( selected, token ) : checkoutAlert;
		} );
	}

	private async Task RunSelectedActionAsync(
		string opName,
		bool warnIfEmpty,
		Func<SearchRow[], Task<ActionAlert>> work )
	{
		if( !await this.EnsureNotLockedAsync( opName ) ) {
			return;
		}
		SearchRow[] selected = [ .. this.SelectedResults ];
		if( selected.Length == 0 ) {
			if( warnIfEmpty ) {
				await this.ShowSafelyAsync( "Select at least one search result first." );
			}
			return;
		}

		ActionAlert alert = await work( selected );
		if( alert.Message is not null ) {
			await this.ShowSafelyAsync( alert.Message, alert.Title, alert.Icon );
		}
	}

	private async Task<(bool Ok, ActionAlert Alert)> ExecuteCheckoutCoreAsync( int[] ids, bool checkout, CancellationToken token )
	{
		string opName = checkout ? "Checkout" : "Undo Checkout";
		try {
			token.ThrowIfCancellationRequested();
			string? expectedDigest;
			if( checkout ) {
				PdmResult<CheckoutPlanDto> planRes = await this._workflow.PlanCheckoutAsync(
					new PlanCheckoutRequest( EntryIds: ids, IncludeDependencies: false ),
					ct: token );
				if( !planRes.IsSuccess || planRes.Value is not { } plan ) {
					return this.FormatWorkflowError( planRes.Error, opName );
				}
				expectedDigest = plan.PlanDigest;
			} else {
				PdmResult<UnCheckoutPlanDto> planRes = await this._workflow.PlanUnCheckoutAsync(
					new PlanUnCheckoutRequest( EntryIds: ids, IncludeDependencies: false, ForceOtherMachine: false ),
					ct: token );
				if( !planRes.IsSuccess || planRes.Value is not { } plan ) {
					return this.FormatWorkflowError( planRes.Error, opName );
				}
				expectedDigest = plan.PlanDigest;
			}

			using IDisposable? lease = this._workflow.OperationLock.TryAcquire( opName );
			if( lease is null ) {
				return (false, new ActionAlert(
					this._workflow.OperationLock.FormatBusyMessage( opName ),
					"Operation In Progress",
					MessageBoxIcon.Information ));
			}

			PdmError? workflowError = null;
			async Task RunCoreAsync()
			{
				this.Reporter.ShowWindow();
				if( checkout ) {
					PdmResult<CheckoutOutcomeDto> res = await this._workflow.ExecuteCheckoutAsync(
						new ExecuteCheckoutCommand(
							EntryIds: ids,
							DownloadLatestFirst: true,
							IncludeDependencies: false,
							ExpectedPlanDigest: expectedDigest ),
						ct: token );
					if( !res.IsSuccess ) {
						workflowError = res.Error;
					}
				} else {
					PdmResult<UnCheckoutOutcomeDto> res = await this._workflow.ExecuteUnCheckoutAsync(
						new ExecuteUnCheckoutCommand(
							EntryIds: ids,
							IncludeDependencies: false,
							RevertLocalChanges: false,
							ExpectedPlanDigest: expectedDigest,
							ForceOtherMachine: false ),
						ct: token );
					if( !res.IsSuccess ) {
						workflowError = res.Error;
					}
				}
			}

			bool ok = this._runTracked is not null
				? await this._runTracked( RunCoreAsync ).WaitAsync( token )
				: await RunUntrackedAsync( RunCoreAsync, token );
			if( workflowError is { } err ) {
				return this.FormatWorkflowError( err, opName );
			}
			return (ok, default);
		} catch( PdmOperationInProgressException ex ) {
			HackLogger.Info( LogCategory, ex.Message );
			this.Reporter.Log( StatusMessage.INFO, ex.Message );
			return (false, new ActionAlert( ex.Message, "Operation In Progress", MessageBoxIcon.Information ));
		} catch( OperationCanceledException ) {
			if( !token.IsCancellationRequested ) {
				HackLogger.Info( LogCategory, $"{opName} operation cancelled." );
				this.Reporter.Log( StatusMessage.INFO, $"{opName}: cancelled." );
			}
			return (false, default);
		} catch( Exception ex ) {
			HackLogger.Error( LogCategory, $"{opName} operation failed: {ex.Message}", ex );
			this.Reporter.Log( StatusMessage.ERROR, $"{opName} operation failed: {ex.Message}" );
			return (false, new ActionAlert( $"Operation failed: {ex.Message}" ));
		}

		static async Task<bool> RunUntrackedAsync( Func<Task> body, CancellationToken ct )
		{
			await body().WaitAsync( ct );
			return true;
		}
	}

	private (bool Ok, ActionAlert Alert) FormatWorkflowError( PdmError? error, string opName )
	{
		if( error is null ) {
			string fallback = $"{opName} failed.";
			this.Reporter.Log( StatusMessage.ERROR, fallback );
			return (false, new ActionAlert( fallback ));
		}
		if( error.Code == PdmErrorCode.Cancelled ) {
			return (false, default);
		}
		if( error.Code == PdmErrorCode.OperationInProgress ) {
			HackLogger.Info( LogCategory, error.Message );
			this.Reporter.Log( StatusMessage.INFO, error.Message );
			return (false, new ActionAlert( error.Message, "Operation In Progress", MessageBoxIcon.Information ));
		}
		this.Reporter.Log( StatusMessage.ERROR, error.Message );
		return (false, new ActionAlert( error.Message ));
	}

	private async Task<ActionAlert> ExecuteOpenCoreAsync( IReadOnlyList<SearchRow> selected, CancellationToken token )
	{
		try {
			await Task.Run( async () => {
				foreach( SearchRow row in selected ) {
					token.ThrowIfCancellationRequested();
					if( row.Id is int id and not 0 ) {
						await this._files.OpenLatestRemoteAsync( id, token );
					} else if( row.Directory is { Length: > 0 } directory ) {
						if( row.Name is { Length: > 0 } name ) {
							this._files.OpenFile( Path.Combine( directory, name ) );
						} else {
							this._files.OpenFolder( directory );
						}
					}
				}
			}, token );
			return default;
		} catch( PdmOperationInProgressException ex ) {
			return new ActionAlert( ex.Message, "Operation In Progress", MessageBoxIcon.Information );
		} catch( OperationCanceledException ) {
			return default;
		} catch( Exception ex ) {
			HackLogger.Error( LogCategory, $"Opening selected files failed: {ex.Message}", ex );
			return new ActionAlert( $"Could not open file(s): {ex.Message}", "Open Failed" );
		}
	}

	// ------------------------------------------------------------------ helpers

	private void OnSearchFiltersChanged()
	{
		if( this._disposed ) {
			return;
		}
		UiDispatcher.RunOrPost( () => {
			if( !this._disposed ) {
				this.RefreshPropertyOperators( overwriteSelection: false );
			}
		} );
	}

	private void ClearSearchResults()
	{
		this.SearchResultsList.ClearIfNonEmpty();
		this.SelectedResults = [];
		this.SearchStatusText = string.Empty;
		this.OnPropertyChanged( nameof( this.QuickResultsPlaceholder ) );
	}

	private void ClearActivePropertyFilters()
	{
		this.SelectedProperty = null;
		this.PropertiesActive.ClearIfNonEmpty();
		this.SelectedActiveProperties = [];
	}

	private void EnsureDefaultOperators( bool overwrite )
	{
		if( overwrite || this.SelectedComparer is null ) {
			this.SelectedComparer = this.FileNameOperatorList.FirstOrDefault( static o => o.Operator == Operators.ILike )
				?? this.FileNameOperatorList.FirstOrDefault();
		}
		this.RefreshPropertyOperators( overwriteSelection: overwrite );
	}

	private void RefreshPropertyOperators( bool overwriteSelection )
	{
		IReadOnlyList<OperatorsRow> allowed = SearchRules.GetPropertyOperatorRows( this.SelectedPropertyType, this._searchFilters );
		Operators? previousOp = overwriteSelection ? null : this.SelectedPropertyOperator?.Operator;
		if( !ReferenceEquals( this._currentPropertyOperators, allowed ) ) {
			this._currentPropertyOperators = allowed;
			this.PropertyOperatorList.ReplaceAll( allowed );
		}
		OperatorsRow? matched = previousOp is { } op
			? this.PropertyOperatorList.FirstOrDefault( o => o.Operator == op )
			: null;
		this.SelectedPropertyOperator = matched
			?? this.PropertyOperatorList.FirstOrDefault( static o => o.Operator == Operators.Equal )
			?? this.PropertyOperatorList.FirstOrDefault();
	}

	private string CurrentAccountKey()
	{
		if( this._session is { Current: { AccountKey.Length: > 0 } snap } ) {
			return snap.AccountKey;
		}
		OdooDefaults odoo = OdooDefaults.Instance;
		return $"{odoo.OdooUrl}|{odoo.OdooDb}|{odoo.OdooUser}|{HackDefaults.Instance.PwaPathAbsolute}";
	}
}