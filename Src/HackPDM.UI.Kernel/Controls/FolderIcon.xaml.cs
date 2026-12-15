using HackPDM.Infrastructure;
using HackPDM.Presentation.FileManager;
using HackPDM.UI.Kernel.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Controls;

/// <summary>Vector folder icon adapting to folder origin, open/closed state, and reactive theme invalidation.</summary>
public sealed partial class FolderIcon : UserControl
{
	private const double DefaultIconSize = 18.0;

	private readonly record struct FolderPalette(
		SolidColorBrush Closed, SolidColorBrush Highlight, SolidColorBrush OpenBack, SolidColorBrush OpenFront, SolidColorBrush Stroke );

	private static readonly FolderPalette s_fallbackRootPalette = CreateFallbackPalette( 0xFF_8D5BE0, 0xFF_D4BDFF, 0xFF_6436B2, 0xFF_A275ED, 0xFF_401C7A );
	private static readonly FolderPalette s_fallbackSyncedPalette = CreateFallbackPalette( 0xFF_F0AD32, 0xFF_FFE294, 0xFF_C78418, 0xFF_F7BE4A, 0xFF_7A4E08 );
	private static readonly FolderPalette s_fallbackLocalPalette = CreateFallbackPalette( 0xFF_28BD60, 0xFF_8EF2B2, 0xFF_198A44, 0xFF_3CD474, 0xFF_0D5729 );
	private static readonly FolderPalette s_fallbackRemotePalette = CreateFallbackPalette( 0xFF_2998E6, 0xFF_8AD8FF, 0xFF_186CA8, 0xFF_47B3FA, 0xFF_0C436E );

