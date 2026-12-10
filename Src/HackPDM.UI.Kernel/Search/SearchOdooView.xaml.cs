using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Commands;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Search;
using HackPDM.Shell;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;
using HackPDM.Windowing;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using WinUI.TableView;

namespace HackPDM.Search;

/// <summary>Declarative column contribution for Search Vault rules and results tables.</summary>
public sealed record SearchTableColumnContribution(
	string ContributionId,
	string ColumnKey,
	string Header,
	string SortMemberPath,
	double Width,
	bool IsStar,
	string? CellTemplateKey,
	SlotAnchor Anchor ) : IUiSlotContribution;

/// <summary>View for <see cref="SearchOdooViewModel"/>: supports both full search and compact bar + quick-jump combolist.</summary>
public sealed partial class SearchOdooView : Page, IDockablePanel
{
	public const string DrawerShortcutContainerId = "search.drawer";
	public const string FilenameShortcutContainerId = "search.filenameInput";
	public const string PropertyValueShortcutContainerId = "search.propertyValueInput";

	public static readonly DependencyProperty IsMinimalModeProperty =
		PageHelpers.RegisterBoolDp<SearchOdooView>( nameof( IsMinimalMode ) );
	public static readonly DependencyProperty IsFullModeProperty =
		PageHelpers.RegisterBoolDp<SearchOdooView>( nameof( IsFullMode ), true );
	public static readonly DependencyProperty IsQueryLoadedProperty =
		PageHelpers.RegisterBoolDp<SearchOdooView>( nameof( IsQueryLoaded ) );
	public static readonly DependencyProperty IsRulesLoadedProperty =
		PageHelpers.RegisterBoolDp<SearchOdooView>( nameof( IsRulesLoaded ) );
	public static readonly DependencyProperty IsResultsLoadedProperty =
		PageHelpers.RegisterBoolDp<SearchOdooView>( nameof( IsResultsLoaded ) );

	private static readonly GridLength Star = new( 1, GridUnitType.Star );

	private sealed record BoundScopeCheckbox( SearchFilterContribution Spec, CheckBox CheckBox );

	private sealed record BoundFooterAction( ToolbarItemContribution<SearchOdooView> Spec, UIElement Root, Control? Interactive );

	private readonly IEditionServiceProvider _services;
	private readonly IUiConfigStore _configStore;
	private readonly IDockablePanelService _panels;
	private readonly IDialogService _dialogs;
	private readonly INavigationService _navigation;
	private readonly IUiSlotReader _slots;
	private readonly ICommandDispatcher _commands;
	private readonly IShortcutReader _shortcuts;
	private readonly IUiComponentRegistry? _components;

	private readonly UiSubscriptionScope _lifecycleScope = new();
	private readonly UiSubscriptionScope _fullScopeFlagsScope = new();
	private readonly UiSubscriptionScope _miniScopeFlagsScope = new();
	private readonly UiSubscriptionScope _footerScope = new();
	private readonly List<BoundScopeCheckbox> _fullScopeCheckboxes = [];
	private readonly List<BoundScopeCheckbox> _miniScopeCheckboxes = [];
	private readonly List<BoundFooterAction> _footerActions = [];
	private readonly LazySlotConnector _lazySlots;

	private Window? _parentWindow;
	private bool _isMinimal;
	private bool _suppressComboNavigate;
	private bool _syncingScopeFlags;
	private bool? _lastCompact;
	private bool? _lastVeryNarrow;
	private bool? _propertyRuleTwoRows;
	private EntryTableView? _wiredResultsTable;
	private EntryTableView? _wiredPropsTable;
	private Button? _primarySearchButton;
	private CancellationTokenSource? _loadCts;

	public SearchOdooViewModel ViewModel { get; }

	public SearchOdooView( SearchOdooViewModel viewModel, IEditionServiceProvider services )
	{
		ArgumentNullException.ThrowIfNull( viewModel );
		ArgumentNullException.ThrowIfNull( services );

		this.ViewModel = viewModel;
		this._services = services;
		this._configStore = services.GetRequired<IUiConfigStore>();
		this._panels = services.GetRequired<IDockablePanelService>();
		this._dialogs = services.GetRequired<IDialogService>();
		this._navigation = services.GetRequired<INavigationService>();
		this._slots = services.Slots;
		this._commands = services.Commands;
		this._shortcuts = services.Shortcuts;
		this._components = services.GetOptional<IUiComponentRegistry>();

		this._isMinimal = this._configStore.GlobalData.WorkspaceLayout.SearchMinimalMode;
		this.IsMinimalMode = this._isMinimal;
		this.IsFullMode = !this._isMinimal;
		this.InitializeComponent();

		this._lazySlots = new LazySlotConnector( this );
		this.RegisterLazySlotBindings();

		this.EnsureFullSearchWired();
		this.SizeChanged += this.OnSizeChanged;
		this.Loaded += this.OnLoaded;
		this.Unloaded += this.OnUnloaded;
	}

