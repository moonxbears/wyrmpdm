using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.UI.Kernel.Contracts;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Controls;

public sealed partial class FolderIcon : UserControl
{
	private const double DefaultIconSize = 18.0;

	private readonly record struct FolderPalette(
		SolidColorBrush Closed, SolidColorBrush Highlight, SolidColorBrush OpenBack, SolidColorBrush OpenFront, SolidColorBrush Stroke );

	private static readonly FolderPalette FallbackRootPalette = CreateFallbackPalette( 0xFF_8D5BE0, 0xFF_D4BDFF, 0xFF_6436B2, 0xFF_A275ED, 0xFF_401C7A );
	private static readonly FolderPalette FallbackSyncedPalette = CreateFallbackPalette( 0xFF_F0AD32, 0xFF_FFE294, 0xFF_C78418, 0xFF_F7BE4A, 0xFF_7A4E08 );
	private static readonly FolderPalette FallbackLocalPalette = CreateFallbackPalette( 0xFF_28BD60, 0xFF_8EF2B2, 0xFF_198A44, 0xFF_3CD474, 0xFF_0D5729 );
	private static readonly FolderPalette FallbackRemotePalette = CreateFallbackPalette( 0xFF_2998E6, 0xFF_8AD8FF, 0xFF_186CA8, 0xFF_47B3FA, 0xFF_0C436E );

	public static readonly DependencyProperty OriginProperty = DependencyProperty.Register(
		nameof( Origin ), typeof( FolderOriginKind ), typeof( FolderIcon ),
		new PropertyMetadata( FolderOriginKind.Synced, static ( d, _ ) => ( (FolderIcon)d ).ApplyVisualState() ) );

	public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(
		nameof( IsOpen ), typeof( bool ), typeof( FolderIcon ),
		new PropertyMetadata( false, static ( d, e ) => ( (FolderIcon)d ).ApplyIsOpen( (bool)e.NewValue ) ) );

	public static readonly DependencyProperty IsRootProperty = DependencyProperty.Register(
		nameof( IsRoot ), typeof( bool ), typeof( FolderIcon ),
		new PropertyMetadata( false, static ( d, _ ) => ( (FolderIcon)d ).ApplyVisualState() ) );

	public static readonly DependencyProperty IconSizeProperty = DependencyProperty.Register(
		nameof( IconSize ), typeof( double ), typeof( FolderIcon ),
		new PropertyMetadata( DefaultIconSize, static ( d, e ) =>
		{
			double size = e.NewValue is double v && v > 0 ? v : DefaultIconSize;
			( (FolderIcon)d ).IconBox.Width = ( (FolderIcon)d ).IconBox.Height = size;
		} ) );

	public static readonly DependencyProperty IsLocalOriginProperty =
		PageHelpers.RegisterBoolDp<FolderIcon>( nameof( IsLocalOrigin ) );

	public static readonly DependencyProperty IsRemoteOriginProperty =
		PageHelpers.RegisterBoolDp<FolderIcon>( nameof( IsRemoteOrigin ) );

	private (FolderOriginKind Origin, bool IsRoot, bool IsDark)? _appliedState;
	private bool _themeSubscribed;

	public FolderOriginKind Origin
	{
		get => (FolderOriginKind)GetValue( OriginProperty );
		set => SetValue( OriginProperty, value );
	}

	public bool IsOpen
	{
		get => (bool)GetValue( IsOpenProperty );
		set => SetValue( IsOpenProperty, value );
	}

	public bool IsRoot
	{
		get => (bool)GetValue( IsRootProperty );
		set => SetValue( IsRootProperty, value );
	}

	public double IconSize
	{
		get => (double)GetValue( IconSizeProperty );
		set => SetValue( IconSizeProperty, value );
	}

	public bool IsLocalOrigin
	{
		get => (bool)GetValue( IsLocalOriginProperty );
		private set => SetValue( IsLocalOriginProperty, value );
	}

	public bool IsRemoteOrigin
	{
		get => (bool)GetValue( IsRemoteOriginProperty );
		private set => SetValue( IsRemoteOriginProperty, value );
	}

	public FolderIcon()
	{
		InitializeComponent();
		Loaded += ( _, _ ) => SetThemeSubscription( true );
		Unloaded += ( _, _ ) => SetThemeSubscription( false );
		ActualThemeChanged += ( _, _ ) => RefreshPalette();
		ApplyIsOpen( false );
		ApplyVisualState();
	}

	private static FolderPalette CreateFallbackPalette( uint closed, uint highlight, uint openBack, uint openFront, uint stroke )
		=> new( new( UiColors.ToUiColor( closed ) ), new( UiColors.ToUiColor( highlight ) ),
			new( UiColors.ToUiColor( openBack ) ), new( UiColors.ToUiColor( openFront ) ),
			new( UiColors.ToUiColor( stroke ) ) );