	private static long s_cachedGen = -1;
	private static bool s_cachedIsDark;
	private static FolderPalette? s_cachedRoot;
	private static FolderPalette? s_cachedSynced;
	private static FolderPalette? s_cachedLocal;
	private static FolderPalette? s_cachedRemote;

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
			FolderIcon icon = (FolderIcon)d;
			icon.IconBox.Width = size;
			icon.IconBox.Height = size;
		} ) );

	public static readonly DependencyProperty IsLocalOriginProperty =
		PageHelpers.RegisterBoolDp<FolderIcon>( nameof( IsLocalOrigin ) );

	public static readonly DependencyProperty IsRemoteOriginProperty =
		PageHelpers.RegisterBoolDp<FolderIcon>( nameof( IsRemoteOrigin ) );

	private readonly UiSubscriptionScope _loadedScope = new();
	private (FolderOriginKind Origin, bool IsRoot, bool IsDark, long CacheGen)? _appliedState;

	public FolderOriginKind Origin {
		get => ( FolderOriginKind )this.GetValue( OriginProperty );
		set => this.SetValue( OriginProperty, value );
	}

	public bool IsOpen {
		get => ( bool )this.GetValue( IsOpenProperty );
		set => this.SetValue( IsOpenProperty, value );
	}

	public bool IsRoot {
		get => ( bool )this.GetValue( IsRootProperty );
		set => this.SetValue( IsRootProperty, value );
	}

	public double IconSize {
		get => ( double )this.GetValue( IconSizeProperty );
		set => this.SetValue( IconSizeProperty, value );
	}

	public bool IsLocalOrigin {
		get => ( bool )this.GetValue( IsLocalOriginProperty );
		private set => this.SetValue( IsLocalOriginProperty, value );
	}

	public bool IsRemoteOrigin {
		get => ( bool )this.GetValue( IsRemoteOriginProperty );
		private set => this.SetValue( IsRemoteOriginProperty, value );
	}

	public FolderIcon()
	{
		this.InitializeComponent();
		this.Loaded += this.OnLoaded;
		this.Unloaded += this.OnUnloaded;
		this.ActualThemeChanged += this.OnActualThemeChanged;
	}

	private static FolderPalette CreateFallbackPalette( uint closed, uint highlight, uint openBack, uint openFront, uint stroke )
	{
		return new(
			new( UiColors.ToUiColor( closed ) ),
			new( UiColors.ToUiColor( highlight ) ),
			new( UiColors.ToUiColor( openBack ) ),
			new( UiColors.ToUiColor( openFront ) ),
			new( UiColors.ToUiColor( stroke ) ) );
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		this._loadedScope.Clear();
		if( ThemeBrushCache.ActiveInstance is { } cache ) {
			_ = this._loadedScope.Add( cache.Subscribe( this.RefreshPalette ) );
		}
		this.ApplyVisualState();
		this.ApplyIsOpen( this.IsOpen );
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		this._loadedScope.Clear();
	}

	private void OnActualThemeChanged( FrameworkElement sender, object args )
	{
		this.RefreshPalette();
	}

	private void RefreshPalette()
	{
		this._appliedState = null;
		this.ApplyVisualState();
	}

	private bool ResolveIsDark()
	{
		if( ThemeBrushCache.ActiveInstance is { } cache ) {
			return cache.IsDarkActive;
		}
		return KernelThemeBrushes.IsDarkActive( this );
	}

	private FolderPalette ActivePalette( bool isDark, long cacheGen )
	{
		if( cacheGen == 0 && !this.IsLoaded ) {
			return this.BuildPalette( this.IsRoot, this.Origin, isDark );
		}

		if( s_cachedGen != cacheGen || s_cachedIsDark != isDark ) {
			s_cachedGen = cacheGen;
			s_cachedIsDark = isDark;
			s_cachedRoot = null;
			s_cachedSynced = null;
			s_cachedLocal = null;
			s_cachedRemote = null;
		}

		if( this.IsRoot ) {
			return s_cachedRoot ??= this.BuildPalette( isRoot: true, this.Origin, isDark );
		}

		return this.Origin switch {
			FolderOriginKind.RemoteOnly => s_cachedRemote ??= this.BuildPalette( isRoot: false, FolderOriginKind.RemoteOnly, isDark ),
			FolderOriginKind.LocalOnly => s_cachedLocal ??= this.BuildPalette( isRoot: false, FolderOriginKind.LocalOnly, isDark ),
			_ => s_cachedSynced ??= this.BuildPalette( isRoot: false, FolderOriginKind.Synced, isDark ),
		};
	}

	private FolderPalette BuildPalette( bool isRoot, FolderOriginKind origin, bool isDark )
	{
		if( isRoot ) {
			return this.ResolvePalette(
				"HackFolderOriginRootBrush",
				"HackFolderRootHighlightBrush",
				"HackFolderRootOpenBackBrush",
				"HackFolderRootOpenFrontBrush",
				"HackFolderRootStrokeBrush",
				s_fallbackRootPalette,
				isDark );
		}

		return origin switch {
			FolderOriginKind.RemoteOnly => this.ResolvePalette(
				"HackFolderOriginRemoteBrush",
				"HackFolderRemoteHighlightBrush",
				"HackFolderRemoteOpenBackBrush",
				"HackFolderRemoteOpenFrontBrush",
				"HackFolderRemoteStrokeBrush",
				s_fallbackRemotePalette,
				isDark ),
			FolderOriginKind.LocalOnly => this.ResolvePalette(
				"HackFolderOriginLocalBrush",
				"HackFolderLocalHighlightBrush",
				"HackFolderLocalOpenBackBrush",
				"HackFolderLocalOpenFrontBrush",
				"HackFolderLocalStrokeBrush",
				s_fallbackLocalPalette,
				isDark ),
			_ => this.ResolvePalette(
				"HackFolderOriginSyncedBrush",
				"HackFolderSyncedHighlightBrush",
				"HackFolderSyncedOpenBackBrush",
				"HackFolderSyncedOpenFrontBrush",
				"HackFolderSyncedStrokeBrush",
				s_fallbackSyncedPalette,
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
	{
		ThemeBrushCache? cache = ThemeBrushCache.ActiveInstance;
		return new(
			this.ResolveSolid( cache, closedKey, isDark ) ?? fallback.Closed,
			this.ResolveSolid( cache, highlightKey, isDark ) ?? fallback.Highlight,
			this.ResolveSolid( cache, openBackKey, isDark ) ?? fallback.OpenBack,
			this.ResolveSolid( cache, openFrontKey, isDark ) ?? fallback.OpenFront,
			this.ResolveSolid( cache, strokeKey, isDark ) ?? fallback.Stroke );
	}

	private SolidColorBrush? ResolveSolid( ThemeBrushCache? cache, string key, bool isDark )
	{
		return cache is not null
			? cache.TryGetSolid( key, isDark, this )
			: KernelThemeBrushes.TryGetSolid( key, isDark, this );
	}

	private void ApplyIsOpen( bool open )
	{
		this.ClosedGroup.Visibility = ( !open ).ToVisibility();
		this.OpenGroup.Visibility = open.ToVisibility();
		if( open ) {
			long cacheGen = ThemeBrushCache.ActiveInstance?.Generation ?? 0;
			this.ApplyOpenPalette( this.ActivePalette( this.ResolveIsDark(), cacheGen ) );
		}
	}

	private void ApplyOpenPalette( FolderPalette palette )
	{
		this.OpenFolderBack.Fill = palette.OpenBack;
		this.OpenFolderBack.Stroke = palette.Stroke;
		this.OpenFolderFront.Fill = palette.OpenFront;
		this.OpenFolderFront.Stroke = palette.Stroke;
	}

	private void ApplyVisualState()
	{
		FolderOriginKind origin = this.Origin;
		bool isRoot = this.IsRoot;
		bool isDark = this.ResolveIsDark();
		long cacheGen = ThemeBrushCache.ActiveInstance?.Generation ?? 0;
		bool canCacheState = cacheGen > 0 || this.IsLoaded;
		if( canCacheState && this._appliedState == (origin, isRoot, isDark, cacheGen) ) {
			return;
		}
		if( canCacheState ) {
			this._appliedState = (origin, isRoot, isDark, cacheGen);
		}

		bool isLocal = origin == FolderOriginKind.LocalOnly;
		bool isRemote = origin == FolderOriginKind.RemoteOnly;
		this.RootAccent.Visibility = isRoot.ToVisibility();
		this.LocalBadge.Visibility = isLocal.ToVisibility();
		this.RemoteBadge.Visibility = isRemote.ToVisibility();
		if( this.IsLocalOrigin != isLocal ) {
			this.IsLocalOrigin = isLocal;
		}
		if( this.IsRemoteOrigin != isRemote ) {
			this.IsRemoteOrigin = isRemote;
		}

		FolderPalette palette = this.ActivePalette( isDark, cacheGen );
		this.ClosedFolderBody.Fill = palette.Closed;
		this.ClosedFolderBody.Stroke = palette.Stroke;
		this.ClosedFolderHighlight.Fill = palette.Highlight;
		if( this.IsOpen ) {
			this.ApplyOpenPalette( palette );
		}
	}
}