	public bool IsMinimalMode {
		get => ( bool )this.GetValue( IsMinimalModeProperty );
		private set => this.SetValue( IsMinimalModeProperty, value );
	}

	public bool IsFullMode {
		get => ( bool )this.GetValue( IsFullModeProperty );
		private set => this.SetValue( IsFullModeProperty, value );
	}

	public bool IsQueryLoaded {
		get => ( bool )this.GetValue( IsQueryLoadedProperty );
		private set => this.SetValue( IsQueryLoadedProperty, value );
	}

	public bool IsRulesLoaded {
		get => ( bool )this.GetValue( IsRulesLoadedProperty );
		private set => this.SetValue( IsRulesLoadedProperty, value );
	}

	public bool IsResultsLoaded {
		get => ( bool )this.GetValue( IsResultsLoadedProperty );
		private set => this.SetValue( IsResultsLoadedProperty, value );
	}

	public Window? HostWindow {
		get => this._parentWindow;
		set => this.StoreWindowInstance( value );
	}

	public bool CanDock => this._parentWindow is not null && HomeView.Current is not null;

	public void StoreWindowInstance( Window? window )
	{
		this._parentWindow = window;
		this.UpdateHostButtons();
	}

	public void SetHostMode( bool isDocked )
	{
		if( isDocked ) {
			this._parentWindow = null;
		}
		this.UpdateHostButtons();
		this.UpdateResponsiveLayout();
	}

	public void SetMinimalMode( bool minimal )
	{
		this._isMinimal = minimal;
		this.IsMinimalMode = minimal;
		this.IsFullMode = !minimal;
		if( !minimal && this.IsLoaded && !this.IsQueryLoaded ) {
			this.IsQueryLoaded = true;
			this.IsRulesLoaded = true;
			this.IsResultsLoaded = true;
		}
		if( this.FullSearchRoot is not null ) {
			this.FullSearchRoot.Visibility = ( !minimal ).ToVisibility();
			this.EnsureFullSearchWired();
		}
		if( this.MinimalSearchRoot is not null ) {
			this.MinimalSearchRoot.Visibility = minimal.ToVisibility();
		}
		this.UpdateHostButtons();
		this.UpdateResponsiveLayout();
		this.FocusSearchInput();
	}

	public void CloseView()
	{
		if( this.MiniResultsCombo is not null ) {
			this.MiniResultsCombo.IsDropDownOpen = false;
		}
		if( this.Frame?.CanGoBack is true ) {
			this.Frame.GoBack();
		} else if( this._parentWindow is not null ) {
			this._parentWindow.Close();
		} else {
			this._panels.Close( DockPanelId.Search );
		}
	}

	public async Task LocateRowSafeAsync( SearchRow? row )
	{
		if( row is null ) {
			return;
		}
		try {
			if( this._parentWindow is not null ) {
				WindowHelper.MainWindow?.Activate();
			}
			await this.ViewModel.LocateCommand.ExecuteAsync( row );
		} catch( Exception ex ) {
			HackLogger.Warn( "Search", $"Locating entry '{row.Name}' failed: {ex.Message}", ex );
		}
	}

	// ------------------------------------------------------------------ lazy slot bindings & lifecycle

