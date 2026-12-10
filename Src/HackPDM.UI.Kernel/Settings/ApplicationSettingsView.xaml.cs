using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Navigation;
using HackPDM.UI.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Settings;

/// <summary>Application settings hub populated reactively from <see cref="UiSlotKeys.SettingsSections"/> and inner card slots.</summary>
public sealed partial class ApplicationSettingsView : Page
{
	public const string StatusSectionKey = "Status";
	public const string AboutSectionKey = "About";

	private readonly record struct SectionSlot(
		SettingsSectionContribution Contribution,
		TabViewItem Tab,
		FontIconSource Icon,
		SolidColorBrush DarkBrush,
		SolidColorBrush LightBrush );

	private readonly IEditionServiceProvider _services;
	private readonly IUiSlotReader _slots;
	private readonly IPageActivator _pageActivator;
	private readonly IUiComponentRegistry? _components;
	private readonly SettingsSectionNavigationState _navigationState;
	private readonly IThemeController? _theme;
	private readonly List<SectionSlot> _sections = [];
	private readonly List<SettingsSectionContribution> _orderedContributions = [];
	private readonly UiSubscriptionScope _lifecycleScope = new();
	private readonly UiSubscriptionScope _cardsScope = new();

	private CancellationTokenSource? _loadCts;
	private string? _currentSectionKey;
	private Type? _currentSectionPageType;
	private string? _currentSectionFactoryKey;
	private bool _initialSectionReady;
	private bool _isRebuildingTabs;

	public ApplicationSettingsView( IEditionServiceProvider services )
	{
		ArgumentNullException.ThrowIfNull( services );

		this._services = services;
		this._slots = services.Slots;
		this._pageActivator = services.GetRequired<IPageActivator>();
		this._components = services.GetOptional<IUiComponentRegistry>();
		this._navigationState = services.GetRequired<SettingsSectionNavigationState>();
		this._theme = services.GetOptional<IThemeController>();

		this.InitializeComponent();
		this.RebuildSectionsFromSlots( preserveSelection: false );

		this.Loaded += this.OnLoaded;
		this.Unloaded += this.OnUnloaded;
	}

	internal bool HasPendingSection => this._navigationState.HasPendingSection;

	internal bool ApplyPendingSectionIfAny()
	{
		string? requested = this._navigationState.ConsumePendingSection();
		if( requested is null ) {
			return false;
		}
		this.SelectSection( requested );
		return true;
	}

	/// <summary>Switches the active tab (for example <see cref="StatusSectionKey"/> or <see cref="AboutSectionKey"/>).</summary>
	public void SelectSection( string sectionName )
	{
		this._initialSectionReady = true;
		int currentIndex = this._sections.FindIndex(
			s => ReferenceEquals( s.Tab, this.SettingsSections.SelectedItem as TabViewItem ) );
		int targetIndex = SettingsSectionNavigationRules.ResolveTargetSectionIndex(
			this._orderedContributions,
			sectionName,
			currentIndex );
		if( targetIndex < 0 ) {
			return;
		}

		TabViewItem target = this._sections[ targetIndex ].Tab;
		this.SettingsSections.SelectedItem = target;
		this.ShowSection( target, forceReload: false );
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		this._lifecycleScope.Clear();

		this._slots.SlotChanged += this.OnSlotChanged;
		this._lifecycleScope.Add( () => this._slots.SlotChanged -= this.OnSlotChanged );

		if( this._theme is not null ) {
			this._theme.ThemeChanged += this.ApplyTabIconTints;
			this._lifecycleScope.Add( () => this._theme.ThemeChanged -= this.ApplyTabIconTints );
		}

		this.SettingsSections.SelectionChanged += this.SettingsSections_SelectionChanged;
		this._lifecycleScope.Add( () => this.SettingsSections.SelectionChanged -= this.SettingsSections_SelectionChanged );

		this.ApplyTabIconTints();

		_ = PageHelpers.RunPhasedLoadAsync(
			this,
			CtsHelper.Replace( ref this._loadCts ).Token,
			"Settings",
			"Loading initial settings section",
			_ => {
				this._initialSectionReady = true;
				if( !this.ApplyPendingSectionIfAny() ) {
					this.SelectInitialOrCurrentSection();
				}
				return Task.CompletedTask;
			} );
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		this._lifecycleScope.Clear();
		this._cardsScope.Clear();
		CtsHelper.CancelAndDispose( ref this._loadCts );
	}

	private void OnSlotChanged( SlotChangeEvent change )
	{
		if( !string.Equals( change.SlotKey, UiSlotKeys.SettingsSections, StringComparison.Ordinal ) ) {
			return;
		}
		UiDispatcher.RunOrPost( () => this.RebuildSectionsFromSlots( preserveSelection: true ) );
	}

