using HackPDM.Infrastructure;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Controls;

public sealed partial class FolderIcon : UserControl
{
	private const double DefaultIconSize = 18.0;

	private readonly record struct FolderPalette(
		SolidColorBrush Closed, SolidColorBrush Highlight, SolidColorBrush OpenBack, SolidColorBrush OpenFront, SolidColorBrush Stroke );

	private static readonly FolderPalette RootPalette   = CreatePalette( 0xFF_8D5BE0, 0xFF_D4BDFF, 0xFF_6436B2, 0xFF_A275ED, 0xFF_401C7A );
	private static readonly FolderPalette SyncedPalette = CreatePalette( 0xFF_F0AD32, 0xFF_FFE294, 0xFF_C78418, 0xFF_F7BE4A, 0xFF_7A4E08 );
	private static readonly FolderPalette LocalPalette  = CreatePalette( 0xFF_28BD60, 0xFF_8EF2B2, 0xFF_198A44, 0xFF_3CD474, 0xFF_0D5729 );
	private static readonly FolderPalette RemotePalette = CreatePalette( 0xFF_2998E6, 0xFF_8AD8FF, 0xFF_186CA8, 0xFF_47B3FA, 0xFF_0C436E );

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

	private (FolderOriginKind Origin, bool IsRoot)? _appliedState;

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

	public FolderIcon()
	{
		InitializeComponent();
		ApplyIsOpen( false );
		ApplyVisualState();
	}

	private static FolderPalette CreatePalette( uint closed, uint highlight, uint openBack, uint openFront, uint stroke )
		=> new( new( UiColors.ToUiColor( closed ) ), new( UiColors.ToUiColor( highlight ) ),
			new( UiColors.ToUiColor( openBack ) ), new( UiColors.ToUiColor( openFront ) ),
			new( UiColors.ToUiColor( stroke ) ) );

	private void ApplyIsOpen( bool open )
	{
		ClosedGroup.Visibility = ( !open ).ToVisibility();
		OpenGroup.Visibility = open.ToVisibility();
	}

	private void ApplyVisualState()
	{
		FolderOriginKind origin = Origin;
		bool isRoot = IsRoot;
		if( _appliedState == (origin, isRoot) )
			return;
		_appliedState = (origin, isRoot);

		RootAccent.Visibility = isRoot.ToVisibility();
		LocalBadge.Visibility = ( origin == FolderOriginKind.LocalOnly ).ToVisibility();
		RemoteBadge.Visibility = ( origin == FolderOriginKind.RemoteOnly ).ToVisibility();

		FolderPalette palette = isRoot
			? RootPalette
			: origin switch
			{
				FolderOriginKind.RemoteOnly => RemotePalette,
				FolderOriginKind.LocalOnly => LocalPalette,
				_ => SyncedPalette,
			};
		ClosedFolderBody.Fill = palette.Closed;
		ClosedFolderBody.Stroke = palette.Stroke;
		ClosedFolderHighlight.Fill = palette.Highlight;
		OpenFolderBack.Fill = palette.OpenBack;
		OpenFolderBack.Stroke = palette.Stroke;
		OpenFolderFront.Fill = palette.OpenFront;
		OpenFolderFront.Stroke = palette.Stroke;
	}
}