	private void RegisterLazySlotBindings()
	{
		this._lazySlots
			.Register<Border>( "QueryBuilderCard", ( _, scope ) => {
				this.RebuildQuerySections();
				this.RebuildFullScopeFlags();
				if( this.FullFileNameBox is not null ) {
					scope.Add( ShortcutRouter.Attach(
						this.FullFileNameBox, this._shortcuts, this._commands,
						() => this.CreateContainerShortcutContext( FilenameShortcutContainerId ) ) );
				}
				if( this.FullMaxResultsBox is not null ) {
					scope.Add( ShortcutRouter.Attach(
						this.FullMaxResultsBox, this._shortcuts, this._commands,
						() => this.CreateContainerShortcutContext( FilenameShortcutContainerId ) ) );
				}
				if( this.PropertyValueBox is not null ) {
					scope.Add( ShortcutRouter.Attach(
						this.PropertyValueBox, this._shortcuts, this._commands,
						() => this.CreateContainerShortcutContext( PropertyValueShortcutContainerId ) ) );
				}
			} )
			.Register<EntryTableView>( "OdooSearchPropList", ( table, _ ) => {
				this.PopulateTableColumns( table, UiSlotKeys.SearchRulesColumns );
			} )
			.Register<EntryTableView>( "OdooSearchResults", ( table, scope ) => {
				this.PopulateTableColumns( table, UiSlotKeys.SearchResultsColumns );
				if( this.ResultsContextFlyout is not null ) {
					scope.Add( SlotMenuHost.Attach(
						this.ResultsContextFlyout,
						UiSlotKeys.SearchResultsContextMenu,
						this.CreateResultSelectionContext,
						this._services ) );
				}
			} )
			.Register<Grid>( "FullSearchRoot", ( _, _ ) => {
				this.RebuildFooterActions();
			} )
			.Register<Border>( "MinimalSearchRoot", ( _, scope ) => {
				this.RebuildMiniScopeFlags();
				if( this.MiniFileNameBox is not null ) {
					scope.Add( ShortcutRouter.Attach(
						this.MiniFileNameBox, this._shortcuts, this._commands,
						() => this.CreateContainerShortcutContext( FilenameShortcutContainerId ) ) );
				}
				if( this.MiniMaxResultsBox is not null ) {
					scope.Add( ShortcutRouter.Attach(
						this.MiniMaxResultsBox, this._shortcuts, this._commands,
						() => this.CreateContainerShortcutContext( FilenameShortcutContainerId ) ) );
				}
			} );
	}

	private SearchResultSelectionContext CreateResultSelectionContext()
	{
		IReadOnlyList<SearchRow> selected = this.ViewModel.SelectedResults;
		if( selected.Count == 0 && this.OdooSearchResults?.SelectedItem is SearchRow single ) {
			selected = [ single ];
		}
		return new SearchResultSelectionContext(
			selected,
			this._dialogs,
			this._navigation,
			this._services );
	}

	private ShortcutContext CreateContainerShortcutContext( string containerId )
	{
		return new ShortcutContext(
			ActivePage: null,
			FocusedContainerId: containerId,
			ActiveDialogId: null,
			IsUiLocked: this.ViewModel.IsOperationLocked,
			CommandParameter: this );
	}

	private void EnsureFullSearchWired()
	{
		if( this.FullSearchRoot is not null ) {
			this._lazySlots.AttachElement( "FullSearchRoot", this.FullSearchRoot );
		}
		if( this.QueryBuilderCard is not null ) {
			this._lazySlots.AttachElement( "QueryBuilderCard", this.QueryBuilderCard );
		}
		if( this.OdooSearchPropList is not null ) {
			this._lazySlots.AttachElement( "OdooSearchPropList", this.OdooSearchPropList );
			EntryTableView.WireSelection<SearchPropertiesRow>(
				this.OdooSearchPropList, ref this._wiredPropsTable, rows => this.ViewModel.SelectedActiveProperties = rows );
		}
		if( this.OdooSearchResults is not null ) {
			this._lazySlots.AttachElement( "OdooSearchResults", this.OdooSearchResults );
			if( EntryTableView.WireSelection<SearchRow>(
				this.OdooSearchResults, ref this._wiredResultsTable, rows => this.ViewModel.SelectedResults = rows ) ) {
				EntryTableView.OnRowDoubleTapped(
					this.OdooSearchResults, () => _ = this.LocateRowSafeAsync( this.OdooSearchResults.SelectedItem as SearchRow ) );
				this.ResetResponsiveCache();
			}
		}
	}

	private void ResetResponsiveCache()
	{
		this._lastCompact = null;
		this._lastVeryNarrow = null;
		this._propertyRuleTwoRows = null;
	}

	private void OnSizeChanged( object sender, SizeChangedEventArgs e )
	{
		this.UpdateResponsiveLayout();
	}

	private void FullSearchRoot_Loaded( object sender, RoutedEventArgs e )
	{
		this.EnsureFullSearchWired();
		this.UpdateHostButtons();
		this.UpdateResponsiveLayout();
	}

	private void QueryBuilderCard_Loaded( object sender, RoutedEventArgs e )
	{
		this.EnsureFullSearchWired();
		this.ResetResponsiveCache();
		this.UpdateResponsiveLayout();
		if( this.PropertySection is { ActualWidth: > 0 } section ) {
			this._propertyRuleTwoRows = section.ActualWidth < 600;
			this.ArrangePropertyRule( this._propertyRuleTwoRows.Value );
		}
		this.FocusSearchInput();
	}

	private void FullSearchTable_Loaded( object sender, RoutedEventArgs e )
	{
		this.EnsureFullSearchWired();
	}