	private void RebuildSectionsFromSlots( bool preserveSelection )
	{
		string? previousKey = preserveSelection ? this._currentSectionKey : null;
		this._isRebuildingTabs = true;
		try {
			this._sections.Clear();
			this._orderedContributions.Clear();
			this.SettingsSections.TabItems.Clear();

			IReadOnlyList<SettingsSectionContribution> contributions =
				SettingsSectionNavigationRules.GetOrderedSections( this._slots );

			for( int i = 0; i < contributions.Count; i++ ) {
				SettingsSectionContribution spec = contributions[ i ];
				FontIconSource icon = new() { Glyph = spec.Glyph };
				TabViewItem tab = new()
				{
					Header = spec.Header,
					IsClosable = false,
					IconSource = icon,
				};
				SolidColorBrush darkBrush = new( spec.DarkTint.ToUiColor() );
				SolidColorBrush lightBrush = new( spec.LightTint.ToUiColor() );

				this._orderedContributions.Add( spec );
				this._sections.Add( new SectionSlot( spec, tab, icon, darkBrush, lightBrush ) );
				this.SettingsSections.TabItems.Add( tab );
			}

			this.ApplyTabIconTints();
		} finally {
			this._isRebuildingTabs = false;
		}

		if( !preserveSelection || !this._initialSectionReady ) {
			return;
		}

		int targetIndex = SettingsSectionNavigationRules.ResolveTargetSectionIndex(
			this._orderedContributions,
			previousKey,
			currentSelectedIndex: -1 );
		if( targetIndex < 0 ) {
			this._currentSectionKey = null;
			this._currentSectionPageType = null;
			this._currentSectionFactoryKey = null;
			this.SectionFrame.Content = null;
			this._cardsScope.Clear();
			this.SectionExtraCardsHost.Visibility = Visibility.Collapsed;
			return;
		}

		TabViewItem targetTab = this._sections[ targetIndex ].Tab;
		this.SettingsSections.SelectedItem = targetTab;
		this.ShowSection( targetTab, forceReload: true );
	}

	private void SelectInitialOrCurrentSection()
	{
		int currentIndex = this._sections.FindIndex(
			s => ReferenceEquals( s.Tab, this.SettingsSections.SelectedItem as TabViewItem ) );
		int targetIndex = SettingsSectionNavigationRules.ResolveTargetSectionIndex(
			this._orderedContributions,
			requestedKey: null,
			currentIndex );
		if( targetIndex < 0 ) {
			return;
		}

		TabViewItem targetTab = this._sections[ targetIndex ].Tab;
		if( !ReferenceEquals( this.SettingsSections.SelectedItem, targetTab ) ) {
			this.SettingsSections.SelectedItem = targetTab;
		}
		this.ShowSection( targetTab, forceReload: false );
	}

	private void ApplyTabIconTints()
	{
		bool isDark = this._theme?.IsDarkActive == true;
		for( int i = 0; i < this._sections.Count; i++ ) {
			SectionSlot slot = this._sections[ i ];
			slot.Icon.Foreground = isDark ? slot.DarkBrush : slot.LightBrush;
		}
	}

	private void SettingsSections_SelectionChanged( object sender, SelectionChangedEventArgs args )
	{
		if( this._initialSectionReady && !this._isRebuildingTabs ) {
			this.ShowSection( this.SettingsSections.SelectedItem as TabViewItem, forceReload: false );
		}
	}

	private void ShowSection( TabViewItem? item, bool forceReload )
	{
		int newIndex = this._sections.FindIndex( s => ReferenceEquals( s.Tab, item ) );
		if( newIndex < 0 ) {
			return;
		}

		SettingsSectionContribution spec = this._sections[ newIndex ].Contribution;
		bool sameTarget = !forceReload
			&& string.Equals( this._currentSectionKey, spec.SectionKey, StringComparison.OrdinalIgnoreCase )
			&& this._currentSectionPageType == spec.PageType
			&& string.Equals( this._currentSectionFactoryKey, spec.PageFactoryKey, StringComparison.Ordinal );
		if( sameTarget ) {
			return;
		}

		try {
			int oldIndex = this._sections.FindIndex(
				s => string.Equals( s.Contribution.SectionKey, this._currentSectionKey, StringComparison.OrdinalIgnoreCase ) );
			NavigationSlideAxis slide = SettingsSectionNavigationRules.ComputeSlideDirection( oldIndex, newIndex ) switch
			{
				SettingsSlideDirection.Left => NavigationSlideAxis.Left,
				SettingsSlideDirection.Right => NavigationSlideAxis.Right,
				_ => NavigationSlideAxis.None,
			};

			UIElement sectionContent = this.ActivateSectionContent( spec );
			this.SectionFrame.Content = sectionContent;
			this._currentSectionKey = spec.SectionKey;
			this._currentSectionPageType = spec.PageType;
			this._currentSectionFactoryKey = spec.PageFactoryKey;

			NavigationTransitions.Play( sectionContent, slide );
			this.AttachExtraCards( spec.SectionKey );
		} catch( Exception ex ) {
			HackLogger.Error( "Settings", $"Settings page {spec.PageType.Name} failed to open: {ex.Message}", ex );
			this.SectionFrame.Content = new TextBlock {
				Text = $"Could not open {item?.Header}: {ex.Message}",
				Margin = new Thickness( 12 ),
			};
			this._cardsScope.Clear();
			this.SectionExtraCardsHost.Visibility = Visibility.Collapsed;
		}
	}

	private UIElement ActivateSectionContent( SettingsSectionContribution spec )
	{
		PageActivationContext ctx = new( null, spec.PageType, null, this._services );
		if( !string.IsNullOrWhiteSpace( spec.PageFactoryKey )
			&& this._components is not null
			&& this._components.TryCreateElement( spec.PageFactoryKey, ctx, out UIElement? custom )
			&& custom is not null ) {
			return custom;
		}
		return this._pageActivator.Activate( spec.PageType, ctx );
	}

	private void AttachExtraCards( string sectionKey )
	{
		this._cardsScope.Clear();
		string cardSlotKey = UiSlotKeys.SettingsSectionCards( sectionKey );
		SettingsCardHost host = SettingsCardHost.Attach(
			this.SectionExtraCardsPanel,
			cardSlotKey,
			this._services,
			visibilityTarget: this.SectionExtraCardsHost );
		this._cardsScope.Add( host );
	}
}