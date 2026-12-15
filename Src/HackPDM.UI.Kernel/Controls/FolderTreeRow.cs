using System;
using System.Globalization;

using HackPDM.Core.Pdm;
using HackPDM.Infrastructure;
using HackPDM.Presentation.FileManager;
using HackPDM.UI.Contracts;

using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using Windows.Foundation;
using Windows.UI.Text;

namespace HackPDM.Controls;

/// <summary>Shared style/typography bundle passed to <see cref="FolderTreeRow.Bind"/>.</summary>
public readonly record struct FolderTreeRowRenderStyle(
	double RowHeight,
	double IndentWidth,
	double FontSize,
	double IconSize,
	FontFamily FontFamily,
	int CharacterSpacing,
	Brush NormalForeground,
	Brush SelectedForeground,
	Brush SubtleForeground,
	Brush PillBackground,
	Brush DirectMatchForeground );

/// <summary>Lightweight pooled folder row (~9 UIElements) with imperative cached <see cref="Bind"/>.</summary>
public sealed partial class FolderTreeRow : UserControl, IFolderTreeRowAutomationTarget
{
	internal const double LeftPaddingPx = 4.0;
	internal const double RightPaddingPx = 8.0;
	internal const double ChevronButtonSizePx = 20.0;
	internal const double ChevronCenterOffsetPx = LeftPaddingPx + ( ChevronButtonSizePx * 0.5 );

	private static readonly Brush s_transparentBrush = new SolidColorBrush( Colors.Transparent );

	private readonly Grid _rootGrid;
	private readonly Button _chevronButton;
	private readonly FontIcon _chevronIcon;
	private readonly FolderIcon _folderIcon;
	private readonly TextBlock _nameText;
	private readonly Border _countPill;
	private readonly TextBlock _countText;
	private readonly TextBlock _badgeText;

	private Action<FolderTreeRow>? _onChevronClicked;
	private Action<FolderTreeRow>? _onSelectRequested;
	private Action<FolderTreeRow, bool>? _onSetExpandedRequested;
	private Action<FolderTreeRow>? _onScrollIntoViewRequested;

	private FolderNodeId _nodeId = FolderNodeId.None;
	private int _visibleRow = -1;
	private string _name = string.Empty;
	private string _fullPath = string.Empty;
	private int _depth = -1;
	private int _subfolderCount = -1;
	private FolderOriginKind _origin = ( FolderOriginKind )( -1 );
	private bool _hasChildren;
	private bool _isExpanded;
	private bool _isSelected;
	private bool _isRoot;
	private bool _isDirectMatch;
	private int _positionInSet = 1;
	private int _sizeOfSet = 1;

	private double _rowHeight = double.NaN;
	private double _indentWidth = double.NaN;
	private double _fontSize = double.NaN;
	private double _iconSize = double.NaN;
	private FontFamily? _fontFamily;
	private int _characterSpacing = int.MinValue;
	private Brush? _nameForeground;
	private Brush? _subtleForeground;
	private Brush? _pillBackground;

	private string _badgeDisplayText = string.Empty;
	private Brush? _badgeBrush;
	private double _badgeOpacity = double.NaN;
	private bool _badgeVisible;

	private string? _tooltipKeyPath;
	private FolderOriginKind _tooltipKeyOrigin = ( FolderOriginKind )( -1 );
	private int _tooltipKeySubfolderCount = -1;
	private bool _layoutDirty = true;
	private double _cachedDesiredWidth;