	private void MinimalSearchRoot_Loaded( object sender, RoutedEventArgs e )
	{
		if( this.MinimalSearchRoot is not null ) {
			this._lazySlots.AttachElement( "MinimalSearchRoot", this.MinimalSearchRoot );
		}
		this.UpdateHostButtons();
		this.FocusSearchInput();
	}

	private void FocusSearchInput()
	{
		TextBox? box = this._isMinimal ? this.MiniFileNameBox : this.FullFileNameBox;
		if( box is not { IsLoaded: true } ) {
			return;
		}
		box.Focus( FocusState.Programmatic );
		box.SelectAll();
	}

	private void UpdateHostButtons()
	{
		bool canDock = this.CanDock;
		this.MiniDockBtn?.Visibility = canDock.ToVisibility();
		this.MiniCloseBtn?.Visibility = ( this._parentWindow is not null ).ToVisibility();
		this.RefreshFooterState();
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		this._lifecycleScope.Clear();

		this.ViewModel.SearchCompleted += this.OnSearchCompleted;
		this._lifecycleScope.Add( () => this.ViewModel.SearchCompleted -= this.OnSearchCompleted );

		this.ViewModel.PropertyChanged += this.OnViewModelPropertyChanged;
		this._lifecycleScope.Add( () => this.ViewModel.PropertyChanged -= this.OnViewModelPropertyChanged );

		this._slots.SlotChanged += this.OnSlotChanged;
		this._lifecycleScope.Add( () => this._slots.SlotChanged -= this.OnSlotChanged );

		this._lifecycleScope.Add( ShortcutRouter.Attach(
			this,
			this._shortcuts,
			this._commands,
			() => this.CreateContainerShortcutContext( DrawerShortcutContainerId ) ) );

		this.EnsureFullSearchWired();
		if( this.MinimalSearchRoot is not null ) {
			this._lazySlots.AttachElement( "MinimalSearchRoot", this.MinimalSearchRoot );
		}

		_ = PageHelpers.RunPhasedLoadAsync(
			this, CtsHelper.Replace( ref this._loadCts ).Token, "Search", "Deferred search lookup load",
			async token => {
				this.ViewModel.LoadLookups();
				if( this.IsFullMode ) {
					DependencyProperty[] loadProps = [ IsQueryLoadedProperty, IsRulesLoadedProperty, IsResultsLoadedProperty ];
					for( int i = 0; i < loadProps.Length; i++ ) {
						DependencyProperty prop = loadProps[ i ];
						if( ( bool )this.GetValue( prop ) ) {
							continue;
						}
						this.SetValue( prop, true );
						this.EnsureFullSearchWired();
						if( !await PageHelpers.WaitPhaseAsync( this, 16, token ) ) {
							return;
						}
					}
				}
				this.FocusSearchInput();
			} );
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		CtsHelper.CancelAndDispose( ref this._loadCts );
		this._lifecycleScope.Clear();
		this._lazySlots.DetachAll();
		this._fullScopeFlagsScope.Clear();
		this._miniScopeFlagsScope.Clear();
		this._footerScope.Clear();
		this._fullScopeCheckboxes.Clear();
		this._miniScopeCheckboxes.Clear();
		this._footerActions.Clear();
		this._primarySearchButton = null;
		if( this.MiniResultsCombo is not null ) {
			this.MiniResultsCombo.IsDropDownOpen = false;
		}
	}

	private void OnSlotChanged( SlotChangeEvent change )
	{
		switch( change.SlotKey ) {
			case UiSlotKeys.SearchQuerySections:
			UiDispatcher.RunOrPost( this.RebuildQuerySections );
			break;
			case UiSlotKeys.SearchQueryScopeFlags:
			UiDispatcher.RunOrPost( () => {
				this.RebuildFullScopeFlags();
				this.RebuildMiniScopeFlags();
			} );
			break;
			case UiSlotKeys.SearchRulesColumns:
			UiDispatcher.RunOrPost( () => {
				if( this.OdooSearchPropList is not null ) {
					this.PopulateTableColumns( this.OdooSearchPropList, UiSlotKeys.SearchRulesColumns );
				}
			} );
			break;
			case UiSlotKeys.SearchResultsColumns:
			UiDispatcher.RunOrPost( () => {
				if( this.OdooSearchResults is not null ) {
					this.PopulateTableColumns( this.OdooSearchResults, UiSlotKeys.SearchResultsColumns );
				}
			} );
			break;
			case UiSlotKeys.SearchFooterActions:
			UiDispatcher.RunOrPost( this.RebuildFooterActions );
			break;
		}
	}

