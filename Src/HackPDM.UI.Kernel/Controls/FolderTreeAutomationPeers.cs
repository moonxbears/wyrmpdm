using System;
using System.Collections.Generic;

using HackPDM.Infrastructure;

using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;

namespace HackPDM.Controls;

/// <summary>Viewport-level UIA tree peer returning only the <c>K</c> materialized row peers (O(viewport)).</summary>
public sealed partial class FolderTreeViewportAutomationPeer : FrameworkElementAutomationPeer, ISelectionProvider, IScrollProvider
{
	private const double NoScrollPercent = -1.0;

	private readonly FolderTreeViewport _viewport;

	public FolderTreeViewportAutomationPeer( FolderTreeViewport owner ) : base( owner )
	{
		this._viewport = owner;
	}

	public bool CanSelectMultiple => false;
	public bool IsSelectionRequired => false;

	public bool HorizontallyScrollable => this._viewport.ScrollableWidthPx > 0.5;
	public bool VerticallyScrollable => this._viewport.ScrollableHeightPx > 0.5;

	public double HorizontalScrollPercent => this.HorizontallyScrollable
		? Math.Clamp( ( this._viewport.HorizontalOffsetPx / this._viewport.ScrollableWidthPx ) * 100.0, 0.0, 100.0 )
		: NoScrollPercent;

	public double VerticalScrollPercent => this.VerticallyScrollable
		? Math.Clamp( ( this._viewport.VerticalOffsetPx / this._viewport.ScrollableHeightPx ) * 100.0, 0.0, 100.0 )
		: NoScrollPercent;

	public double HorizontalViewSize {
		get {
			double totalWidth = this._viewport.ViewportWidthPx + this._viewport.ScrollableWidthPx;
			return totalWidth > 0.5
				? Math.Clamp( ( this._viewport.ViewportWidthPx / totalWidth ) * 100.0, 0.0, 100.0 )
				: 100.0;
		}
	}

	public double VerticalViewSize {
		get {
			double totalHeight = this._viewport.ViewportHeightPx + this._viewport.ScrollableHeightPx;
			return totalHeight > 0.5
				? Math.Clamp( ( this._viewport.ViewportHeightPx / totalHeight ) * 100.0, 0.0, 100.0 )
				: 100.0;
		}
	}

	public IRawElementProviderSimple[] GetSelection()
	{
		if( this._viewport.TryGetActiveSelectedRow( out FolderTreeRow? row ) && row is not null ) {
			AutomationPeer? peer = FromElement( row ) ?? CreatePeerForElement( row );
			if( peer is not null ) {
				return [ this.ProviderFromPeer( peer ) ];
			}
		}
		return [];
	}

	public void Scroll( ScrollAmount horizontalAmount, ScrollAmount verticalAmount )
	{
		double targetH = this._viewport.HorizontalOffsetPx;
		double targetV = this._viewport.VerticalOffsetPx;
		double rowH = Math.Max( 1.0, this._viewport.RowHeightPx );
		double viewH = Math.Max( rowH, this._viewport.ViewportHeightPx );
		double viewW = Math.Max( 24.0, this._viewport.ViewportWidthPx );

		targetH = horizontalAmount switch {
			ScrollAmount.LargeDecrement => targetH - ( viewW * 0.8 ),
			ScrollAmount.SmallDecrement => targetH - 24.0,
			ScrollAmount.LargeIncrement => targetH + ( viewW * 0.8 ),
			ScrollAmount.SmallIncrement => targetH + 24.0,
			_ => targetH,
		};

		targetV = verticalAmount switch {
			ScrollAmount.LargeDecrement => targetV - viewH,
			ScrollAmount.SmallDecrement => targetV - rowH,
			ScrollAmount.LargeIncrement => targetV + viewH,
			ScrollAmount.SmallIncrement => targetV + rowH,
			_ => targetV,
		};

		this._viewport.ScrollToPx( targetH, targetV );
	}

	public void SetScrollPercent( double horizontalPercent, double verticalPercent )
	{
		double targetH = horizontalPercent >= 0.0
			? Math.Clamp( horizontalPercent / 100.0, 0.0, 1.0 ) * this._viewport.ScrollableWidthPx
			: this._viewport.HorizontalOffsetPx;
		double targetV = verticalPercent >= 0.0
			? Math.Clamp( verticalPercent / 100.0, 0.0, 1.0 ) * this._viewport.ScrollableHeightPx
			: this._viewport.VerticalOffsetPx;
		this._viewport.ScrollToPx( targetH, targetV );
	}