	public FolderTreeRow()
	{
		this.Background = s_transparentBrush;
		this.IsTabStop = false;
		this.HorizontalAlignment = HorizontalAlignment.Left;
		this.VerticalAlignment = VerticalAlignment.Top;

		this._chevronIcon = new FontIcon {
			FontSize = 10,
			Glyph = "\uE76C",
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
			Opacity = 0.0,
		};

		this._chevronButton = new Button {
			Width = ChevronButtonSizePx,
			Height = ChevronButtonSizePx,
			MinWidth = ChevronButtonSizePx,
			MinHeight = ChevronButtonSizePx,
			Padding = new Thickness( 0 ),
			Margin = new Thickness( 0 ),
			Background = s_transparentBrush,
			BorderThickness = new Thickness( 0 ),
			CornerRadius = new CornerRadius( 10 ),
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
			IsTabStop = false,
			IsHitTestVisible = false,
			Content = this._chevronIcon,
		};
		AutomationProperties.SetAccessibilityView( this._chevronButton, AccessibilityView.Raw );
		this._chevronButton.Click += this.OnChevronButtonClick;

		this._folderIcon = new FolderIcon {
			Margin = new Thickness( 2, 0, 6, 0 ),
			VerticalAlignment = VerticalAlignment.Center,
			IconSize = 20,
		};

		this._nameText = new TextBlock {
			Margin = new Thickness( 0, 0, 6, 0 ),
			VerticalAlignment = VerticalAlignment.Center,
			TextWrapping = TextWrapping.NoWrap,
		};

		this._countText = new TextBlock {
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
			TextWrapping = TextWrapping.NoWrap,
		};

		this._countPill = new Border {
			MinWidth = 20,
			Margin = new Thickness( 0, 0, 6, 0 ),
			Padding = new Thickness( 6, 1, 6, 1 ),
			VerticalAlignment = VerticalAlignment.Center,
			CornerRadius = new CornerRadius( 8 ),
			Visibility = Visibility.Collapsed,
			Child = this._countText,
		};

		this._badgeText = new TextBlock {
			Margin = new Thickness( 2, 0, 0, 0 ),
			VerticalAlignment = VerticalAlignment.Center,
			TextWrapping = TextWrapping.NoWrap,
			Visibility = Visibility.Collapsed,
		};

		this._rootGrid = new Grid {
			VerticalAlignment = VerticalAlignment.Stretch,
			HorizontalAlignment = HorizontalAlignment.Left,
		};
		this._rootGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );
		this._rootGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );
		this._rootGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );
		this._rootGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );
		this._rootGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );

		Grid.SetColumn( this._chevronButton, 0 );
		Grid.SetColumn( this._folderIcon, 1 );
		Grid.SetColumn( this._nameText, 2 );
		Grid.SetColumn( this._countPill, 3 );
		Grid.SetColumn( this._badgeText, 4 );

		this._rootGrid.Children.Add( this._chevronButton );
		this._rootGrid.Children.Add( this._folderIcon );
		this._rootGrid.Children.Add( this._nameText );
		this._rootGrid.Children.Add( this._countPill );
		this._rootGrid.Children.Add( this._badgeText );

		this.Content = this._rootGrid;
	}

	public FolderNodeId NodeId => this._nodeId;
	public int VisibleRow => this._visibleRow;
	public string FolderName => this._name;
	public string FullPath => this._fullPath;
	public int Depth => this._depth;
	public bool IsExpanded => this._isExpanded;
	public bool HasChildren => this._hasChildren;
	public bool IsSelected => this._isSelected;
	public int PositionInSet => this._positionInSet;
	public int SizeOfSet => this._sizeOfSet;
	public double CachedDesiredWidth => this._cachedDesiredWidth;

	public void InvokeSelect()
	{
		this._onSelectRequested?.Invoke( this );
	}

	public void SetExpanded( bool expanded )
	{
		this._onSetExpandedRequested?.Invoke( this, expanded );
	}

	internal void RequestScrollIntoView()
	{
		this._onScrollIntoViewRequested?.Invoke( this );
	}

	internal void ConfigureCallbacks(
		Action<FolderTreeRow>? onChevronClicked,
		Action<FolderTreeRow>? onSelectRequested,
		Action<FolderTreeRow, bool>? onSetExpandedRequested,
		Action<FolderTreeRow>? onScrollIntoViewRequested )
	{
		this._onChevronClicked = onChevronClicked;
		this._onSelectRequested = onSelectRequested;
		this._onSetExpandedRequested = onSetExpandedRequested;
		this._onScrollIntoViewRequested = onScrollIntoViewRequested;
	}

	internal bool IsChevronSource( DependencyObject? source )
	{
		DependencyObject? current = source;
		while( current is not null && !ReferenceEquals( current, this ) ) {
			if( ReferenceEquals( current, this._chevronButton ) ) {
				return true;
			}
			current = VisualTreeHelper.GetParent( current );
		}
		return false;
	}

	internal void Bind(
		in FolderRowSnapshot row,
		int subfolderCount,
		in FolderTreeRowRenderStyle style,
		string? badgeText,
		Brush? badgeBrush,
		double badgeOpacity,
		int positionInSet,
		int sizeOfSet )
	{
		this._nodeId = row.NodeId;
		this._visibleRow = row.VisibleRow;
		this._positionInSet = Math.Max( 1, positionInSet );
		this._sizeOfSet = Math.Max( 1, sizeOfSet );

		if( this._rowHeight != style.RowHeight ) {
			this._rowHeight = style.RowHeight;
			this.Height = style.RowHeight;
		}

		bool indentChanged = this._depth != row.Depth || Math.Abs( this._indentWidth - style.IndentWidth ) > 0.05;
		if( indentChanged ) {
			this._depth = row.Depth;
			this._indentWidth = style.IndentWidth;
			double leftMargin = LeftPaddingPx + ( Math.Max( 0, row.Depth ) * style.IndentWidth );
			this._rootGrid.Margin = new Thickness( leftMargin, 0, RightPaddingPx, 0 );
			this._layoutDirty = true;
		}

		bool isRoot = row.Depth == 0;
		bool isOpen = row.HasChildren && row.IsExpanded;
		if( this._hasChildren != row.HasChildren || this._isExpanded != row.IsExpanded ) {
			this._hasChildren = row.HasChildren;
			this._isExpanded = row.IsExpanded;
			this._chevronButton.IsHitTestVisible = row.HasChildren;
			this._chevronIcon.Opacity = row.HasChildren ? 1.0 : 0.0;
			this._chevronIcon.Glyph = row.IsExpanded ? "\uE70D" : "\uE76C";
		}

		if( this._isRoot != isRoot ) {
			this._isRoot = isRoot;
			this._folderIcon.IsRoot = isRoot;
		}
		if( this._origin != row.Origin ) {
			this._origin = row.Origin;
			this._folderIcon.Origin = row.Origin;
		}
		if( this._folderIcon.IsOpen != isOpen ) {
			this._folderIcon.IsOpen = isOpen;
		}
		if( Math.Abs( this._iconSize - style.IconSize ) > 0.05 ) {
			this._iconSize = style.IconSize;
			this._folderIcon.IconSize = style.IconSize;
			this._layoutDirty = true;
		}

		bool typographyChanged = Math.Abs( this._fontSize - style.FontSize ) > 0.05
			|| !ReferenceEquals( this._fontFamily, style.FontFamily )
			|| this._characterSpacing != style.CharacterSpacing;
		if( typographyChanged ) {
			this._fontSize = style.FontSize;
			this._fontFamily = style.FontFamily;
			this._characterSpacing = style.CharacterSpacing;

			this._nameText.FontSize = style.FontSize;
			this._nameText.FontFamily = style.FontFamily;
			this._nameText.CharacterSpacing = style.CharacterSpacing;

			double pillFontSize = Math.Max( 8.5, style.FontSize - 2.5 );
			this._countText.FontSize = pillFontSize;
			this._countText.FontFamily = style.FontFamily;
			this._countText.CharacterSpacing = style.CharacterSpacing;

			double badgeFontSize = Math.Max( 9.0, style.FontSize - 2.0 );
			this._badgeText.FontSize = badgeFontSize;
			this._badgeText.FontFamily = style.FontFamily;
			this._layoutDirty = true;
		}

		if( !string.Equals( this._name, row.Name, StringComparison.Ordinal ) ) {
			this._name = row.Name;
			this._nameText.Text = row.Name;
			this._layoutDirty = true;
		}

		this._fullPath = row.FullPath;

		bool weightChanged = this._isSelected != row.IsSelected || isRoot != ( this._nameText.FontWeight.Weight == FontWeights.SemiBold.Weight && !this._isSelected );
		bool wasBold = this._isSelected || this._nameText.FontWeight.Weight == FontWeights.SemiBold.Weight;
		bool shouldBold = isRoot || row.IsSelected;
		if( wasBold != shouldBold || weightChanged ) {
			FontWeight targetWeight = shouldBold ? FontWeights.SemiBold : FontWeights.Normal;
			if( this._nameText.FontWeight.Weight != targetWeight.Weight ) {
				this._nameText.FontWeight = targetWeight;
				this._layoutDirty = true;
			}
		}

		this._isSelected = row.IsSelected;
		this._isDirectMatch = row.IsDirectMatch;

		Brush targetForeground = row.IsSelected
			? style.SelectedForeground
			: ( row.IsDirectMatch ? style.DirectMatchForeground : style.NormalForeground );
		if( !ReferenceEquals( this._nameForeground, targetForeground ) ) {
			this._nameForeground = targetForeground;
			this._nameText.Foreground = targetForeground;
		}

		if( !ReferenceEquals( this._subtleForeground, style.SubtleForeground ) ) {
			this._subtleForeground = style.SubtleForeground;
			this._chevronIcon.Foreground = style.SubtleForeground;
			this._countText.Foreground = style.SubtleForeground;
		}
		if( !ReferenceEquals( this._pillBackground, style.PillBackground ) ) {
			this._pillBackground = style.PillBackground;
			this._countPill.Background = style.PillBackground;
		}

		int clampedCount = row.HasChildren ? Math.Max( 0, subfolderCount ) : 0;
		if( this._subfolderCount != clampedCount ) {
			this._subfolderCount = clampedCount;
			Visibility pillVis = ( clampedCount > 0 ).ToVisibility();
			if( this._countPill.Visibility != pillVis ) {
				this._countPill.Visibility = pillVis;
			}
			if( clampedCount > 0 ) {
				this._countText.Text = clampedCount.ToString( CultureInfo.InvariantCulture );
			}
			this._layoutDirty = true;
		}

		this.ApplyBadge( badgeText, badgeBrush, badgeOpacity );
		this.UpdateTooltipIfChanged( row.FullPath, row.Origin, clampedCount );

		if( this._layoutDirty ) {
			this.Measure( new Size( double.PositiveInfinity, style.RowHeight ) );
			this._cachedDesiredWidth = this.DesiredSize.Width;
			this._layoutDirty = false;
		}
	}

	internal void ClearBinding()
	{
		this._nodeId = FolderNodeId.None;
		this._visibleRow = -1;
		this._isSelected = false;
		if( this._badgeVisible ) {
			this._badgeVisible = false;
			this._badgeText.Visibility = Visibility.Collapsed;
		}
	}

	protected override AutomationPeer OnCreateAutomationPeer()
	{
		return new FolderTreeRowAutomationPeer( this );
	}

	private void ApplyBadge( string? badgeText, Brush? badgeBrush, double badgeOpacity )
	{
		bool shouldShow = !string.IsNullOrEmpty( badgeText ) && badgeOpacity > 0.001;
		if( !shouldShow ) {
			if( this._badgeVisible ) {
				this._badgeVisible = false;
				this._badgeText.Visibility = Visibility.Collapsed;
				this._layoutDirty = true;
			}
			return;
		}

		if( !this._badgeVisible ) {
			this._badgeVisible = true;
			this._badgeText.Visibility = Visibility.Visible;
			this._layoutDirty = true;
		}
		if( !string.Equals( this._badgeDisplayText, badgeText, StringComparison.Ordinal ) ) {
			this._badgeDisplayText = badgeText!;
			this._badgeText.Text = badgeText;
			this._layoutDirty = true;
		}
		if( badgeBrush is not null && !ReferenceEquals( this._badgeBrush, badgeBrush ) ) {
			this._badgeBrush = badgeBrush;
			this._badgeText.Foreground = badgeBrush;
		}
		double clampedOpacity = Math.Clamp( badgeOpacity, 0.0, 1.0 );
		if( double.IsNaN( this._badgeOpacity ) || Math.Abs( this._badgeOpacity - clampedOpacity ) > 0.01 ) {
			this._badgeOpacity = clampedOpacity;
			this._badgeText.Opacity = clampedOpacity;
		}
	}

	private void UpdateTooltipIfChanged( string fullPath, FolderOriginKind origin, int subfolderCount )
	{
		if( this._tooltipKeyOrigin == origin
			&& this._tooltipKeySubfolderCount == subfolderCount
			&& string.Equals( this._tooltipKeyPath, fullPath, StringComparison.Ordinal ) ) {
			return;
		}

		this._tooltipKeyPath = fullPath;
		this._tooltipKeyOrigin = origin;
		this._tooltipKeySubfolderCount = subfolderCount;

		string originLabel = FormatOriginLabel( origin );
		string displayPath = string.IsNullOrEmpty( fullPath ) ? this._name : fullPath;
		string suffix = subfolderCount > 0
			? $" · {subfolderCount} subfolder{( subfolderCount == 1 ? string.Empty : "s" )}"
			: string.Empty;
		ToolTipService.SetToolTip( this, $"{displayPath}\n{originLabel}{suffix}" );
	}

	private static string FormatOriginLabel( FolderOriginKind origin )
	{
		return origin switch {
			FolderOriginKind.LocalOnly => "Local only",
			FolderOriginKind.RemoteOnly => "Server only",
			_ => "Synced",
		};
	}

	private void OnChevronButtonClick( object sender, RoutedEventArgs e )
	{
		if( this._hasChildren && this._nodeId.IsValid ) {
			this._onChevronClicked?.Invoke( this );
		}
	}
}