	private void OnViewModelPropertyChanged( object? sender, PropertyChangedEventArgs e )
	{
		if( e.PropertyName is nameof( SearchOdooViewModel.CheckedOutMe )
			or nameof( SearchOdooViewModel.LocalOnly )
			or nameof( SearchOdooViewModel.DeletedRemotely )
			or nameof( SearchOdooViewModel.AllVersions )
			or nameof( SearchOdooViewModel.PresentLocally )
			or nameof( SearchOdooViewModel.AreRemoteFiltersEnabled )
			or nameof( SearchOdooViewModel.IsLocalOnlyEnabled ) ) {
			this.SyncScopeCheckboxes( this._fullScopeCheckboxes );
			this.SyncScopeCheckboxes( this._miniScopeCheckboxes );
		} else if( e.PropertyName is nameof( SearchOdooViewModel.IsSearching )
			or nameof( SearchOdooViewModel.IsOperationLocked ) ) {
			this.RefreshFooterState();
		}
	}

	private void OnSearchCompleted( int count )
	{
		if( !this._isMinimal || this.MiniResultsCombo is null || this.MiniLocateBtn is null ) {
			return;
		}
		UiGuards.RunSuppressed( ref this._suppressComboNavigate, () => {
			this.MiniResultsCombo.SelectedIndex = -1;
			this.MiniLocateBtn.IsEnabled = false;
		} );

		if( count > 0 && this.IsLoaded ) {
			this.MiniResultsCombo.IsDropDownOpen = true;
		}
	}

	// ------------------------------------------------------------------ reactive slot projections

	private void RebuildQuerySections()
	{
		if( this.QueryBuilderCard is null || this.FilenameSection is null || this.PropertySection is null || this.QueryDivider is null || this.ExtraQuerySectionsPanel is null ) {
			return;
		}

		IReadOnlyList<SearchFilterContribution> sections = this._slots.Get<SearchFilterContribution>( UiSlotKeys.SearchQuerySections );
		bool showFilename = false;
		bool showProperty = false;
		this.ExtraQuerySectionsPanel.Children.Clear();

		for( int i = 0; i < sections.Count; i++ ) {
			SearchFilterContribution sec = sections[ i ];
			if( string.Equals( sec.ContributionId, ShellKernelDefaults.SearchSectionFilenameId, StringComparison.Ordinal ) ) {
				showFilename = true;
			} else if( string.Equals( sec.ContributionId, ShellKernelDefaults.SearchSectionPropertyId, StringComparison.Ordinal ) ) {
				showProperty = true;
			} else if( !string.IsNullOrWhiteSpace( sec.ComponentFactoryKey )
				&& this._components is not null
				&& this._components.TryCreateElement( sec.ComponentFactoryKey, this._services, out UIElement? custom )
				&& custom is not null ) {
				this.ExtraQuerySectionsPanel.Children.Add( this._components.ApplyDecorators( sec.ContributionId, custom, this._services ) );
			}
		}

		this.FilenameSection.Visibility = showFilename.ToVisibility();
		this.PropertySection.Visibility = showProperty.ToVisibility();
		this.QueryDivider.Visibility = ( showFilename && showProperty ).ToVisibility();
		this.ExtraQuerySectionsPanel.Visibility = ( this.ExtraQuerySectionsPanel.Children.Count > 0 ).ToVisibility();
	}

	private void RebuildFullScopeFlags()
	{
		if( this.CheckboxesPanel is null || this.ScopeCheckboxesPanel is null ) {
			return;
		}
		this._fullScopeFlagsScope.Clear();
		this._fullScopeCheckboxes.Clear();
		this.CheckboxesPanel.Children.Clear();
		this.ScopeCheckboxesPanel.Children.Clear();

		IReadOnlyList<SearchFilterContribution> flags = this._slots.Get<SearchFilterContribution>( UiSlotKeys.SearchQueryScopeFlags );
		for( int i = 0; i < flags.Count; i++ ) {
			SearchFilterContribution flag = flags[ i ];
			Panel target = string.Equals( flag.Anchor.Group, "scope", StringComparison.OrdinalIgnoreCase )
				? this.ScopeCheckboxesPanel
				: this.CheckboxesPanel;
			this.AddScopeFlagElement( target, flag, this._fullScopeCheckboxes, this._fullScopeFlagsScope );
		}

		this.ScopeCheckboxesPanel.Visibility = ( this.ScopeCheckboxesPanel.Children.Count > 0 ).ToVisibility();
		this.SyncScopeCheckboxes( this._fullScopeCheckboxes );
	}

