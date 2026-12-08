using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;
using HackPDM.Themes;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace HackPDM.Settings;

/// <summary>Application settings hub (the NavigationView's settings gear): one section per settings page.</summary>
public sealed partial class ApplicationSettingsView : Page
{
	public const string ThemeSectionKey = "Theme";
	public const string StatusSectionKey = "Status";
	public const string AccessibilitySectionKey = "Accessibility";
	public const string AboutSectionKey = "About";

	private static readonly SolidColorBrush ThemeDarkBrush = new( UiColors.ToUiColor( 0xFF_CA94E8 ) );
	private static readonly SolidColorBrush ThemeLightBrush = new( UiColors.ToUiColor( 0xFF_7E48A8 ) );
	private static readonly SolidColorBrush StatusDarkBrush = new( UiColors.ToUiColor( 0xFF_6DCA8D ) );
	private static readonly SolidColorBrush StatusLightBrush = new( UiColors.ToUiColor( 0xFF_1F7C45 ) );
	private static readonly SolidColorBrush AccessDarkBrush = new( UiColors.ToUiColor( 0xFF_7AB6F2 ) );
	private static readonly SolidColorBrush AccessLightBrush = new( UiColors.ToUiColor( 0xFF_2165AA ) );
	private static readonly SolidColorBrush AboutDarkBrush = new( UiColors.ToUiColor( 0xFF_66C4C8 ) );
	private static readonly SolidColorBrush AboutLightBrush = new( UiColors.ToUiColor( 0xFF_157880 ) );

	private readonly (string Key, TabViewItem Tab, Type Page)[] _sections;
	private CancellationTokenSource? _loadCts;
	private bool _initialSectionReady;

	public ApplicationSettingsView()
	{
		InitializeComponent();
		_sections =
		[
			(ThemeSectionKey, ThemeSection, typeof( ThemeEditorView )),
			(StatusSectionKey, StatusSection, typeof( StatusSettingsView )),
			(AccessibilitySectionKey, AccessibilitySection, typeof( AccessibilitySettingsView )),
			(AboutSectionKey, AboutSection, typeof( AboutUpdatesView )),
		];
		ApplyTabIconTints();
		AppComposition.Theme.ThemeChanged += ApplyTabIconTints;
		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		Loaded -= OnLoaded;
		_ = PageHelpers.RunPhasedLoadAsync(
			this, CtsHelper.Replace( ref _loadCts ).Token, "Settings", "Loading initial settings section",
			_ =>
			{
				_initialSectionReady = true;
				SettingsSections.SelectedItem ??= ThemeSection;
				ShowSection( SettingsSections.SelectedItem as TabViewItem );
				return Task.CompletedTask;
			} );
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		AppComposition.Theme.ThemeChanged -= ApplyTabIconTints;
		CtsHelper.CancelAndDispose( ref _loadCts );
	}

	private void ApplyTabIconTints()
	{
		bool isDark = AppComposition.Theme.IsDarkActive;
		ThemeTabIcon.Foreground = isDark ? ThemeDarkBrush : ThemeLightBrush;
		StatusTabIcon.Foreground = isDark ? StatusDarkBrush : StatusLightBrush;
		AccessibilityTabIcon.Foreground = isDark ? AccessDarkBrush : AccessLightBrush;
		AboutTabIcon.Foreground = isDark ? AboutDarkBrush : AboutLightBrush;
	}

	private void SettingsSections_SelectionChanged( object sender, SelectionChangedEventArgs args )
	{
		if( _initialSectionReady )
			ShowSection( SettingsSections.SelectedItem as TabViewItem );
	}

	/// <summary>Switches the active tab (for example <see cref="StatusSectionKey"/>, <see cref="AccessibilitySectionKey"/>, or <see cref="AboutSectionKey"/>).</summary>
	public void SelectSection( string sectionName )
	{
		_initialSectionReady = true;
		TabViewItem target = _sections.FirstOrDefault( s => s.Key == sectionName ).Tab ?? ThemeSection;
		SettingsSections.SelectedItem = target;
		ShowSection( target );
	}

	private void ShowSection( TabViewItem? item )
	{
		int newIndex = Array.FindIndex( _sections, s => ReferenceEquals( s.Tab, item ) );
		if( newIndex < 0 )
			return;
		Type page = _sections[ newIndex ].Page;
		if( SectionFrame.CurrentSourcePageType == page )
			return;

		try
		{
			int oldIndex = Array.FindIndex( _sections, s => s.Page == SectionFrame.CurrentSourcePageType );
			NavigationSlideAxis slide = oldIndex < 0
				? NavigationSlideAxis.None
				: newIndex > oldIndex ? NavigationSlideAxis.Left : NavigationSlideAxis.Right;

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