	internal void RaiseSelectionOrFocusEvents( FolderTreeRow? row, bool selectionChanged, bool focusChanged )
	{
		if( row is null ) {
			return;
		}
		AutomationPeer? rowPeer = FromElement( row ) ?? CreatePeerForElement( row );
		if( rowPeer is null ) {
			return;
		}
		if( selectionChanged && ListenerExists( AutomationEvents.SelectionItemPatternOnElementSelected ) ) {
			rowPeer.RaiseAutomationEvent( AutomationEvents.SelectionItemPatternOnElementSelected );
		}
		if( focusChanged && ListenerExists( AutomationEvents.AutomationFocusChanged ) ) {
			rowPeer.RaiseAutomationEvent( AutomationEvents.AutomationFocusChanged );
		}
	}

	protected override AutomationControlType GetAutomationControlTypeCore()
	{
		return AutomationControlType.Tree;
	}

	protected override string GetClassNameCore()
	{
		return nameof( FolderTreeViewport );
	}

	protected override object? GetPatternCore( PatternInterface patternInterface )
	{
		return patternInterface switch {
			PatternInterface.Selection => this,
			PatternInterface.Scroll => this,
			_ => base.GetPatternCore( patternInterface ),
		};
	}

	protected override IList<AutomationPeer> GetChildrenCore()
	{
		IReadOnlyList<FolderTreeRow> activeRows = this._viewport.GetActivePoolRows();
		List<AutomationPeer> peers = new( activeRows.Count );
		for( int i = 0; i < activeRows.Count; i++ ) {
			FolderTreeRow row = activeRows[ i ];
			if( row.NodeId.IsValid ) {
				AutomationPeer? peer = FromElement( row ) ?? CreatePeerForElement( row );
				if( peer is not null ) {
					peers.Add( peer );
				}
			}
		}
		return peers;
	}
}

/// <summary>UIA tree-item peer for a pooled <see cref="FolderTreeRow"/>.</summary>
public sealed partial class FolderTreeRowAutomationPeer : FrameworkElementAutomationPeer, ISelectionItemProvider, IExpandCollapseProvider, IScrollItemProvider
{
	private readonly FolderTreeRow _row;

	public FolderTreeRowAutomationPeer( FolderTreeRow owner ) : base( owner )
	{
		this._row = owner;
	}

	public bool IsSelected => this._row.IsSelected;

	public IRawElementProviderSimple? SelectionContainer {
		get {
			FolderTreeViewport? viewport = this._row.FindAncestor<FolderTreeViewport>();
			if( viewport is null ) {
				return null;
			}
			AutomationPeer? peer = FromElement( viewport ) ?? CreatePeerForElement( viewport );
			return peer is not null ? this.ProviderFromPeer( peer ) : null;
		}
	}

	public ExpandCollapseState ExpandCollapseState {
		get {
			if( !this._row.HasChildren ) {
				return ExpandCollapseState.LeafNode;
			}
			return this._row.IsExpanded
				? ExpandCollapseState.Expanded
				: ExpandCollapseState.Collapsed;
		}
	}

	public void Select()
	{
		this._row.InvokeSelect();
	}

	public void AddToSelection()
	{
		this._row.InvokeSelect();
	}

	public void RemoveFromSelection()
	{
	}

	public void Expand()
	{
		if( this._row.HasChildren ) {
			this._row.SetExpanded( true );
		}
	}

	public void Collapse()
	{
		if( this._row.HasChildren ) {
			this._row.SetExpanded( false );
		}
	}

	public void ScrollIntoView()
	{
		this._row.RequestScrollIntoView();
	}

	protected override AutomationControlType GetAutomationControlTypeCore()
	{
		return AutomationControlType.TreeItem;
	}

	protected override string GetClassNameCore()
	{
		return nameof( FolderTreeRow );
	}

	protected override string GetNameCore()
	{
		return this._row.FolderName;
	}

	protected override int GetPositionInSetCore()
	{
		return this._row.PositionInSet;
	}

	protected override int GetSizeOfSetCore()
	{
		return this._row.SizeOfSet;
	}

#if WINDOWS
	protected override int GetLevelCore()
	{
		return Math.Max( 1, this._row.Depth + 1 );
	}
#endif

	protected override object? GetPatternCore( PatternInterface patternInterface )
	{
		return patternInterface switch {
			PatternInterface.SelectionItem => this,
			PatternInterface.ExpandCollapse => this,
			PatternInterface.ScrollItem => this,
			_ => base.GetPatternCore( patternInterface ),
		};
	}
}