	private void RebuildMiniScopeFlags()
	{
		if( this.MiniScopeFlagsHost is null ) {
			return;
		}
		this._miniScopeFlagsScope.Clear();
		this._miniScopeCheckboxes.Clear();
		this.MiniScopeFlagsHost.Children.Clear();

		IReadOnlyList<SearchFilterContribution> flags = this._slots.Get<SearchFilterContribution>( UiSlotKeys.SearchQueryScopeFlags );
		for( int i = 0; i < flags.Count; i++ ) {
			this.AddScopeFlagElement( this.MiniScopeFlagsHost, flags[ i ], this._miniScopeCheckboxes, this._miniScopeFlagsScope );
		}
		this.SyncScopeCheckboxes( this._miniScopeCheckboxes );
	}

	private void AddScopeFlagElement(
		Panel container,
		SearchFilterContribution spec,
		List<BoundScopeCheckbox> list,
		UiSubscriptionScope scope )
	{
		if( !string.IsNullOrWhiteSpace( spec.ComponentFactoryKey )
			&& this._components is not null
			&& this._components.TryCreateElement( spec.ComponentFactoryKey, this._services, out UIElement? custom )
			&& custom is not null ) {
			container.Children.Add( this._components.ApplyDecorators( spec.ContributionId, custom, this._services ) );
			return;
		}

		CheckBox cb = new()
		{
			MinWidth = 0,
			Content = spec.Label,
			IsChecked = this.ViewModel.GetScopeFlag( spec.FilterKey ),
			IsEnabled = this.ViewModel.IsScopeFlagEnabled( spec.FilterKey, spec.RequiresRemoteSession ),
		};
		if( !string.IsNullOrWhiteSpace( spec.Tooltip ) ) {
			ToolTipService.SetToolTip( cb, spec.Tooltip );
		}

		RoutedEventHandler onChanged = ( _, _ ) => {
			if( this._syncingScopeFlags ) {
				return;
			}
			this.ViewModel.SetScopeFlag( spec.FilterKey, cb.IsChecked == true );
		};
		cb.Checked += onChanged;
		cb.Unchecked += onChanged;
		scope.Add( () => {
			cb.Checked -= onChanged;
			cb.Unchecked -= onChanged;
		} );

		list.Add( new BoundScopeCheckbox( spec, cb ) );
		UIElement element = this._components is not null
			? this._components.ApplyDecorators( spec.ContributionId, cb, this._services )
			: cb;
		container.Children.Add( element );
	}

	private void SyncScopeCheckboxes( List<BoundScopeCheckbox> list )
	{
		if( list.Count == 0 ) {
			return;
		}
		this._syncingScopeFlags = true;
		try {
			for( int i = 0; i < list.Count; i++ ) {
				BoundScopeCheckbox item = list[ i ];
				bool expected = this.ViewModel.GetScopeFlag( item.Spec.FilterKey );
				if( item.CheckBox.IsChecked != expected ) {
					item.CheckBox.IsChecked = expected;
				}
				item.CheckBox.IsEnabled = this.ViewModel.IsScopeFlagEnabled( item.Spec.FilterKey, item.Spec.RequiresRemoteSession );
			}
		} finally {
			this._syncingScopeFlags = false;
		}
	}

	private void PopulateTableColumns( TableView table, string slotKey )
	{
		IReadOnlyList<SearchTableColumnContribution> cols = this._slots.Get<SearchTableColumnContribution>( slotKey );
		table.Columns.Clear();
		for( int i = 0; i < cols.Count; i++ ) {
			SearchTableColumnContribution col = cols[ i ];
			DataTemplate? template = !string.IsNullOrWhiteSpace( col.CellTemplateKey )
				&& this.Resources.TryGetValue( col.CellTemplateKey, out object? val )
				? val as DataTemplate
				: null;
			if( template is null ) {
				continue;
			}

			TableViewTemplateColumn tvCol = new()
			{
				Header = col.Header,
				CellTemplate = template,
				Width = col.IsStar
					? new GridLength( col.Width > 0 ? col.Width : 1, GridUnitType.Star )
					: new GridLength( col.Width > 0 ? col.Width : 160 ),
			};
			if( !string.IsNullOrWhiteSpace( col.SortMemberPath ) ) {
				tvCol.SortMemberPath = col.SortMemberPath;
			}
			table.Columns.Add( tvCol );
		}
	}

