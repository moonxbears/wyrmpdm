using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Primitives;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Navigation;
using HackPDM.UI.Kernel.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace HackPDM.Settings;

/// <summary>Application settings hub populated dynamically from <see cref="UiSlotKeys.SettingsSections"/>.</summary>
public sealed partial class ApplicationSettingsView : Page
{
	public const string StatusSectionKey = "Status";
	public const string AboutSectionKey = "About";

	private static readonly SettingsSectionNavigationState FallbackNavigationState = new();

	private readonly record struct SectionSlot(
		SettingsSectionContribution Contribution,
		TabViewItem Tab,
		FontIconSource Icon );

	private readonly List<SectionSlot> _sections = [];
	private readonly List<SettingsSectionContribution> _orderedContributions = [];
	private readonly SettingsSectionNavigationState _navigationState;
	private readonly IThemeController? _theme;
	private CancellationTokenSource? _loadCts;
	private bool _initialSectionReady;

	public ApplicationSettingsView()
	{
		InitializeComponent();
		IEditionServiceProvider? sp = HackAppHost.TryGetServices( out IEditionServiceProvider? resolved ) ? resolved : null;
		_navigationState = sp?.GetOptional<SettingsSectionNavigationState>() ?? FallbackNavigationState;
		_theme = sp?.GetOptional<IThemeController>();

		BuildSectionsFromSlots();
		ApplyTabIconTints();
		if( _theme is not null )
			_theme.ThemeChanged += ApplyTabIconTints;
		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
	}

	internal bool HasPendingSection => _navigationState.HasPendingSection;

	internal static void RequestInitialSection( string sectionKey )
		=> ResolveNavigationState().RequestSection( sectionKey );

	private static SettingsSectionNavigationState ResolveNavigationState()
		=> HackAppHost.TryGetServices( out IEditionServiceProvider? sp )
			&& sp?.GetOptional<SettingsSectionNavigationState>() is { } state
			? state
			: FallbackNavigationState;

	internal bool ApplyPendingSectionIfAny()
	{
		string? requested = _navigationState.ConsumePendingSection();
		if( requested is null )
			return false;
		SelectSection( requested );
		return true;
	}

	private void BuildSectionsFromSlots()
	{
		IReadOnlyList<SettingsSectionContribution> contributions = SettingsSectionNavigationRules.OrderSections(
			HackAppHost.Services.Slots.Get<SettingsSectionContribution>( UiSlotKeys.SettingsSections ) );

		foreach( SettingsSectionContribution c in contributions )
		{
			FontIconSource icon = new() { Glyph = c.Glyph };
			TabViewItem tab = new()
			{
				Header = c.Header,
				IsClosable = false,
				IconSource = icon,
			};
			_orderedContributions.Add( c );
			_sections.Add( new SectionSlot( c, tab, icon ) );
			SettingsSections.TabItems.Add( tab );
		}
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		Loaded -= OnLoaded;
		_ = PageHelpers.RunPhasedLoadAsync(
			this, CtsHelper.Replace( ref _loadCts ).Token, "Settings", "Loading initial settings section",
			_ =>
			{
				_initialSectionReady = true;
				if( !ApplyPendingSectionIfAny() )
				{
					int currentIndex = _sections.FindIndex( s => ReferenceEquals( s.Tab, SettingsSections.SelectedItem as TabViewItem ) );
					int targetIndex = SettingsSectionNavigationRules.ResolveTargetSectionIndex(
						_orderedContributions,
						requestedKey: null,
						currentIndex );
					if( targetIndex >= 0 )
					{
						TabViewItem targetTab = _sections[ targetIndex ].Tab;
						if( !ReferenceEquals( SettingsSections.SelectedItem, targetTab ) )
							SettingsSections.SelectedItem = targetTab;
						ShowSection( targetTab );
					}
				}
				return Task.CompletedTask;
			} );
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		if( _theme is not null )
			_theme.ThemeChanged -= ApplyTabIconTints;
		CtsHelper.CancelAndDispose( ref _loadCts );
	}

	private void ApplyTabIconTints()
	{
		bool isDark = _theme?.IsDarkActive == true;
		foreach( SectionSlot slot in _sections )
		{
			ArgbColor tint = isDark ? slot.Contribution.DarkTint : slot.Contribution.LightTint;
			slot.Icon.Foreground = new SolidColorBrush( tint.ToUiColor() );
		}
	}

	private void SettingsSections_SelectionChanged( object sender, SelectionChangedEventArgs args )
	{
		if( _initialSectionReady )
			ShowSection( SettingsSections.SelectedItem as TabViewItem );
	}

	/// <summary>Switches the active tab (for example <see cref="StatusSectionKey"/> or <see cref="AboutSectionKey"/>).</summary>
	public void SelectSection( string sectionName )
	{
		_initialSectionReady = true;
		int currentIndex = _sections.FindIndex( s => ReferenceEquals( s.Tab, SettingsSections.SelectedItem as TabViewItem ) );
		int targetIndex = SettingsSectionNavigationRules.ResolveTargetSectionIndex(
			_orderedContributions,
			sectionName,
			currentIndex );
		if( targetIndex < 0 )
			return;
		TabViewItem target = _sections[ targetIndex ].Tab;
		SettingsSections.SelectedItem = target;
		ShowSection( target );
	}

	private void ShowSection( TabViewItem? item )
	{
		int newIndex = _sections.FindIndex( s => ReferenceEquals( s.Tab, item ) );
		if( newIndex < 0 )
			return;
		Type page = _sections[ newIndex ].Contribution.PageType;
		if( !SettingsSectionNavigationRules.ShouldNavigateFrame( SectionFrame.CurrentSourcePageType, page ) )
			return;

		try
		{
			int oldIndex = _sections.FindIndex( s => s.Contribution.PageType == SectionFrame.CurrentSourcePageType );
			NavigationSlideAxis slide = SettingsSectionNavigationRules.ComputeSlideDirection( oldIndex, newIndex ) switch
			{
				SettingsSlideDirection.Left => NavigationSlideAxis.Left,
				SettingsSlideDirection.Right => NavigationSlideAxis.Right,
				_ => NavigationSlideAxis.None,
			};

			SectionFrame.Navigate( page, null, new SuppressNavigationTransitionInfo() );
			NavigationTransitions.Play( SectionFrame.Content, slide );
		}
		catch( Exception ex )
		{
			HackLogger.Error( "Settings", $"Settings page {page.Name} failed to open: {ex.Message}", ex );
			SectionFrame.Content = new TextBlock { Text = $"Could not open {item?.Header}: {ex.Message}", Margin = new( 12 ) };
		}
	}
}