	private void SetThemeSubscription( bool subscribe )
	{
		if( _themeSubscribed == subscribe || Application.Current is null )
			return;
		IThemeController? theme = HackAppHost.TryGetServices( out IEditionServiceProvider? sp )
			? sp?.GetOptional<IThemeController>()
			: null;
		if( theme is null )
			return;
		_themeSubscribed = subscribe;
		if( subscribe )
		{
			theme.ThemeChanged += RefreshPalette;
			RefreshPalette();
		}
		else
		{
			theme.ThemeChanged -= RefreshPalette;
		}
	}

	private void RefreshPalette()
	{
		_appliedState = null;
		ApplyVisualState();
	}

	private FolderPalette ActivePalette( bool isDark )
	{
		if( IsRoot )
		{
			return ResolvePalette(
				"HackFolderOriginRootBrush",
				"HackFolderRootHighlightBrush",
				"HackFolderRootOpenBackBrush",
				"HackFolderRootOpenFrontBrush",
				"HackFolderRootStrokeBrush",
				FallbackRootPalette,
				isDark );
		}

		return Origin switch
		{
			FolderOriginKind.RemoteOnly => ResolvePalette(
				"HackFolderOriginRemoteBrush",
				"HackFolderRemoteHighlightBrush",
				"HackFolderRemoteOpenBackBrush",
				"HackFolderRemoteOpenFrontBrush",
				"HackFolderRemoteStrokeBrush",
				FallbackRemotePalette,
				isDark ),
			FolderOriginKind.LocalOnly => ResolvePalette(
				"HackFolderOriginLocalBrush",
				"HackFolderLocalHighlightBrush",
				"HackFolderLocalOpenBackBrush",
				"HackFolderLocalOpenFrontBrush",
				"HackFolderLocalStrokeBrush",
				FallbackLocalPalette,
				isDark ),
			_ => ResolvePalette(
				"HackFolderOriginSyncedBrush",
				"HackFolderSyncedHighlightBrush",
				"HackFolderSyncedOpenBackBrush",
				"HackFolderSyncedOpenFrontBrush",
				"HackFolderSyncedStrokeBrush",
				FallbackSyncedPalette,
				isDark ),
		};
	}

	private FolderPalette ResolvePalette(
		string closedKey,
		string highlightKey,
		string openBackKey,
		string openFrontKey,
		string strokeKey,
		FolderPalette fallback,
		bool isDark )
		=> new(
			KernelThemeBrushes.TryGetSolid( closedKey, isDark, this ) ?? fallback.Closed,
			KernelThemeBrushes.TryGetSolid( highlightKey, isDark, this ) ?? fallback.Highlight,
			KernelThemeBrushes.TryGetSolid( openBackKey, isDark, this ) ?? fallback.OpenBack,
			KernelThemeBrushes.TryGetSolid( openFrontKey, isDark, this ) ?? fallback.OpenFront,
			KernelThemeBrushes.TryGetSolid( strokeKey, isDark, this ) ?? fallback.Stroke );

	private void ApplyIsOpen( bool open )
	{
		ClosedGroup.Visibility = ( !open ).ToVisibility();
		if( open )
			ApplyOpenPalette( ActivePalette( KernelThemeBrushes.IsDarkActive( this ) ) );
	}

	private void OpenGroup_Loaded( object sender, RoutedEventArgs e )
		=> ApplyOpenPalette( ActivePalette( KernelThemeBrushes.IsDarkActive( this ) ) );

	private void ApplyOpenPalette( FolderPalette palette )
	{
		if( OpenFolderBack is not null )
		{
			OpenFolderBack.Fill = palette.OpenBack;
			OpenFolderBack.Stroke = palette.Stroke;
		}
		if( OpenFolderFront is not null )
		{
			OpenFolderFront.Fill = palette.OpenFront;
			OpenFolderFront.Stroke = palette.Stroke;
		}
	}

	private void ApplyVisualState()
	{
		FolderOriginKind origin = Origin;
		bool isRoot = IsRoot;
		bool isDark = KernelThemeBrushes.IsDarkActive( this );
		if( _appliedState == ( origin, isRoot, isDark ) )
			return;
		_appliedState = ( origin, isRoot, isDark );

		bool isLocal = origin == FolderOriginKind.LocalOnly;
		bool isRemote = origin == FolderOriginKind.RemoteOnly;
		if( IsLocalOrigin != isLocal )
			IsLocalOrigin = isLocal;
		if( IsRemoteOrigin != isRemote )
			IsRemoteOrigin = isRemote;

		FolderPalette palette = ActivePalette( isDark );
		ClosedFolderBody.Fill = palette.Closed;
		ClosedFolderBody.Stroke = palette.Stroke;
		ClosedFolderHighlight.Fill = palette.Highlight;
		if( IsOpen )
			ApplyOpenPalette( palette );
	}
}