	private void RebuildFooterActions()
	{
		if( this.SearchFooterLeftPanel is null || this.SearchFooterRightPanel is null ) {
			return;
		}

		this._footerScope.Clear();
		this._footerActions.Clear();
		this._primarySearchButton = null;
		this.SearchFooterLeftPanel.Children.Clear();
		this.SearchFooterRightPanel.Children.Clear();

		Style? textBtnStyle = TryResolveStyle( "TextButtonStyle" );
		Style? filledBtnStyle = TryResolveStyle( "FilledButtonStyle" );

		IReadOnlyList<ToolbarItemContribution<SearchOdooView>> items =
			this._slots.Get<ToolbarItemContribution<SearchOdooView>>( UiSlotKeys.SearchFooterActions );

		for( int i = 0; i < items.Count; i++ ) {
			ToolbarItemContribution<SearchOdooView> spec = items[ i ];
			bool isPrimary = string.Equals( spec.Anchor.Group, "primary", StringComparison.OrdinalIgnoreCase );
			StackPanel host = isPrimary ? this.SearchFooterRightPanel : this.SearchFooterLeftPanel;

			UIElement? element;
			Control? interactive = null;
			if( spec.Kind == ToolbarItemKind.CustomElement
				&& !string.IsNullOrWhiteSpace( spec.CustomComponentFactoryKey )
				&& this._components is not null
				&& this._components.TryCreateElement( spec.CustomComponentFactoryKey, this, out UIElement? custom )
				&& custom is not null ) {
				element = custom;
				interactive = custom as Control;
			} else {
				Button btn = new()
				{
					Content = spec.Label,
					Style = isPrimary ? filledBtnStyle : textBtnStyle,
				};
				if( isPrimary && string.Equals( spec.ContributionId, ShellKernelDefaults.SearchFooterSearchId, StringComparison.Ordinal ) ) {
					btn.MinWidth = this._lastCompact == true ? 110 : 200;
					this._primarySearchButton = btn;
				}
				if( !string.IsNullOrWhiteSpace( spec.Tooltip ) ) {
					ToolTipService.SetToolTip( btn, spec.Tooltip );
				}
				RoutedEventHandler handler = ( _, _ ) => this.ExecuteFooterAction( spec );
				btn.Click += handler;
				this._footerScope.Add( () => btn.Click -= handler );
				element = btn;
				interactive = btn;
			}

			if( this._components is not null ) {
				element = this._components.ApplyDecorators( spec.ContributionId, element, this );
			}
			host.Children.Add( element );
			this._footerActions.Add( new BoundFooterAction( spec, element, interactive ) );
		}

		this.RefreshFooterState();
	}

	private void RefreshFooterState()
	{
		for( int i = 0; i < this._footerActions.Count; i++ ) {
			BoundFooterAction item = this._footerActions[ i ];
			bool visible = item.Spec.IsVisible is null || item.Spec.IsVisible( this );
			item.Root.Visibility = visible.ToVisibility();
			if( visible && item.Interactive is not null ) {
				bool enabled = item.Spec.CanExecute is null || item.Spec.CanExecute( this );
				if( enabled && !string.IsNullOrWhiteSpace( item.Spec.CommandId ) && item.Spec.ExecuteAsync is null ) {
					enabled = this._commands.CanExecute( item.Spec.CommandId, this );
				}
				item.Interactive.IsEnabled = enabled;
			}
		}
	}

	private async void ExecuteFooterAction( ToolbarItemContribution<SearchOdooView> spec )
	{
		try {
			if( spec.ExecuteAsync is not null ) {
				await spec.ExecuteAsync( this, CancellationToken.None );
			} else if( !string.IsNullOrWhiteSpace( spec.CommandId ) && this._commands.CanExecute( spec.CommandId, this ) ) {
				await this._commands.ExecuteAsync( spec.CommandId, this, CancellationToken.None );
			}
			this.RefreshFooterState();
		} catch( OperationCanceledException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "Search", $"Footer action '{spec.ContributionId}' failed: {ex.Message}", ex );
		}
	}

	// ------------------------------------------------------------------ responsive layout

	private void UpdateResponsiveLayout()
	{
		if( this._isMinimal || this.FullSearchRoot is null || this.QueryBuilderCard is null ) {
			return;
		}
		bool compact = this.ActualWidth > 0 && this.ActualWidth < 860;
		bool veryNarrow = compact && this.ActualWidth < 430;
		if( this._lastCompact == compact && this._lastVeryNarrow == veryNarrow ) {
			return;
		}

		bool compactChanged = this._lastCompact != compact;
		this._lastCompact = compact;
		this._lastVeryNarrow = veryNarrow;

		if( compactChanged ) {
			this.FullSearchRoot.Margin = new Thickness( compact ? 10 : 16 );
			this.FullSearchRoot.RowSpacing = compact ? 8 : 12;
			this.QueryBuilderCard.Padding = new Thickness( compact ? 10 : 14 );
			if( this.OdooSearchPropList is not null ) {
				this.OdooSearchPropList.Height = compact ? 84 : 110;
			}
			if( this._primarySearchButton is not null ) {
				this._primarySearchButton.MinWidth = compact ? 110 : 200;
			}

			this.QueryLayoutGrid.SetGridTracks(
				compact ? [ GridLength.Auto, GridLength.Auto, GridLength.Auto ] : [ GridLength.Auto ],
				compact ? [ Star ] : [ Star, GridLength.Auto, new GridLength( 1.15, GridUnitType.Star ) ] );
			this.FilenameSection.SetGrid( 0, 0 );
			this.QueryDivider.Width = compact ? double.NaN : 1;
			this.QueryDivider.Height = compact ? 1 : double.NaN;
			this.QueryDivider.SetGrid( compact ? 1 : 0, compact ? 0 : 1 );
			this.PropertySection.SetGrid( compact ? 2 : 0, compact ? 0 : 2 );
		}

		Orientation checkboxOrientation = veryNarrow ? Orientation.Vertical : Orientation.Horizontal;
		double checkboxSpacing = compact ? ( veryNarrow ? 4 : 8 ) : 16;
		this.CheckboxesPanel.Orientation = checkboxOrientation;
		this.CheckboxesPanel.Spacing = checkboxSpacing;
		if( this.ScopeCheckboxesPanel is not null ) {
			this.ScopeCheckboxesPanel.Orientation = checkboxOrientation;
			this.ScopeCheckboxesPanel.Spacing = checkboxSpacing;
		}
	}

	private void PropertySection_SizeChanged( object sender, SizeChangedEventArgs e )
	{
		bool twoRows = e.NewSize.Width > 0 && e.NewSize.Width < 600;
		if( this._propertyRuleTwoRows == twoRows ) {
			return;
		}
		this._propertyRuleTwoRows = twoRows;
		this.ArrangePropertyRule( twoRows );
	}

	private void ArrangePropertyRule( bool twoRows )
	{
		if( this.PropertyRuleGrid is null || this.PropertyCombo is null || this.ComparerCombo is null || this.PropertyValueBox is null || this.AddRuleButton is null ) {
			return;
		}

		this.PropertyRuleGrid.SetGridTracks(
			twoRows ? [ GridLength.Auto, GridLength.Auto ] : [ GridLength.Auto ],
			twoRows ? [ new GridLength( 116 ), Star, GridLength.Auto ] : [ Star, new GridLength( 124 ), Star, GridLength.Auto ] );
		this.PropertyCombo.SetGrid( 0, 0, columnspan: twoRows ? 3 : 1 );
		this.ComparerCombo.SetGrid( twoRows ? 1 : 0, twoRows ? 0 : 1 );
		this.PropertyValueBox.SetGrid( twoRows ? 1 : 0, twoRows ? 1 : 2 );
		this.AddRuleButton.SetGrid( twoRows ? 1 : 0, twoRows ? 2 : 3 );
		this.AddRuleButton.MinWidth = twoRows ? 0 : 84;
	}

	// ------------------------------------------------------------------ UI events

	private void OdooDock_Click( object sender, RoutedEventArgs e )
	{
		this._panels.Dock( DockPanelId.Search );
	}

	private void OpenFullSearch_Click( object sender, RoutedEventArgs e )
	{
		if( this.MiniResultsCombo is not null ) {
			this.MiniResultsCombo.IsDropDownOpen = false;
		}
		this._panels.ShowFull( DockPanelId.Search );
	}

	private async void MiniResultsCombo_SelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		if( this.MiniResultsCombo is null || this.MiniLocateBtn is null ) {
			return;
		}
		SearchRow? row = this.MiniResultsCombo.SelectedItem as SearchRow;
		this.MiniLocateBtn.IsEnabled = row is not null;
		if( !this._suppressComboNavigate && row is not null ) {
			await this.LocateRowSafeAsync( row );
		}
	}

	private async void MiniLocate_Click( object sender, RoutedEventArgs e )
	{
		await this.LocateRowSafeAsync( this.MiniResultsCombo?.SelectedItem as SearchRow );
	}

	private void OdooCancel_Click( object sender, RoutedEventArgs e )
	{
		this.CloseView();
	}

	private static Style? TryResolveStyle( string key )
	{
		if( Application.Current?.Resources is { } resources
			&& resources.TryGetValue( key, out object? value )
			&& value is Style style ) {
			return style;
		}
		return null;
	}
}

/// <summary>Formats search <see cref="Operators"/> for display, distinguishing <see cref="Operators.Unset"/> from <see cref="Operators.Equal"/>.</summary>
public sealed partial class SearchOperatorLabelConverter : OneWayConverter
{
	public override object? Convert( object? value, Type targetType, object? parameter, string language )
	{
		return value is Operators op ? SearchRules.FormatOperatorLabel( op ) : string.Empty;
	}
}